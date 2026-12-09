using System;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Profiling;
using Saesentsessis.Rendering.Buffers;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// Per-camera CPU culling of one store's spot lights, and the GPU buffer of visible light indices the draws read.
	/// </summary>
	/// <remarks>
	/// Culling layout, per pool (static, then dynamic): one region per bucket, each sized for the whole pool, because the
	/// parallel jobs append without knowing how many lights land in a bucket. Bucket 0 holds the lights the camera may be
	/// inside of (inside pass, LOD0), bucket <c>1 + lod</c> the other lights drawn with that LOD (outside pass). When the
	/// camera splits large lights off (for the downsampled light buffer), large outside lights are in bucket
	/// <c>1 + LodCount + lod</c> instead.
	/// <para>
	/// Draw layout: the kept lights of every slot, back to back in slot order (<see cref="Complete"/> gives each slot its
	/// compact start). The draw ranges are compact, and <see cref="Upload"/> copies the kept indices together and
	/// uploads them with one <c>SetData</c> into a buffer sized for the visible lights. The upload happens while the
	/// camera's graph executes: URP submits every camera before recording the next, so a later camera's upload can't
	/// reach an earlier camera's draws.
	/// </para>
	/// </remarks>
	internal sealed class SpotLightCuller : IDisposable
	{
		private const int PoolCount = 2;
		private const int SlotsPerPool = SpotLightCullingJob.MaxBucketCount;
		private const int SlotCount = PoolCount * SlotsPerPool;

		private static int Slot(int pool, int bucket) => pool * SlotsPerPool + bucket;

		private static int ClampToCreated(int count, NativeArray<float4> spheres)
			=> math.min(count, spheres.IsCreated ? spheres.Length : 0);

		private static void DisposeIfCreated<T>(ref NativeArray<T> array) where T : struct
		{
			if (array.IsCreated)
				array.Dispose();

			array = default;
		}

		private static void EnsureRows<T>(ref NativeArray<T> array, int required) where T : struct
		{
			if (array.IsCreated && array.Length >= required)
				return;

			if (array.IsCreated)
				array.Dispose();

			array = new NativeArray<T>(math.ceilpow2(math.max(required, 256)), Allocator.Persistent,
				NativeArrayOptions.UninitializedMemory);
		}

		private static void EnsureConstantBuffer(ref GraphicsBuffer buffer, int rows)
		{
			if (buffer != null && buffer.count >= rows)
				return;

			buffer?.Release();
			buffer = new GraphicsBuffer(GraphicsBuffer.Target.Constant, math.ceilpow2(rows), SpotLightRecords.RowBytes);
		}

		// Per slot (pool * SlotsPerPool + bucket): region start in the culling layout, start in the draw layout, and
		// visible lights kept.
		private readonly int[] _regions = new int[SlotCount];
		private readonly int[] _compactStarts = new int[SlotCount];
		private readonly int[] _counts = new int[SlotCount];

		private NativeArray<uint> _indices;
		private NativeArray<int> _counters;

		// The kept indices of every slot, back to back (the draw layout); filled on demand after Complete.
		private NativeArray<uint> _compactIndices;
		private bool _compacted;

		// Class counts (LightClassJob: clip class, then unprofiled before profiled) per slot, as found and as kept; and per
		// pool whether it had references to order by (without, every light of it has no boxes).
		private NativeArray<int> _regionStarts;
		private NativeArray<LightClassCounts> _foundClasses;
		private readonly LightClassCounts[] _classes = new LightClassCounts[SlotCount];
		private readonly bool[] _poolHasReferences = new bool[PoolCount];

		/// <summary>
		/// The profiles' flags the partition reads (<see cref="LightClassJob{TLight}.ProfileFlags"/>: profiled), copied at
		/// <see cref="Schedule"/> so the caller may change its own while the jobs run.
		/// </summary>
		private NativeList<byte> _profiled;

		/// <summary>
		/// The clip class of lights a region wasn't ordered by clip class for: without boxes, or general when clip boxes
		/// draw without the partition (<c>ForceGeneralClipVariant</c>).
		/// </summary>
		private int _defaultClipClass;

		private GraphicsBuffer _buffer;
		private JobHandle _handle;

		// Constant-buffer path: per slot its compact start, kept count, first record row and plain lights (LayOutRecords);
		// the records and the camera's clip box table (UploadRecords), on the CPU as raw bits and on the GPU.
		private NativeArray<int4> _slotLayout;
		private readonly int[] _rowStarts = new int[SlotCount];
		private readonly int[] _plainCounts = new int[SlotCount];
		private NativeArray<uint4> _records;
		private NativeArray<uint4> _boxTable;
		private NativeArray<int> _boxRemap;
		private NativeArray<int> _boxStats;
		private GraphicsBuffer _recordBuffer;
		private GraphicsBuffer _boxTableBuffer;

		// Stand-ins for a pool without lights or references (jobs can't take unassigned arrays).
		private NativeArray<uint4> _noRows;
		private NativeArray<uint2> _noReferences;

		/// <summary>
		/// Empty stand-ins for the partition's inputs it doesn't read (a job's arrays must exist).
		/// </summary>
		private NativeArray<PackedClipBoxReferences> _noClipBoxReferences;
		private NativeArray<PackedSpotLightData> _noLights;

		public SpotLightCuller()
		{
			_counters = new NativeArray<int>(SlotCount, Allocator.Persistent);
			_regionStarts = new NativeArray<int>(SlotCount, Allocator.Persistent);
			_foundClasses = new NativeArray<LightClassCounts>(SlotCount, Allocator.Persistent);
			_profiled = new NativeList<byte>(16, Allocator.Persistent);
			_noClipBoxReferences = new NativeArray<PackedClipBoxReferences>(0, Allocator.Persistent);
			_noLights = new NativeArray<PackedSpotLightData>(0, Allocator.Persistent);
		}

		/// <summary>
		/// Constant-buffer path: the records of the last <see cref="UploadRecords"/> (<see cref="SpotLightRecords"/>), with
		/// at least a window of rows past the last record, so every window bound from a record is fully backed.
		/// </summary>
		public GraphicsBuffer Records => _recordBuffer;

		/// <summary>
		/// Constant-buffer path: the camera's clip box table (a whole window); null until clip boxes were gathered.
		/// </summary>
		public GraphicsBuffer BoxTable => _boxTableBuffer;

		/// <summary>
		/// Constant-buffer path: lights the last <see cref="UploadRecords"/> skipped because the camera's clip box table
		/// was full, and the distinct boxes its lights referenced.
		/// </summary>
		public int SkippedClipBoxLights { get; private set; }

		/// <inheritdoc cref="SkippedClipBoxLights"/>
		public int NeededClipBoxes { get; private set; }

		/// <summary>
		/// Visible light indices; bind before drawing (valid after <see cref="Complete"/>).
		/// </summary>
		public GraphicsBuffer Buffer => _buffer;

		/// <summary>
		/// Visible lights the last <see cref="Complete"/> dropped because of its maximum.
		/// </summary>
		public int Dropped { get; private set; }

		/// <summary>
		/// Visible lights kept by the last <see cref="Complete"/>, over every pool and bucket.
		/// </summary>
		public int Visible { get; private set; }

		/// <summary>
		/// LOD count of the last scheduled camera.
		/// </summary>
		public int LodCount { get; private set; } = 1;

		/// <summary>
		/// Whether the last scheduled camera split large outside lights into buckets of their own
		/// (<see cref="LargeDraw"/>).
		/// </summary>
		public bool SplitsLargeLights { get; private set; }

		/// <summary>
		/// Lights kept by the last <see cref="Complete"/> that the downsampled buffer draws when large lights are split
		/// off: every inside-pass light and every large outside light, over both pools.
		/// </summary>
		public int LowResolutionLights { get; private set; }

		/// <summary>
		/// Whether the last <see cref="Schedule"/> ordered each region by clip class (<see cref="ClipClasses"/>;
		/// see the draw ranges' <c>classes</c>).
		/// </summary>
		public bool PartitionedByClipClass { get; private set; }

		/// <summary>
		/// Whether the last <see cref="Schedule"/> ordered each region unprofiled before profiled (some profile index is
		/// profiled; see the draw ranges' <c>classes</c>).
		/// </summary>
		public bool PartitionedByProfile { get; private set; }

		/// <summary>
		/// Whether the last <see cref="Schedule"/> used <see cref="SpotLightCullingFastJob"/> (one LOD) rather than
		/// <see cref="SpotLightCullingJob"/>.
		/// </summary>
		internal bool LastUsedFastJob { get; private set; }

		/// <summary>
		/// Use <see cref="SpotLightCullingJob"/> even with one LOD (tests compare it with the fast job).
		/// </summary>
		internal bool ForceLodJob { get; set; }

		private int BucketCount => 1 + LodCount * (SplitsLargeLights ? 2 : 1);

		/// <summary>
		/// Schedules culling of the first <paramref name="staticCount"/> static and <paramref name="dynamicCount"/> dynamic
		/// lights of <paramref name="store"/> (what its GPU mirror holds). Pair with <see cref="Complete"/>.
		/// </summary>
		/// <param name="partitionByClipClass">Also order each region by clip class (<see cref="PartitionedByClipClass"/>).</param>
		/// <param name="profiled">Per profile index, nonzero when its lights draw through the lookup table: each region is
		/// also ordered unprofiled before profiled (<see cref="PartitionedByProfile"/>). Empty: none is.</param>
		/// <param name="defaultClipClass">The clip class of lights not ordered by clip class (general when clip boxes draw
		/// without the partition).</param>
		public JobHandle Schedule(LightStore store, in SpotLightCullingCamera camera, int staticCount, int dynamicCount,
			bool partitionByClipClass = false, NativeArray<byte> profiled = default, int defaultClipClass = ClipClasses.NoBoxes)
		{
			_handle.Complete();

			var anyProfiled = false;
			_profiled.Clear();
			if (profiled.IsCreated)
			{
				_profiled.CopyFrom(profiled);
				for (var profile = 0; profile < profiled.Length; profile++)
					anyProfiled |= profiled[profile] != 0;
			}

			PartitionedByProfile = anyProfiled;
			_defaultClipClass = defaultClipClass;

			// Before the culling jobs: getting the references may first drop removed boxes from them, which waits for
			// every reader of the store.
			var staticReferences = partitionByClipClass ? store.GetSpotLightClipBoxReferences(LightTransformMode.Static) : default;
			var dynamicReferences = partitionByClipClass ? store.GetSpotLightClipBoxReferences(LightTransformMode.Dynamic) : default;

			store.GetSpotLightCullingInput(LightTransformMode.Static, out var staticSpheres, out var staticLights, out _);
			store.GetSpotLightCullingInput(LightTransformMode.Dynamic, out var dynamicSpheres, out var dynamicLights, out var dynamicDependency);

			staticCount = ClampToCreated(staticCount, staticSpheres);
			dynamicCount = ClampToCreated(dynamicCount, dynamicSpheres);

			LodCount = camera.LodCount;
			SplitsLargeLights = camera.LargeBucketOffset != 0;
			LastUsedFastJob = LodCount == 1 && ForceLodJob == false;
			LayOutRegions(staticCount, dynamicCount);
			ResetCounters();

			var handle = default(JobHandle);

			PartitionedByClipClass = partitionByClipClass;
			_poolHasReferences[(int)LightTransformMode.Static] = staticReferences.IsCreated;
			_poolHasReferences[(int)LightTransformMode.Dynamic] = dynamicReferences.IsCreated;

			if (staticCount > 0)
			{
				handle = ScheduleJob(staticSpheres, staticLights, staticCount, camera, LightTransformMode.Static, default);
				handle = SchedulePartition(store, staticReferences, LightTransformMode.Static, handle);
			}

			if (dynamicCount > 0)
			{
				var dynamicHandle = ScheduleJob(dynamicSpheres, dynamicLights, dynamicCount, camera, LightTransformMode.Dynamic,
					dynamicDependency);
				handle = JobHandle.CombineDependencies(handle,
					SchedulePartition(store, dynamicReferences, LightTransformMode.Dynamic, dynamicHandle));
			}

			_handle = handle;
			store.AddLightReader(handle);
			JobHandle.ScheduleBatchedJobs();
			return handle;
		}

		/// <summary>
		/// Waits for culling and lays out the draws, keeping at most <paramref name="maxLights"/> visible lights (in slot
		/// order: static inside, static LOD0, LOD1, ..., large LOD0, LOD1, ..., then the same for dynamic lights).
		/// </summary>
		public void Complete(int maxLights)
		{
			_handle.Complete();
			_handle = default;

			var budget = math.max(0, maxLights);
			var visible = 0;
			var kept = 0;
			var lowResolution = 0;

			for (var pool = 0; pool < PoolCount; pool++)
			for (var bucket = 0; bucket < SlotsPerPool; bucket++)
			{
				var slot = Slot(pool, bucket);
				var found = bucket < BucketCount ? _counters[slot] : 0;

				visible += found;
				_counts[slot] = math.min(found, budget);
				_compactStarts[slot] = kept;
				budget -= _counts[slot];
				kept += _counts[slot];
				_classes[slot] = KeptClasses(pool, slot);

				if (bucket == SpotLightCullingJob.InsideBucket || IsLargeBucket(bucket))
					lowResolution += _counts[slot];
			}

			Visible = kept;
			Dropped = visible - kept;
			LowResolutionLights = SplitsLargeLights ? lowResolution : 0;
			SkippedClipBoxLights = 0;
			NeededClipBoxes = 0;
			_compacted = false;
		}

		/// <summary>
		/// Uploads the kept indices of every slot, back to back, with one <c>SetData</c>.
		/// </summary>
		public void Upload()
		{
			if (Visible == 0)
				return;

			Compact();
			EnsureBufferCapacity(Visible);
			_buffer.SetData(_compactIndices, 0, 0, Visible);
		}

		/// <summary>
		/// Constant-buffer path: gathers the kept lights' records in the draw layout (<see cref="SpotLightRecords"/>),
		/// builds the clip box table when <paramref name="clipBoxes"/>, and uploads both with one <c>SetData</c> each. Call
		/// after <see cref="Complete"/>, once the store's dynamic lights and boxes are synced for this frame.
		/// </summary>
		/// <param name="clipBoxes">Whether this camera draws by clip class: then every slot's lights without boxes come first
		/// at <see cref="SpotLightRecords.PlainRows"/>, the rest at <see cref="SpotLightRecords.ClipRows"/>; otherwise every
		/// light is plain.</param>
		/// <param name="windows">The windows the draws bind (1024 or 4096 rows each, as the shader declares).</param>
		public void UploadRecords(LightStore store, bool clipBoxes, in ConstantBufferWindowLayout windows)
		{
			if (Visible == 0 || store == null || store.IsAllocated == false)
				return;

			Compact();
			var rows = LayOutRecords(clipBoxes);
			EnsureRows(ref _records, rows);

			var gather = new SpotLightRecordGatherJob
			{
				Indices = _compactIndices,
				Slots = _slotLayout,
				SlotsPerPool = SlotsPerPool,
				StaticTransforms = Rows(store.GetSpotLightTransforms(LightTransformMode.Static)),
				StaticLights = Rows(store.GetSpotLights(LightTransformMode.Static)),
				StaticReferences = References(store, LightTransformMode.Static, clipBoxes),
				DynamicTransforms = Rows(store.GetSpotLightTransforms(LightTransformMode.Dynamic)),
				DynamicLights = Rows(store.GetSpotLights(LightTransformMode.Dynamic)),
				DynamicReferences = References(store, LightTransformMode.Dynamic, clipBoxes),
				Records = _records
			};

			var boxCapacity = SpotLightRecords.BoxCapacity(windows.WindowRows);
			var boxTable = clipBoxes ? CreateBoxTableJob(store, boxCapacity) : default;

			// Up to one batch, the work is shorter than scheduling it and waiting for a worker: run it here (Burst).
			if (Visible <= SpotLightRecordGatherJob.BatchSize)
			{
				gather.RunBatch(Visible);
				if (clipBoxes)
					boxTable.Run();
			}
			else
			{
				var handle = gather.ScheduleBatch(Visible, SpotLightRecordGatherJob.BatchSize);
				if (clipBoxes)
					handle = boxTable.Schedule(handle);

				handle.Complete();
			}

			EnsureConstantBuffer(ref _recordBuffer, windows.BackingRows(rows));
			_recordBuffer.SetData(_records, 0, 0, rows);

			if (clipBoxes == false)
				return;

			SkippedClipBoxLights = _boxStats[SpotLightClipBoxTableJob.SkippedLightsStat];
			NeededClipBoxes = _boxStats[SpotLightClipBoxTableJob.NeededBoxesStat];
			var tableRows = boxCapacity * SpotLightRecords.BoxRows;
			if (_boxTableBuffer == null || _boxTableBuffer.count != tableRows)
			{
				_boxTableBuffer?.Release();
				_boxTableBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Constant, tableRows, SpotLightRecords.RowBytes);
			}

			var usedRows = _boxStats[SpotLightClipBoxTableJob.UsedBoxesStat] * SpotLightRecords.BoxRows;
			if (usedRows > 0)
				_boxTableBuffer.SetData(_boxTable, 0, 0, usedRows);
		}

		/// <summary>
		/// Constant-buffer path: the first record row of the light at <paramref name="compactIndex"/> in the draw layout
		/// (a draw range's start, plus the lights before its clip class).
		/// </summary>
		public int RecordRow(int compactIndex)
		{
			for (var slot = 0; slot < SlotCount; slot++)
			{
				var local = compactIndex - _compactStarts[slot];
				if (local >= 0 && local < _counts[slot])
					return _rowStarts[slot] + SpotLightRecords.RowInSlot(local, _plainCounts[slot]);
			}

			return 0;
		}

		/// <summary>
		/// Lights of <paramref name="pool"/> the camera may be inside of: inside pass, LOD0.
		/// </summary>
		public RangeInt InsideDraw(LightTransformMode pool) => Draw(pool, SpotLightCullingJob.InsideBucket);

		/// <summary>
		/// The other visible lights of <paramref name="pool"/> drawn with <paramref name="lod"/>: outside pass. With
		/// <see cref="SplitsLargeLights"/>, only the small ones (the large ones are in <see cref="LargeDraw"/>).
		/// </summary>
		public RangeInt OutsideDraw(LightTransformMode pool, int lod) => Draw(pool, 1 + lod);

		/// <summary>
		/// Large outside lights of <paramref name="pool"/> drawn with <paramref name="lod"/> (outside pass); empty unless
		/// <see cref="SplitsLargeLights"/>.
		/// </summary>
		public RangeInt LargeDraw(LightTransformMode pool, int lod)
			=> SplitsLargeLights && (uint)lod < (uint)LodCount ? Draw(pool, 1 + LodCount + lod) : default;

		/// <summary>
		/// <see cref="InsideDraw(LightTransformMode)"/> and its classes (<see cref="LightClassJob{TLight}"/>): how many of its
		/// lights fall into each, in the order it lists them. A region nothing ordered has all its lights in one class (the
		/// default clip class, unprofiled).
		/// </summary>
		public RangeInt InsideDraw(LightTransformMode pool, out LightClassCounts classes)
			=> Draw(pool, SpotLightCullingJob.InsideBucket, out classes);

		/// <summary>
		/// <see cref="OutsideDraw(LightTransformMode, int)"/> and its classes (as
		/// <see cref="InsideDraw(LightTransformMode, out LightClassCounts)"/>).
		/// </summary>
		public RangeInt OutsideDraw(LightTransformMode pool, int lod, out LightClassCounts classes) => Draw(pool, 1 + lod, out classes);

		/// <summary>
		/// <see cref="LargeDraw(LightTransformMode, int)"/> and its classes (as
		/// <see cref="InsideDraw(LightTransformMode, out LightClassCounts)"/>).
		/// </summary>
		public RangeInt LargeDraw(LightTransformMode pool, int lod, out LightClassCounts classes)
		{
			classes = default;
			return SplitsLargeLights && (uint)lod < (uint)LodCount ? Draw(pool, 1 + LodCount + lod, out classes) : default;
		}

		/// <summary>
		/// Visible light indices of one draw range after <see cref="Complete"/> (for tests).
		/// </summary>
		internal NativeArray<uint> GetIndices(RangeInt drawRange)
		{
			Compact();
			return _compactIndices.GetSubArray(drawRange.start, drawRange.length);
		}

		/// <summary>
		/// A slot's lights per class, within what <see cref="Complete"/> kept (the beginning of the region). A pool nothing
		/// ordered has every kept light in its default class.
		/// </summary>
		private LightClassCounts KeptClasses(int pool, int slot)
		{
			var kept = _counts[slot];
			if (PartitionsPool(pool) == false)
				return LightClassCounts.AllIn(LightClasses.Key(PoolClipClass(pool), false), kept);

			return _foundClasses[slot].Trimmed(kept);
		}

		/// <summary>
		/// Whether a pool's regions are ordered: by clip class (it has references) or by profile.
		/// </summary>
		private bool PartitionsPool(int pool) => (PartitionedByClipClass && _poolHasReferences[pool]) || PartitionedByProfile;

		/// <summary>
		/// The clip class of a pool's lights when its regions aren't ordered by clip class: without boxes when partitioning
		/// by clip class found no references, else the default (general when clip boxes draw unpartitioned).
		/// </summary>
		private int PoolClipClass(int pool) => PartitionedByClipClass ? ClipClasses.NoBoxes : _defaultClipClass;

		private RangeInt Draw(LightTransformMode pool, int bucket)
		{
			if ((uint)bucket >= (uint)BucketCount)
				return default;

			var slot = Slot((int)pool, bucket);
			return new RangeInt(_compactStarts[slot], _counts[slot]);
		}

		private RangeInt Draw(LightTransformMode pool, int bucket, out LightClassCounts classes)
		{
			classes = (uint)bucket < (uint)BucketCount ? _classes[Slot((int)pool, bucket)] : default;
			return Draw(pool, bucket);
		}

		private bool IsLargeBucket(int bucket) => SplitsLargeLights && bucket > LodCount && bucket < BucketCount;

		/// <summary>
		/// Gives each bucket of each pool room for the whole pool: static buckets first, then dynamic ones.
		/// </summary>
		private void LayOutRegions(int staticCount, int dynamicCount)
		{
			var offset = 0;

			for (var pool = 0; pool < PoolCount; pool++)
			{
				var size = pool == (int)LightTransformMode.Static ? staticCount : dynamicCount;

				for (var bucket = 0; bucket < SlotsPerPool; bucket++)
				{
					_regions[Slot(pool, bucket)] = offset;
					_regionStarts[Slot(pool, bucket)] = offset;
					offset += bucket < BucketCount ? size : 0;
				}
			}

			EnsureIndexCapacity(offset);
		}

		private void ResetCounters()
		{
			for (var slot = 0; slot < SlotCount; slot++)
			{
				_counters[slot] = 0;
				_foundClasses[slot] = default;
			}
		}

		/// <summary>
		/// Orders one pool's regions by class once its culling job is done; nothing to do when neither clip classes (with
		/// references) nor profiles apply.
		/// </summary>
		private JobHandle SchedulePartition(LightStore store, NativeArray<PackedClipBoxReferences> references,
			LightTransformMode pool, JobHandle culling)
		{
			if (PartitionsPool((int)pool) == false)
				return culling;

			var byClipClass = PartitionedByClipClass && references.IsCreated;
			return new LightClassJob<PackedSpotLightData>
			{
				References = byClipClass ? references : _noClipBoxReferences,
				Lights = PartitionedByProfile ? store.GetSpotLights(pool) : _noLights,
				ProfileFlags = _profiled.AsArray(),
				ByClipClass = byClipClass,
				ByProfile = PartitionedByProfile,
				DefaultClipClass = PoolClipClass((int)pool),
				Indices = _indices,
				Counters = _counters,
				RegionStarts = _regionStarts,
				ClassCounts = _foundClasses,
				SlotStart = Slot((int)pool, 0)
			}.Schedule(BucketCount, 1, culling);
		}

		/// <summary>
		/// Each slot's first record row and plain lights (those drawn without clip boxes: the region's lights without boxes,
		/// profiled or not, when drawing by clip class, else every light), and the rows they need in all.
		/// </summary>
		private int LayOutRecords(bool clipBoxes)
		{
			if (_slotLayout.IsCreated == false)
				_slotLayout = new NativeArray<int4>(SlotCount, Allocator.Persistent);

			var rows = 0;
			for (var slot = 0; slot < SlotCount; slot++)
			{
				var count = _counts[slot];
				var plain = clipBoxes ? math.min(_classes[slot].Before(LightClasses.Key(ClipClasses.OneBox, false)), count) : count;
				_rowStarts[slot] = rows;
				_plainCounts[slot] = plain;
				_slotLayout[slot] = new int4(_compactStarts[slot], count, rows, plain);
				rows += plain * SpotLightRecords.PlainRows + (count - plain) * SpotLightRecords.ClipRows;
			}

			return rows;
		}

		/// <summary>
		/// <paramref name="source"/> (16 B elements) as rows of raw bits, or a stand-in when it doesn't exist.
		/// </summary>
		private NativeArray<uint4> Rows<T>(NativeArray<T> source) where T : struct
		{
			if (source.IsCreated)
				return source.Reinterpret<uint4>(UnsafeUtility.SizeOf<T>());

			if (_noRows.IsCreated == false)
				_noRows = new NativeArray<uint4>(1, Allocator.Persistent);

			return _noRows;
		}

		private NativeArray<uint2> References(LightStore store, LightTransformMode pool, bool clipBoxes)
		{
			var references = clipBoxes ? store.GetSpotLightClipBoxReferences(pool) : default;
			if (references.IsCreated)
				return references.Reinterpret<uint2>(UnsafeUtility.SizeOf<PackedClipBoxReferences>());

			if (_noReferences.IsCreated == false)
				_noReferences = new NativeArray<uint2>(0, Allocator.Persistent);

			return _noReferences;
		}

		private SpotLightClipBoxTableJob CreateBoxTableJob(LightStore store, int capacity)
		{
			var storeBoxes = store.GetClipBoxes();
			var boxCount = storeBoxes.IsCreated ? storeBoxes.Length : 0;

			EnsureRows(ref _boxRemap, math.max(boxCount, 1));
			EnsureRows(ref _boxTable, math.max(capacity, 1) * SpotLightRecords.BoxRows);
			if (_boxStats.IsCreated == false)
				_boxStats = new NativeArray<int>(3, Allocator.Persistent);

			return new SpotLightClipBoxTableJob
			{
				Slots = _slotLayout,
				StoreBoxes = boxCount > 0 ? Rows(storeBoxes) : Rows(default(NativeArray<uint4>)),
				Capacity = capacity,
				Records = _records,
				Remap = _boxRemap.GetSubArray(0, math.max(boxCount, 1)),
				Table = _boxTable,
				Stats = _boxStats
			};
		}

		/// <summary>
		/// Copies the kept part of every region into the draw layout, once per <see cref="Complete"/>.
		/// </summary>
		private void Compact()
		{
			if (_compacted)
				return;

			_compacted = true;
			if (_compactIndices.IsCreated == false || _compactIndices.Length < Visible)
			{
				if (_compactIndices.IsCreated)
					_compactIndices.Dispose();

				_compactIndices = new NativeArray<uint>(math.ceilpow2(math.max(Visible, 256)), Allocator.Persistent,
					NativeArrayOptions.UninitializedMemory);
			}

			for (var slot = 0; slot < SlotCount; slot++)
				if (_counts[slot] > 0)
					NativeArray<uint>.Copy(_indices, _regions[slot], _compactIndices, _compactStarts[slot], _counts[slot]);
		}

		private void EnsureBufferCapacity(int required)
		{
			if (_buffer != null && _buffer.count >= required)
				return;

			_buffer?.Release();
			_buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, math.ceilpow2(math.max(required, 64)), sizeof(uint));
		}

		private JobHandle ScheduleJob(NativeArray<float4> spheres, NativeArray<SpotLightCullingData> lights, int count,
			in SpotLightCullingCamera camera, LightTransformMode pool, JobHandle dependency)
		{
			if (LastUsedFastJob)
			{
				return new SpotLightCullingFastJob
				{
					Spheres = spheres,
					Lights = lights,
					Camera = camera,
					Indices = _indices,
					Counters = _counters,
					RegionStart = _regions[Slot((int)pool, 0)],
					RegionSize = count,
					CounterStart = Slot((int)pool, 0),
					Marker = FulumaProfiling.CullingJob
				}.ScheduleBatch(count, SpotLightCullingFastJob.BatchSize, dependency);
			}

			return new SpotLightCullingJob
			{
				Spheres = spheres,
				Lights = lights,
				Camera = camera,
				Indices = _indices,
				Counters = _counters,
				RegionStart = _regions[Slot((int)pool, 0)],
				RegionSize = count,
				CounterStart = Slot((int)pool, 0),
				Marker = FulumaProfiling.CullingJob
			}.ScheduleBatch(count, SpotLightCullingJob.BatchSize, dependency);
		}

		private void EnsureIndexCapacity(int required)
		{
			if (_indices.IsCreated && _indices.Length >= required)
				return;

			if (_indices.IsCreated)
				_indices.Dispose();

			_indices = new NativeArray<uint>(math.ceilpow2(math.max(required, 256)), Allocator.Persistent,
				NativeArrayOptions.UninitializedMemory);
		}

		public void Dispose()
		{
			_handle.Complete();
			_handle = default;

			if (_indices.IsCreated)
				_indices.Dispose();

			if (_compactIndices.IsCreated)
				_compactIndices.Dispose();

			DisposeIfCreated(ref _slotLayout);
			DisposeIfCreated(ref _records);
			DisposeIfCreated(ref _boxTable);
			DisposeIfCreated(ref _boxRemap);
			DisposeIfCreated(ref _boxStats);
			DisposeIfCreated(ref _noRows);
			DisposeIfCreated(ref _noReferences);
			DisposeIfCreated(ref _noClipBoxReferences);
			DisposeIfCreated(ref _noLights);
			if (_profiled.IsCreated)
				_profiled.Dispose();

			_recordBuffer?.Release();
			_recordBuffer = null;
			_boxTableBuffer?.Release();
			_boxTableBuffer = null;

			if (_counters.IsCreated)
				_counters.Dispose();

			if (_regionStarts.IsCreated)
				_regionStarts.Dispose();

			if (_foundClasses.IsCreated)
				_foundClasses.Dispose();

			_buffer?.Release();
			_buffer = null;
		}
	}
}

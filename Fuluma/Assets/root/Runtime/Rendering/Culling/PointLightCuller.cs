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
	/// Per-camera CPU culling of one store's point lights, and the GPU buffer of visible light indices the draws read. The
	/// point light counterpart of <see cref="SpotLightCuller"/>, with the same culling and draw layouts (see its remarks):
	/// per pool one region per bucket (0 inside, <c>1 + lod</c> outside, <c>1 + LodCount + lod</c> large outside lights),
	/// then the kept lights of every slot back to back.
	/// </summary>
	/// <remarks>
	/// Constant-buffer path (<see cref="UploadRecords"/>): every kept light's record (<see cref="PointLightRecords"/>) in the
	/// draw layout, uploaded into a constant buffer the draws bind in windows, and with clip boxes the camera's box table.
	/// With clip boxes each region is ordered by clip class (<see cref="ClipClasses"/>), as for spot lights.
	/// </remarks>
	internal sealed class PointLightCuller : IDisposable
	{
		private const int PoolCount = 2;
		private const int SlotsPerPool = PointLightCullingJob.MaxBucketCount;
		private const int SlotCount = PoolCount * SlotsPerPool;

		private static int Slot(int pool, int bucket) => pool * SlotsPerPool + bucket;

		private static int ClampToCreated(int count, NativeArray<float4> spheres)
			=> spheres.IsCreated ? math.clamp(count, 0, spheres.Length) : 0;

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
			buffer = new GraphicsBuffer(GraphicsBuffer.Target.Constant, math.ceilpow2(rows), PointLightRecords.RowBytes);
		}

		private readonly int[] _regions = new int[SlotCount];
		private readonly int[] _compactStarts = new int[SlotCount];
		private readonly int[] _counts = new int[SlotCount];

		private NativeArray<uint> _indices;
		private NativeArray<int> _counters;

		/// <summary>
		/// The kept indices of every slot, back to back (built on demand by <see cref="Compact"/>).
		/// </summary>
		private NativeArray<uint> _compactIndices;
		private bool _compacted;

		// Clip class counts (ClipClasses) per slot, as found and as kept; and per pool whether it had references to order
		// by (without, every light of it has no boxes).
		private NativeArray<int> _regionStarts;
		private NativeArray<LightClassCounts> _foundClasses;
		private readonly LightClassCounts[] _classes = new LightClassCounts[SlotCount];
		private readonly bool[] _poolHasReferences = new bool[PoolCount];

		/// <summary>
		/// The profiles' flags the partition reads (<see cref="LightClassJob{TLight}.ProfileFlags"/>), copied at
		/// <see cref="Schedule"/> so the caller may change its own while the jobs run.
		/// </summary>
		private NativeList<byte> _profileFlags;

		/// <summary>
		/// The clip class of lights a region wasn't ordered by clip class for: without boxes, or general when clip boxes
		/// draw without the partition (<c>ForceGeneralClipVariant</c>).
		/// </summary>
		private int _defaultClipClass;

		private GraphicsBuffer _buffer;
		private JobHandle _handle;

		// Constant-buffer path: per slot its compact start and kept count (the gather's map from light to pool), and the
		// records on the CPU as raw bits and on the GPU.
		private NativeArray<int2> _slotLayout;
		private NativeArray<uint4> _records;
		private GraphicsBuffer _recordBuffer;
		private NativeArray<uint4> _boxTable;
		private NativeArray<int> _boxRemap;
		private NativeArray<int> _boxStats;
		private GraphicsBuffer _boxTableBuffer;

		// Stand-ins for a pool without lights or references (jobs can't take unassigned arrays).
		private NativeArray<uint4> _noTransforms;
		private NativeArray<uint2> _noPairs;

		/// <summary>
		/// Empty stand-ins for the partition's inputs it doesn't read (a job's arrays must exist).
		/// </summary>
		private NativeArray<PackedClipBoxReferences> _noReferences;
		private NativeArray<PackedPointLightData> _noLights;

		public PointLightCuller()
		{
			_counters = new NativeArray<int>(SlotCount, Allocator.Persistent);
			_regionStarts = new NativeArray<int>(SlotCount, Allocator.Persistent);
			_foundClasses = new NativeArray<LightClassCounts>(SlotCount, Allocator.Persistent);
			_profileFlags = new NativeList<byte>(16, Allocator.Persistent);
			_noReferences = new NativeArray<PackedClipBoxReferences>(0, Allocator.Persistent);
			_noLights = new NativeArray<PackedPointLightData>(0, Allocator.Persistent);
		}

		/// <summary>
		/// Visible light indices of the last <see cref="Upload"/>, in the draw layout.
		/// </summary>
		public GraphicsBuffer Buffer => _buffer;

		/// <summary>
		/// Constant-buffer path: the records of the last <see cref="UploadRecords"/> (<see cref="PointLightRecords"/>), with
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
		/// Whether the last <see cref="Schedule"/> ordered each region by clip class (see the draw ranges'
		/// <c>clipClasses</c>).
		/// </summary>
		public bool PartitionedByClipClass { get; private set; }

		/// <summary>
		/// Whether the last <see cref="Schedule"/> ordered each region by profile flag (<see cref="LightClasses"/>): some profile
		/// draws with a two-color gradient, or with the lookup table off some profile is set.
		/// </summary>
		public bool PartitionedByProfile { get; private set; }

		/// <summary>
		/// Visible lights past the cap of the last <see cref="Complete"/>, not drawn.
		/// </summary>
		public int Dropped { get; private set; }

		/// <summary>
		/// Lights kept by the last <see cref="Complete"/>.
		/// </summary>
		public int Visible { get; private set; }

		/// <summary>
		/// Proxy LODs of the last <see cref="Schedule"/>'s camera.
		/// </summary>
		public int LodCount { get; private set; } = 1;

		/// <summary>
		/// Whether the last camera split large lights off (their buckets are filled).
		/// </summary>
		public bool SplitsLargeLights { get; private set; }

		/// <summary>
		/// Kept lights a downsampled light buffer draws with <see cref="SplitsLargeLights"/>: inside and large ones; else 0.
		/// </summary>
		public int LowResolutionLights { get; private set; }

		/// <summary>
		/// Whether the last <see cref="Schedule"/> used <see cref="PointLightCullingFastJob"/> (tests).
		/// </summary>
		internal bool LastUsedFastJob { get; private set; }

		/// <summary>
		/// Use <see cref="PointLightCullingJob"/> even with one LOD (tests).
		/// </summary>
		internal bool ForceLodJob { get; set; }

		private int BucketCount => 1 + LodCount * (SplitsLargeLights ? 2 : 1);

		/// <summary>
		/// Schedules culling of the first <paramref name="staticCount"/> static and <paramref name="dynamicCount"/> dynamic
		/// point lights of <paramref name="store"/> (what its GPU mirror holds). Pair with <see cref="Complete"/>.
		/// </summary>
		/// <param name="partitionByClipClass">Also order each region by clip class (<see cref="PartitionedByClipClass"/>).</param>
		/// <param name="profileFlags">Per profile slot its flag (<see cref="LightClasses"/>: nonzero for a two-color
		/// gradient, or with the lookup table off for any set profile): each region is also ordered by flag
		/// (<see cref="PartitionedByProfile"/>). Empty: all flag 0.</param>
		/// <param name="defaultClipClass">The clip class of lights not ordered by clip class (general when clip boxes draw
		/// without the partition).</param>
		public JobHandle Schedule(LightStore store, in PointLightCullingCamera camera, int staticCount, int dynamicCount,
			bool partitionByClipClass = false, NativeArray<byte> profileFlags = default,
			int defaultClipClass = ClipClasses.NoBoxes)
		{
			_handle.Complete();

			var anyProfiled = false;
			_profileFlags.Clear();
			if (profileFlags.IsCreated)
			{
				_profileFlags.CopyFrom(profileFlags);
				for (var profile = 0; profile < profileFlags.Length; profile++)
					anyProfiled |= profileFlags[profile] != 0;
			}

			PartitionedByProfile = anyProfiled;
			_defaultClipClass = defaultClipClass;

			// Before the culling jobs: getting the references may first drop removed boxes from them, which waits for every
			// reader of the store.
			var staticReferences = partitionByClipClass ? store.GetPointLightClipBoxReferences(LightTransformMode.Static) : default;
			var dynamicReferences = partitionByClipClass ? store.GetPointLightClipBoxReferences(LightTransformMode.Dynamic) : default;

			store.GetPointLightCullingInput(LightTransformMode.Static, out var staticSpheres, out _);
			store.GetPointLightCullingInput(LightTransformMode.Dynamic, out var dynamicSpheres, out var dynamicDependency);

			staticCount = ClampToCreated(staticCount, staticSpheres);
			dynamicCount = ClampToCreated(dynamicCount, dynamicSpheres);

			LodCount = camera.LodCount;
			SplitsLargeLights = camera.LargeBucketOffset != 0;
			LastUsedFastJob = LodCount == 1 && ForceLodJob == false;
			LayOutRegions(staticCount, dynamicCount);

			for (var slot = 0; slot < SlotCount; slot++)
			{
				_counters[slot] = 0;
				_foundClasses[slot] = default;
			}

			PartitionedByClipClass = partitionByClipClass;
			_poolHasReferences[(int)LightTransformMode.Static] = staticReferences.IsCreated;
			_poolHasReferences[(int)LightTransformMode.Dynamic] = dynamicReferences.IsCreated;

			var handle = default(JobHandle);

			if (staticCount > 0)
			{
				handle = ScheduleJob(staticSpheres, staticCount, camera, LightTransformMode.Static, default);
				handle = SchedulePartition(store, staticReferences, LightTransformMode.Static, handle);
			}

			if (dynamicCount > 0)
			{
				var dynamicHandle = ScheduleJob(dynamicSpheres, dynamicCount, camera, LightTransformMode.Dynamic, dynamicDependency);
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

				if (bucket == PointLightCullingJob.InsideBucket || IsLargeBucket(bucket))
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
		/// Constant-buffer path: gathers the kept lights' records in the draw layout (<see cref="PointLightRecords"/>) and
		/// uploads them with one <c>SetData</c>; with <paramref name="clipBoxes"/> also the camera's clip box table, the
		/// records' references rewritten to it. Call after <see cref="Complete"/>, once the store's dynamic lights and boxes are
		/// synced for this frame.
		/// </summary>
		/// <param name="clipBoxes">Whether the records carry the lights' clip box references (else every slot is unused).</param>
		/// <param name="windows">The windows the draws bind (1024 or 4096 rows each, as the shader declares).</param>
		public void UploadRecords(LightStore store, bool clipBoxes, in ConstantBufferWindowLayout windows)
		{
			if (Visible == 0 || store == null || store.IsAllocated == false)
				return;

			Compact();
			LayOutSlots();
			var rows = Visible * PointLightRecords.Rows;
			EnsureRows(ref _records, rows);

			var gather = new PointLightRecordGatherJob
			{
				Indices = _compactIndices,
				Slots = _slotLayout,
				SlotsPerPool = SlotsPerPool,
				StaticTransforms = Transforms(store.GetPointLightTransforms(LightTransformMode.Static)),
				StaticLights = Lights(store.GetPointLights(LightTransformMode.Static)),
				StaticReferences = References(store, LightTransformMode.Static, clipBoxes),
				DynamicTransforms = Transforms(store.GetPointLightTransforms(LightTransformMode.Dynamic)),
				DynamicLights = Lights(store.GetPointLights(LightTransformMode.Dynamic)),
				DynamicReferences = References(store, LightTransformMode.Dynamic, clipBoxes),
				Records = _records
			};

			var boxCapacity = PointLightRecords.BoxCapacity(windows.WindowRows);
			var boxTable = clipBoxes ? CreateBoxTableJob(store, boxCapacity) : default;

			// Up to one batch, the work is shorter than scheduling it and waiting for a worker: run it here (Burst).
			if (Visible <= PointLightRecordGatherJob.BatchSize)
			{
				gather.RunBatch(Visible);
				if (clipBoxes)
					boxTable.Run();
			}
			else
			{
				var handle = gather.ScheduleBatch(Visible, PointLightRecordGatherJob.BatchSize);
				if (clipBoxes)
					handle = boxTable.Schedule(handle);

				handle.Complete();
			}

			EnsureConstantBuffer(ref _recordBuffer, windows.BackingRows(rows));
			_recordBuffer.SetData(_records, 0, 0, rows);

			if (clipBoxes == false)
				return;

			SkippedClipBoxLights = _boxStats[PointLightClipBoxTableJob.SkippedLightsStat];
			NeededClipBoxes = _boxStats[PointLightClipBoxTableJob.NeededBoxesStat];
			var tableRows = boxCapacity * PointLightRecords.BoxRows;
			if (_boxTableBuffer == null || _boxTableBuffer.count != tableRows)
			{
				_boxTableBuffer?.Release();
				_boxTableBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Constant, tableRows, PointLightRecords.RowBytes);
			}

			var usedRows = _boxStats[PointLightClipBoxTableJob.UsedBoxesStat] * PointLightRecords.BoxRows;
			if (usedRows > 0)
				_boxTableBuffer.SetData(_boxTable, 0, 0, usedRows);
		}

		/// <summary>
		/// Constant-buffer path: the first record row of the light at <paramref name="compactIndex"/> in the draw layout.
		/// </summary>
		public int RecordRow(int compactIndex) => PointLightRecords.Row(compactIndex);

		/// <summary>
		/// Lights of <paramref name="pool"/> the camera may be inside of: inside pass, LOD0.
		/// </summary>
		public RangeInt InsideDraw(LightTransformMode pool) => Draw(pool, PointLightCullingJob.InsideBucket);

		/// <summary>
		/// The other visible lights of <paramref name="pool"/> drawn with <paramref name="lod"/>: outside pass. With
		/// <see cref="SplitsLargeLights"/>, only the small ones.
		/// </summary>
		public RangeInt OutsideDraw(LightTransformMode pool, int lod) => Draw(pool, 1 + lod);

		/// <summary>
		/// Large outside lights of <paramref name="pool"/> drawn with <paramref name="lod"/>; empty unless
		/// <see cref="SplitsLargeLights"/>.
		/// </summary>
		public RangeInt LargeDraw(LightTransformMode pool, int lod)
			=> SplitsLargeLights && (uint)lod < (uint)LodCount ? Draw(pool, 1 + LodCount + lod) : default;

		/// <summary>
		/// <see cref="InsideDraw(LightTransformMode)"/> and its classes (<see cref="LightClassJob{TLight}"/>): how many of its
		/// lights fall into each, in the order it lists them. A region nothing ordered has all its lights in one class (the
		/// default clip class, monochrome).
		/// </summary>
		public RangeInt InsideDraw(LightTransformMode pool, out LightClassCounts classes)
			=> Draw(pool, PointLightCullingJob.InsideBucket, out classes);

		/// <summary>
		/// <see cref="OutsideDraw(LightTransformMode, int)"/> and its classes.
		/// </summary>
		public RangeInt OutsideDraw(LightTransformMode pool, int lod, out LightClassCounts classes)
			=> Draw(pool, 1 + lod, out classes);

		/// <summary>
		/// <see cref="LargeDraw(LightTransformMode, int)"/> and its classes.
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
		/// Whether a pool's regions are ordered: by clip class (it has references) or by color.
		/// </summary>
		private bool PartitionsPool(int pool) => (PartitionedByClipClass && _poolHasReferences[pool]) || PartitionedByProfile;

		/// <summary>
		/// The clip class of a pool's lights when its regions aren't ordered by clip class: without boxes when partitioning
		/// by clip class found no references, else the default (general when clip boxes draw unpartitioned).
		/// </summary>
		private int PoolClipClass(int pool) => PartitionedByClipClass ? ClipClasses.NoBoxes : _defaultClipClass;

		/// <summary>
		/// Orders one pool's regions by class once its culling job is done; nothing to do when neither clip classes (with
		/// references) nor colors apply.
		/// </summary>
		private JobHandle SchedulePartition(LightStore store, NativeArray<PackedClipBoxReferences> references, LightTransformMode pool,
			JobHandle culling)
		{
			if (PartitionsPool((int)pool) == false)
				return culling;

			var byClipClass = PartitionedByClipClass && references.IsCreated;
			return new LightClassJob<PackedPointLightData>
			{
				References = byClipClass ? references : _noReferences,
				Lights = PartitionedByProfile ? store.GetPointLights(pool) : _noLights,
				ProfileFlags = _profileFlags.AsArray(),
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

		private PointLightClipBoxTableJob CreateBoxTableJob(LightStore store, int capacity)
		{
			var storeBoxes = store.GetClipBoxes();
			var boxCount = storeBoxes.IsCreated ? storeBoxes.Length : 0;

			EnsureRows(ref _boxRemap, math.max(boxCount, 1));
			EnsureRows(ref _boxTable, math.max(capacity, 1) * PointLightRecords.BoxRows);
			if (_boxStats.IsCreated == false)
				_boxStats = new NativeArray<int>(3, Allocator.Persistent);

			return new PointLightClipBoxTableJob
			{
				LightCount = Visible,
				StoreBoxes = boxCount > 0
					? storeBoxes.Reinterpret<uint4>(UnsafeUtility.SizeOf<PackedClipBoxData>())
					: Transforms(default),
				Capacity = capacity,
				Records = _records,
				Remap = _boxRemap.GetSubArray(0, math.max(boxCount, 1)),
				Table = _boxTable,
				Stats = _boxStats
			};
		}

		/// <summary>
		/// Each slot's compact start and kept count, for the record gather.
		/// </summary>
		private void LayOutSlots()
		{
			if (_slotLayout.IsCreated == false)
				_slotLayout = new NativeArray<int2>(SlotCount, Allocator.Persistent);

			for (var slot = 0; slot < SlotCount; slot++)
				_slotLayout[slot] = new int2(_compactStarts[slot], _counts[slot]);
		}

		/// <summary>
		/// The packed transforms (16 B each) as rows of raw bits, or a stand-in when the pool has none.
		/// </summary>
		private NativeArray<uint4> Transforms(NativeArray<PackedPointTransformData> source)
		{
			if (source.IsCreated)
				return source.Reinterpret<uint4>(UnsafeUtility.SizeOf<PackedPointTransformData>());

			if (_noTransforms.IsCreated == false)
				_noTransforms = new NativeArray<uint4>(1, Allocator.Persistent);

			return _noTransforms;
		}

		/// <summary>
		/// The packed light data (16 B each) as raw bits, or a stand-in when the pool has none.
		/// </summary>
		private NativeArray<uint4> Lights(NativeArray<PackedPointLightData> source)
		{
			if (source.IsCreated)
				return source.Reinterpret<uint4>(UnsafeUtility.SizeOf<PackedPointLightData>());

			// The same 16 B stand-in as Transforms: a pool without lights has no records to gather.
			return Transforms(default);
		}

		/// <summary>
		/// The pool's clip box references when <paramref name="clipBoxes"/>, else none (every light then reads unused slots).
		/// </summary>
		private NativeArray<uint2> References(LightStore store, LightTransformMode pool, bool clipBoxes)
		{
			var references = clipBoxes ? store.GetPointLightClipBoxReferences(pool) : default;
			if (references.IsCreated)
				return references.Reinterpret<uint2>(UnsafeUtility.SizeOf<PackedClipBoxReferences>());

			return NoPairs();
		}

		private NativeArray<uint2> NoPairs()
		{
			if (_noPairs.IsCreated == false)
				_noPairs = new NativeArray<uint2>(0, Allocator.Persistent);

			return _noPairs;
		}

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

		private JobHandle ScheduleJob(NativeArray<float4> spheres, int count, in PointLightCullingCamera camera,
			LightTransformMode pool, JobHandle dependency)
		{
			if (LastUsedFastJob)
			{
				return new PointLightCullingFastJob
				{
					Spheres = spheres,
					Camera = camera,
					Indices = _indices,
					Counters = _counters,
					RegionStart = _regions[Slot((int)pool, 0)],
					RegionSize = count,
					CounterStart = Slot((int)pool, 0),
					Marker = FulumaProfiling.PointCullingJob
				}.ScheduleBatch(count, PointLightCullingFastJob.BatchSize, dependency);
			}

			return new PointLightCullingJob
			{
				Spheres = spheres,
				Camera = camera,
				Indices = _indices,
				Counters = _counters,
				RegionStart = _regions[Slot((int)pool, 0)],
				RegionSize = count,
				CounterStart = Slot((int)pool, 0),
				Marker = FulumaProfiling.PointCullingJob
			}.ScheduleBatch(count, PointLightCullingJob.BatchSize, dependency);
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

			if (_counters.IsCreated)
				_counters.Dispose();

			DisposeIfCreated(ref _slotLayout);
			DisposeIfCreated(ref _records);
			DisposeIfCreated(ref _boxTable);
			DisposeIfCreated(ref _boxRemap);
			DisposeIfCreated(ref _boxStats);
			DisposeIfCreated(ref _regionStarts);
			DisposeIfCreated(ref _foundClasses);
			if (_profileFlags.IsCreated)
				_profileFlags.Dispose();

			DisposeIfCreated(ref _noReferences);
			DisposeIfCreated(ref _noLights);
			_boxTableBuffer?.Release();
			_boxTableBuffer = null;
			DisposeIfCreated(ref _noTransforms);
			DisposeIfCreated(ref _noPairs);
			_recordBuffer?.Release();
			_recordBuffer = null;

			_buffer?.Release();
			_buffer = null;
		}
	}
}

using System;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Profiling;
using Unity.Collections;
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
	/// No clip-class partition and no constant-buffer records yet (clip boxes and OpenGL ES come later for point lights).
	/// </remarks>
	internal sealed class PointLightCuller : IDisposable
	{
		private const int PoolCount = 2;
		private const int SlotsPerPool = PointLightCullingJob.MaxBucketCount;
		private const int SlotCount = PoolCount * SlotsPerPool;

		private static int Slot(int pool, int bucket) => pool * SlotsPerPool + bucket;

		private static int ClampToCreated(int count, NativeArray<float4> spheres)
			=> spheres.IsCreated ? math.clamp(count, 0, spheres.Length) : 0;

		private NativeArray<uint> _indices;
		private NativeArray<int> _counters;

		/// <summary>
		/// The kept indices of every slot, back to back (built on demand by <see cref="Compact"/>).
		/// </summary>
		private NativeArray<uint> _compactIndices;
		private bool _compacted;

		private readonly int[] _regions = new int[SlotCount];
		private readonly int[] _compactStarts = new int[SlotCount];
		private readonly int[] _counts = new int[SlotCount];

		private GraphicsBuffer _buffer;
		private JobHandle _handle;

		public PointLightCuller()
		{
			_counters = new NativeArray<int>(SlotCount, Allocator.Persistent);
		}

		/// <summary>
		/// Visible light indices of the last <see cref="Upload"/>, in the draw layout.
		/// </summary>
		public GraphicsBuffer Buffer => _buffer;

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
		public JobHandle Schedule(LightStore store, in PointLightCullingCamera camera, int staticCount, int dynamicCount)
		{
			_handle.Complete();

			store.GetPointLightCullingInput(LightTransformMode.Static, out var staticSpheres, out _);
			store.GetPointLightCullingInput(LightTransformMode.Dynamic, out var dynamicSpheres, out var dynamicDependency);

			staticCount = ClampToCreated(staticCount, staticSpheres);
			dynamicCount = ClampToCreated(dynamicCount, dynamicSpheres);

			LodCount = camera.LodCount;
			SplitsLargeLights = camera.LargeBucketOffset != 0;
			LastUsedFastJob = LodCount == 1 && ForceLodJob == false;
			LayOutRegions(staticCount, dynamicCount);

			for (var slot = 0; slot < SlotCount; slot++)
				_counters[slot] = 0;

			var handle = default(JobHandle);

			if (staticCount > 0)
				handle = ScheduleJob(staticSpheres, staticCount, camera, LightTransformMode.Static, default);

			if (dynamicCount > 0)
			{
				handle = JobHandle.CombineDependencies(handle,
					ScheduleJob(dynamicSpheres, dynamicCount, camera, LightTransformMode.Dynamic, dynamicDependency));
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

				if (bucket == PointLightCullingJob.InsideBucket || IsLargeBucket(bucket))
					lowResolution += _counts[slot];
			}

			Visible = kept;
			Dropped = visible - kept;
			LowResolutionLights = SplitsLargeLights ? lowResolution : 0;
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

			_buffer?.Release();
			_buffer = null;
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
	}
}

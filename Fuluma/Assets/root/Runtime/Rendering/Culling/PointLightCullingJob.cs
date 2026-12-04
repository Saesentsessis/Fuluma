using Unity.Burst;
using Unity.Burst.CompilerServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;

namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// Culls one point pool against a camera and appends the dense index of every visible light to one index region per
	/// bucket, with <see cref="SpotLightCullingJob"/>'s layout: bucket 0 for lights the camera may be inside of (inside
	/// pass, always LOD0), bucket <c>1 + lod</c> for the rest (outside pass), and, when the camera splits large lights
	/// off, bucket <c>1 + LodCount + lod</c> for large outside lights.
	/// </summary>
	/// <remarks>
	/// Used when the camera has several LODs; with one, <see cref="PointLightCullingFastJob"/> does the same without the LOD
	/// selection. Each batch collects its indices locally and reserves room in a region with one atomic add
	/// (<see cref="SpotLightCullingMath.Append"/>). Reads only the bounding spheres: 16 B per light.
	/// </remarks>
	// Performance-tuned on 2026-12-04, against its generated assembly (docs/dev/CullingAssembly.md, "Burst review,
	// December 2026"). Remove this comment with any change to the job: performance passes skip what carries it.
	// The job includes PointLightCullingMath and PointLightCullingCamera: a change there removes this comment too.
	// CompileSynchronously: the editor otherwise runs the managed version until Burst is ready (skews tests and timings).
	[BurstCompile(FloatMode = FloatMode.Fast, CompileSynchronously = true)]
	internal unsafe struct PointLightCullingJob : IJobParallelForBatch
	{
		public const int BatchSize = 256;

		/// <summary>
		/// Inside bucket + two outside buckets per LOD (small and large lights).
		/// </summary>
		public const int MaxBucketCount = 1 + 2 * PointLightCullingCamera.MaxLodCount;

		public const int InsideBucket = 0;

		[ReadOnly] public NativeArray<float4> Spheres;

		public PointLightCullingCamera Camera;

		/// <summary>
		/// Shared by both pools' jobs; each writes only within its own regions.
		/// </summary>
		[NativeDisableParallelForRestriction, NativeDisableContainerSafetyRestriction]
		public NativeArray<uint> Indices;

		[NativeDisableParallelForRestriction, NativeDisableContainerSafetyRestriction]
		public NativeArray<int> Counters;

		/// <summary>
		/// Start of this pool's bucket-0 region in <see cref="Indices"/>; bucket b starts at <c>RegionStart + b * RegionSize</c>.
		/// </summary>
		public int RegionStart;

		/// <summary>
		/// Size of each region: the pool's light count.
		/// </summary>
		public int RegionSize;

		/// <summary>
		/// This pool's bucket-0 counter in <see cref="Counters"/>; bucket b's is <c>CounterStart + b</c>.
		/// </summary>
		public int CounterStart;

		/// <summary>
		/// Times every batch. A field: Burst can't create a marker in a static constructor.
		/// </summary>
		public ProfilerMarker Marker;

		[SkipLocalsInit]
		public void Execute(int start, int count)
		{
			using var profilerScope = Marker.Auto();

			var lists = stackalloc uint[MaxBucketCount * BatchSize];
			var counts = stackalloc int[MaxBucketCount];
			var bucketCount = 1 + Camera.LodCount + Camera.LargeBucketOffset;
			for (var b = 0; b < bucketCount; b++)
				counts[b] = 0;

			var spheres = (float4*)Spheres.GetUnsafeReadOnlyPtr();
			var largeOffset = Camera.LargeBucketOffset;

			for (var i = start; i < start + count; i++)
			{
				var visibility = PointLightCullingMath.Classify(spheres[i], Camera, out var lod, out var large);

				// Culled lights are written to bucket 0 too, but its count doesn't move on.
				var outsideBucket = 1 + lod + math.select(0, largeOffset, large);
				var bucket = visibility == LightVisibility.Outside ? outsideBucket : InsideBucket;
				lists[bucket * BatchSize + counts[bucket]] = (uint)i;
				counts[bucket] += visibility == LightVisibility.Culled ? 0 : 1;
			}

			for (var b = 0; b < bucketCount; b++)
				SpotLightCullingMath.Append(Indices, Counters, lists + b * BatchSize, counts[b], RegionStart + b * RegionSize, CounterStart + b);
		}
	}
}

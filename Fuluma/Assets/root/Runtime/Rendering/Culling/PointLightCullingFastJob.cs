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
	/// <see cref="PointLightCullingJob"/> for a camera with a single proxy LOD: no LOD selection, and lists counted in
	/// registers. Writes bucket 0 (inside), bucket 1 (outside, LOD0) and, when the camera splits them off, bucket 2 (large
	/// outside lights), with the same region layout.
	/// </summary>
	// Performance-tuned on 2026-12-04, against its generated assembly (docs/dev/CullingAssembly.md, "Burst review,
	// December 2026"). Remove this comment with any change to the job: performance passes skip what carries it.
	// The job includes PointLightCullingMath and PointLightCullingCamera: a change there removes this comment too.
	// CompileSynchronously: the editor otherwise runs the managed version until Burst is ready (skews tests and timings).
	[BurstCompile(FloatMode = FloatMode.Fast, CompileSynchronously = true)]
	internal unsafe struct PointLightCullingFastJob : IJobParallelForBatch
	{
		public const int BatchSize = PointLightCullingJob.BatchSize;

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
		/// Start of this pool's inside region; the outside region follows at <c>RegionStart + RegionSize</c>, the large one
		/// at <c>RegionStart + 2 * RegionSize</c>.
		/// </summary>
		public int RegionStart;

		/// <summary>
		/// Size of each region: the pool's light count.
		/// </summary>
		public int RegionSize;

		/// <summary>
		/// This pool's inside counter; the outside one is <c>CounterStart + 1</c>, the large one <c>CounterStart + 2</c>.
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

			var inside = stackalloc uint[BatchSize];
			var outside = stackalloc uint[BatchSize];
			var large = stackalloc uint[BatchSize];
			var insideCount = 0;
			var outsideCount = 0;
			var largeCount = 0;

			var spheres = (float4*)Spheres.GetUnsafeReadOnlyPtr();
			var splitLarge = Camera.LargeBucketOffset != 0;

			for (var i = start; i < start + count; i++)
			{
				var visibility = PointLightCullingMath.ClassifyLod0(spheres[i], Camera);
				var isOutside = visibility == LightVisibility.Outside;

				// The same for every light of the camera, so the branch is predictable.
				var isLarge = splitLarge && PointLightCullingMath.IsLarge(spheres[i], Camera);

				// Every slot is written; only the matching count moves on.
				inside[insideCount] = (uint)i;
				outside[outsideCount] = (uint)i;
				large[largeCount] = (uint)i;
				insideCount += visibility == LightVisibility.Inside ? 1 : 0;
				outsideCount += isOutside && isLarge == false ? 1 : 0;
				largeCount += isOutside && isLarge ? 1 : 0;
			}

			SpotLightCullingMath.Append(Indices, Counters, inside, insideCount, RegionStart, CounterStart);
			SpotLightCullingMath.Append(Indices, Counters, outside, outsideCount, RegionStart + RegionSize, CounterStart + 1);
			SpotLightCullingMath.Append(Indices, Counters, large, largeCount, RegionStart + 2 * RegionSize, CounterStart + 2);
		}
	}
}

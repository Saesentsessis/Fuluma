using Saesentsessis.Fuluma.Data;
using Unity.Burst;
using Unity.Collections.Specialized;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Core.Pools
{
	/// <summary>
	/// Burst-compiled light pool changes, called directly from C# (no job): a light's add and removal touch the slot
	/// allocator and five or six lists, whose managed wrappers (bounds and safety checks, one call each) cost more than
	/// the work. One direct call runs them all as native code. The pools' <c>Add</c> / <c>Remove</c> call these; the
	/// bodies are the pools' <c>…InPlace</c> methods.
	/// </summary>
	/// <remarks>
	/// Flags come back as <c>int</c>: a Burst direct call marshals only blittable types, and <c>bool</c> isn't one.
	/// </remarks>
	[BurstCompile]
	internal static class PoolKernels
	{
		[BurstCompile(CompileSynchronously = true)]
		public static void AddSpotLight(ref SpotLightPool pool, in Placement placement, in SpotLightData light,
			out StableIndexHandle slot, out int denseIndex)
		{
			denseIndex = pool.AddInPlace(placement, light, out slot);
		}

		[BurstCompile(CompileSynchronously = true)]
		public static void RemoveSpotLight(ref SpotLightPool pool, in StableIndexHandle slot, out int removedDense, out int removed)
		{
			removed = pool.RemoveInPlace(slot, out removedDense) ? 1 : 0;
		}

		[BurstCompile(CompileSynchronously = true)]
		public static void AddPointLight(ref PointLightPool pool, in float3 position, in PointLightData light,
			out StableIndexHandle slot, out int denseIndex)
		{
			denseIndex = pool.AddInPlace(position, light, out slot);
		}

		[BurstCompile(CompileSynchronously = true)]
		public static void RemovePointLight(ref PointLightPool pool, in StableIndexHandle slot, out int removedDense, out int removed)
		{
			removed = pool.RemoveInPlace(slot, out removedDense) ? 1 : 0;
		}
	}
}

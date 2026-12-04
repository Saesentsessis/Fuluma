using Saesentsessis.Fuluma.Data;
using Unity.Burst;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine.Jobs;

namespace Saesentsessis.Fuluma.Core.Pools
{
	/// <summary>
	/// Reads every tracked <see cref="UnityEngine.Transform"/>'s position into the dense transform list (keeping each
	/// light's range) and into the bounding spheres (keeping their radius, so dark lights stay culled).
	/// </summary>
	/// <remarks>
	/// Runs over all dynamic point lights every frame, moved or not, like <see cref="PackDynamicTransformsJob"/>. The
	/// <c>TransformAccessArray</c> mirrors the dense order of the pool, so <c>index</c> is the dense index. Rotation and
	/// scale are ignored.
	/// </remarks>
	[BurstCompile]
	internal struct PackDynamicPointTransformsJob : IJobParallelForTransform
	{
		/// <summary>
		/// Range is kept; position is replaced.
		/// </summary>
		public NativeArray<PackedPointTransformData> Transforms;

		/// <summary>
		/// Radius is kept; center is replaced.
		/// </summary>
		public NativeArray<float4> CullingSpheres;

		public void Execute(int index, TransformAccess transform)
		{
			if (transform.isValid == false)
				return;

			float3 position = transform.position;

			var packed = Transforms[index];
			packed.Position = position;
			Transforms[index] = packed;

			var sphere = CullingSpheres[index];
			sphere.xyz = position;
			CullingSpheres[index] = sphere;
		}
	}
}

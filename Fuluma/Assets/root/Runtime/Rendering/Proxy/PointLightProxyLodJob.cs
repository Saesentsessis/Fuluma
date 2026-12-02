using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Rendering.Proxy
{
	/// <summary>
	/// Finishes one generated point light proxy LOD in the mesh's own buffers: finds the smallest distance from the centre
	/// to a face plane (in double), scales the vertices in place so every face encloses the unit sphere (with
	/// <see cref="InflationMargin"/>).
	/// </summary>
	[BurstCompile(CompileSynchronously = true)]
	internal struct PointLightProxyLodJob : IJob
	{
		/// <summary>
		/// Margin on the computed inflation, for float rounding of the scaled vertices and in the shader.
		/// </summary>
		public const double InflationMargin = 1.001;

		/// <summary>
		/// The LOD's vertices, on the unit sphere as generated; scaled in place.
		/// </summary>
		public NativeArray<float3> Vertices;

		/// <summary>
		/// The LOD's indices in the mesh's 16-bit index buffer, local to its vertices.
		/// </summary>
		/// <remarks>
		/// Read-only, and a different buffer than <see cref="Vertices"/>; both come from one <c>Mesh.MeshData</c>, whose
		/// shared safety handle would otherwise count as aliasing.
		/// </remarks>
		[ReadOnly, NativeDisableContainerSafetyRestriction] public NativeArray<ushort> Indices;

		[WriteOnly] public NativeReference<float> Inflation;

		public void Execute()
		{
			var smallest = double.MaxValue;
			for (var i = 0; i < Indices.Length; i += 3)
			{
				var a = (double3)Vertices[Indices[i]];
				var b = (double3)Vertices[Indices[i + 1]];
				var c = (double3)Vertices[Indices[i + 2]];

				var normal = math.cross(b - a, c - a);
				var length = math.length(normal);
				if (length < 1e-18)
					continue; // degenerate face

				smallest = math.min(smallest, math.abs(math.dot(normal, a)) / length);
			}

			var inflation = (float)(InflationMargin / smallest);
			for (var i = 0; i < Vertices.Length; i++)
				Vertices[i] *= inflation;

			Inflation.Value = inflation;
		}
	}
}

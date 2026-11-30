using System;
using Saesentsessis.MeshGeneration;
using Saesentsessis.MeshGeneration.Shapes;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Proxy
{
	/// <summary>
	/// Builds point light proxy meshes from a <see cref="PointLightProxyArrayDescriptor"/> with the mesh generator: per
	/// LOD an octahedron sphere or a banded sphere, scaled so its flat faces enclose the unit sphere.
	/// </summary>
	/// <remarks>
	/// The generator puts every vertex on the unit sphere, so each flat face cuts inside it. A sphere needs the same
	/// correction in every direction, so unlike the spot proxy (one mesh for every cone angle, inflated per light in the
	/// vertex shader) the correction is baked: each LOD is scaled by 1 / (the smallest distance from the centre to one
	/// of its face planes), with a small margin. The vertex shader then only multiplies by the light's range. The
	/// generator's winding is kept: <c>cross(b - a, c - a)</c> points outward, as for the spot proxy.
	/// </remarks>
	internal static class PointLightProxyMeshBuilder
	{
		public const string MeshName = "Fuluma Point Light Proxy";

		/// <summary>
		/// LOD data only lives while the mesh is built. Persistent (not Temp) on purpose: a missed dispose shows up as
		/// "Leak Detected" instead of being hidden.
		/// </summary>
		private const Allocator ProxyDataAllocator = Allocator.Persistent;

		/// <summary>
		/// Margin on the computed inflation, for float rounding of the scaled vertices and in the shader.
		/// </summary>
		private const double InflationMargin = 1.001;

		/// <summary>
		/// Builds the first <paramref name="maxLodCount"/> LODs of <paramref name="descriptor"/> (or of the built-in set
		/// when it's null), at most <see cref="PointLightProxyArrayDescriptor.MaxLodCount"/>, into one mesh.
		/// </summary>
		public static PointLightProxyLods CreateLods(PointLightProxyArrayDescriptor descriptor,
			int maxLodCount = PointLightProxyArrayDescriptor.MaxLodCount)
		{
			var data = descriptor != null
				? descriptor.CreateData(ProxyDataAllocator)
				: PointLightProxyArrayData.CreateDefault(ProxyDataAllocator);

			try
			{
				return CreateLods(data, maxLodCount);
			}
			finally
			{
				data.Dispose();
			}
		}

		/// <summary>
		/// Builds the first <paramref name="maxLodCount"/> LODs of <paramref name="data"/> (at least one, at most
		/// <see cref="PointLightProxyArrayDescriptor.MaxLodCount"/>) into one mesh. Screen sizes below 0 become 0, and each
		/// is lowered to the previous one's if larger, so they never increase.
		/// </summary>
		/// <exception cref="ArgumentException"><paramref name="data"/> has no LODs, a banded LOD has no bands or a band
		/// with fewer than 3 vertices, or the LODs need more vertices than 16-bit indices allow.</exception>
		/// <exception cref="ArgumentOutOfRangeException">An octahedron LOD's resolution is outside [0,
		/// <see cref="PointLightProxyDescriptor.MaxResolution"/>], or a LOD's mesh or mapping is unknown.</exception>
		public static PointLightProxyLods CreateLods(in PointLightProxyArrayData data,
			int maxLodCount = PointLightProxyArrayDescriptor.MaxLodCount)
		{
			if (data.Length == 0)
				throw new ArgumentException("The proxy array has no LODs.", nameof(data));

			var count = math.clamp(math.min(data.Length, maxLodCount), 1, PointLightProxyArrayDescriptor.MaxLodCount);
			var lods = new BuiltLod[count];
			var inflations = new float[count];
			var screenSizes = new float[count];
			var qualities = new LightQuality[count];

			for (var lod = 0; lod < count; lod++)
			{
				var entry = data[lod];
				lods[lod] = BuildLod(data, lod);
				inflations[lod] = lods[lod].Inflation;
				qualities[lod] = entry.Quality == LightQuality.Fast ? LightQuality.Fast : LightQuality.Accurate;

				// Non-increasing, so culling can count the thresholds a light falls below.
				screenSizes[lod] = math.max(0f, entry.ScreenSize);
				if (lod > 0)
					screenSizes[lod] = math.min(screenSizes[lod], screenSizes[lod - 1]);
			}

			return new PointLightProxyLods(CreateMesh(lods), inflations, screenSizes, qualities);
		}

		/// <summary>
		/// Builds one LOD alone, as a single-submesh mesh.
		/// </summary>
		/// <param name="inflation">The factor that LOD was scaled by.</param>
		public static Mesh Create(in PointLightProxyArrayData data, int lod, out float inflation)
		{
			var built = BuildLod(data, lod);
			inflation = built.Inflation;
			return CreateMesh(new[] { built });
		}

		private static BuiltLod BuildLod(in PointLightProxyArrayData data, int lod)
		{
			if ((uint)lod >= (uint)data.Length)
				throw new ArgumentOutOfRangeException(nameof(lod), lod, $"The proxy array has {data.Length} LODs.");

			var entry = data[lod];
			NativeArray<float3> vertices;
			NativeArray<int> indices;

			switch (entry.Mesh)
			{
				case PointLightProxyMesh.Octahedron:
				{
					if (entry.Resolution < 0 || entry.Resolution > PointLightProxyDescriptor.MaxResolution)
						throw new ArgumentOutOfRangeException(nameof(data), entry.Resolution,
							$"LOD {lod}: octahedron resolution should be in range [0 : {PointLightProxyDescriptor.MaxResolution}].");

					// Validates the mapping.
					var sphere = MeshGenerator.CreateOctahedronSphereMeshDescriptor(entry.Resolution, entry.Mapping);
					vertices = new NativeArray<float3>(sphere.VertexCount, Allocator.Temp);
					indices = new NativeArray<int>(sphere.IndexCount, Allocator.Temp);
					MeshGenerator.GenerateOctahedronSphereMeshData(sphere, vertices, indices);
					break;
				}
				case PointLightProxyMesh.Banded:
				{
					// A view of memory owned by `data`: the sphere descriptor built on it must not be disposed (it would
					// dispose the view). Creating it validates the bands (at least one, each with 3 or more vertices).
					var sphere = MeshGenerator.CreateBandedSphereMeshDescriptor(data.GetBandResolutions(lod));
					vertices = new NativeArray<float3>(sphere.VertexCount, Allocator.Temp);
					indices = new NativeArray<int>(sphere.IndexCount, Allocator.Temp);
					MeshGenerator.GenerateBandedSphereMeshData(sphere, vertices, indices);
					break;
				}
				default:
					throw new ArgumentOutOfRangeException(nameof(data), entry.Mesh, $"LOD {lod}: unknown proxy mesh.");
			}

			try
			{
				var indexArray = indices.ToArray();
				var inflation = (float)(InflationMargin / SmallestFacePlaneDistance(vertices, indexArray));

				var scaled = new Vector3[vertices.Length];
				for (var i = 0; i < scaled.Length; i++)
					scaled[i] = vertices[i] * inflation;

				return new BuiltLod(scaled, indexArray, inflation);
			}
			finally
			{
				vertices.Dispose();
				indices.Dispose();
			}
		}

		/// <summary>
		/// Smallest distance from the centre to the plane of a face, in double: the generator's vertices lie on the unit
		/// sphere, so this is how far the flattest part of the mesh dips inside it.
		/// </summary>
		private static double SmallestFacePlaneDistance(NativeArray<float3> vertices, int[] indices)
		{
			var smallest = double.MaxValue;

			for (var i = 0; i < indices.Length; i += 3)
			{
				var a = (double3)vertices[indices[i]];
				var b = (double3)vertices[indices[i + 1]];
				var c = (double3)vertices[indices[i + 2]];

				var normal = math.cross(b - a, c - a);
				var length = math.length(normal);
				if (length < 1e-18)
					continue; // degenerate face

				smallest = math.min(smallest, math.abs(math.dot(normal, a)) / length);
			}

			return smallest;
		}

		/// <summary>
		/// One mesh holding every LOD's vertices back to back, with one submesh per LOD (local indices, base vertex).
		/// </summary>
		private static Mesh CreateMesh(BuiltLod[] lods)
		{
			var vertexCount = 0;
			foreach (var lod in lods)
				vertexCount += lod.Vertices.Length;

			if (vertexCount > ushort.MaxValue + 1)
				throw new ArgumentException($"The proxy LODs need {vertexCount} vertices; 16-bit indices allow {ushort.MaxValue + 1}.");

			var vertices = new Vector3[vertexCount];
			var offset = 0;
			foreach (var lod in lods)
			{
				lod.Vertices.CopyTo(vertices, offset);
				offset += lod.Vertices.Length;
			}

			var mesh = new Mesh
			{
				name = MeshName,
				hideFlags = HideFlags.HideAndDontSave,
				subMeshCount = lods.Length
			};

			mesh.SetVertices(vertices);

			offset = 0;
			for (var i = 0; i < lods.Length; i++)
			{
				mesh.SetIndices(lods[i].Indices, MeshTopology.Triangles, i, calculateBounds: false, baseVertex: offset);
				offset += lods[i].Vertices.Length;
			}

			// Instances are placed by the vertex shader; the mesh bounds are never used for culling.
			var extent = 0f;
			foreach (var lod in lods)
				extent = math.max(extent, lod.Inflation);

			mesh.bounds = new Bounds(Vector3.zero, Vector3.one * (2f * extent));
			mesh.UploadMeshData(markNoLongerReadable: false);

			return mesh;
		}

		/// <summary>
		/// One LOD, scaled to enclose the unit sphere, with indices local to its own vertices.
		/// </summary>
		private readonly struct BuiltLod
		{
			public readonly Vector3[] Vertices;
			public readonly int[] Indices;
			public readonly float Inflation;

			public BuiltLod(Vector3[] vertices, int[] indices, float inflation)
			{
				Vertices = vertices;
				Indices = indices;
				Inflation = inflation;
			}
		}
	}
}

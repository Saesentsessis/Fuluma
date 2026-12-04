using System;
using Saesentsessis.MeshGeneration;
using Saesentsessis.MeshGeneration.Shapes;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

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
	/// <para>
	/// Every LOD is generated straight into one <see cref="Mesh.MeshData"/> (positions, 16-bit indices) and finished there
	/// by a Burst job (<see cref="PointLightProxyLodJob"/>): no managed vertex or index arrays.
	/// </para>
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
			var inflations = new float[count];
			var screenSizes = new float[count];
			var qualities = new LightQuality[count];

			for (var lod = 0; lod < count; lod++)
			{
				var entry = data[lod];
				qualities[lod] = entry.Quality == LightQuality.Fast ? LightQuality.Fast : LightQuality.Accurate;

				// Non-increasing, so culling can count the thresholds a light falls below.
				screenSizes[lod] = math.max(0f, entry.ScreenSize);
				if (lod > 0)
					screenSizes[lod] = math.min(screenSizes[lod], screenSizes[lod - 1]);
			}

			var mesh = CreateMesh(data, 0, inflations);
			return new PointLightProxyLods(mesh, inflations, screenSizes, qualities);
		}

		/// <summary>
		/// Builds one LOD alone, as a single-submesh mesh.
		/// </summary>
		/// <param name="inflation">The factor that LOD was scaled by.</param>
		public static Mesh Create(in PointLightProxyArrayData data, int lod, out float inflation)
		{
			if ((uint)lod >= (uint)data.Length)
				throw new ArgumentOutOfRangeException(nameof(lod), lod, $"The proxy array has {data.Length} LODs.");

			Span<float> inflations = stackalloc float[1];
			var mesh = CreateMesh(data, lod, inflations);
			inflation = inflations[0];
			return mesh;
		}

		/// <summary>
		/// One mesh holding LODs <paramref name="firstLod"/> to <paramref name="firstLod"/> + inflations.Length - 1 back to
		/// back, one submesh each (local indices, base vertex): counted first, then generated into the mesh's own buffers
		/// and finished there (<see cref="PointLightProxyLodJob"/>). Each LOD's scale goes to <paramref name="inflations"/>.
		/// </summary>
		private static Mesh CreateMesh(in PointLightProxyArrayData data, int firstLod, Span<float> inflations)
		{
			var count = inflations.Length;
			Span<int> vertexCounts = stackalloc int[count];
			Span<int> indexCounts = stackalloc int[count];
			int totalVertices = 0, totalIndices = 0;
			for (var i = 0; i < count; i++)
			{
				Count(data, firstLod + i, out vertexCounts[i], out indexCounts[i]);
				totalVertices += vertexCounts[i];
				totalIndices += indexCounts[i];
			}

			if (totalVertices > ushort.MaxValue + 1)
				throw new ArgumentException($"The proxy LODs need {totalVertices} vertices; 16-bit indices allow {ushort.MaxValue + 1}.");

			var meshes = Mesh.AllocateWritableMeshData(1);
			var inflation = new NativeReference<float>(Allocator.TempJob);
			try
			{
				var meshData = meshes[0];
				meshData.SetVertexBufferParams(totalVertices, new VertexAttributeDescriptor(VertexAttribute.Position));
				meshData.SetIndexBufferParams(totalIndices, IndexFormat.UInt16);
				var vertices = meshData.GetVertexData<float3>();
				var indices = meshData.GetIndexData<ushort>();
				meshData.subMeshCount = count;

				int vertexOffset = 0, indexOffset = 0;
				var extent = 0f;
				for (var i = 0; i < count; i++)
				{
					var lodVertices = vertices.GetSubArray(vertexOffset, vertexCounts[i]);
					var lodIndices = indices.GetSubArray(indexOffset, indexCounts[i]);
					Generate(data, firstLod + i, lodVertices, lodIndices);

					new PointLightProxyLodJob { Vertices = lodVertices, Indices = lodIndices, Inflation = inflation }.Run();

					inflations[i] = inflation.Value;
					extent = math.max(extent, inflation.Value);

					// Instances are placed by the vertex shader; the bounds are never used for culling.
					meshData.SetSubMesh(i, new SubMeshDescriptor(indexOffset, indexCounts[i])
					{
						baseVertex = vertexOffset,
						firstVertex = 0, // relative to baseVertex: the indices are local
						vertexCount = vertexCounts[i],
						bounds = new Bounds(Vector3.zero, Vector3.one * (2f * inflation.Value))
					}, MeshUpdateFlags.DontRecalculateBounds);

					vertexOffset += vertexCounts[i];
					indexOffset += indexCounts[i];
				}

				var mesh = new Mesh { name = MeshName, hideFlags = HideFlags.HideAndDontSave };
				Mesh.ApplyAndDisposeWritableMeshData(meshes, mesh, MeshUpdateFlags.DontRecalculateBounds);
				mesh.bounds = new Bounds(Vector3.zero, Vector3.one * (2f * extent));
				return mesh;
			}
			catch
			{
				meshes.Dispose();
				throw;
			}
			finally
			{
				inflation.Dispose();
			}
		}

		/// <summary>
		/// Vertex and index counts of LOD <paramref name="lod"/> (validating it: resolution, mapping, bands).
		/// </summary>
		private static void Count(in PointLightProxyArrayData data, int lod, out int vertexCount, out int indexCount)
		{
			var entry = data[lod];
			switch (entry.Mesh)
			{
				case PointLightProxyMesh.Octahedron:
				{
					var sphere = OctahedronSphere(entry, lod);
					vertexCount = sphere.VertexCount;
					indexCount = sphere.IndexCount;
					return;
				}
				case PointLightProxyMesh.Banded:
				{
					// A view of memory owned by `data`: the sphere descriptor built on it must not be disposed (it would
					// dispose the view). Creating it validates the bands (at least one, each with 3 or more vertices).
					var sphere = MeshGenerator.CreateBandedSphereMeshDescriptor(data.GetBandResolutions(lod));
					vertexCount = sphere.VertexCount;
					indexCount = sphere.IndexCount;
					return;
				}
				default:
					throw new ArgumentOutOfRangeException(nameof(data), entry.Mesh, $"LOD {lod}: unknown proxy mesh.");
			}
		}

		/// <summary>
		/// LOD <paramref name="lod"/>'s vertices (on the unit sphere) and local 16-bit indices, written straight into the
		/// mesh's buffers.
		/// </summary>
		private static void Generate(in PointLightProxyArrayData data, int lod, NativeArray<float3> vertices, NativeArray<ushort> indices)
		{
			var entry = data[lod];
			if (entry.Mesh == PointLightProxyMesh.Octahedron)
				MeshGenerator.GenerateOctahedronSphereMeshData(OctahedronSphere(entry, lod), vertices, indices);
			else
				MeshGenerator.GenerateBandedSphereMeshData(MeshGenerator.CreateBandedSphereMeshDescriptor(data.GetBandResolutions(lod)),
					vertices, indices);
		}

		private static OctahedronSphereMeshDescriptor OctahedronSphere(in PointLightProxyData entry, int lod)
		{
			if (entry.Resolution < 0 || entry.Resolution > PointLightProxyDescriptor.MaxResolution)
				throw new ArgumentOutOfRangeException(nameof(entry), entry.Resolution,
					$"LOD {lod}: octahedron resolution should be in range [0 : {PointLightProxyDescriptor.MaxResolution}].");

			// Validates the mapping.
			return MeshGenerator.CreateOctahedronSphereMeshDescriptor(entry.Resolution, entry.Mapping);
		}
	}
}

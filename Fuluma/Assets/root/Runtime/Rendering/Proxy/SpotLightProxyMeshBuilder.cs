using System;
using Saesentsessis.Fuluma.Data;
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
	/// Builds spot light proxy meshes from a <see cref="SpotLightProxyArrayDescriptor"/> with the mesh generator: per LOD,
	/// a hollow cone (the side) and a hollow half-sphere (the cap) that share the rim ring.
	/// </summary>
	/// <remarks>
	/// Vertices are rewritten into <b>proxy space</b>, which the vertex shader (<c>FulumaSpotLightForwardPass.hlsl</c>)
	/// turns into a cone of the light's angle and range:
	/// <list type="bullet">
	/// <item>Apex: <c>(0, 0, -1)</c> (negative z is the marker). It maps to the light origin.</item>
	/// <item>Every other vertex: <c>(cos a, sin a, u)</c>. <c>a</c> is the angle around the axis, and <c>u</c> runs from 0
	/// (rim, where the cone side meets the cap) to 1 (cap tip on the axis), uniformly per band. It maps to polar angle
	/// <c>(1 - u) * widenedHalfAngle</c> at distance <c>range * inflation</c>.</item>
	/// </list>
	/// One LOD has <c>1 + sum(bands) + 1</c> vertices (apex, every band, tip): the cone's ring is the cap's band 0, not a
	/// copy of it. The generator places both rings with the same resolution from the same starting angle, so the cone's
	/// own indices (apex 0, ring 1 to n) are already proxy indices, and the cap's are generated with a base vertex of 1.
	/// The generator's winding is kept: <c>cross(b - a, c - a)</c> points outward (checked by
	/// <c>ProxyMesh_WindsOutward_AndEnclosesTheTrueVolume</c>), as the shader's passes expect (front faces outside, back
	/// faces inside).
	/// <para>
	/// Every LOD is generated straight into one <see cref="Mesh.MeshData"/> (positions, 16-bit indices) and finished there
	/// by a Burst job (<see cref="SpotLightProxyLodJob"/>: proxy space and the cap fit): no managed vertex or index arrays.
	/// </para>
	/// </remarks>
	internal static class SpotLightProxyMeshBuilder
	{
		public const string MeshName = "Fuluma Spot Light Proxy";

		/// <summary>
		/// LOD data only lives while the mesh is built. Persistent (not Temp) on purpose: a missed dispose shows up as
		/// "Leak Detected" instead of being hidden.
		/// </summary>
		private const Allocator ProxyDataAllocator = Allocator.Persistent;

		/// <summary>
		/// Builds the first <paramref name="maxLodCount"/> LODs of <paramref name="descriptor"/> (or of the built-in set
		/// when it's null), at most <see cref="SpotLightProxyArrayDescriptor.MaxLodCount"/>, into one mesh.
		/// </summary>
		public static SpotLightProxyLods CreateLods(SpotLightProxyArrayDescriptor descriptor,
			int maxLodCount = SpotLightProxyArrayDescriptor.MaxLodCount)
		{
			var data = descriptor != null
				? descriptor.CreateData(ProxyDataAllocator)
				: SpotLightProxyArrayData.CreateDefault(ProxyDataAllocator);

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
		/// <see cref="SpotLightProxyArrayDescriptor.MaxLodCount"/>) into one mesh. Screen sizes below 0 become 0, and
		/// each is lowered to the previous one's if larger, so they never increase.
		/// </summary>
		/// <exception cref="ArgumentException"><paramref name="data"/> has no LODs, a LOD has no bands or a band has fewer
		/// than 3 vertices, or the LODs need more vertices than 16-bit indices allow.</exception>
		public static SpotLightProxyLods CreateLods(in SpotLightProxyArrayData data,
			int maxLodCount = SpotLightProxyArrayDescriptor.MaxLodCount)
		{
			if (data.Length == 0)
				throw new ArgumentException("The proxy array has no LODs.", nameof(data));

			var count = math.clamp(math.min(data.Length, maxLodCount), 1, SpotLightProxyArrayDescriptor.MaxLodCount);
			var shapes = new SpotLightProxyShape[count];
			var screenSizes = new float[count];
			var qualities = new LightQuality[count];

			for (var lod = 0; lod < count; lod++)
			{
				qualities[lod] = data.GetQuality(lod);

				// Non-increasing, so culling can count the thresholds a light falls below.
				screenSizes[lod] = math.max(0f, data.GetScreenSize(lod));
				if (lod > 0)
					screenSizes[lod] = math.min(screenSizes[lod], screenSizes[lod - 1]);
			}

			var bandCounts = new int[count];
			var bandTotal = 0;
			for (var lod = 0; lod < count; lod++)
			{
				bandCounts[lod] = data.GetBandResolutions(lod).Length;
				bandTotal += bandCounts[lod];
			}

			var bands = new int[bandTotal];
			for (int lod = 0, offset = 0; lod < count; lod++)
			{
				var lodBands = data.GetBandResolutions(lod);
				for (var i = 0; i < lodBands.Length; i++)
					bands[offset++] = lodBands[i];
			}

			var mesh = CreateMesh(data, 0, shapes);
			return new SpotLightProxyLods(mesh, shapes, screenSizes, qualities, bands, bandCounts);
		}

		/// <summary>
		/// Builds one LOD alone, as a single-submesh mesh.
		/// </summary>
		/// <param name="shape">The fitted shape of that LOD.</param>
		public static Mesh Create(in SpotLightProxyArrayData data, int lod, out SpotLightProxyShape shape)
		{
			if ((uint)lod >= (uint)data.Length)
				throw new ArgumentOutOfRangeException(nameof(lod), lod, $"The proxy array has {data.Length} LODs.");

			Span<SpotLightProxyShape> shapes = stackalloc SpotLightProxyShape[1];
			var mesh = CreateMesh(data, lod, shapes);
			shape = shapes[0];
			return mesh;
		}

		/// <summary>
		/// One mesh holding LODs <paramref name="firstLod"/> to <paramref name="firstLod"/> + shapes.Length - 1 back to back,
		/// one submesh each (local indices, base vertex): counted first, then generated into the mesh's own buffers and
		/// finished there (<see cref="SpotLightProxyLodJob"/>). Each LOD's fitted shape goes to <paramref name="shapes"/>.
		/// </summary>
		private static Mesh CreateMesh(in SpotLightProxyArrayData data, int firstLod, Span<SpotLightProxyShape> shapes)
		{
			var count = shapes.Length;
			Span<int> vertexCounts = stackalloc int[count];
			Span<int> coneIndexCounts = stackalloc int[count];
			Span<int> indexCounts = stackalloc int[count];
			int totalVertices = 0, totalIndices = 0;
			for (var i = 0; i < count; i++)
			{
				Describe(data, firstLod + i, out var cone, out var cap);
				vertexCounts[i] = 1 + cap.VertexCount;
				coneIndexCounts[i] = cone.IndexCount;
				indexCounts[i] = cone.IndexCount + cap.IndexCount;
				totalVertices += vertexCounts[i];
				totalIndices += indexCounts[i];
			}

			if (totalVertices > ushort.MaxValue + 1)
				throw new ArgumentException($"The proxy LODs need {totalVertices} vertices; 16-bit indices allow {ushort.MaxValue + 1}.");

			var meshes = Mesh.AllocateWritableMeshData(1);
			var shape = new NativeReference<SpotLightProxyShape>(Allocator.TempJob);
			try
			{
				var meshData = meshes[0];
				meshData.SetVertexBufferParams(totalVertices, new VertexAttributeDescriptor(VertexAttribute.Position));
				meshData.SetIndexBufferParams(totalIndices, IndexFormat.UInt16);
				var vertices = meshData.GetVertexData<float3>();
				var indices = meshData.GetIndexData<ushort>();
				meshData.subMeshCount = count;

				// Instances are placed by the vertex shader; the bounds are never used for culling.
				var bounds = new Bounds(Vector3.zero, Vector3.one * 2f);
				int vertexOffset = 0, indexOffset = 0;
				for (var i = 0; i < count; i++)
				{
					var lod = firstLod + i;
					var lodVertices = vertices.GetSubArray(vertexOffset, vertexCounts[i]);
					var lodIndices = indices.GetSubArray(indexOffset, indexCounts[i]);
					var bands = data.GetBandResolutions(lod);

					// A LOD depends only on its bands: one built before is copied (the fit is nearly all of a build).
					if (SpotLightProxyLodCache.TryCopy(bands, lodVertices, lodIndices, out shapes[i]) == false)
					{
						Describe(data, lod, out var cone, out var cap);

						// Only the cone's triangles are kept: its vertices are the apex and the rim ring, which the cap writes
						// again (proxy layout: apex, then the cap's vertices, its band 0 doubling as the cone's ring).
						MeshGenerator.GenerateHollowConeMeshData(in cone, lodVertices.Slice(0, cone.VertexCount),
							lodIndices.Slice(0, cone.IndexCount));
						MeshGenerator.GenerateHollowHalfSphereMeshData(in cap, lodVertices.Slice(1), lodIndices.Slice(cone.IndexCount),
							baseVertexIndex: 1);

						new SpotLightProxyLodJob
						{
							Vertices = lodVertices,
							Bands = bands,
							Indices = lodIndices,
							CapIndexStart = coneIndexCounts[i],
							Shape = shape
						}.Run();
						shapes[i] = shape.Value;
						SpotLightProxyLodCache.Add(bands, lodVertices, lodIndices, shapes[i]);
					}

					meshData.SetSubMesh(i, new SubMeshDescriptor(indexOffset, indexCounts[i])
					{
						baseVertex = vertexOffset,
						firstVertex = 0, // relative to baseVertex: the indices are local
						vertexCount = vertexCounts[i],
						bounds = bounds
					}, MeshUpdateFlags.DontRecalculateBounds);

					vertexOffset += vertexCounts[i];
					indexOffset += indexCounts[i];
				}

				var mesh = new Mesh { name = MeshName, hideFlags = HideFlags.HideAndDontSave };
				Mesh.ApplyAndDisposeWritableMeshData(meshes, mesh, MeshUpdateFlags.DontRecalculateBounds);
				mesh.bounds = bounds;
				return mesh;
			}
			catch
			{
				meshes.Dispose();
				throw;
			}
			finally
			{
				shape.Dispose();
			}
		}

		/// <summary>
		/// LOD <paramref name="lod"/>'s cone and cap (validating its bands: at least one, each with 3 or more vertices).
		/// </summary>
		/// <remarks>
		/// The bands are a view of memory owned by <paramref name="data"/>: the half-sphere descriptor built on it must not
		/// be disposed (its Dispose would dispose the view).
		/// </remarks>
		private static void Describe(in SpotLightProxyArrayData data, int lod, out HollowConeMeshDescriptor cone,
			out HollowHalfSphereMeshDescriptor cap)
		{
			var bands = data.GetBandResolutions(lod);
			cap = MeshGenerator.CreateHollowHalfSphereMeshDescriptor(bands);
			cone = MeshGenerator.CreateHollowConeMeshDescriptor(bands[0], math.PIHALF);
		}
	}
}

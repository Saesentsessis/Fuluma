using System;
using NUnit.Framework;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.MeshGeneration.Shapes;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Point light proxy meshes built from <see cref="PointLightProxyArrayDescriptor"/> LODs: topology, the baked
	/// inflation (every LOD encloses the unit sphere, tightly) and the descriptor's copy into native data. Needs no
	/// graphics device.
	/// </summary>
	public class PointLightProxyMeshTests
	{
		/// <summary>
		/// How far past the unit sphere a LOD's nearest face plane may lie: the builder's margin (1.001) plus rounding.
		/// </summary>
		private const double TightnessTolerance = 0.0015;

		// ---------- Helpers ----------

		private static PointLightProxyArrayDescriptor Descriptor(params PointLightProxyDescriptor[] lods)
		{
			var descriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
			descriptor.SetLods(lods);
			return descriptor;
		}

		private static PointLightProxyDescriptor Octahedron(float screenSize, int resolution, OctahedronSphereMapping mapping)
			=> new(screenSize, LightQuality.Accurate, PointLightProxyMesh.Octahedron, resolution, mapping, null);

		private static void AssertRejects<TException>(PointLightProxyDescriptor lod, string message) where TException : Exception
		{
			var descriptor = Descriptor(lod);
			try
			{
				Assert.Catch<TException>(() =>
				{
					var lods = PointLightProxyMeshBuilder.CreateLods(descriptor);
					Object.DestroyImmediate(lods.Mesh);
				}, message);
			}
			finally
			{
				Object.DestroyImmediate(descriptor);
			}
		}

		private static int[] SubMeshVertexCounts(Mesh mesh)
		{
			var counts = new int[mesh.subMeshCount];
			for (var i = 0; i < counts.Length; i++)
				counts[i] = mesh.GetSubMesh(i).vertexCount;

			return counts;
		}

		private NativeLeakDetectionMode _previousLeakMode;

		[OneTimeSetUp]
		public void OneTimeSetUp()
		{
			_previousLeakMode = NativeLeakDetection.Mode;
			NativeLeakDetection.Mode = NativeLeakDetectionMode.EnabledWithStackTrace;
		}

		[OneTimeTearDown]
		public void OneTimeTearDown() => NativeLeakDetection.Mode = _previousLeakMode;

		// ---------- Built-in and asset defaults ----------

		[Test]
		public void BuiltInLods_AreOctahedronResolutions3To1_Accurate()
		{
			var lods = PointLightProxyMeshBuilder.CreateLods((PointLightProxyArrayDescriptor)null);

			try
			{
				Assert.AreEqual(3, lods.Count);
				Assert.AreEqual(3, lods.Mesh.subMeshCount);
				CollectionAssert.AreEqual(new[] { 66, 38, 18 }, SubMeshVertexCounts(lods.Mesh));
				CollectionAssert.AreEqual(new[] { 0.25f, 0.08f, 0f }, lods.ScreenSizes);
				CollectionAssert.AreEqual(new[] { LightQuality.Accurate, LightQuality.Accurate, LightQuality.Accurate }, lods.Qualities);
			}
			finally
			{
				Object.DestroyImmediate(lods.Mesh);
			}
		}

		[Test]
		public void AssetDefaults_AreOctahedronResolutions3To0()
		{
			var descriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
			var lods = PointLightProxyMeshBuilder.CreateLods(descriptor);

			try
			{
				CollectionAssert.AreEqual(new[] { 66, 38, 18, 6 }, SubMeshVertexCounts(lods.Mesh));
				CollectionAssert.AreEqual(new[] { 0.3f, 0.15f, 0.06f, 0f }, lods.ScreenSizes);
			}
			finally
			{
				Object.DestroyImmediate(lods.Mesh);
				Object.DestroyImmediate(descriptor);
			}
		}

		// ---------- Inflation ----------

		/// <summary>
		/// Every LOD's flat faces lie outside the unit sphere (a light's range) but barely: the nearest face plane sits
		/// between 1 and 1 + tolerance from the centre. Also checks the winding faces outward.
		/// </summary>
		[Test]
		public void EveryLod_EnclosesTheUnitSphere_Tightly_AndFacesOutward()
		{
			var descriptor = Descriptor(
				PointLightProxyDescriptor.Octahedron(0.5f, 4),
				Octahedron(0.4f, 3, OctahedronSphereMapping.EqualArea),
				PointLightProxyDescriptor.Octahedron(0.3f, 2),
				PointLightProxyDescriptor.Banded(0.2f, LightQuality.Accurate, 8, 6, 4),
				PointLightProxyDescriptor.Banded(0.15f, LightQuality.Accurate, 7, 5, 3),
				PointLightProxyDescriptor.Octahedron(0.1f, 1),
				PointLightProxyDescriptor.Banded(0.05f, LightQuality.Accurate, 6, 4),
				PointLightProxyDescriptor.Octahedron(0f, 0));
			var lods = PointLightProxyMeshBuilder.CreateLods(descriptor);

			try
			{
				var vertices = lods.Mesh.vertices;

				for (var lod = 0; lod < lods.Count; lod++)
				{
					// With the submesh's base vertex applied: indices into the whole vertex array.
					var indices = lods.Mesh.GetIndices(lod, applyBaseVertex: true);
					var nearest = double.MaxValue;

					for (var i = 0; i < indices.Length; i += 3)
					{
						var a = (double3)(float3)vertices[indices[i]];
						var b = (double3)(float3)vertices[indices[i + 1]];
						var c = (double3)(float3)vertices[indices[i + 2]];
						var normal = math.normalize(math.cross(b - a, c - a));

						// A plain comparison per triangle; the message is formatted only on a failure (as in ProxyMeshTests).
						var distance = math.dot(normal, a);
						if (distance <= 0.0)
							Assert.Fail($"LOD {lod}, triangle {i / 3} faces inward.");

						nearest = math.min(nearest, distance);
					}

					Assert.GreaterOrEqual(nearest, 1.0, $"LOD {lod}: a face cuts into the unit sphere.");
					Assert.LessOrEqual(nearest, 1.0 + TightnessTolerance, $"LOD {lod}: inflated more than needed.");
				}
			}
			finally
			{
				Object.DestroyImmediate(lods.Mesh);
				Object.DestroyImmediate(descriptor);
			}
		}

		/// <summary>
		/// The inflations of the 2026-11-30 comparison of sphere proxies (docs: CLAUDE.md, "Proxy design"), times the
		/// builder's 1.001 margin.
		/// </summary>
		[TestCase(0, 1.7321f)]
		[TestCase(1, 1.2247f)]
		[TestCase(2, 1.0845f)]
		[TestCase(3, 1.0479f)]
		public void OctahedronInflation_MatchesTheMeasuredValues(int resolution, float measured)
		{
			var descriptor = Descriptor(PointLightProxyDescriptor.Octahedron(0f, resolution));
			var lods = PointLightProxyMeshBuilder.CreateLods(descriptor);

			try
			{
				Assert.AreEqual(measured * 1.001f, lods.Inflations[0], 0.0005f);
			}
			finally
			{
				Object.DestroyImmediate(lods.Mesh);
				Object.DestroyImmediate(descriptor);
			}
		}

		// ---------- Descriptor data ----------

		[Test]
		public void CreateData_CopiesEachLodsMesh_AndTheBandedLodsRings()
		{
			var descriptor = Descriptor(
				Octahedron(0.4f, 3, OctahedronSphereMapping.EqualArea),
				PointLightProxyDescriptor.Banded(0.2f, LightQuality.Fast, 8, 6, 4),
				PointLightProxyDescriptor.Octahedron(0.1f, 1, LightQuality.Fast),
				PointLightProxyDescriptor.Banded(0f, LightQuality.Accurate, 5, 3));
			var data = descriptor.CreateData(Allocator.Persistent);

			try
			{
				Assert.AreEqual(4, data.Length);

				Assert.AreEqual(PointLightProxyMesh.Octahedron, data[0].Mesh);
				Assert.AreEqual(3, data[0].Resolution);
				Assert.AreEqual(OctahedronSphereMapping.EqualArea, data[0].Mapping);
				Assert.AreEqual(0.4f, data[0].ScreenSize);

				Assert.AreEqual(PointLightProxyMesh.Banded, data[1].Mesh);
				Assert.AreEqual(LightQuality.Fast, data[1].Quality);
				CollectionAssert.AreEqual(new[] { 8, 6, 4 }, data.GetBandResolutions(1).ToArray());

				Assert.AreEqual(LightQuality.Fast, data[2].Quality);
				CollectionAssert.AreEqual(new[] { 5, 3 }, data.GetBandResolutions(3).ToArray());
			}
			finally
			{
				data.Dispose();
				Object.DestroyImmediate(descriptor);
			}
		}

		[Test]
		public void CreateLods_MakesScreenSizesNonIncreasing_AndUnknownQualitiesAccurate()
		{
			var descriptor = Descriptor(
				PointLightProxyDescriptor.Octahedron(0.1f, 2),
				PointLightProxyDescriptor.Octahedron(0.3f, 1, (LightQuality)7),
				PointLightProxyDescriptor.Octahedron(-1f, 0));
			var lods = PointLightProxyMeshBuilder.CreateLods(descriptor);

			try
			{
				CollectionAssert.AreEqual(new[] { 0.1f, 0.1f, 0f }, lods.ScreenSizes);
				Assert.AreEqual(LightQuality.Accurate, lods.Qualities[1]);
			}
			finally
			{
				Object.DestroyImmediate(lods.Mesh);
				Object.DestroyImmediate(descriptor);
			}
		}

		[Test]
		public void CreateLods_KeepsAtMostMaxLodCount()
		{
			var entries = new PointLightProxyDescriptor[PointLightProxyArrayDescriptor.MaxLodCount + 2];
			for (var i = 0; i < entries.Length; i++)
				entries[i] = PointLightProxyDescriptor.Octahedron(1f / (i + 1), 1);

			var descriptor = Descriptor(entries);
			var lods = PointLightProxyMeshBuilder.CreateLods(descriptor);

			try
			{
				Assert.AreEqual(PointLightProxyArrayDescriptor.MaxLodCount, lods.Count);
				Assert.AreEqual(PointLightProxyArrayDescriptor.MaxLodCount, lods.Mesh.subMeshCount);
			}
			finally
			{
				Object.DestroyImmediate(lods.Mesh);
				Object.DestroyImmediate(descriptor);
			}
		}

		[Test]
		public void CreateLods_RejectsInvalidLods()
		{
			AssertRejects<ArgumentOutOfRangeException>(PointLightProxyDescriptor.Octahedron(0f, -1), "negative resolution");
			AssertRejects<ArgumentOutOfRangeException>(
				PointLightProxyDescriptor.Octahedron(0f, PointLightProxyDescriptor.MaxResolution + 1), "resolution above the maximum");
			AssertRejects<ArgumentOutOfRangeException>(Octahedron(0f, 1, (OctahedronSphereMapping)9), "unknown mapping");
			AssertRejects<ArgumentOutOfRangeException>(PointLightProxyDescriptor.Banded(0f, LightQuality.Accurate, 6, 2), "band below 3");
			AssertRejects<ArgumentException>(PointLightProxyDescriptor.Banded(0f, LightQuality.Accurate), "no bands");
			AssertRejects<ArgumentOutOfRangeException>(
				new PointLightProxyDescriptor(0f, LightQuality.Accurate, (PointLightProxyMesh)5, 1, OctahedronSphereMapping.CubicWarp, null),
				"unknown mesh");

			var empty = Descriptor();
			try
			{
				Assert.Throws<ArgumentException>(() => PointLightProxyMeshBuilder.CreateLods(empty), "no LODs");
			}
			finally
			{
				Object.DestroyImmediate(empty);
			}
		}
	}
}

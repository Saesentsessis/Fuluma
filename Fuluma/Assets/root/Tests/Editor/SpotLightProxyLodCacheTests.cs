using NUnit.Framework;
using Saesentsessis.Fuluma.Rendering.Proxy;
using UnityEngine;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// <see cref="SpotLightProxyLodCache"/>: a LOD built before is copied, and the copy is exactly what a fresh build
	/// makes.
	/// </summary>
	public class SpotLightProxyLodCacheTests
	{
		private static void AssertSameLods(in SpotLightProxyLods expected, in SpotLightProxyLods actual, string what)
		{
			Assert.AreEqual(expected.Count, actual.Count, what);
			CollectionAssert.AreEqual(expected.Mesh.vertices, actual.Mesh.vertices, $"{what}: vertices");
			for (var lod = 0; lod < expected.Count; lod++)
			{
				CollectionAssert.AreEqual(expected.Mesh.GetIndices(lod), actual.Mesh.GetIndices(lod), $"{what}: LOD {lod} indices");
				Assert.AreEqual(expected.Mesh.GetSubMesh(lod).baseVertex, actual.Mesh.GetSubMesh(lod).baseVertex);
				Assert.AreEqual(expected.Shapes[lod].ToVector(), actual.Shapes[lod].ToVector(), $"{what}: LOD {lod} shape");
			}
		}

		[TearDown]
		public void TearDown() => SpotLightProxyLodCache.ReleaseAll();

		/// <summary>
		/// The built-in LODs built cold, then again from the cache: the same mesh and shapes, and no new entry.
		/// <para>Guards a cached LOD differing from a fresh build (a vertex left in generated space, the wrong slice, a stale
		/// shape).</para>
		/// </summary>
		[Test]
		public void CreateLods_Again_CopiesTheCachedLods_Exactly()
		{
			SpotLightProxyLodCache.ReleaseAll();
			var cold = SpotLightProxyMeshBuilder.CreateLods((SpotLightProxyArrayDescriptor)null);
			var entries = SpotLightProxyLodCache.Count;
			var cached = SpotLightProxyMeshBuilder.CreateLods((SpotLightProxyArrayDescriptor)null);

			try
			{
				Assert.AreEqual(cold.Count, entries, "One entry per distinct LOD.");
				Assert.AreEqual(entries, SpotLightProxyLodCache.Count, "The second build adds nothing.");
				AssertSameLods(cold, cached, "Built-in LODs");
			}
			finally
			{
				Object.DestroyImmediate(cold.Mesh);
				Object.DestroyImmediate(cached.Mesh);
			}
		}

		/// <summary>
		/// A descriptor whose LODs share bands with ones built before reuses them and builds only its new bands; its
		/// mesh is what it is without any cache.
		/// <para>Guards an entry matched by part of its bands, or by its position instead of its bands.</para>
		/// </summary>
		[Test]
		public void CreateLods_WithSomeKnownBands_BuildsOnlyTheNewOnes_AndMatchesAColdBuild()
		{
			var first = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			var second = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			first.SetLods(new[] { new SpotLightProxyDescriptor(0.2f, 12, 8, 4), new SpotLightProxyDescriptor(0f, 6, 4) });
			second.SetLods(new[]
			{
				new SpotLightProxyDescriptor(0.3f, 12, 8, 4), new SpotLightProxyDescriptor(0.1f, 12, 8),
				new SpotLightProxyDescriptor(0f, 6, 4)
			});

			SpotLightProxyLodCache.ReleaseAll();
			var secondCold = SpotLightProxyMeshBuilder.CreateLods(second);
			SpotLightProxyLodCache.ReleaseAll();
			var firstLods = SpotLightProxyMeshBuilder.CreateLods(first);
			var secondCached = SpotLightProxyMeshBuilder.CreateLods(second);

			try
			{
				Assert.AreEqual(3, SpotLightProxyLodCache.Count, "Bands 12,8,4 and 6,4 reused; only 12,8 new.");
				AssertSameLods(secondCold, secondCached, "Partly cached descriptor");
			}
			finally
			{
				Object.DestroyImmediate(firstLods.Mesh);
				Object.DestroyImmediate(secondCold.Mesh);
				Object.DestroyImmediate(secondCached.Mesh);
				Object.DestroyImmediate(first);
				Object.DestroyImmediate(second);
			}
		}

		/// <summary>
		/// <see cref="SpotLightProxyLodCache.ReleaseUnused"/> frees only the LODs no pass holds; the held ones, moved down
		/// over the freed memory, still copy exactly; released, they go too.
		/// <para>Guards freeing a LOD a pass draws with (its next rebuild would fit it again for nothing), and an entry
		/// moved into the wrong range.</para>
		/// </summary>
		[Test]
		public void ReleaseUnused_FreesOnlyUnheldLods_AndTheHeldOnesStillCopyExactly()
		{
			var first = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			var second = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			first.SetLods(new[] { new SpotLightProxyDescriptor(0.2f, 12, 8, 4), new SpotLightProxyDescriptor(0f, 6, 4) });
			second.SetLods(new[] { new SpotLightProxyDescriptor(0.3f, 10, 6), new SpotLightProxyDescriptor(0f, 5) });

			SpotLightProxyLodCache.ReleaseAll();
			var firstLods = SpotLightProxyMeshBuilder.CreateLods(first);
			var secondLods = SpotLightProxyMeshBuilder.CreateLods(second);
			SpotLightProxyLods again = default;

			try
			{
				Assert.AreEqual(4, SpotLightProxyLodCache.Count);

				// The second set sits after the first: freeing the first moves it down.
				SpotLightProxyLodCache.Hold(secondLods.Bands, secondLods.BandCounts);
				SpotLightProxyLodCache.ReleaseUnused();
				Assert.AreEqual(2, SpotLightProxyLodCache.Count, "Only the held LODs stay.");
				Assert.AreEqual(-1, SpotLightProxyLodCache.HoldsOf(new[] { 12, 8, 4 }));
				Assert.AreEqual(1, SpotLightProxyLodCache.HoldsOf(new[] { 10, 6 }));

				again = SpotLightProxyMeshBuilder.CreateLods(second);
				Assert.AreEqual(2, SpotLightProxyLodCache.Count, "Copied from the moved entries, not built.");
				AssertSameLods(secondLods, again, "Held LODs after a release");

				SpotLightProxyLodCache.Release(secondLods.Bands, secondLods.BandCounts);
				SpotLightProxyLodCache.ReleaseUnused();
				Assert.AreEqual(0, SpotLightProxyLodCache.Count, "Released, they go too.");
			}
			finally
			{
				Object.DestroyImmediate(firstLods.Mesh);
				Object.DestroyImmediate(secondLods.Mesh);
				if (again.Mesh != null)
					Object.DestroyImmediate(again.Mesh);
				Object.DestroyImmediate(first);
				Object.DestroyImmediate(second);
			}
		}
	}
}

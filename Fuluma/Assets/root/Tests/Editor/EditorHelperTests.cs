using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Editor.Components;
using Saesentsessis.Fuluma.Editor.Drawing;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using UnityEngine;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Editor helpers behind the Inspectors: the lookup of the renderers that draw a store (the registration status
	/// box), and the LOD bar's scale.
	/// </summary>
	public class EditorHelperTests
	{
		/// <summary>
		/// The status box on every fake light says which renderers draw its store, read from the project's quality
		/// levels. Against this project's real setup (every quality level uses the pipeline asset whose renderer holds
		/// the feature): the feature's store is drawn, by a named renderer, on every level; switched off, the renderer
		/// moves to the disabled list and every level is missing; with clip boxes off it is listed as such; and a store
		/// no feature names is drawn by nothing.
		/// <para>Guards a status box that says "no renderer draws this store" for a working setup (or the opposite),
		/// which sends users looking for a problem that isn't there.</para>
		/// </summary>
		[Test]
		public void StoreFeatureLookup_ReportsThisProjectsRenderer_AndFollowsTheFeaturesState()
		{
			GpuRequirement.IgnoreUnlessFakeLightsDraw();
			using var scene = new RenderScene();
			var feature = scene.Feature;
			var result = new StoreFeatureLookup.Result();
			var otherStore = ScriptableObject.CreateInstance<LightStore>();

			try
			{
				scene.UseClipBoxes(true);
				StoreFeatureLookup.Find(feature.OverrideStore, result);
				Assert.IsTrue(result.AnyUniversalPipeline);
				Assert.AreEqual(QualitySettings.count, result.LevelCount);
				Assert.AreEqual(1, result.DrawingRenderers.Count, "One renderer draws the store: " + string.Join(", ", result.DrawingRenderers));
				Assert.IsEmpty(result.DisabledRenderers);
				Assert.IsEmpty(result.NoClipBoxRenderers);
				Assert.IsEmpty(result.MissingLevels, "Every quality level draws the store.");
				var renderer = result.DrawingRenderers[0];

				scene.UseClipBoxes(false);
				StoreFeatureLookup.Find(feature.OverrideStore, result);
				CollectionAssert.AreEqual(new[] { renderer }, result.DrawingRenderers);
				CollectionAssert.AreEqual(new[] { renderer }, result.NoClipBoxRenderers, "Clip boxes off: listed.");
				scene.UseClipBoxes(true);

				feature.SetActive(false);
				try
				{
					StoreFeatureLookup.Find(feature.OverrideStore, result);
					Assert.IsEmpty(result.DrawingRenderers, "An inactive feature draws nothing.");
					CollectionAssert.AreEqual(new[] { renderer }, result.DisabledRenderers);
					Assert.AreEqual(result.LevelCount, result.MissingLevels.Count, "No level draws the store now.");
					Assert.IsEmpty(result.NoClipBoxRenderers);
				}
				finally
				{
					feature.SetActive(true);
				}

				StoreFeatureLookup.Find(otherStore, result);
				Assert.IsTrue(result.AnyUniversalPipeline);
				Assert.IsEmpty(result.DrawingRenderers, "No feature names this store.");
				Assert.IsEmpty(result.DisabledRenderers, "The result is cleared between lookups.");
				Assert.AreEqual(result.LevelCount, result.MissingLevels.Count);

				// Back to the first answer: nothing sticks from one lookup to the next.
				StoreFeatureLookup.Find(feature.OverrideStore, result);
				CollectionAssert.AreEqual(new[] { renderer }, result.DrawingRenderers);
				Assert.IsEmpty(result.MissingLevels);
			}
			finally
			{
				Object.DestroyImmediate(otherStore);
			}
		}

		/// <summary>
		/// The LOD bar maps screen sizes to positions on a square-root scale, 100% at the left edge and 0% at the right,
		/// and back when a boundary is dragged. The two maps must be inverses over the whole bar, monotonic, and clamp
		/// what lies outside (a drag past the bar's end, a screen size above 1 or NaN-free negatives); a LOD's range runs
		/// from the previous threshold (1 for LOD 0) down to its own (0 for the last LOD, whatever its stored value).
		/// No graphics device needed.
		/// <para>Guards a dragged boundary jumping (maps that aren't inverses), and a last LOD drawn with a gap at the
		/// right end when its stored threshold isn't 0.</para>
		/// </summary>
		[Test]
		public void LodBar_ScaleIsAnInvertibleSquareRoot_AndRangesChainFromOneToZero()
		{
			Assert.AreEqual(0f, FulumaGui.ScreenSizeToBar(1f), "100% is the left edge.");
			Assert.AreEqual(1f, FulumaGui.ScreenSizeToBar(0f), "0% is the right edge.");
			Assert.AreEqual(0.5f, FulumaGui.ScreenSizeToBar(0.25f), 1e-6f, "25% sits in the middle (square-root scale).");
			Assert.AreEqual(0f, FulumaGui.ScreenSizeToBar(7f), "Above 100%: clamped.");
			Assert.AreEqual(1f, FulumaGui.ScreenSizeToBar(-3f), "Below 0%: clamped.");
			Assert.AreEqual(1f, FulumaGui.BarToScreenSize(-2f), "Left of the bar: 100%.");
			Assert.AreEqual(0f, FulumaGui.BarToScreenSize(5f), "Right of the bar: 0%.");

			var previousBar = -1f;
			for (var i = 0; i <= 1000; i++)
			{
				var size = 1f - i / 1000f;
				var bar = FulumaGui.ScreenSizeToBar(size);
				if (bar < 0f || bar > 1f || bar <= previousBar && i > 0)
					Assert.Fail($"Screen size {size}: bar position {bar} after {previousBar} (must grow from 0 to 1).");

				previousBar = bar;
				var back = FulumaGui.BarToScreenSize(bar);
				if (Unity.Mathematics.math.abs(back - size) > 2e-6f)
					Assert.Fail($"Screen size {size} maps to bar {bar} and back to {back}.");
			}

			var sizes = new[] { 0.3f, 0.15f, 0.06f, 0.02f };
			Assert.AreEqual(1f, FulumaGui.LodRangeTop(sizes, 0));
			Assert.AreEqual(0.3f, FulumaGui.LodRangeBottom(sizes, 0));
			for (var lod = 1; lod < sizes.Length; lod++)
				Assert.AreEqual(FulumaGui.LodRangeBottom(sizes, lod - 1), FulumaGui.LodRangeTop(sizes, lod), $"LOD {lod} starts where LOD {lod - 1} ends.");
			Assert.AreEqual(0f, FulumaGui.LodRangeBottom(sizes, 3), "The last LOD reaches 0%, whatever its threshold.");

			var wild = new[] { 4f, -1f };
			Assert.AreEqual(1f, FulumaGui.LodRangeBottom(wild, 0), "A threshold above 100% is drawn at 100%.");
			Assert.AreEqual(1f, FulumaGui.LodRangeTop(wild, 1));
			Assert.AreEqual(0f, FulumaGui.LodRangeBottom(wild, 1));

			var single = new[] { 0.4f };
			Assert.AreEqual(1f, FulumaGui.LodRangeTop(single, 0));
			Assert.AreEqual(0f, FulumaGui.LodRangeBottom(single, 0), "One LOD spans the whole bar.");
		}
	}
}

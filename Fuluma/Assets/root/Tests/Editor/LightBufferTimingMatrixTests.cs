using NUnit.Framework;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// The light buffer's Auto timing over the renderer's depth settings. With Auto the feature shades the downsampled
	/// buffer before the opaques whenever it predicts, from URP's public settings alone (<c>UrpDepthPrepass</c>), that
	/// URP renders a depth prepass anyway, and reads that prepass's depth. A wrong prediction reads a depth buffer that
	/// isn't there or isn't complete: glow shines through walls, with no error. Needs a graphics device.
	/// </summary>
	public class LightBufferTimingMatrixTests
	{
		private const int Size = 64;

		/// <summary>
		/// The layer of the occluder the prepass is told to skip (4: the built-in "Water" layer; any layer does).
		/// </summary>
		private const int SkippedLayer = 4;

		/// <summary>
		/// Largest mean difference between the Auto picture and the after-opaques picture, as a fraction of the glow: the
		/// tolerance of the existing timing tests (<c>FulumaSpotLightRenderPassTests.AssertSamePicture</c>, 1%), which
		/// compare the same two ways of making the buffer (one reads the prepass depth, the other the opaques' depth).
		/// </summary>
		private const double SamePictureTolerance = 0.01;

		/// <summary>
		/// Two spot lights behind and beside a wall, shaded in a quarter-resolution buffer.
		/// </summary>
		private static RenderScene CreateScene(int msaaSamples, bool withWall, int wallLayer = 0)
		{
			var scene = new RenderScene(msaaSamples, Size);
			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
			scene.AddLight(new Vector3(1f, -2.5f, 7f), Quaternion.LookRotation(new Vector3(0.2f, 1f, 0.1f)));
			if (withWall)
				scene.AddOccluder(new Vector3(-1.6f, 0f, 3f), new Vector3(3f, 8f, 0.2f), wallLayer);

			scene.UseLightBufferScale(0.25f);
			scene.UseLightBufferUpsample(LightBufferUpsample.DepthAware);
			scene.UseLightBufferLights(LightBufferLights.All);
			return scene;
		}

		/// <summary>
		/// Renders twice with <paramref name="timing"/> (the buffer's passes follow the camera's previous culling) and
		/// reports where the buffer was drawn.
		/// </summary>
		private static LightContribution Render(RenderScene scene, LightBufferTiming timing, out bool beforeOpaques)
		{
			// The pass is read after rendering: changing the renderer's settings makes URP rebuild the renderer, which
			// recreates the feature's passes.
			scene.UseLightBufferTiming(timing);
			scene.RenderLightContribution();

			var early = false;
			var picture = scene.RenderLightContribution(() => early = scene.Feature.LightBufferPass.LastRecordedLightBufferBeforeOpaques);
			beforeOpaques = early;
			Assert.AreEqual(0, picture.BadPixelCount, $"{timing}: NaN, infinite or negative pixels.");
			return picture;
		}

		/// <summary>
		/// The glow of the same scene without the wall: what would show if the buffer ignored the scene's depth.
		/// </summary>
		private static double GlowWithoutTheWall(int msaaSamples)
		{
			using var open = CreateScene(msaaSamples, withWall: false);
			return PictureComparison.TotalGlow(Render(open, LightBufferTiming.AfterOpaques, out _));
		}

		/// <summary>
		/// Every combination of the settings that decide whether and where URP renders a depth prepass (the URP asset's
		/// Depth Texture, the renderer's Depth Texture Mode and Depth Priming Mode, MSAA): the Auto picture must be the
		/// after-opaques picture, wall included. The existing Auto tests cover three combinations without MSAA.
		/// <para>Guards a prediction that is wrong for some renderer setup: the early pass would read an empty or
		/// unreadable depth and the lights would shine through the wall on that setup only.</para>
		/// </summary>
		[Test]
		public void Render_LightBufferTimingAuto_MatchesAfterOpaques_ForEveryDepthSetup(
			[Values(false, true)] bool depthTexture,
			[Values(CopyDepthMode.AfterOpaques, CopyDepthMode.AfterTransparents, CopyDepthMode.ForcePrepass)] CopyDepthMode copyDepthMode,
			[Values(DepthPrimingMode.Disabled, DepthPrimingMode.Auto, DepthPrimingMode.Forced)] DepthPrimingMode depthPrimingMode,
			[Values(1, 4)] int msaaSamples)
		{
			var open = GlowWithoutTheWall(msaaSamples);

			using var scene = CreateScene(msaaSamples, withWall: true);
			scene.UseDepthPrepassSettings(depthTexture, copyDepthMode, depthPrimingMode);

			var after = Render(scene, LightBufferTiming.AfterOpaques, out var afterWasEarly);
			var auto = Render(scene, LightBufferTiming.Auto, out var autoWasEarly);

			var glow = PictureComparison.TotalGlow(after);
			var difference = PictureComparison.RelativeDifference(after, auto);
			TestContext.WriteLine($"AUTO MATRIX depth texture {depthTexture}, {copyDepthMode}, priming {depthPrimingMode}, MSAA {msaaSamples}: " +
			                      $"Auto drew the buffer {(autoWasEarly ? "before" : "after")} the opaques; differs by {difference:P3} of the " +
			                      $"glow ({glow:F1}; {open:F1} without the wall)");

			Assert.IsFalse(afterWasEarly, "After Opaques draws the buffer after the opaques.");
			Assert.Greater(glow, 1.0, "The test scene should glow.");
			Assert.Less(glow, 0.9 * open, "The wall should hide a good part of the glow, or the comparison shows nothing.");
			Assert.Less(difference, SamePictureTolerance, "The Auto picture differs from the after-opaques picture.");
		}

#if UNITY_6000_2_OR_NEWER
		/// <summary>
		/// Unity 6.2 and newer let the renderer's depth prepass draw fewer layers than the opaque pass (Prepass Layer
		/// Mask). Here the wall is on a layer the prepass skips, with settings that make URP render a prepass (Depth
		/// Texture on, Depth Texture Mode "Force Prepass"): the prepass depth has no wall in it, so a buffer shaded from it
		/// glows through the wall. The Auto picture must still be the after-opaques picture.
		/// <para>Guards Auto trusting a prepass that exists but doesn't hold the whole scene: <c>UrpDepthPrepass</c> only
		/// asks whether the prepass layers miss the camera altogether.</para>
		/// <para>Not tested with depth priming: URP then draws the opaques with a depth-equal test against the prepass, so
		/// an object the prepass skipped isn't drawn at all (measured 2026-12-01: the after-opaques picture has no wall
		/// either), and there is nothing to compare.</para>
		/// </summary>
		[TestCase(true, CopyDepthMode.ForcePrepass, DepthPrimingMode.Disabled)]
		public void Render_LightBufferTimingAuto_MatchesAfterOpaques_WhenThePrepassSkipsTheWallsLayer(bool depthTexture,
			CopyDepthMode copyDepthMode, DepthPrimingMode depthPrimingMode)
		{
			var open = GlowWithoutTheWall(1);

			using var scene = CreateScene(1, withWall: true, SkippedLayer);
			scene.UseDepthPrepassSettings(depthTexture, copyDepthMode, depthPrimingMode);
			scene.UsePrepassLayerMask(~(1 << SkippedLayer));

			var after = Render(scene, LightBufferTiming.AfterOpaques, out _);
			var auto = Render(scene, LightBufferTiming.Auto, out var autoWasEarly);

			var glow = PictureComparison.TotalGlow(after);
			var difference = PictureComparison.RelativeDifference(after, auto);
			TestContext.WriteLine($"AUTO PREPASS LAYERS depth texture {depthTexture}, {copyDepthMode}, priming {depthPrimingMode}: Auto drew the " +
			                      $"buffer {(autoWasEarly ? "before" : "after")} the opaques; differs by {difference:P3} of the glow " +
			                      $"({glow:F1}; {open:F1} without the wall; Auto's glow {PictureComparison.TotalGlow(auto):F1})");

			Assert.Greater(glow, 1.0, "The test scene should glow.");
			Assert.Less(glow, 0.9 * open, "The wall should hide a good part of the glow after the opaques, or the comparison shows nothing.");
			Assert.Less(difference, SamePictureTolerance,
				"The Auto picture differs from the after-opaques picture: the buffer was shaded from a prepass without the wall.");
		}
#endif
	}
}

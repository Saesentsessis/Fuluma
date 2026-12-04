using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Buffers;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using UnityEngine;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// What the passes keep between cameras and between frames: one pass object serves every camera (shared materials,
	/// per-camera keywords and MSAA sample counts, one culler handed from camera to camera), and on the RenderGraph path
	/// the light buffer's passes are recorded from what the camera's previous frame saw. Needs a graphics device.
	/// </summary>
	public class RenderAcrossCamerasAndFramesTests
	{
		private const int Size = 64;

		/// <summary>
		/// Largest difference allowed between a camera's picture when another camera renders in between and its picture
		/// alone, as a fraction of the glow: the tolerance of the existing two-camera test for point lights
		/// (<c>FulumaPointLightRenderPassTests.Render_SecondCameraInBetween_LeavesTheFirstCamerasPictureUnchanged</c>,
		/// 1e-4). The same camera draws the same lights with the same variants; nothing may differ.
		/// </summary>
		private const double SamePictureTolerance = 1e-4;

		/// <summary>
		/// How far the appearing light's total glow may be from its settled value. A light drawn at full resolution and the
		/// same light through a quarter-resolution buffer add nearly the same total (the buffer blurs, it doesn't dim);
		/// missing is -100%, doubled is +100%. Measured on 2026-12-01: see the "APPEARING" log lines.
		/// </summary>
		private const double GlowTolerance = 0.05;

		/// <summary>
		/// Largest pixel-wise difference between the frame the light appears in and the settled one, as a fraction of the
		/// glow: the tolerance the existing tests use between a full-resolution picture and the quarter-resolution
		/// buffer's (<c>Render_LargeLightsOnly_SkipsTheBufferWithoutLargeLights</c>, 0.15).
		/// </summary>
		private const double PictureTolerance = 0.15;

		/// <summary>
		/// Six spot lights in front of the origin, one per clip class (no boxes, one box, keep minus subtract, two keeps,
		/// two subtracts, three boxes), and one around the origin (the first camera is inside it).
		/// </summary>
		private static void AddClippedSpotLights(RenderScene scene)
		{
			var room = scene.AddClipBox(Matrix4x4.Translate(new Vector3(0f, 0f, 7f)), new ClipBoxData { Size = new Vector3(14f, 8f, 8f) });
			var hall = scene.AddClipBox(Matrix4x4.Translate(new Vector3(0f, 0f, 13f)), new ClipBoxData { Size = new Vector3(14f, 8f, 4f) });
			var slab = scene.AddClipBox(Matrix4x4.Translate(new Vector3(0f, 2f, 7f)), new ClipBoxData { Size = new Vector3(14f, 0.8f, 8f) });
			var pillar = scene.AddClipBox(Matrix4x4.Translate(new Vector3(0f, 0f, 7f)), new ClipBoxData { Size = new Vector3(0.8f, 8f, 8f) });

			var classes = new[]
			{
				new ClipBoxReference[0],
				new[] { ClipBoxReference.Keep(room) },
				new[] { ClipBoxReference.Keep(room), ClipBoxReference.Subtract(slab) },
				new[] { ClipBoxReference.Keep(room), ClipBoxReference.Keep(hall) },
				new[] { ClipBoxReference.Subtract(slab), ClipBoxReference.Subtract(pillar) },
				new[] { ClipBoxReference.Keep(room), ClipBoxReference.Subtract(slab), ClipBoxReference.Subtract(pillar) }
			};

			for (var i = 0; i < classes.Length; i++)
			{
				var data = RenderScene.DefaultTestLight();
				data.Range = 6f;
				scene.AddLight(new Vector3(-5f + 2f * i, -2.5f, 6f + i % 2), Quaternion.LookRotation(new Vector3(0.1f * (i - 2), 1f, 0f)), data,
					classes[i]);
			}

			var around = RenderScene.DefaultTestLight();
			around.Range = 5f;
			scene.AddLight(new Vector3(0.3f, -0.2f, -0.6f), Quaternion.LookRotation(new Vector3(0.1f, 0.1f, 1f)), around);
		}

		/// <summary>
		/// The second camera's picture minus its background, as a light contribution.
		/// </summary>
		private static LightContribution Contribution(Color[] lit, Color[] background)
		{
			var difference = new Color[lit.Length];
			for (var i = 0; i < difference.Length; i++)
				difference[i] = lit[i] - background[i];

			return new LightContribution(difference, Size);
		}

		private static Color[] ReadPixels(RenderTexture target)
		{
			var previous = RenderTexture.active;
			RenderTexture.active = target;

			var readback = new Texture2D(target.width, target.height, TextureFormat.RGBAHalf, false, linear: true);
			readback.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0);
			readback.Apply();

			RenderTexture.active = previous;

			var pixels = readback.GetPixels();
			Object.DestroyImmediate(readback);
			return pixels;
		}

		/// <summary>
		/// Spot lights drawn by two cameras in turn that differ in everything the pass sets per camera: the first has no
		/// MSAA and is close to the lights (fine LODs, some lights around it in the inside pass), the second renders into
		/// a 4x MSAA target from far away at another angle (coarse LODs, another depth source). The lights use clip boxes
		/// of several classes, so every material copy is in play. Each camera's picture, rendered right after the other
		/// camera, must be its picture when it renders alone; at full resolution and through the light buffer.
		/// <para>Guards one camera's state leaking into the next through what the pass shares: the depth-source keywords
		/// and <c>_FulumaMsaaSampleCount</c> on the shared materials, the culler's results, the per-camera light buffer
		/// decision. The existing two-camera test draws point lights without clip boxes and checks the first camera
		/// only.</para>
		/// </summary>
		[TestCase(1f, LightBufferLights.All)]
		[TestCase(0.5f, LightBufferLights.All)]
		[TestCase(0.5f, LightBufferLights.LargeOnly)]
		public void Render_TwoCameras_WithDifferentMsaaAndDistance_EachMatchesItsSoloRender(float lightBufferScale,
			LightBufferLights lightBufferLights)
		{
			// MSAA 4 in the URP asset: a camera then takes its sample count from its target (the scene's own target has
			// one sample, the second camera's four).
			using var scene = new RenderScene(4, Size);
			scene.UseLightBufferScale(lightBufferScale);
			scene.UseLightBufferLights(lightBufferLights);
			AddClippedSpotLights(scene);

			var target = new RenderTexture(Size, Size, 24, RenderTextureFormat.ARGBHalf) { antiAliasing = 4 };
			var go = new GameObject("Fuluma Second Test Camera") { hideFlags = HideFlags.HideAndDontSave };

			try
			{
				var second = go.AddComponent<Camera>();

				// Like the scene's own camera: URP 14 finds a camera's renderer, and so allows its MSAA, only through this
				// component (URP 17 falls back to the asset's default renderer).
				var secondData = go.AddComponent<UnityEngine.Rendering.Universal.UniversalAdditionalCameraData>();
				secondData.renderPostProcessing = false;
				secondData.antialiasing = UnityEngine.Rendering.Universal.AntialiasingMode.None;
				second.enabled = false;
				second.targetTexture = target;
				second.allowMSAA = true;
				second.allowHDR = true;
				second.clearFlags = CameraClearFlags.SolidColor;
				second.backgroundColor = Color.black;
				second.nearClipPlane = 0.5f;
				second.farClipPlane = 200f;
				second.fieldOfView = 60f;
				// About 89 units from the lights: each is below the large-light screen size there (range 6 over 89 units at
				// 60 degrees is 0.12 of the screen height), so with Large Only this camera draws at full resolution what the
				// first camera draws through the buffer.
				go.transform.SetPositionAndRotation(new Vector3(40f, 18f, -70f), Quaternion.LookRotation(new Vector3(-40f, -18f, 77f)));

				// The sample count the spot pass last bound for a camera.
				int BoundSamples() => scene.Feature.SpotLightRenderPass.Material.GetInteger("_FulumaMsaaSampleCount");

				var secondSamples = 0;
				Color[] RenderSecond()
				{
					// Each render is a frame as far as the lights are concerned (the test runner stays in one Time.frameCount).
					LightGpuMirror.ForgetFrameGuardsForTests();
					second.Render();
					secondSamples = BoundSamples();
					return ReadPixels(target);
				}

				// Each camera alone (twice in a row: the light buffer's passes follow the camera's previous frame).
				scene.RenderLightContribution();
				var firstSamples = 0;
				var firstAlone = scene.RenderLightContribution(() => firstSamples = BoundSamples());

				Color[] secondAloneLit = null;
				scene.RenderLightContribution(() =>
				{
					RenderSecond();
					RenderSecond();
					secondAloneLit = RenderSecond();
				});
				var secondBackground = RenderSecond();
				var secondAlone = Contribution(secondAloneLit, secondBackground);

				TestContext.WriteLine($"TWO CAMERAS samples bound: first camera {firstSamples}, second camera {secondSamples}");
				Assert.AreEqual(1, firstSamples, "The first camera should render without MSAA.");
				Assert.AreEqual(4, secondSamples, "The second camera should render with 4x MSAA.");
				Assert.Greater(PictureComparison.TotalGlow(firstAlone), 1.0, "The first camera should see the lights.");
				Assert.Greater(PictureComparison.TotalGlow(secondAlone), 1.0, "The second camera should see the lights.");
				Assert.AreEqual(0, secondAlone.BadPixelCount, "The second camera alone: NaN, infinite or negative pixels.");

				// In turn: first, second, first, second...
				for (var round = 0; round < 3; round++)
				{
					Color[] secondLit = null;
					var first = scene.RenderLightContribution(() => secondLit = RenderSecond());
					var secondInTurn = Contribution(secondLit, secondBackground);

					var firstDifference = PictureComparison.RelativeDifference(firstAlone, first);
					var secondDifference = PictureComparison.RelativeDifference(secondAlone, secondInTurn);
					TestContext.WriteLine($"TWO CAMERAS scale {lightBufferScale}, {lightBufferLights}, round {round}: first camera differs by " +
					                      $"{firstDifference:P4} of its glow ({PictureComparison.TotalGlow(firstAlone):F1}), second by " +
					                      $"{secondDifference:P4} ({PictureComparison.TotalGlow(secondAlone):F1})");

					Assert.AreEqual(0, first.BadPixelCount, $"Round {round}: the first camera has NaN, infinite or negative pixels.");
					Assert.AreEqual(0, secondInTurn.BadPixelCount, $"Round {round}: the second camera has NaN, infinite or negative pixels.");
					Assert.Less(firstDifference, SamePictureTolerance, $"Round {round}: the first camera's picture changed because the second rendered.");
					Assert.Less(secondDifference, SamePictureTolerance, $"Round {round}: the second camera's picture changed because the first rendered.");
				}
			}
			finally
			{
				Object.DestroyImmediate(go);
				target.Release();
				Object.DestroyImmediate(target);
			}
		}

		/// <summary>
		/// On the RenderGraph path the buffer's passes for a frame are decided while recording, before that frame's
		/// culling ends, from what each light type had for the buffer in the camera's previous frame. Here one type is
		/// visible all along while the other has only a light behind the camera; then a light of the other type appears
		/// in view. In the very frame it appears its glow must be there, once: as much as in the next frame, when
		/// everything has settled (it may be drawn at full resolution in the first frame and through the buffer in the
		/// second, hence the tolerances). For a spot light appearing among point lights and the reverse, with every light
		/// in the buffer and with large ones only.
		/// <para>Guards a light missing for a frame, or drawn twice, when it comes into view while the other type keeps
		/// the buffer's passes alive: the two passes decide per type, the buffer pass for both. The existing tests
		/// (<c>Render_LightBuffer_SkippedWhileNoLightIsVisible</c>, <c>Render_LargeLightsOnly_SkipsTheBufferWithoutLargeLights</c>)
		/// make a spot light appear in a scene without any other visible light.</para>
		/// </summary>
		[Test]
		public void Render_LightOfOneTypeAppearing_WhileTheOtherTypeIsVisible_IsDrawnThatFrame(
			[Values(false, true)] bool pointLightAppears,
			[Values(LightBufferLights.All, LightBufferLights.LargeOnly)] LightBufferLights lightBufferLights)
		{
			const int size = 128;
			using var scene = new RenderScene(size: size);
			scene.UseLightBufferScale(0.25f);
			scene.UseLightBufferLights(lightBufferLights);

			// The type that is visible all along (near and wide: large), and the other type's light behind the camera: in
			// the store, never visible, so that type's pass knows the camera and that it had nothing for the buffer.
			if (pointLightAppears)
			{
				scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
				scene.AddPointLight(new Vector3(0f, 0f, -40f));
			}
			else
			{
				scene.AddPointLight(new Vector3(-2f, 0.5f, 6f));
				scene.AddLight(new Vector3(0f, 0f, -40f), Quaternion.LookRotation(Vector3.back));
			}

			var recorded = false;
			LightContribution Render() => scene.RenderLightContribution(
				() => recorded = scene.Feature.LightBufferPass?.LastRecordedLowResolutionPasses ?? false);

			Render();
			var before = Render();
			Assert.IsTrue(recorded, "The visible type keeps the buffer's passes recorded.");
			Assert.Greater(PictureComparison.TotalGlow(before), 1.0, "The scene should glow before the other light appears.");

			// The other type's light comes into view (near: large on screen).
			if (pointLightAppears)
				scene.AddPointLight(new Vector3(2.5f, -0.5f, 6f));
			else
				scene.AddLight(new Vector3(3f, -2.5f, 7f), Quaternion.LookRotation(new Vector3(-0.3f, 1f, 0.1f)));

			var appearing = Render();
			Assert.IsTrue(recorded);
			var settled = Render();
			var later = Render();

			var appearingGlow = PictureComparison.TotalGlow(appearing) - PictureComparison.TotalGlow(before);
			var settledGlow = PictureComparison.TotalGlow(settled) - PictureComparison.TotalGlow(before);
			var pictureDifference = PictureComparison.RelativeDifference(settled, appearing);
			var steadyDifference = PictureComparison.RelativeDifference(settled, later);
			TestContext.WriteLine($"APPEARING {(pointLightAppears ? "point" : "spot")} light, {lightBufferLights}: its glow in the frame it " +
			                      $"appears {appearingGlow:F1}, one frame later {settledGlow:F1} (the scene before: " +
			                      $"{PictureComparison.TotalGlow(before):F1}); the two pictures differ by {pictureDifference:P3}; two settled " +
			                      $"frames differ by {steadyDifference:P4}");

			Assert.AreEqual(0, appearing.BadPixelCount, "NaN, infinite or negative pixels in the frame the light appears.");
			Assert.Greater(settledGlow, 0.1 * PictureComparison.TotalGlow(before), "The new light should add a good part to the picture.");
			Assert.Less(steadyDifference, 1e-4, "Two settled frames should be the same picture.");

			// Not missing and not doubled: within GlowTolerance of what it adds once settled.
			Assert.Greater(appearingGlow, (1.0 - GlowTolerance) * settledGlow, "The light is missing (or dimmer) in the frame it appears.");
			Assert.Less(appearingGlow, (1.0 + GlowTolerance) * settledGlow, "The light is brighter in the frame it appears (drawn twice?).");
			Assert.Less(pictureDifference, PictureTolerance, "The frame in which the light appears differs from the settled picture.");
		}
	}
}

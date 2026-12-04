using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Profiling;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.TestTools;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Spot and point lights drawn through the project's renderer in situations the other render tests leave out: far
	/// from the world origin, lights that emit nothing, a camera stack with a reduced render scale, and the last-camera
	/// statistics. Needs a graphics device that draws fake lights.
	/// </summary>
	public class RenderEdgeTests
	{
		private const int Size = 64;

		private static void AddSceneAt(RenderScene scene, Vector3 offset, bool spot, bool point)
		{
			scene.SetCamera(offset, offset + Vector3.forward);
			if (spot)
			{
				scene.AddLight(offset + new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
				scene.AddLight(offset + new Vector3(0.5f, -0.2f, -1f), Quaternion.LookRotation(new Vector3(0.1f, 0.1f, 1f)));
			}

			if (point)
			{
				scene.AddPointLight(offset + new Vector3(1.5f, 1f, 5f));
				scene.AddPointLight(offset + new Vector3(-0.5f, 0.4f, 1.2f));
			}
		}

		[SetUp]
		public void SetUp() => GpuRequirement.IgnoreUnlessFakeLightsDraw();

		/// <summary>
		/// World positions are 32-bit floats: 5 km from the origin one step is 0.5 mm, and every difference of two
		/// positions (camera to light, the ray origin in a light's space) loses those digits unless it is taken before
		/// anything else. The same camera and lights moved together far from the origin must give the picture they give
		/// at the origin, for spot lights (cone intersections: the terms that cancel) and point lights, with the camera
		/// outside and inside a light.
		/// <para>Tolerance: the summed absolute difference stays under 0.1% of the total glow. Measured 2026-12-02 (RTX
		/// 3060): 0.0014% (spot) and 0.0025% (point) 1.2 km out, 0.010% and 0.021% 7.7 km out, where positions are
		/// quantized to 0.5 mm, 1e-4 of the 4-8 unit ranges; five times the largest measured value.</para>
		/// <para>Guards large worlds: a shader that subtracts positions late or intersects in world space breaks up into
		/// noise or holes there, which no test near the origin can see.</para>
		/// </summary>
		[TestCase(true, false, TestName = "Render_FarFromTheWorldOrigin_MatchesTheSameSceneAtTheOrigin(spot)")]
		[TestCase(false, true, TestName = "Render_FarFromTheWorldOrigin_MatchesTheSameSceneAtTheOrigin(point)")]
		public void Render_FarFromTheWorldOrigin_MatchesTheSameSceneAtTheOrigin(bool spot, bool point)
		{
			LightContribution Render(Vector3 offset)
			{
				using var scene = new RenderScene(size: Size);
				AddSceneAt(scene, offset, spot, point);
				var glow = scene.RenderLightContribution();
				Assert.AreEqual(0, glow.BadPixelCount, $"At {offset}: NaN, infinite or negative pixels.");
				return glow;
			}

			var atOrigin = Render(Vector3.zero);
			Assert.Greater(PictureComparison.TotalGlow(atOrigin), 1.0, "The lights should glow.");

			foreach (var offset in new[] { new Vector3(512f, -256f, 1024f), new Vector3(4096f, -2048f, 6144f) })
			{
				var far = Render(offset);
				var difference = PictureComparison.RelativeDifference(atOrigin, far);
				TestContext.WriteLine($"FAR FROM ORIGIN {(spot ? "spot" : "point")} at {offset}: differs by {difference:P4} of the glow");
				Assert.Less(difference, 0.001, $"The picture at {offset} against the one at the origin.");
			}
		}

		/// <summary>
		/// Lights that emit nothing draw nothing and break nothing: zero intensity, a transparent color (alpha multiplies
		/// the intensity), black, and zero range, for both light types and both pools. Next to an ordinary light the
		/// picture is that light's alone, bit for bit; alone, the picture is black; no pixel is NaN (a zero range divides
		/// by zero in 1/range² unless the light is culled first) and no error is logged.
		/// <para>Guards a light switched off by animating its intensity or range to zero turning into NaN pixels (which
		/// bloom spreads over the screen) or still costing draws.</para>
		/// </summary>
		[TestCase(false)]
		[TestCase(true)]
		public void Render_LightsThatEmitNothing_DrawNothing(bool dynamic)
		{
			var kinds = new[] { "zero intensity", "transparent color", "black color", "zero range", "zero intensity around the camera" };

			// kind < 0: every kind.
			void AddDarkLights(RenderScene scene, int kind)
			{
				var position = new Vector3(0f, 0f, 5f);
				var rotation = Quaternion.LookRotation(Vector3.right);
				for (var i = 0; i < kinds.Length; i++)
				{
					if (kind >= 0 && kind != i)
						continue;

					var spot = RenderScene.DefaultTestLight();
					var point = RenderScene.DefaultTestPointLight();
					switch (i)
					{
						case 0: spot.Intensity = 0f; point.Intensity = 0f; break;
						case 1: spot.Color = new Color32(255, 255, 255, 0); point.Color = new Color32(255, 255, 255, 0); break;
						case 2: spot.Color = new Color32(0, 0, 0, 255); point.Color = new Color32(0, 0, 0, 255); break;
						case 3: spot.Range = 0f; point.Range = 0f; break;
						default: spot.Intensity = 0f; point.Intensity = 0f; break;
					}

					var at = i == 4 ? new Vector3(0.2f, 0f, 0.5f) : position;
					scene.AddLight(i == 4 ? new Vector3(0f, 0f, -1f) : position, i == 4 ? Quaternion.identity : rotation, spot);
					scene.AddPointLight(at, point);
				}
			}

			LightContribution Render(bool lit, int darkKind, out int visibleSpots, out int visiblePoints)
			{
				using var scene = new RenderScene(size: Size);
				scene.UseDynamicLights(dynamic);
				if (darkKind > -2)
					AddDarkLights(scene, darkKind);

				if (lit)
				{
					scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
					scene.AddPointLight(new Vector3(1.5f, 1f, 5f));
				}

				var spots = 0;
				var points = 0;
				var glow = scene.RenderLightContribution(() =>
				{
					spots = FulumaProfiling.LastVisibleSpotLights;
					points = FulumaProfiling.LastVisiblePointLights;
				});
				visibleSpots = spots;
				visiblePoints = points;
				return glow;
			}

			const int none = -2, all = -1;
			var darkOnly = Render(lit: false, all, out _, out _);
			Assert.AreEqual(0, darkOnly.BadPixelCount, "Dark lights alone: NaN, infinite or negative pixels.");
			Assert.AreEqual(0.0, PictureComparison.TotalGlow(darkOnly), "Dark lights alone: a black picture.");

			var litOnly = Render(lit: true, none, out _, out _);
			var together = Render(lit: true, all, out _, out _);
			Assert.AreEqual(0, together.BadPixelCount, "With dark lights around: NaN, infinite or negative pixels.");
			Assert.Greater(PictureComparison.TotalGlow(litOnly), 1.0);
			Assert.AreEqual(0.0, PictureComparison.AbsoluteDifference(litOnly, together), "Dark lights change no pixel of the others' glow.");
			LogAssert.NoUnexpectedReceived();

			// Each kind alone: culled, not drawn (every problem listed, not only the first).
			var problems = new System.Collections.Generic.List<string>();
			for (var kind = 0; kind < kinds.Length; kind++)
			{
				Render(lit: false, kind, out var spots, out var points);
				if (spots != 0)
					problems.Add($"a spot light with {kinds[kind]} is drawn ({spots} visible)");
				if (points != 0)
					problems.Add($"a point light with {kinds[kind]} is drawn ({points} visible)");
			}

			Assert.IsEmpty(problems, "Lights that emit nothing should be culled, not drawn:\n  " + string.Join("\n  ", problems));
		}

		/// <summary>
		/// A light whose position, rotation or range is NaN or infinite (a bad Transform, a division by zero in game
		/// code) must not put NaN or infinite pixels on the screen, where bloom and auto exposure spread them over the
		/// whole picture, and must not change the glow of the lights next to it. One broken light of each kind and type
		/// next to an ordinary spot and point light; every kind that leaves bad pixels is listed, and so is a light with
		/// a broken position, a NaN range or a NaN intensity that changes the picture at all (it has no place or
		/// brightness to draw with). An infinite range or intensity and a NaN rotation leave a light that may still
		/// shine (measured 2026-12-02: a spot light with a NaN rotation draws, adding 10% to the glow), so only their
		/// pixels are checked.
		/// <para>Guards one broken light blacking out (or whiting out) the frame: culling counts most such lights as
		/// visible (see <c>CullingNonFiniteTests</c>), so the shaders do run for them.</para>
		/// </summary>
		[Test]
		public void Render_NonFiniteLights_LeaveNoBadPixels()
		{
			var kinds = new[] { "NaN position", "infinite position", "NaN range", "infinite range", "NaN rotation", "NaN intensity", "infinite intensity" };

			LightContribution Render(int kind, bool spot)
			{
				using var scene = new RenderScene(size: Size);
				scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
				scene.AddPointLight(new Vector3(1.5f, 1f, 5f));
				if (kind < 0)
					return scene.RenderLightContribution();

				var position = new Vector3(0f, 0f, 5f);
				var rotation = Quaternion.LookRotation(Vector3.right);
				var spotData = RenderScene.DefaultTestLight();
				var pointData = RenderScene.DefaultTestPointLight();
				switch (kind)
				{
					case 0: position.x = float.NaN; break;
					case 1: position.y = float.PositiveInfinity; break;
					case 2: spotData.Range = float.NaN; pointData.Range = float.NaN; break;
					case 3: spotData.Range = float.PositiveInfinity; pointData.Range = float.PositiveInfinity; break;
					case 4: rotation = new Quaternion(float.NaN, 0f, 0f, 1f); break;
					case 5: spotData.Intensity = float.NaN; pointData.Intensity = float.NaN; break;
					default: spotData.Intensity = float.PositiveInfinity; pointData.Intensity = float.PositiveInfinity; break;
				}

				if (spot)
					scene.AddLight(position, rotation, spotData);
				else
					scene.AddPointLight(position, pointData);

				return scene.RenderLightContribution();
			}

			var clean = Render(-1, false);
			var cleanTotal = PictureComparison.TotalGlow(clean);
			Assert.Greater(cleanTotal, 1.0);
			Assert.AreEqual(0, clean.BadPixelCount);

			var problems = new System.Collections.Generic.List<string>();
			UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true; // a store may reject such a light with a message: not this test's subject
			try
			{
				foreach (var spot in new[] { true, false })
				for (var kind = 0; kind < kinds.Length; kind++)
				{
					if (spot == false && kind == 4)
						continue; // point lights have no rotation

					var name = $"a {(spot ? "spot" : "point")} light with {kinds[kind]}";
					try
					{
						var glow = Render(kind, spot);
						if (glow.BadPixelCount > 0)
							problems.Add($"{name}: {glow.BadPixelCount} NaN, infinite or negative pixels of {Size * Size}");
						else if (kind != 3 && kind != 4 && kind != 6 && PictureComparison.AbsoluteDifference(clean, glow) > 1e-3 * cleanTotal)
							problems.Add($"{name}: changes the other lights' picture by {PictureComparison.AbsoluteDifference(clean, glow) / cleanTotal:P2}");
					}
					catch (System.Exception exception) when (exception is not AssertionException)
					{
						problems.Add($"{name}: {exception.GetType().Name}: {exception.Message}");
					}
				}
			}
			finally
			{
				UnityEngine.TestTools.LogAssert.ignoreFailingMessages = false;
			}

			Assert.IsEmpty(problems, $"{problems.Count} kind(s) of broken light damage the picture:\n  " + string.Join("\n  ", problems));
		}

		/// <summary>
		/// A light with an enormous intensity (1e6, float.MaxValue, infinity: all clamped to the largest half, 65504) and
		/// a color with black channels must render without NaN or infinite pixels: red light stays red, its green and
		/// blue stay exactly 0, and the red glow is 65504 / 100 times that of the same light at intensity 100 (the
		/// target is a 16-bit float texture, so the comparison uses a dim color that keeps the brightest pixel finite).
		/// <para>Guards the 0 x infinity NaN an unclamped half intensity gave every black channel (finding 6 of the test
		/// review), which bloom then spreads over the frame.</para>
		/// </summary>
		[Test]
		public void Render_HugeIntensity_StaysFiniteAndKeepsBlackChannelsBlack([Values(1e6f, float.MaxValue, float.PositiveInfinity)] float intensity)
		{
			// Red 1/255, so 65504 x the glow still fits a half target.
			var color = new Color32(1, 0, 0, 255);

			(double red, double other, int bad) Render(float lightIntensity)
			{
				using var scene = new RenderScene(size: Size);
				var spot = RenderScene.DefaultTestLight();
				spot.Color = color;
				spot.Intensity = lightIntensity;
				scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right), spot);
				var point = RenderScene.DefaultTestPointLight();
				point.Color = color;
				point.Intensity = lightIntensity;
				scene.AddPointLight(new Vector3(1.5f, 1f, 5f), point);

				var glow = scene.RenderLightContribution();
				double red = 0, other = 0;
				for (var y = 0; y < Size; y++)
				for (var x = 0; x < Size; x++)
				{
					var pixel = glow.Pixel(x, y);
					red += pixel.r;
					other += System.Math.Abs(pixel.g) + System.Math.Abs(pixel.b);
				}

				return (red, other, glow.BadPixelCount);
			}

			var reference = Render(100f);
			var huge = Render(intensity);
			TestContext.WriteLine($"HUGE INTENSITY {intensity}: red glow {huge.red:G6} against {reference.red:G6} at intensity 100 " +
			                      $"(ratio {huge.red / reference.red:F2}, expected {65504.0 / 100.0:F2}); other channels {huge.other:G3}");
			Assert.AreEqual(0, reference.bad);
			Assert.Greater(reference.red, 0.0, "The reference lights should glow.");
			Assert.AreEqual(0, huge.bad, "NaN, infinite or negative pixels.");
			Assert.AreEqual(0.0, huge.other, "The black channels stay black.");
			// Half-float pixels: 11 bits of mantissa, so each pixel is exact to 5e-4; 1% leaves room for the sum.
			Assert.AreEqual(65504.0 / 100.0, huge.red / reference.red, 0.01 * 655.04, "The glow scales with the clamped intensity.");
		}

		/// <summary>
		/// URP renders at Render Scale times the target's size and upscales at the end, and a base camera may carry a stack
		/// of overlay cameras, each running the renderer's features again. With a render scale of 0.5 and an overlay camera
		/// on the stack, at full resolution and through the light buffer: no error is logged, no pixel is NaN, and the
		/// lights glow about as much as without either (the total, since the picture itself is half as sharp).
		/// <para>Tolerance on the total glow at render scale 0.5: 5%. Measured 2026-12-02 (RTX 3060): +0.31% at full
		/// resolution, -2.06% through a half-size light buffer (a quarter-size buffer of the 64-pixel target, where the
		/// lamps' bright cores fall between texels). The overlay camera changed nothing (0.00%).</para>
		/// <para>Guards a light buffer sized from the target instead of the scaled camera (stretched or cropped glow),
		/// an exception in a stacked camera's passes, and fake lights added once per stacked camera.</para>
		/// </summary>
		[TestCase(1f)]
		[TestCase(0.5f)]
		public void Render_RenderScaleAndCameraStack_KeepTheGlow(float lightBufferScale)
		{
			var pipeline = (UniversalRenderPipelineAsset)UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
			var previousRenderScale = pipeline.renderScale;
			GameObject overlayObject = null;

			try
			{
				using var scene = new RenderScene(size: Size);
				scene.UseLightBufferScale(lightBufferScale);
				scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
				scene.AddPointLight(new Vector3(1.5f, 1f, 5f));

				var plain = scene.RenderLightContribution();
				var plainTotal = PictureComparison.TotalGlow(plain);
				Assert.Greater(plainTotal, 1.0);

				// Half the render scale.
				pipeline.renderScale = 0.5f;
				var scaled = scene.RenderLightContribution();
				var scaledTotal = PictureComparison.TotalGlow(scaled);
				Assert.AreEqual(0, scaled.BadPixelCount, "Render scale 0.5: NaN, infinite or negative pixels.");
				pipeline.renderScale = previousRenderScale;

				// An overlay camera on the test camera's stack, drawing nothing of its own.
				Camera baseCamera = null;
				foreach (var camera in Resources.FindObjectsOfTypeAll<Camera>())
				{
					if (camera.name == "Fuluma Test Camera")
						baseCamera = camera;
				}

				Assert.IsNotNull(baseCamera, "The scene's camera.");
				overlayObject = new GameObject("Fuluma Test Overlay Camera") { hideFlags = HideFlags.HideAndDontSave };
				var overlay = overlayObject.AddComponent<Camera>();
				overlay.transform.SetPositionAndRotation(baseCamera.transform.position, baseCamera.transform.rotation);
				overlay.fieldOfView = baseCamera.fieldOfView;
				overlay.nearClipPlane = baseCamera.nearClipPlane;
				overlay.farClipPlane = baseCamera.farClipPlane;
				overlay.cullingMask = 0;
				overlay.enabled = false;
				overlayObject.AddComponent<UniversalAdditionalCameraData>().renderType = CameraRenderType.Overlay;
				var stack = baseCamera.GetUniversalAdditionalCameraData().cameraStack;
				stack.Add(overlay);

				var stacked = scene.RenderLightContribution();
				var stackedTotal = PictureComparison.TotalGlow(stacked);
				stack.Remove(overlay);
				Assert.AreEqual(0, stacked.BadPixelCount, "Camera stack: NaN, infinite or negative pixels.");

				TestContext.WriteLine($"SCALE AND STACK light buffer {lightBufferScale}: plain {plainTotal:F2}, render scale 0.5 {scaledTotal:F2} " +
				                      $"({scaledTotal / plainTotal:P2}), with an overlay camera {stackedTotal:F2} ({stackedTotal / plainTotal:P2})");
				Assert.AreEqual(1.0, scaledTotal / plainTotal, 0.05, "Render scale 0.5: the same total glow.");
				Assert.AreEqual(1.0, stackedTotal / plainTotal, 1e-3, "An overlay camera that sees no layer adds no glow of its own.");
				LogAssert.NoUnexpectedReceived();
			}
			finally
			{
				pipeline.renderScale = previousRenderScale;
				if (overlayObject != null)
					Object.DestroyImmediate(overlayObject);
			}
		}

		/// <summary>
		/// <see cref="FulumaProfiling"/>'s last-camera statistics are what users read to tune LODs: visible lights, lights
		/// per LOD and proxy triangles, for each light type. A scene with a known number of lights at each LOD distance
		/// (static and dynamic, one with the camera inside, one behind the camera) must report exactly those counts and
		/// the triangles they add up to; a camera that sees no light, and <c>ResetStatistics</c>, report zeros.
		/// <para>Guards statistics that count a pool twice, leave the inside lights out, pair a LOD with another LOD's
		/// triangle count, or keep the previous camera's numbers when nothing is drawn.</para>
		/// </summary>
		[Test]
		public void Statistics_ReportTheLightsLodsAndTrianglesOfTheLastCamera()
		{
			var spotDescriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			spotDescriptor.SetLods(new[]
			{
				new SpotLightProxyDescriptor(0.3f, 16, 12, 9, 7, 4),
				new SpotLightProxyDescriptor(0.02f, 8, 4),
				new SpotLightProxyDescriptor(0f, 3)
			});
			var pointDescriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
			pointDescriptor.SetLods(new[]
			{
				PointLightProxyDescriptor.Octahedron(0.3f, 3),
				PointLightProxyDescriptor.Octahedron(0.02f, 1),
				PointLightProxyDescriptor.Octahedron(0f, 0)
			});

			try
			{
				using var scene = new RenderScene(size: Size);
				scene.UseProxyDescriptor(spotDescriptor);
				scene.UsePointLightDescriptor(pointDescriptor);
				scene.UsePointLightLods(true);
				var previousSpotLods = scene.Feature.UseSpotLightLods;
				scene.Feature.UseSpotLightLods = true;

				try
				{
					// Screen size = bounding sphere diameter / (distance x 2 tan 30 deg); thresholds 0.3 and 0.02.
					var spot = RenderScene.DefaultTestLight();
					var right = Quaternion.LookRotation(Vector3.right);
					spot.Range = 4f;
					scene.AddLight(new Vector3(-3f, 0f, 6f), right, spot); // LOD 0 (at least 0.5)
					scene.AddLight(new Vector3(0f, 0f, -1f), Quaternion.LookRotation(Vector3.forward), spot); // camera inside: LOD 0
					spot.Range = 2f;
					scene.AddLight(new Vector3(0f, 2f, 30f), right, spot); // LOD 1 (0.06 to 0.12)
					scene.AddLight(new Vector3(3f, -2f, 30f), right, spot); // LOD 1
					scene.AddLight(new Vector3(-4f, -2f, 32f), right, spot); // LOD 1
					spot.Range = 0.5f;
					scene.AddLight(new Vector3(1f, 1f, 60f), right, spot); // LOD 2 (at most 0.015)
					spot.Range = 4f;
					scene.AddLight(new Vector3(0f, 0f, -30f), right, spot); // behind the camera

					var point = RenderScene.DefaultTestPointLight();
					point.Range = 2f;
					scene.AddPointLight(new Vector3(1f, 0f, 4f), point); // LOD 0 (0.87)
					scene.AddPointLight(new Vector3(0.3f, 0f, 0.5f), point); // camera inside: LOD 0
					point.Range = 1f;
					scene.AddPointLight(new Vector3(0f, 3f, 15f), point); // LOD 1 (0.115)
					scene.AddDynamicPointLight(new Vector3(-3f, 1f, 15f), point); // LOD 1, dynamic pool
					point.Range = 0.5f;
					scene.AddPointLight(new Vector3(2f, 2f, 60f), point); // LOD 2 (0.014)
					scene.AddPointLight(new Vector3(-2f, 2f, 60f), point); // LOD 2
					scene.AddDynamicPointLight(new Vector3(-2f, -3f, 60f), point); // LOD 2, dynamic pool
					point.Range = 2f;
					scene.AddPointLight(new Vector3(0f, 0f, -30f), point); // behind the camera

					var spotPerLod = new int[8];
					var pointPerLod = new int[8];
					int visibleSpots = -1, visiblePoints = -1;
					long spotTriangles = -1, pointTriangles = -1, expectedSpotTriangles = 0;

					scene.RenderLightContribution(() =>
					{
						visibleSpots = FulumaProfiling.LastVisibleSpotLights;
						visiblePoints = FulumaProfiling.LastVisiblePointLights;
						spotTriangles = FulumaProfiling.LastSpotLightTriangles;
						pointTriangles = FulumaProfiling.LastPointLightTriangles;
						FulumaProfiling.LastSpotLightsPerLod.CopyTo(spotPerLod);
						FulumaProfiling.LastPointLightsPerLod.CopyTo(pointPerLod);

						var mesh = scene.Feature.SpotLightRenderPass.ProxyMesh;
						expectedSpotTriangles = 2L * (mesh.GetIndexCount(0) / 3) + 3L * (mesh.GetIndexCount(1) / 3) + mesh.GetIndexCount(2) / 3;
					});

					Assert.AreEqual(6, visibleSpots, "Visible spot lights (the one behind the camera is culled).");
					CollectionAssert.AreEqual(new[] { 2, 3, 1, 0, 0, 0, 0, 0 }, spotPerLod, "Spot lights per LOD.");
					Assert.AreEqual(expectedSpotTriangles, spotTriangles, "Spot proxy triangles: lights x their LOD's submesh.");

					Assert.AreEqual(7, visiblePoints, "Visible point lights (the one behind the camera is culled).");
					CollectionAssert.AreEqual(new[] { 2, 2, 3, 0, 0, 0, 0, 0 }, pointPerLod, "Point lights per LOD.");
					// An octahedron of resolution r has 8 (r + 1)^2 triangles: 128, 32 and 8.
					Assert.AreEqual(2L * 128 + 2L * 32 + 3L * 8, pointTriangles, "Point proxy triangles.");

					// RenderLightContribution's second render had no lights: the last camera saw nothing.
					Assert.AreEqual(0, FulumaProfiling.LastVisibleSpotLights, "A camera without lights: no visible spot lights.");
					Assert.AreEqual(0, FulumaProfiling.LastVisiblePointLights, "A camera without lights: no visible point lights.");
					Assert.AreEqual(0L, FulumaProfiling.LastSpotLightTriangles);
					Assert.AreEqual(0L, FulumaProfiling.LastPointLightTriangles);
					foreach (var lights in FulumaProfiling.LastSpotLightsPerLod)
						Assert.AreEqual(0, lights, "Spot lights per LOD after a camera without lights.");
					foreach (var lights in FulumaProfiling.LastPointLightsPerLod)
						Assert.AreEqual(0, lights, "Point lights per LOD after a camera without lights.");

					// And the explicit reset, from non-zero values.
					FulumaProfiling.LastVisibleSpotLights = 5;
					FulumaProfiling.LastPointLightTriangles = 99;
					FulumaProfiling.SpotLightsPerLod[7] = 3;
					FulumaProfiling.PointLightsPerLod[0] = 2;
					FulumaProfiling.ResetStatistics();
					Assert.AreEqual(0, FulumaProfiling.LastVisibleSpotLights);
					Assert.AreEqual(0L, FulumaProfiling.LastPointLightTriangles);
					Assert.AreEqual(0, FulumaProfiling.LastSpotLightsPerLod[7]);
					Assert.AreEqual(0, FulumaProfiling.LastPointLightsPerLod[0]);
				}
				finally
				{
					scene.Feature.UseSpotLightLods = previousSpotLods;
				}
			}
			finally
			{
				Object.DestroyImmediate(spotDescriptor);
				Object.DestroyImmediate(pointDescriptor);
				FulumaProfiling.ResetStatistics();
			}
		}
	}
}

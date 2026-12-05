using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Buffers;
using Saesentsessis.Fuluma.Rendering.Culling;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.TestTools;
using static Saesentsessis.Fuluma.Tests.Editor.Utils.TestImages;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Spot light shader and render pass (proxy meshes: <see cref="ProxyMeshTests"/>). Needs a graphics device with compute and vertex-stage structured
	/// buffers (run without -nographics).
	/// </summary>
#if UNITY_6000_5_OR_NEWER
	// Immutable: the gallery's camera table.
	[NoAutoStaticsCleanup]
#endif
	public class FulumaSpotLightRenderPassTests
	{
		internal const int TimingSceneSize = 128;

		private const string ShaderName = "Hidden/Fuluma/Analytical/SpotLight";

		// ---------- Helpers ----------

		private const string ImageDirectoryVariable = "FULUMA_TEST_IMAGE_DIR";
		private const string BenchmarkVariable = "FULUMA_BENCHMARK";

		// ---------- Gallery (for eyes; only runs when FULUMA_TEST_IMAGE_DIR is set) ----------

		private static readonly (string name, Vector3 camera, Vector3 target, float fov, int light)[] GalleryViews =
		{
			("side", new Vector3(12f, 0f, 4f), new Vector3(0f, 0f, 4f), 60f, 0),
			("above-oblique", new Vector3(8f, 6f, -2f), new Vector3(0f, 0f, 4f), 60f, 0),
			("into-cap", new Vector3(0f, 0f, 14f), Vector3.zero, 60f, 0),
			("behind-apex", new Vector3(0f, 0f, -6f), new Vector3(0f, 0f, 4f), 60f, 0),
			("inside-forward", new Vector3(0f, 0f, 1f), new Vector3(0f, 0f, 8f), 60f, 0),
			("inside-back-at-apex", new Vector3(0f, 0f, 6f), Vector3.zero, 60f, 0),
			("inside-sideways", new Vector3(0f, 0f, 4f), new Vector3(8f, 0f, 4f), 60f, 0),
			("grazing-surface", new Vector3(1.2f, 0f, -0.8f), new Vector3(5.2f, 0f, 6.1f), 60f, 0),
			("far", new Vector3(40f, 12f, 4f), new Vector3(0f, 0f, 4f), 20f, 0),
			("onto-floor", new Vector3(9f, 3f, -3f), new Vector3(0f, 1f, 4f), 60f, 1),
			("wide-150", new Vector3(12f, 0f, 4f), new Vector3(0f, 0f, 4f), 60f, 2),
			("narrow-8", new Vector3(10f, 0f, 4f), new Vector3(0f, 0f, 4f), 60f, 3)
		};

		/// <summary>
		/// Renders twice with <paramref name="timing"/> (LargeOnly needs a culled frame first) and checks where the buffer
		/// was drawn.
		/// </summary>
		internal static LightContribution RenderWithTiming(RenderScene scene, LightBufferTiming timing, bool expectBeforeOpaques)
		{
			// The pass is read after rendering: changing the renderer's settings makes URP rebuild the renderer, which
			// recreates the feature's pass.
			scene.UseLightBufferTiming(timing);
			scene.RenderLightContribution();
			var beforeOpaques = false;
			var picture = scene.RenderLightContribution(
				() => beforeOpaques = scene.Feature.LightBufferPass.LastRecordedLightBufferBeforeOpaques);
			Assert.AreEqual(expectBeforeOpaques, beforeOpaques, $"{timing}: where the light buffer was drawn.");
			Assert.AreEqual(0, picture.BadPixelCount, "NaN, infinite or negative pixels.");
			return picture;
		}

		internal static void AssertSamePicture(LightContribution reference, LightContribution test, string label)
		{
			double energy = 0, difference = 0;
			for (var y = 0; y < TimingSceneSize; y++)
			for (var x = 0; x < TimingSceneSize; x++)
			{
				var a = Luminance(reference.Pixel(x, y));
				energy += a;
				difference += math.abs(a - Luminance(test.Pixel(x, y)));
			}

			var meanError = (float)(difference / energy);
			TestContext.WriteLine($"{label}: mean absolute difference {meanError:P2} of the mean glow");
			Assert.Greater(energy, 1.0, "The test scene should glow.");
			Assert.Less(meanError, 0.01f, $"{label}: the picture differs from the reference.");
		}

		internal static (Matrix4x4 placement, ClipBoxData box, ClipBoxRole role)[] ClipBoxSetup(string setup)
		{
			// The beam: apex (0, -2.5, 6), axis up, range 8; the camera at the origin looks along +z.
			static (Matrix4x4, ClipBoxData, ClipBoxRole) Box(Vector3 center, Vector3 size, ClipBoxRole role, float yaw = 0f)
				=> (Matrix4x4.TRS(center, Quaternion.Euler(0f, yaw, 10f), Vector3.one), new ClipBoxData { Size = size }, role);

			return setup switch
			{
				// A room ending at y ~ 0.5: no glow above its ceiling.
				"KeepLowerPart" => new[] { Box(new Vector3(0f, -1f, 6f), new Vector3(12f, 3f, 12f), ClipBoxRole.Keep) },
				// A slab cut out of the middle of the beam.
				"SubtractMiddle" => new[] { Box(new Vector3(0f, 1f, 6f), new Vector3(12f, 1.2f, 12f), ClipBoxRole.Subtract) },
				// Two keep boxes forming an L in the view plane.
				"LShapedRoom" => new[]
				{
					Box(new Vector3(1.5f, -1.5f, 6f), new Vector3(5f, 3f, 8f), ClipBoxRole.Keep),
					Box(new Vector3(-1.2f, 1f, 6f), new Vector3(2f, 8f, 8f), ClipBoxRole.Keep)
				},
				// A room with a pillar-like cut-out (rotated, so it splits view rays).
				"KeepMinusCutOut" => new[]
				{
					Box(new Vector3(0f, 0f, 6f), new Vector3(10f, 6f, 10f), ClipBoxRole.Keep),
					Box(new Vector3(0.3f, 0.5f, 6f), new Vector3(0.6f, 2f, 0.6f), ClipBoxRole.Subtract, yaw: 35f)
				},
				// The same, listed subtract first (the variant sorts the roles out).
				"CutOutThenKeep" => new[]
				{
					Box(new Vector3(0.3f, 0.5f, 6f), new Vector3(0.6f, 2f, 0.6f), ClipBoxRole.Subtract, yaw: 35f),
					Box(new Vector3(0f, 0f, 6f), new Vector3(10f, 6f, 10f), ClipBoxRole.Keep)
				},
				// A room with two pillars cut out (three boxes: the general variant).
				"RoomTwoPillars" => new[]
				{
					Box(new Vector3(0f, 0f, 6f), new Vector3(10f, 6f, 10f), ClipBoxRole.Keep),
					Box(new Vector3(-0.6f, 0.5f, 6f), new Vector3(0.5f, 2f, 0.5f), ClipBoxRole.Subtract, yaw: 35f),
					Box(new Vector3(0.7f, -0.3f, 5.5f), new Vector3(0.6f, 1.5f, 0.6f), ClipBoxRole.Subtract, yaw: -20f)
				},
				// Two subtract slabs across the beam: three pieces from two subtracts.
				"TwoCutOuts" => new[]
				{
					Box(new Vector3(0f, -0.5f, 6f), new Vector3(12f, 0.5f, 12f), ClipBoxRole.Subtract),
					Box(new Vector3(0f, 1.2f, 6f), new Vector3(12f, 0.6f, 12f), ClipBoxRole.Subtract)
				},
				// Two keep slabs with a gap between them along the view: two pieces from two keeps.
				"TwoRoomsApart" => new[]
				{
					Box(new Vector3(0f, 0f, 5.3f), new Vector3(12f, 12f, 0.8f), ClipBoxRole.Keep),
					Box(new Vector3(0f, 0f, 6.7f), new Vector3(12f, 12f, 0.8f), ClipBoxRole.Keep)
				},
				// A cut-out that no ray through the room reaches: the room alone.
				"CutOutOutsideRoom" => new[]
				{
					Box(new Vector3(0f, -1f, 6f), new Vector3(12f, 3f, 12f), ClipBoxRole.Keep),
					Box(new Vector3(0f, 4f, 6f), new Vector3(3f, 1f, 3f), ClipBoxRole.Subtract)
				},
				// Thin slabs across the view direction: rays through the beam cross three cuts (four pieces).
				"FourPiecesExact" => new[]
				{
					Box(new Vector3(0f, 0f, 6f), new Vector3(12f, 12f, 12f), ClipBoxRole.Keep),
					Box(new Vector3(0f, 0f, 5.2f), new Vector3(12f, 12f, 0.3f), ClipBoxRole.Subtract),
					Box(new Vector3(0f, 0f, 6f), new Vector3(12f, 12f, 0.3f), ClipBoxRole.Subtract),
					Box(new Vector3(0f, 0f, 6.8f), new Vector3(12f, 12f, 0.3f), ClipBoxRole.Subtract)
				},
				_ => throw new System.ArgumentException(setup)
			};
		}

		/// <summary>
		/// The check of <see cref="Shader_DepthInputAttachmentVariants_CompileOnEveryApi"/> for any of Fuluma's light shaders
		/// (they share the scene depth include, FulumaSceneDepth.hlsl).
		/// </summary>
		internal static void AssertDepthInputAttachmentVariantsCompile(Shader shader)
		{
			// Per graphics API: whether its variants read the input attachment (OpenGL Core never does: no device there reads
			// depth that way, and Core's fallback declaration doesn't compile on it).
			var targets = new List<(UnityEditor.Rendering.ShaderCompilerPlatform platform, BuildTarget target, string buffers, bool input)>
			{
				(UnityEditor.Rendering.ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64, "_FULUMA_STRUCTURED_BUFFERS", true),
				(UnityEditor.Rendering.ShaderCompilerPlatform.Vulkan, BuildTarget.Android, "_FULUMA_STRUCTURED_BUFFERS", true),
				(UnityEditor.Rendering.ShaderCompilerPlatform.GLES3x, BuildTarget.Android, "_FULUMA_CONSTANT_BUFFERS", true),
				(UnityEditor.Rendering.ShaderCompilerPlatform.GLES3x, BuildTarget.WebGL, "_FULUMA_CONSTANT_BUFFERS", true),
				(UnityEditor.Rendering.ShaderCompilerPlatform.Metal, BuildTarget.iOS, "_FULUMA_STRUCTURED_BUFFERS", true),
				(UnityEditor.Rendering.ShaderCompilerPlatform.OpenGLCore, BuildTarget.StandaloneLinux64, "_FULUMA_CONSTANT_BUFFERS", false)
			};

			// Not in 6000.3's enum.
			if (System.Enum.TryParse<UnityEditor.Rendering.ShaderCompilerPlatform>("D3D12", out var d3d12))
				targets.Add((d3d12, BuildTarget.StandaloneWindows64, "_FULUMA_STRUCTURED_BUFFERS", true));

			var framebufferInput = new System.Text.RegularExpressions.Regex("fbinput|fbfetch|subpass",
				System.Text.RegularExpressions.RegexOptions.IgnoreCase);
			var subShader = ShaderUtil.GetShaderData(shader).GetSubshader(0);
			var failures = new List<string>();
			var compiled = 0;

			for (var passIndex = 0; passIndex < subShader.PassCount; passIndex++)
			{
				var pass = subShader.GetPass(passIndex);
				foreach (var (platform, target, buffers, input) in targets)
				foreach (var depth in new[] { null, "_FULUMA_DEPTH_INPUT_ATTACHMENT", "_FULUMA_DEPTH_INPUT_ATTACHMENT_MSAA" })
				{
					var keywords = depth == null ? new[] { buffers } : new[] { buffers, depth };
					var what = $"{pass.Name} {platform} {target} {depth ?? "depth texture"}";

					byte[] fragment = null;
					foreach (var stage in new[] { UnityEditor.Rendering.ShaderType.Vertex, UnityEditor.Rendering.ShaderType.Fragment })
					{
						var info = pass.CompileVariant(stage, keywords, platform, target, forExternalTool: true);
						compiled++;
						if (info.Success == false)
							failures.Add($"{what} {stage}: {string.Join(" | ", info.Messages.Select(m => m.message))}");
						else if (stage == UnityEditor.Rendering.ShaderType.Fragment)
							fragment = info.ShaderData;
					}

					if (fragment == null)
						continue;

					// Before 6000.6 nothing binds an input attachment: every variant is the depth-texture path.
					var expectsInput = depth != null && input && FulumaSpotLightRenderPass.DepthInputAttachmentApiAvailable;
					var readsInput = ReadsFramebufferInput(pass, keywords, platform, target, fragment, framebufferInput);
					if (readsInput != expectsInput)
						failures.Add($"{what}: framebuffer input {(expectsInput ? "missing" : "present")} in the fragment code");
				}
			}

			TestContext.WriteLine($"{compiled} stage compilations over {targets.Count} graphics APIs.");
			Assert.IsEmpty(failures, string.Join("\n", failures));
		}

		private static RenderScene CreateTimingScene(float scale, LightBufferUpsample upsample, LightBufferLights lights,
			bool withWall = true)
		{
			var scene = new RenderScene(size: TimingSceneSize);
			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
			scene.AddLight(new Vector3(1f, -2.5f, 7f), Quaternion.LookRotation(new Vector3(0.2f, 1f, 0.1f)));
			if (withWall)
				scene.AddOccluder(new Vector3(-1.6f, 0f, 3f), new Vector3(3f, 8f, 0.2f));
			scene.UseLightBufferScale(scale);
			scene.UseLightBufferUpsample(upsample);
			scene.UseLightBufferLights(lights, 0.05f);
			return scene;
		}

		private static void RenderGallerySheet(string path, List<string> badViews)
		{
			const int tile = 192;
			const int columns = 4;
			var sheet = new ContactSheet(tile, columns, rows: (GalleryViews.Length + columns - 1) / columns);

			for (var v = 0; v < GalleryViews.Length; v++)
			{
				var (name, cameraPosition, target, fov, light) = GalleryViews[v];

				using var scene = new RenderScene(size: tile);
				scene.SetCamera(cameraPosition, target, fov);

				AddGalleryLight(scene, light);

				var glow = scene.RenderLightContribution();

				TestContext.WriteLine($"{v:00} {name}: max luminance {glow.MaxLuminance:F3}, bad pixels {glow.BadPixelCount}");
				if (glow.BadPixelCount > 0)
					badViews.Add(name);

				sheet.Place(v % columns, v / columns, glow.Tonemapped());
			}

			sheet.Save(path);
		}

		/// <param name="light">Light setup of a <see cref="GalleryViews"/> entry.</param>
		private static void AddGalleryLight(RenderScene scene, int light)
		{
			var data = RenderScene.DefaultTestLight();
			var forward = Quaternion.LookRotation(Vector3.forward);

			switch (light)
			{
				case 1: // pointing down onto a floor
					scene.AddLight(new Vector3(0f, 4f, 4f), Quaternion.LookRotation(Vector3.down), data);
					scene.AddOccluder(new Vector3(0f, -0.1f, 4f), new Vector3(30f, 0.2f, 30f));
					break;
				case 2: // wide
					data.InnerAngleDegrees = 120f;
					data.OuterAngleDegrees = 150f;
					scene.AddLight(Vector3.zero, forward, data);
					break;
				case 3: // narrow
					data.InnerAngleDegrees = 4f;
					data.OuterAngleDegrees = 8f;
					scene.AddLight(Vector3.zero, forward, data);
					break;
				default:
					scene.AddLight(Vector3.zero, forward, data);
					break;
			}
		}

		/// <summary>
		/// Glow <paramref name="test"/> adds where <paramref name="reference"/> has none (bleed), and its mean absolute
		/// difference from it, both as fractions of the reference's total glow.
		/// </summary>
		private static (float bleed, float meanError) CompareWithReference(LightContribution reference, LightContribution test, int size)
		{
			double total = 0, bleed = 0, difference = 0;

			for (var y = 0; y < size; y++)
			for (var x = 0; x < size; x++)
			{
				var expected = Luminance(reference.Pixel(x, y));
				var actual = Luminance(test.Pixel(x, y));

				total += expected;
				difference += math.abs(actual - expected);
				if (expected < 1e-4f)
					bleed += actual;
			}

			return ((float)(bleed / total), (float)(difference / total));
		}

		// ---------- LargeOnly light buffer ----------

		/// <summary>
		/// Near and wide: far above the default large-light screen size (0.15).
		/// </summary>
		private static void AddLargeTestLight(RenderScene scene)
			=> scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));

		/// <summary>
		/// Far and short: about 0.08 of the screen height, below the default large-light screen size. Brighter, so its
		/// share of the glow is large enough to check.
		/// </summary>
		private static void AddSmallTestLight(RenderScene scene)
		{
			var data = RenderScene.DefaultTestLight();
			data.Range = 2f;
			data.Intensity *= 20f;
			scene.AddLight(new Vector3(3f, 1f, 22f), Quaternion.LookRotation(new Vector3(-0.3f, 1f, 0.2f)), data);
		}

		private static void AssertMatches(LightContribution reference, LightContribution test, int size, float tolerance, string what)
		{
			var (_, meanError) = CompareWithReference(reference, test, size);
			TestContext.WriteLine($"{what}: mean absolute difference {meanError:P2} of the reference glow");
			Assert.AreEqual(0, test.BadPixelCount, $"{what}: NaN, infinite or negative pixels.");
			Assert.Less(meanError, tolerance, what);
		}

		// Renders one light and compares sampled pixels with the brute-force integral. Logs an "ACCURACY" line.
		/// <param name="orthographicSize">Above 0: an orthographic camera of that size (fieldOfView is ignored).</param>
		/// <param name="clipBoxes">Adds clip boxes to the scene and returns the light's references to them.</param>
		/// <param name="region">The light's region for the brute-force integral (default: everywhere).</param>
		private static void CompareWithBruteForce(float lx, float ly, float lz, float dx, float dy, float dz, float fieldOfView,
			float tolerance, SpotLightProxyArrayDescriptor descriptor = null, System.Action<FulumaSpotLightRenderPass> afterLitRender = null,
			float orthographicSize = 0f, System.Func<RenderScene, ClipBoxReference[]> clipBoxes = null,
			ClipRegion region = default, int clipBoxPieceLimit = FulumaSpotLightRenderPass.MinClipBoxPieces,
			bool forceGeneralClipVariant = false, float innerAngle = 30f, float outerAngle = 60f, bool wideConePrecision = false,
			LightModel model = default, float featureIntensity = 1f, float meanTolerance = float.PositiveInfinity,
			bool innerTable = true, GpuBufferType bufferType = GpuBufferType.Auto, LightProfile[] spotProfiles = null,
			ushort lightProfile = 0, float angularPower = 2f, LightModel? featureModel = null, bool profiledFastAsAccurate = false)
		{
			const int size = 48;
			using var scene = new RenderScene(size: size);
			if (bufferType != GpuBufferType.Auto)
				scene.UseGpuBufferType(bufferType);

			scene.UseWideConePrecision(wideConePrecision);
			scene.UseSpotLightLookupTable(innerTable);
			var feature = featureModel ?? model;
			scene.UseScattering(feature.Phase, feature.Anisotropy, feature.Falloff, feature.Glare);
			if (spotProfiles != null)
				scene.UseSpotLightProfiles(spotProfiles);

			scene.Feature.ProfiledFastAsAccurate = profiledFastAsAccurate;
			scene.Feature.LightIntensity = featureIntensity;

			if (orthographicSize > 0f)
				scene.SetOrthographicCamera(Vector3.zero, Vector3.forward, orthographicSize);
			else
				scene.SetCamera(Vector3.zero, Vector3.forward, fieldOfView);

			if (descriptor != null)
				scene.UseProxyDescriptor(descriptor);

			var lightPosition = new Vector3(lx, ly, lz);
			var lightDirection = new Vector3(dx, dy, dz).normalized;
			var data = RenderScene.DefaultTestLight();
			data.InnerAngleDegrees = innerAngle;
			data.OuterAngleDegrees = outerAngle;

			if (clipBoxes != null)
			{
				scene.UseClipBoxes(true, clipBoxPieceLimit);
				scene.AddLight(lightPosition, Quaternion.LookRotation(lightDirection), data, lightProfile, clipBoxes(scene));
			}
			else
			{
				scene.AddLight(lightPosition, Quaternion.LookRotation(lightDirection), data, lightProfile);
			}

			scene.Feature.ForceGeneralClipVariant = forceGeneralClipVariant;
			var glow = scene.RenderLightContribution(() =>
			{
				var pass = scene.Feature.SpotLightRenderPass;
				Assert.AreEqual(forceGeneralClipVariant, pass.ForceGeneralClipVariant, "The pass was rebuilt before drawing.");
				afterLitRender?.Invoke(pass);
			});
			var intensity = scene.Feature.LightIntensity;

			// The brute force of every compared pixel at once (Burst, in parallel).
			var rays = new List<Ray>();
			for (var y = 2; y < size; y += 5)
			for (var x = 2; x < size; x += 5)
				rays.Add(scene.PixelRay(x, y));

			var integrals = BruteForceGlow.Spot(rays, new BruteForceSpotLight(lightPosition, lightDirection, data, angularPower),
				model, region);

			var compared = 0;
			var worst = 0f;
			var errorSum = 0f;
			var rayIndex = 0;
			for (var y = 2; y < size; y += 5)
			for (var x = 2; x < size; x += 5)
			{
				var ray = rays[rayIndex];
				var expected = integrals[rayIndex++] * intensity;
				var rendered = glow.Pixel(x, y).g; // white light: every channel carries the same value

				// Too faint to compare relatively, but must stay faint (catches glow a clip box should have cut away).
				if (expected < 0.02f)
				{
					Assert.Less(rendered, 0.03f, $"Pixel ({x}, {y}): rendered {rendered:F4} where the brute force has {expected:F4}.");
					continue;
				}

				var error = math.abs(rendered / expected - 1f);
				if (error > worst)
					TestContext.WriteLine($"  new worst at ({x}, {y}): rendered {rendered:F5}, brute force {expected:F5}, ray {ray.direction}");
				worst = math.max(worst, error);
				errorSum += error;
				compared++;

				Assert.IsFalse(float.IsNaN(rendered) || float.IsInfinity(rendered), $"Pixel ({x}, {y}) is not finite.");
				Assert.Less(math.abs(rendered - expected), math.max(tolerance * expected, 0.0015f),
					$"Pixel ({x}, {y}): rendered {rendered:F4}, brute force {expected:F4}.");
			}

			TestContext.WriteLine($"Compared {compared} pixels, worst relative error {worst:P2}.");
			TestContext.WriteLine($"ACCURACY light ({lx}, {ly}, {lz}) fov {fieldOfView}: {compared} pixels, " +
			                      $"worst {worst:P1}, mean {(compared > 0 ? errorSum / compared : 0f):P1}");
			Assert.Greater(compared, 5, "Too few glowing pixels to compare.");
			Assert.Less(errorSum / compared, meanTolerance, "Mean relative error over the compared pixels.");
		}

		private static ClipBoxReference[] AddClipBoxes(RenderScene scene, (Matrix4x4 placement, ClipBoxData box, ClipBoxRole role)[] boxes)
		{
			var references = new ClipBoxReference[boxes.Length];
			for (var i = 0; i < boxes.Length; i++)
				references[i] = new ClipBoxReference(scene.AddClipBox(boxes[i].placement, boxes[i].box), boxes[i].role);
			return references;
		}

		/// <summary>
		/// Directory for saved pictures; ignores the test when <c>FULUMA_TEST_IMAGE_DIR</c> isn't set.
		/// </summary>
		private static string ImageDirectoryOrIgnore(string what)
		{
			var directory = System.Environment.GetEnvironmentVariable(ImageDirectoryVariable);
			if (string.IsNullOrEmpty(directory))
				Assert.Ignore($"Set {ImageDirectoryVariable} to render {what}.");

			return directory;
		}

		private static void IgnoreUnlessBenchmarking()
		{
			if (string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable(BenchmarkVariable)))
				Assert.Ignore($"Set {BenchmarkVariable}=1 to run the benchmark.");
		}

		/// <summary>
		/// Milliseconds per frame the lights add (with minus without), once per run, sorted.
		/// </summary>
		private static List<double> MeasureLightCost(RenderScene scene, int frames = 40, int runs = 5)
		{
			var samples = new List<double>(runs);

			for (var run = 0; run < runs; run++)
			{
				var empty = scene.TimeFrames(frames, withLights: false);
				var lit = scene.TimeFrames(frames, withLights: true);
				samples.Add(lit - empty);
			}

			samples.Sort();
			return samples;
		}

		private static int CountProxyMeshes()
			=> Resources.FindObjectsOfTypeAll<Mesh>().Count(m => m.name == SpotLightProxyMeshBuilder.MeshName);

		/// <summary>
		/// Whether a compiled fragment variant reads a framebuffer input. Vulkan and GLES 3 give no preprocessed code: Vulkan's
		/// SPIR-V is searched for a subpass image (OpTypeImage with Dim SubpassData, 6), GLES 3's and OpenGL Core's GLSL for
		/// Core's input name;
		/// the others' preprocessed code for any API's framebuffer-input form.
		/// </summary>
		private static bool ReadsFramebufferInput(ShaderData.Pass pass, string[] keywords, UnityEditor.Rendering.ShaderCompilerPlatform platform,
			BuildTarget target, byte[] fragment, System.Text.RegularExpressions.Regex framebufferInput)
		{
			if (platform == UnityEditor.Rendering.ShaderCompilerPlatform.Vulkan)
			{
				Assert.IsTrue(fragment.Length > 20 && System.BitConverter.ToUInt32(fragment, 0) == 0x07230203, "Plain SPIR-V.");
				for (var word = 5; word + 3 < fragment.Length / 4;)
				{
					var instruction = System.BitConverter.ToUInt32(fragment, word * 4);
					var opcode = instruction & 0xFFFF;
					if (opcode == 25 && System.BitConverter.ToUInt32(fragment, (word + 3) * 4) == 6)
						return true;

					word += (int)math.max(1u, instruction >> 16);
				}

				return false;
			}

			// GLSL (GLES 3, OpenGL Core: their preprocessing isn't available).
			if (platform is UnityEditor.Rendering.ShaderCompilerPlatform.GLES3x or UnityEditor.Rendering.ShaderCompilerPlatform.OpenGLCore)
				return framebufferInput.IsMatch(System.Text.Encoding.ASCII.GetString(fragment));

			var code = pass.PreprocessVariant(UnityEditor.Rendering.ShaderType.Fragment, keywords, platform, target, stripLineDirectives: true);
			Assert.IsTrue(code.Success && string.IsNullOrEmpty(code.PreprocessedCode) == false, $"{platform}: preprocessed code.");
			return framebufferInput.IsMatch(code.PreprocessedCode);
		}

		/// <summary>
		/// A light profile of the Model source with Henyey-Greenstein <paramref name="anisotropy"/>; a
		/// <see cref="SpotLightProfile"/> with the angular profile <c>x^angularPower</c> when that isn't 2 (many keys, so the
		/// curve follows the power closely), else a plain <see cref="LightProfile"/> (the default penumbra).
		/// </summary>
		private static LightProfile SpotProfile(float anisotropy, float angularPower = 2f,
			LightProfileSource source = LightProfileSource.Model)
		{
			LightProfile profile;
			if (angularPower == 2f)
			{
				profile = ScriptableObject.CreateInstance<LightProfile>();
			}
			else
			{
				var spot = ScriptableObject.CreateInstance<SpotLightProfile>();
				// The curve runs from the inner cone (0) to the outer cone (1): the falloff argument is 1 - its x.
				var curve = new AnimationCurve();
				for (var i = 0; i <= 64; i++)
				{
					var x = i / 64f;
					curve.AddKey(new Keyframe(x, math.pow(1f - x, angularPower)));
				}

				for (var i = 0; i < curve.length; i++)
					curve.SmoothTangents(i, 0f);

				spot.AngularProfile = curve;
				profile = spot;
			}

			profile.Source = source;
			profile.Anisotropy = anisotropy;

			// The Curve source reproduces the range-scaled window exactly, so the brute force applies unchanged.
			var radial = new AnimationCurve();
			for (var i = 0; i <= 64; i++)
			{
				var x = i / 64f;
				radial.AddKey(new Keyframe(x, (1f - x * x) * (1f - x * x)));
			}

			for (var i = 0; i < radial.length; i++)
				radial.SmoothTangents(i, 0f);

			profile.RadialProfile = radial;
			return profile;
		}

		/// <summary>
		/// Checks, after a render, that the light drew with the profiled variant of <paramref name="quality"/>.
		/// </summary>
		private static System.Action<FulumaSpotLightRenderPass> AssertDrewProfiled(LightQuality quality = LightQuality.Accurate,
			int clipClass = ClipClasses.NoBoxes)
		{
			return pass =>
			{
				Assert.IsTrue(pass.ProfilesDrawing, $"Profiled lights didn't draw: {pass.DescribeChordSlices()}");
				var material = pass.StaticMaterial(quality, clipClass, profiled: true);
				Assert.IsNotNull(material, "No profiled material drew.");
				Assert.IsTrue(material.IsKeywordEnabled("_FULUMA_SPOT_PROFILE"));
				Assert.AreEqual(quality == LightQuality.Fast && pass.ProfiledFastAsAccurate == false,
					material.IsKeywordEnabled("_FULUMA_ONE_SAMPLE"));
			};
		}

		/// <summary>
		/// The sum of the green channel over a light contribution (a white light's total glow).
		/// </summary>
		private static double Total(LightContribution glow)
		{
			var total = 0.0;
			for (var y = 0; y < glow.Size; y++)
			for (var x = 0; x < glow.Size; x++)
				total += glow.Pixel(x, y).g;

			return total;
		}

		/// <summary>
		/// A descriptor with the built-in LODs' bands and screen sizes, every LOD drawn with <paramref name="quality"/>.
		/// </summary>
		private static SpotLightProxyArrayDescriptor BuiltInLodsWith(LightQuality quality)
		{
			var descriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			descriptor.SetLods(new[]
			{
				new SpotLightProxyDescriptor(0.25f, quality, 16, 12, 9, 7, 4),
				new SpotLightProxyDescriptor(0.08f, quality, 12, 9, 7, 4),
				new SpotLightProxyDescriptor(0f, quality, 10, 7, 4)
			});
			return descriptor;
		}

		/// <summary>
		/// Fast (one sample per ray) against the brute-force integral, with every LOD Fast; checks that the Fast variant
		/// drew. Fast trades accuracy for speed, so the tolerances are its measured errors with some margin: per pixel and
		/// over the compared pixels (mean).
		/// </summary>
		private static void CompareFastWithBruteForce(float lx, float ly, float lz, float dx, float dy, float dz,
			float fieldOfView, float tolerance, float meanTolerance, SpotLightProxyArrayDescriptor descriptor = null,
			float orthographicSize = 0f, System.Func<RenderScene, ClipBoxReference[]> clipBoxes = null,
			ClipRegion region = default, bool forceGeneralClipVariant = false, float innerAngle = 30f,
			float outerAngle = 60f, bool wideConePrecision = false, LightModel model = default, float featureIntensity = 1f)
		{
			var ownDescriptor = descriptor == null;
			descriptor ??= BuiltInLodsWith(LightQuality.Fast);

			try
			{
				CompareWithBruteForce(lx, ly, lz, dx, dy, dz, fieldOfView, tolerance, descriptor,
					pass =>
					{
						Assert.AreEqual(LightQuality.Fast, pass.LodQuality(pass.LodCount - 1), "The test descriptor wasn't applied.");
						var anyFast = false;
						for (var clipClass = 0; clipClass < ClipClasses.Count; clipClass++)
						{
							var material = pass.StaticMaterial(LightQuality.Fast, clipClass);
							anyFast |= material != null && material.IsKeywordEnabled("_FULUMA_ONE_SAMPLE");
						}

						Assert.IsTrue(anyFast, "No Fast material drew.");
					},
					orthographicSize, clipBoxes, region, FulumaSpotLightRenderPass.MinClipBoxPieces, forceGeneralClipVariant,
					innerAngle, outerAngle, wideConePrecision, model, featureIntensity, meanTolerance);
			}
			finally
			{
				if (ownDescriptor)
					Object.DestroyImmediate(descriptor);
			}
		}

		private NativeLeakDetectionMode _previousLeakMode;
		private LightStore _store;
		private Shader _shader;

		[OneTimeSetUp]
		public void OneTimeSetUp()
		{
			_previousLeakMode = NativeLeakDetection.Mode;
			NativeLeakDetection.Mode = NativeLeakDetectionMode.EnabledWithStackTrace;
		}

		[OneTimeTearDown]
		public void OneTimeTearDown() => NativeLeakDetection.Mode = _previousLeakMode;

		[SetUp]
		public void SetUp()
		{
			GpuRequirement.IgnoreUnlessFakeLightsDraw();

			_store = ScriptableObject.CreateInstance<LightStore>();
			_shader = Shader.Find(ShaderName);
			Assert.IsNotNull(_shader, $"Shader '{ShaderName}' not found.");
		}

		[TearDown]
		public void TearDown()
		{
			if (_store != null)
				Object.DestroyImmediate(_store);
		}

		// ---------- Shader ----------

		/// <summary>
		/// The depth input attachment variants compile on every graphics API players can use, both stages of both passes,
		/// and their fragment code reads Fuluma's own input attachment declaration (any API's framebuffer-input form), while
		/// the depth-texture variant doesn't. Fuluma declares it itself since URP strips its own keywords' variants
		/// (FulumaSpotLightInput.hlsl).
		/// </summary>
		[Test]
		public void Shader_DepthInputAttachmentVariants_CompileOnEveryApi() => AssertDepthInputAttachmentVariantsCompile(_shader);

		[Test]
		public void Shader_AllVariantsCompile_WithoutErrors()
		{
			var shader = _shader;
			var material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };

			try
			{
				string[] depthSources = { null, "_FULUMA_DEPTH_INPUT_ATTACHMENT", "_FULUMA_DEPTH_INPUT_ATTACHMENT_MSAA" };

				ShaderUtil.ClearShaderMessages(shader);

				foreach (var depth in depthSources)
				foreach (var wideCones in new[] { false, true })
				{
					var keywords = new List<string>();
					if (depth != null)
						keywords.Add(depth);
					if (wideCones)
						keywords.Add("_FULUMA_WIDE_CONES");

					material.shaderKeywords = keywords.ToArray();

					for (var pass = 0; pass < material.passCount; pass++)
						ShaderUtil.CompilePass(material, pass, forceSync: true);
				}

				var errors = ShaderUtil.GetShaderMessages(shader)
					.Where(m => m.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error)
					.Select(m => $"{m.file}({m.line}): {m.message} {m.messageDetails}")
					.ToArray();

				Assert.IsEmpty(errors, string.Join("\n", errors));
				Assert.IsFalse(ShaderUtil.ShaderHasError(shader));
			}
			finally
			{
				Object.DestroyImmediate(material);
			}
		}

		// ---------- Pass lifetime ----------

		[Test]
		public void Feature_DrawsWithEveryLodOfItsDescriptor()
		{
			// Four LODs, one more than the built-in set, so the descriptor visibly wins over the fallback.
			var descriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			descriptor.SetLods(new[]
			{
				new SpotLightProxyDescriptor(0.3f, 16, 12, 9, 7, 4),
				new SpotLightProxyDescriptor(0.15f, 12, 9, 7, 4),
				new SpotLightProxyDescriptor(0.05f, 8, 4),
				new SpotLightProxyDescriptor(0f, 3)
			});

			try
			{
				using var scene = new RenderScene();
				scene.UseProxyDescriptor(descriptor);
				var pass = scene.Feature.SpotLightRenderPass;

				Assert.AreEqual(descriptor.LodCount, pass.LodCount);
				Assert.AreEqual(pass.LodCount, pass.ProxyMesh.subMeshCount);
			}
			finally
			{
				Object.DestroyImmediate(descriptor);
			}
		}

		[Test]
		public void Pass_WithoutShader_LogsAnError_AndDrawsNothing()
		{
			LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("need a spot light shader"));

			var pass = new FulumaSpotLightRenderPass(_store, null);
			Assert.IsFalse(pass.IsCreated);
			pass.Dispose();
		}

		[Test]
		public void Pass_WithInvalidDescriptor_LogsAnError_AndUsesTheBuiltInLods()
		{
			var descriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			descriptor.SetLods(new[] { new SpotLightProxyDescriptor(0f, 16, 2) }); // a band below 3 vertices
			LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("proxy descriptor is invalid"));

			var pass = new FulumaSpotLightRenderPass(_store, _shader, proxyDescriptor: descriptor);
			try
			{
				Assert.IsTrue(pass.IsCreated);
				Assert.AreEqual(3, pass.LodCount, "The built-in set has three LODs.");
			}
			finally
			{
				pass.Dispose();
				Object.DestroyImmediate(descriptor);
			}
		}

		[Test]
		public void Feature_Create_BringsInvalidSettingsBackIntoRange()
		{
			var feature = ScriptableObject.CreateInstance<FulumaRenderFeature>();
			try
			{
				var serialized = new SerializedObject(feature);
				serialized.FindProperty("lightIntensity").floatValue = float.NaN;
				serialized.FindProperty("nearPlaneFadeDistance").floatValue = -1f;
				serialized.FindProperty("dynamicBufferCount").intValue = 9;
				serialized.FindProperty("gpuBufferType").intValue = 7;
				serialized.FindProperty("maxSpotLights").intValue = -5;
				serialized.FindProperty("clipBoxPieceLimit").intValue = 1;
				serialized.FindProperty("lightBufferScale").floatValue = float.PositiveInfinity;
				serialized.FindProperty("largeLightScreenSize").floatValue = 7f;
				serialized.FindProperty("lightBufferLights").intValue = 5;
				serialized.FindProperty("lightBufferTiming").intValue = -1;
				serialized.FindProperty("fidelityFeatures").intValue = 1 << 30 | (int)FidelityFeatures.ClipBoxes;
				serialized.ApplyModifiedPropertiesWithoutUndo();

				feature.Create();

				Assert.AreEqual(1f, feature.LightIntensity);
				Assert.AreEqual(0.001f, feature.NearPlaneFadeDistance);
				Assert.AreEqual(LightGpuMirror.MaximumRingLength, feature.DynamicBufferCount);
				Assert.AreEqual(GpuBufferType.Auto, feature.GpuBufferType);
				Assert.AreEqual(1, feature.MaxSpotLights);
				Assert.AreEqual(FulumaSpotLightRenderPass.MinClipBoxPieces, feature.ClipBoxPieceLimit);
				Assert.AreEqual(LightBufferScaling.Full, feature.LightBufferScale);
				Assert.AreEqual(1f, feature.LargeLightScreenSize);
				Assert.AreEqual(LightBufferLights.All, feature.LightBufferLights);
				Assert.AreEqual(LightBufferTiming.Auto, feature.LightBufferTiming);
				Assert.AreEqual(FidelityFeatures.ClipBoxes, feature.FidelityFeatures);
			}
			finally
			{
				feature.Dispose();
				Object.DestroyImmediate(feature);
			}
		}

		[Test]
		public void Pass_CreateAndDispose_LeavesNothingBehind()
		{
			var meshes = CountProxyMeshes();
			var materials = CountMaterials();
			var mirrors = LightGpuMirror.MirrorCount;

			for (var i = 0; i < 20; i++)
			{
				var pass = new FulumaSpotLightRenderPass(_store, _shader);
				Assert.AreEqual(mirrors + 1, LightGpuMirror.MirrorCount);
				Assert.IsNotNull(pass.ProxyMesh);
				pass.Dispose();
			}

			Assert.AreEqual(meshes, CountProxyMeshes());
			Assert.AreEqual(materials, CountMaterials());
			Assert.AreEqual(mirrors, LightGpuMirror.MirrorCount);
		}

		[Test]
		public void Pass_WithoutLodsAndDownsampled_DrawsLod0_AndLeavesNothingBehind()
		{
			var lightBufferShader = Shader.Find(DownsampledLightBuffer.ShaderName);
			Assert.IsNotNull(lightBufferShader, $"Shader '{DownsampledLightBuffer.ShaderName}' not found.");

			int CountLightBufferMaterials() => Resources.FindObjectsOfTypeAll<Material>().Count(m => m.shader == lightBufferShader);
			var meshes = CountProxyMeshes();
			var materials = CountMaterials() + CountLightBufferMaterials();

			var lightBuffer = FulumaLightBufferPass.TryCreate(lightBufferShader, 0.125f, LightBufferUpsample.Bilinear,
				LightBufferLights.All, LightBufferScaling.DefaultLargeLightScreenSize, useSceneDepth: true);
			var pass = new FulumaSpotLightRenderPass(_store, _shader, useLods: false, lightBuffer: lightBuffer);
			Assert.AreEqual(LightBufferUpsample.Bilinear, lightBuffer.Upsample);
			Assert.AreEqual(1, pass.LodCount);
			Assert.AreEqual(3, pass.ProxyMesh.subMeshCount, "The built-in set's three LODs are built either way (SetLods).");
			Assert.AreEqual(0.125f, lightBuffer.Scale);
			Assert.IsFalse(pass.UsesDepthInputAttachment, "The downsampled buffer reads its own low-resolution depth.");
			pass.Dispose();
			lightBuffer.Dispose();

			Assert.AreEqual(meshes, CountProxyMeshes());
			Assert.AreEqual(materials, CountMaterials() + CountLightBufferMaterials());
		}

		[Test]
		public void Pass_Downsampled_RequestsUrpDepthCopyOnlyWithMsaa()
		{
			// Single-sampled, the light buffer reads the camera's depth attachment itself: no _CameraDepthTexture copy
			// (on a Mali-G52 that copy was a whole-screen pass plus ~6 MB of extra reads per frame).
			var lightBuffer = FulumaLightBufferPass.TryCreate(null, 0.25f, LightBufferUpsample.DepthAware,
				LightBufferLights.All, LightBufferScaling.DefaultLargeLightScreenSize, useSceneDepth: true);
			var pass = new FulumaSpotLightRenderPass(_store, _shader, useLods: false, lightBuffer: lightBuffer);
			try
			{
				// Every light goes through the buffer: the light pass reads no scene depth at full resolution.
				Assert.AreEqual(ScriptableRenderPassInput.None, pass.input & ScriptableRenderPassInput.Depth);

				if (pass.UsesCompatibilityPath)
				{
					// The Compatibility path can sample the depth attachment only where URP certainly renders into an
					// intermediate depth texture; otherwise it reads URP's depth texture.
					lightBuffer.ConfigureDepthSource(1, intermediateDepth: false);
					Assert.AreEqual(ScriptableRenderPassInput.Depth, lightBuffer.input & ScriptableRenderPassInput.Depth);
				}

				lightBuffer.ConfigureDepthSource(1, intermediateDepth: true);
				Assert.AreEqual(ScriptableRenderPassInput.None, lightBuffer.input & ScriptableRenderPassInput.Depth);
#if UNITY_6000_0_OR_NEWER
				Assert.IsTrue(lightBuffer.requiresIntermediateTexture);
#endif

				// MSAA: the buffer's passes read single samples, so they need URP's resolved copy.
				lightBuffer.ConfigureDepthSource(4, intermediateDepth: true);
				Assert.AreEqual(ScriptableRenderPassInput.Depth, lightBuffer.input & ScriptableRenderPassInput.Depth);
			}
			finally
			{
				pass.Dispose();
				lightBuffer.Dispose();
			}
		}

		[TestCase(0.25f, LightBufferUpsample.DepthAware, LightBufferLights.All)]
		[TestCase(0.25f, LightBufferUpsample.Bilinear, LightBufferLights.All)]
		[TestCase(0.5f, LightBufferUpsample.DepthAware, LightBufferLights.LargeOnly)]
		public void Render_LightBufferBeforeOpaques_MatchesTheBufferAfterOpaques(float scale, LightBufferUpsample upsample,
			LightBufferLights lights)
		{
			// The same buffer, made from the depth prepass instead of the opaques' depth: the same picture.
			using var scene = CreateTimingScene(scale, upsample, lights);
			var after = RenderWithTiming(scene, LightBufferTiming.AfterOpaques, false);
			var before = RenderWithTiming(scene, LightBufferTiming.BeforeOpaques, true);
			AssertSamePicture(after, before, $"BEFORE OPAQUES {scale} {upsample} {lights}");
		}

		/// <summary>
		/// The light buffer shader's second SubShader (shader model 3.5, for OpenGL ES 3.0: loads instead of gathers),
		/// picked on this GPU by lowering the shader's LOD limit, draws the same picture as the first: the same texels, in
		/// the same order. Scales: 0.5 and 0.2 gather in the downsample (one and several gathers per pixel), 0.75 loads in
		/// both SubShaders; the wall's edge sends the depth-aware composite down its weighted path.
		/// </summary>
		[Test]
		public void Render_LightBufferWithoutGathers_MatchesTheGatherSubShader([Values(0.5f, 0.2f, 0.75f)] float scale,
			[Values(LightBufferUpsample.DepthAware, LightBufferUpsample.Bilinear)] LightBufferUpsample upsample)
		{
			const int loadsLod = 100;

			using var scene = CreateTimingScene(scale, upsample, LightBufferLights.All);
			var shader = Shader.Find(DownsampledLightBuffer.ShaderName);
			Assert.AreEqual(2, ShaderUtil.GetShaderData(shader).SubshaderCount, "A gather SubShader and a load SubShader.");

			var gathers = RenderWithTiming(scene, LightBufferTiming.AfterOpaques, false);
			LightContribution loads;
			var previousLod = shader.maximumLOD;
			try
			{
				shader.maximumLOD = loadsLod;
				loads = RenderWithTiming(scene, LightBufferTiming.AfterOpaques, false);
			}
			finally
			{
				shader.maximumLOD = previousLod;
			}

			var worst = 0f;
			for (var y = 0; y < TimingSceneSize; y++)
			for (var x = 0; x < TimingSceneSize; x++)
			{
				var a = gathers.Pixel(x, y);
				var b = loads.Pixel(x, y);
				worst = math.max(worst, math.max(math.abs(a.r - b.r), math.max(math.abs(a.g - b.g), math.abs(a.b - b.b))));
			}

			Assert.Greater(gathers.MaxLuminance, 0f, "The test scene should glow.");
			Assert.LessOrEqual(worst, 1e-4f, $"Loads should read what gathers read ({scale}, {upsample}).");
		}

		/// <summary>
		/// The glow in the camera color's format (what a device without float render targets gets) instead of the packed
		/// float format: the same picture, give or take the format's precision.
		/// </summary>
		[Test]
		public void Render_LightBufferInTheCameraFormat_MatchesTheFloatBuffer(
			[Values(LightBufferUpsample.DepthAware, LightBufferUpsample.Bilinear)] LightBufferUpsample upsample)
		{
			using var scene = CreateTimingScene(0.5f, upsample, LightBufferLights.All);
			var floatBuffer = RenderWithTiming(scene, LightBufferTiming.AfterOpaques, false);

			scene.Feature.LightBufferPass.LightBuffer.UseCameraFormat = true;
			var cameraFormat = RenderWithTiming(scene, LightBufferTiming.AfterOpaques, false);
			Assert.IsTrue(scene.Feature.LightBufferPass.LightBuffer.UseCameraFormat, "The same pass drew both.");

			AssertSamePicture(floatBuffer, cameraFormat, $"CAMERA FORMAT {upsample}");
		}

		[TestCase(true, CopyDepthMode.ForcePrepass, DepthPrimingMode.Disabled, TestName = "Render_LightBufferTimingAuto_UsesTheForcedPrepass")]
		[TestCase(false, CopyDepthMode.AfterTransparents, DepthPrimingMode.Forced, TestName = "Render_LightBufferTimingAuto_UsesThePrimedDepth")]
		[TestCase(true, CopyDepthMode.ForcePrepass, DepthPrimingMode.Forced, TestName = "Render_LightBufferTimingAuto_UsesThePrimedDepth_WithForcedPrepass")]
		public void Render_LightBufferTimingAuto_UsesAPrepassTheRendererMakesAnyway(bool depthTexture, CopyDepthMode copyDepthMode,
			DepthPrimingMode depthPrimingMode)
		{
			using var scene = CreateTimingScene(0.25f, LightBufferUpsample.DepthAware, LightBufferLights.All);
			var after = RenderWithTiming(scene, LightBufferTiming.AfterOpaques, false);

			scene.UseDepthPrepassSettings(depthTexture, copyDepthMode, depthPrimingMode);

#if PLATFORM_WEBGL
			// URP never primes depth for the web (WebGL build targets, Editor included): only a forced prepass gives Auto
			// one to draw from.
			var prepass = copyDepthMode == CopyDepthMode.ForcePrepass;
#else
			var prepass = true;
#endif
			// Deferred renderers never get the buffer before the opaques: Auto draws after them there (by design).
			var auto = RenderWithTiming(scene, LightBufferTiming.Auto, expectBeforeOpaques: prepass && scene.RendersDeferred == false);
			AssertSamePicture(after, auto, $"AUTO {copyDepthMode} {depthPrimingMode}");
		}

		[TestCase(false, CopyDepthMode.AfterTransparents)]
		[TestCase(true, CopyDepthMode.AfterTransparents)]
		[TestCase(true, CopyDepthMode.AfterOpaques)]
		public void Render_LightBufferTimingAuto_DrawsAfterOpaques_WithoutAPrepass(bool depthTexture, CopyDepthMode copyDepthMode)
		{
			using var scene = CreateTimingScene(0.25f, LightBufferUpsample.DepthAware, LightBufferLights.All);
			scene.UseDepthPrepassSettings(depthTexture, copyDepthMode, DepthPrimingMode.Disabled);
			RenderWithTiming(scene, LightBufferTiming.Auto, false);
		}

		[Test]
		public void Render_RightAfterTheRendererIsRebuilt_StillDrawsTheLights()
		{
			// Changing renderer settings makes URP rebuild the renderer mid-frame, which recreates the feature's pass. The
			// new pass has to keep the store's GPU mirror (and this frame's upload): a fresh one drew nothing for a frame.
			using var scene = CreateTimingScene(1f, LightBufferUpsample.DepthAware, LightBufferLights.All);
			var reference = scene.RenderLightContribution();
			var passBefore = scene.Feature.SpotLightRenderPass;

			scene.UseDepthPrepassSettings(false, CopyDepthMode.AfterOpaques, DepthPrimingMode.Disabled);
			var firstFrame = scene.RenderLightContribution();

			Assert.AreNotSame(passBefore, scene.Feature.SpotLightRenderPass, "The renderer should have been rebuilt.");
			AssertSamePicture(reference, firstFrame, "REBUILD");
		}

		[TestCase(1f)]
		[TestCase(0.25f)]
		[TestCase(0.5f, LightBufferLights.LargeOnly)]
		public void Render_WithoutSceneDepth_IgnoresOccluders(float scale, LightBufferLights lights = LightBufferLights.All)
		{
			// The same lights with and without a wall in front of them: with scene depth the wall hides glow, without it the
			// picture is the same as without the wall.
			LightContribution Render(bool useSceneDepth, bool withWall)
			{
				using var scene = CreateTimingScene(scale, LightBufferUpsample.DepthAware, lights, withWall);
				scene.UseSceneDepth(useSceneDepth);
				scene.RenderLightContribution();
				var picture = scene.RenderLightContribution();
				Assert.AreEqual(0, picture.BadPixelCount, "NaN, infinite or negative pixels.");
				return picture;
			}

			var noWall = Render(false, false);
			AssertSamePicture(noWall, Render(false, true), $"NO SCENE DEPTH {scale} {lights}");

			var occluded = Render(true, true);
			double total = 0, hidden = 0;
			for (var y = 0; y < TimingSceneSize; y++)
			for (var x = 0; x < TimingSceneSize; x++)
			{
				var free = Luminance(noWall.Pixel(x, y));
				total += free;
				hidden += math.max(0f, free - Luminance(occluded.Pixel(x, y)));
			}

			Assert.Greater(hidden / total, 0.05, "With scene depth the wall should hide part of the glow.");
		}

		[Test]
		public void Pass_WithoutSceneDepth_AsksUrpForNoDepth_AndUpscalesBilinearly()
		{
			var lightBuffer = FulumaLightBufferPass.TryCreate(null, 0.25f, LightBufferUpsample.DepthAware,
				LightBufferLights.All, LightBufferScaling.DefaultLargeLightScreenSize, useSceneDepth: false);
			var pass = new FulumaSpotLightRenderPass(_store, _shader, useLods: false, lightBuffer: lightBuffer,
				useSceneDepth: false);
			try
			{
				Assert.IsFalse(pass.UsesSceneDepth);
				Assert.IsFalse(pass.UsesDepthInputAttachment);
				Assert.AreEqual(LightBufferUpsample.Bilinear, lightBuffer.Upsample, "Depth-aware upscaling needs scene depth.");

				lightBuffer.ConfigureDepthSource(4, intermediateDepth: false);
				Assert.AreEqual(ScriptableRenderPassInput.None, lightBuffer.input & ScriptableRenderPassInput.Depth);
				Assert.AreEqual(ScriptableRenderPassInput.None, pass.input & ScriptableRenderPassInput.Depth);

				lightBuffer.Timing = LightBufferTiming.BeforeOpaques;
				Assert.IsNull(lightBuffer.BeforeOpaquesPass, "Without depth there is no prepass to draw from.");
			}
			finally
			{
				pass.Dispose();
				lightBuffer.Dispose();
			}
		}

		[Test]
		public void LightBufferTiming_NeedsABuffer_AndOnlyBeforeOpaquesRequestsThePrepass()
		{
			Assert.IsNull(FulumaLightBufferPass.TryCreate(null, LightBufferScaling.Full, LightBufferUpsample.DepthAware,
				LightBufferLights.All, LightBufferScaling.DefaultLargeLightScreenSize, useSceneDepth: true),
				"At full resolution there is no buffer, so nothing to draw early.");

			var buffered = FulumaLightBufferPass.TryCreate(null, 0.25f, LightBufferUpsample.DepthAware, LightBufferLights.All,
				LightBufferScaling.DefaultLargeLightScreenSize, useSceneDepth: true);
			try
			{
				buffered.Timing = LightBufferTiming.AfterOpaques;
				Assert.IsNull(buffered.BeforeOpaquesPass);

				// Auto only uses a prepass URP renders anyway: it asks for nothing.
				buffered.Timing = LightBufferTiming.Auto;
				var early = buffered.BeforeOpaquesPass;
				Assert.IsNotNull(early);
				Assert.Less((int)early.renderPassEvent, (int)RenderPassEvent.AfterRenderingOpaques);
				Assert.AreEqual(ScriptableRenderPassInput.None, early.input);

				// Asking for the depth texture before the opaques is what makes URP render a depth prepass.
				buffered.Timing = LightBufferTiming.BeforeOpaques;
				Assert.AreSame(early, buffered.BeforeOpaquesPass);
				Assert.AreEqual(ScriptableRenderPassInput.Depth, early.input & ScriptableRenderPassInput.Depth);
			}
			finally
			{
				buffered.Dispose();
			}
		}

		// ---------- Clip boxes ----------

		/// <summary>
		/// A beam rising in front of the camera (seen from the side), limited by boxes; compared with the brute-force
		/// integral over the same region.
		/// </summary>
		[TestCase("KeepLowerPart")]
		[TestCase("SubtractMiddle")]
		[TestCase("LShapedRoom")]
		[TestCase("KeepMinusCutOut")]
		[TestCase("CutOutThenKeep")]
		[TestCase("CutOutOutsideRoom")]
		[TestCase("TwoRoomsApart")]
		[TestCase("TwoCutOuts")]
		[TestCase("RoomTwoPillars")]
		[TestCase("FourPiecesExact", 5)]
		public void Render_ClipBoxes_MatchBruteForceIntegral(string setup, int pieceLimit = FulumaSpotLightRenderPass.MinClipBoxPieces)
		{
			var boxes = ClipBoxSetup(setup);

			CompareWithBruteForce(0f, -2.5f, 6f, 0f, 1f, 0f, 60f, tolerance: 0.08f,
				clipBoxes: scene =>
				{
					var references = new ClipBoxReference[boxes.Length];
					for (var i = 0; i < boxes.Length; i++)
						references[i] = new ClipBoxReference(scene.AddClipBox(boxes[i].placement, boxes[i].box), boxes[i].role);
					return references;
				},
				region: ClipRegion.From(boxes),
				clipBoxPieceLimit: pieceLimit);
		}

		/// <summary>
		/// Clipped lights seen by an orthographic camera: the one- and two-box variants take the box-space ray origin from
		/// the vertex stage's interpolated term there (the rays are parallel and start on the camera plane).
		/// </summary>
		[TestCase("KeepLowerPart")]
		[TestCase("SubtractMiddle")]
		[TestCase("KeepMinusCutOut")]
		[TestCase("LShapedRoom")]
		[TestCase("TwoRoomsApart")]
		[TestCase("TwoCutOuts")]
		[TestCase("RoomTwoPillars")]
		public void Render_ClipBoxesOrthographic_MatchBruteForceIntegral(string setup)
		{
			var boxes = ClipBoxSetup(setup);

			CompareWithBruteForce(0f, -2.5f, 6f, 0f, 1f, 0f, 60f, tolerance: 0.08f, orthographicSize: 4f,
				clipBoxes: scene =>
				{
					var references = new ClipBoxReference[boxes.Length];
					for (var i = 0; i < boxes.Length; i++)
						references[i] = new ClipBoxReference(scene.AddClipBox(boxes[i].placement, boxes[i].box), boxes[i].role);
					return references;
				},
				region: ClipRegion.From(boxes));
		}

		/// <summary>
		/// The general clip box variant (the fallback when culling didn't sort lights by clip class) on lights with one box
		/// or none.
		/// </summary>
		[TestCase("KeepLowerPart")]
		[TestCase("SubtractMiddle")]
		[TestCase("KeepMinusCutOut")]
		[TestCase("TwoCutOuts")]
		[TestCase("None")]
		public void Render_GeneralClipVariant_MatchesBruteForceIntegral(string setup)
		{
			var boxes = setup == "None" ? System.Array.Empty<(Matrix4x4, ClipBoxData, ClipBoxRole)>() : ClipBoxSetup(setup);

			CompareWithBruteForce(0f, -2.5f, 6f, 0f, 1f, 0f, 60f, tolerance: 0.08f,
				clipBoxes: scene =>
				{
					// Without boxes the store needs one anyway, or the clip box variants aren't used at all.
					if (boxes.Length == 0)
						scene.AddClipBox(Matrix4x4.TRS(new Vector3(50f, 0f, 0f), Quaternion.identity, Vector3.one), ClipBoxData.Default);

					var references = new ClipBoxReference[boxes.Length];
					for (var i = 0; i < boxes.Length; i++)
						references[i] = new ClipBoxReference(scene.AddClipBox(boxes[i].Item1, boxes[i].Item2), boxes[i].Item3);
					return references;
				},
				region: ClipRegion.From(boxes),
				afterLitRender: pass => Assert.IsTrue(pass.LastRecordedClipBoxes),
				forceGeneralClipVariant: true);
		}

		/// <summary>
		/// Lights of every clip class in one scene, in both pools: drawn per class (each with its own variant), they look
		/// the same as when all of them go through the general variant.
		/// </summary>
		[Test]
		public void Render_ClipClasses_DrawLikeTheGeneralVariant()
		{
			LightContribution Render(bool forceGeneral)
			{
				using var scene = new RenderScene(size: 48);
				scene.SetCamera(Vector3.zero, Vector3.forward, 70f);
				scene.UseClipBoxes(true, FulumaSpotLightRenderPass.MaxClipBoxPieces);

				var room = scene.AddClipBox(Matrix4x4.TRS(new Vector3(0f, -1f, 6f), Quaternion.Euler(0f, 20f, 10f), Vector3.one),
					new ClipBoxData { Size = new Vector3(6f, 3f, 6f) });
				var pillar = scene.AddClipBox(Matrix4x4.TRS(new Vector3(0.4f, 0f, 6f), Quaternion.Euler(0f, 35f, 0f), Vector3.one),
					new ClipBoxData { Size = new Vector3(0.6f, 6f, 0.6f) });
				var shelf = scene.AddClipBox(Matrix4x4.TRS(new Vector3(-0.5f, 0.8f, 6.5f), Quaternion.Euler(0f, 0f, 15f), Vector3.one),
					new ClipBoxData { Size = new Vector3(3f, 0.4f, 3f) });

				var data = RenderScene.DefaultTestLight();
				data.InnerAngleDegrees = 30f;
				data.OuterAngleDegrees = 60f;
				var up = Quaternion.LookRotation(Vector3.up);
				scene.AddLight(new Vector3(-2f, -2.5f, 7f), up, data);
				scene.AddLight(new Vector3(0f, -2.5f, 6f), up, data, ClipBoxReference.Keep(room));
				scene.AddLight(new Vector3(1.5f, -2.5f, 5f), up, data, ClipBoxReference.Subtract(pillar));
				scene.AddLight(new Vector3(-0.5f, -2.5f, 8f), up, data, ClipBoxReference.Keep(room), ClipBoxReference.Subtract(pillar));
				scene.AddLight(new Vector3(0.8f, -2.5f, 7f), up, data, ClipBoxReference.Subtract(pillar), ClipBoxReference.Keep(room));
				scene.AddLight(new Vector3(-1.2f, -2.5f, 5.5f), up, data, ClipBoxReference.Keep(room), ClipBoxReference.Keep(pillar));
				scene.AddLight(new Vector3(1.0f, -2.5f, 8.5f), up, data, ClipBoxReference.Subtract(pillar), ClipBoxReference.Subtract(shelf));
				scene.AddLight(new Vector3(-1.5f, -2.5f, 7.5f), up, data, ClipBoxReference.Keep(room), ClipBoxReference.Subtract(pillar),
					ClipBoxReference.Subtract(shelf));

				scene.Feature.ForceGeneralClipVariant = forceGeneral;
				var glow = scene.RenderLightContribution(() =>
				{
					var pass = scene.Feature.SpotLightRenderPass;
					Assert.AreEqual(forceGeneral, pass.ForceGeneralClipVariant, "The pass was rebuilt before drawing.");
					Assert.IsTrue(pass.LastRecordedClipBoxes);
					Assert.AreEqual(forceGeneral == false, pass.Culler.PartitionedByClipClass);

					// Per class: the eight lights split 1 none / 2 one box / 2 keep minus subtract / 1 two keeps / 1 two
					// subtracts / 1 general (three boxes).
					var classes = new int[ClipClasses.Count];
					var total = 0;
					var culler = pass.Culler;

					void Add(RangeInt range, LightClassCounts counts)
					{
						total += range.length;
						Assert.AreEqual(range.length, counts.Before(LightClasses.Count));
						for (var key = 0; key < LightClasses.Count; key++)
							classes[key / LightClasses.FlagCount] += counts[key];
					}

					Add(culler.InsideDraw(LightTransformMode.Static, out var inside), inside);
					for (var lod = 0; lod < culler.LodCount; lod++)
						Add(culler.OutsideDraw(LightTransformMode.Static, lod, out var outside), outside);

					Assert.AreEqual(8, total);
					Assert.AreEqual(forceGeneral ? new[] { 0, 0, 0, 0, 0, 8 } : new[] { 1, 2, 2, 1, 1, 1 }, classes);
				});
				Assert.AreEqual(0, glow.BadPixelCount);
				return glow;
			}

			var perClass = Render(false);
			var general = Render(true);

			var worst = 0f;
			for (var y = 0; y < 48; y++)
			for (var x = 0; x < 48; x++)
			{
				var a = perClass.Pixel(x, y);
				var b = general.Pixel(x, y);
				worst = math.max(worst, math.max(math.abs(a.r - b.r), math.max(math.abs(a.g - b.g), math.abs(a.b - b.b))));
			}

			TestContext.WriteLine($"CLASSES max {general.MaxLuminance:F3}, worst difference {worst:F5}");
			Assert.Greater(general.MaxLuminance, 0.05f, "The lights should glow.");
			Assert.Less(worst, 0.002f * math.max(1f, general.MaxLuminance));
		}

		[Test]
		public void Render_PieceLimit_MergesTheExtraPieces()
		{
			// Four pieces along the rays through the beam: exact with a limit of 5, brighter with 3 (the last gaps glow).
			var boxes = ClipBoxSetup("FourPiecesExact");

			float Total(int limit)
			{
				using var scene = new RenderScene(size: 48);
				scene.SetCamera(Vector3.zero, Vector3.forward, 60f);
				scene.UseClipBoxes(true, limit);
				var references = boxes.Select(b => new ClipBoxReference(scene.AddClipBox(b.placement, b.box), b.role)).ToArray();
				var data = RenderScene.DefaultTestLight();
				data.InnerAngleDegrees = 30f;
				data.OuterAngleDegrees = 60f;
				scene.AddLight(new Vector3(0f, -2.5f, 6f), Quaternion.LookRotation(Vector3.up), data, references);
				var glow = scene.RenderLightContribution();
				Assert.AreEqual(0, glow.BadPixelCount);

				var total = 0f;
				for (var y = 0; y < 48; y++)
				for (var x = 0; x < 48; x++)
					total += glow.Pixel(x, y).g;
				return total;
			}

			var exact = Total(5);
			var merged = Total(3);
			TestContext.WriteLine($"PIECES total glow: limit 5 {exact:F2}, limit 3 {merged:F2}");
			Assert.Greater(merged, exact * 1.02f, "Merging pieces should fill gaps.");
		}

		/// <summary>
		/// Lights in the dynamic pool (their own materials, their pool's buffers bound per camera) draw exactly like the
		/// same lights in the static pool, with and without clip boxes, in both drawing paths.
		/// </summary>
		[TestCase(false, 1f)]
		[TestCase(true, 1f)]
		[TestCase(true, 0.5f)]
		public void Render_DynamicLights_MatchStaticOnes(bool clipBoxes, float lightBufferScale)
		{
			var boxes = ClipBoxSetup("RoomTwoPillars");

			LightContribution Render(bool dynamic)
			{
				using var scene = new RenderScene(size: 48);
				scene.SetCamera(Vector3.zero, Vector3.forward, 60f);
				scene.UseLightBufferScale(lightBufferScale);
				scene.UseDynamicLights(dynamic);

				var references = System.Array.Empty<ClipBoxReference>();
				if (clipBoxes)
				{
					scene.UseClipBoxes(true);
					references = boxes.Select(b => new ClipBoxReference(scene.AddClipBox(b.placement, b.box), b.role)).ToArray();
				}

				var data = RenderScene.DefaultTestLight();
				data.InnerAngleDegrees = 30f;
				data.OuterAngleDegrees = 60f;
				scene.AddLight(new Vector3(0f, -2.5f, 6f), Quaternion.LookRotation(Vector3.up), data, references);
				scene.AddLight(new Vector3(1.5f, -2f, 8f), Quaternion.LookRotation(new Vector3(-0.3f, 1f, 0.1f)), data, references);

				var glow = scene.RenderLightContribution(() =>
				{
					var mirror = scene.Feature.SpotLightRenderPass.Mirror;
					Assert.AreEqual(dynamic ? 2 : 0, mirror.SpotLights.DynamicCount);
					Assert.AreEqual(dynamic ? 0 : 2, mirror.SpotLights.StaticCount);
				});
				Assert.AreEqual(0, glow.BadPixelCount);
				return glow;
			}

			var placed = Render(false);
			var following = Render(true);

			var worst = 0f;
			for (var y = 0; y < 48; y++)
			for (var x = 0; x < 48; x++)
				worst = math.max(worst, math.abs(placed.Pixel(x, y).g - following.Pixel(x, y).g));

			TestContext.WriteLine($"DYNAMIC LIGHTS boxes {clipBoxes} scale {lightBufferScale}: max {placed.MaxLuminance:F3}, worst difference {worst:F5}");
			Assert.Greater(placed.MaxLuminance, 0.05f);
			Assert.Less(worst, 0.002f * math.max(1f, placed.MaxLuminance));
		}

		/// <summary>
		/// Boxes that follow transforms (uploaded through the per-frame ring) clip exactly like the same boxes placed
		/// statically.
		/// </summary>
		[TestCase("KeepMinusCutOut")]
		[TestCase("RoomTwoPillars")]
		public void Render_DynamicClipBoxes_MatchStaticOnes(string setup)
		{
			var boxes = ClipBoxSetup(setup);

			LightContribution Render(bool dynamic)
			{
				using var scene = new RenderScene(size: 48);
				scene.SetCamera(Vector3.zero, Vector3.forward, 60f);
				scene.UseClipBoxes(true);

				var references = new ClipBoxReference[boxes.Length];
				for (var i = 0; i < boxes.Length; i++)
				{
					var handle = dynamic
						? scene.AddDynamicClipBox(boxes[i].placement, boxes[i].box)
						: scene.AddClipBox(boxes[i].placement, boxes[i].box);
					references[i] = new ClipBoxReference(handle, boxes[i].role);
				}

				var data = RenderScene.DefaultTestLight();
				data.InnerAngleDegrees = 30f;
				data.OuterAngleDegrees = 60f;
				scene.AddLight(new Vector3(0f, -2.5f, 6f), Quaternion.LookRotation(Vector3.up), data, references);

				var glow = scene.RenderLightContribution(() =>
				{
					// Only a structured-buffer mirror has box buffers; the constant path builds a table per camera.
					var mirror = scene.Feature.SpotLightRenderPass.Mirror;
					if (mirror.ConstantBuffers == false)
						Assert.AreEqual(dynamic, mirror.ClipBoxes.FromRing);
				});
				Assert.AreEqual(0, glow.BadPixelCount);
				return glow;
			}

			var placed = Render(false);
			var following = Render(true);

			var worst = 0f;
			for (var y = 0; y < 48; y++)
			for (var x = 0; x < 48; x++)
				worst = math.max(worst, math.abs(placed.Pixel(x, y).g - following.Pixel(x, y).g));

			TestContext.WriteLine($"DYNAMIC BOXES max {placed.MaxLuminance:F3}, worst difference {worst:F5}");
			Assert.Greater(placed.MaxLuminance, 0.05f);
			Assert.Less(worst, 0.002f * math.max(1f, placed.MaxLuminance));
		}

		[Test]
		public void ClipBoxes_Off_OrUnused_UseThePlainVariant()
		{
			using var scene = new RenderScene(size: 32);
			scene.SetCamera(Vector3.zero, Vector3.forward, 60f);
			var data = RenderScene.DefaultTestLight();
			scene.AddLight(new Vector3(0f, -2.5f, 6f), Quaternion.LookRotation(Vector3.up), data);

			// Enabled, but the store has no boxes.
			scene.UseClipBoxes(true);
			var plain = scene.RenderLightContribution(() =>
			{
				var pass = scene.Feature.SpotLightRenderPass;
				Assert.IsFalse(pass.LastRecordedClipBoxes, "No boxes: the plain variant.");
				if (pass.Mirror.ConstantBuffers == false)
					Assert.IsNotNull(pass.Mirror.ClipBoxes.Buffer, "The box buffers exist with the mirror.");
			});

			// Boxes exist, but the feature doesn't use them.
			var box = scene.AddClipBox(Matrix4x4.TRS(new Vector3(0f, -2.5f, 6f), Quaternion.identity, Vector3.one),
				new ClipBoxData { Size = new Vector3(10f, 2f, 10f) });
			scene.UseClipBoxes(false);
			scene.AddLight(new Vector3(0f, -2.5f, 60f), Quaternion.LookRotation(Vector3.up), data, ClipBoxReference.Keep(box));
			var off = scene.RenderLightContribution(() =>
			{
				var pass = scene.Feature.SpotLightRenderPass;
				Assert.IsFalse(pass.LastRecordedClipBoxes, "Feature off: the plain variant.");
			});
			Assert.AreEqual(plain.MaxLuminance, off.MaxLuminance, 1e-5f, "Off: boxes change nothing.");

			// On: buffers and the clipping variant.
			scene.UseClipBoxes(true);
			scene.RenderLightContribution(() =>
			{
				var pass = scene.Feature.SpotLightRenderPass;
				Assert.IsTrue(pass.LastRecordedClipBoxes);
			});
		}

		[Test]
		public void LightBufferScale_ClampsAndRoundsSizesUp()
		{
			Assert.AreEqual(960, DownsampledLightBuffer.ScaledSize(1920, 0.5f));
			Assert.AreEqual(576, DownsampledLightBuffer.ScaledSize(1920, 0.3f), "1920 x 0.3f is 576.00002 in float.");
			Assert.AreEqual(20, DownsampledLightBuffer.ScaledSize(1920, 0.01f));
			Assert.AreEqual(1, DownsampledLightBuffer.ScaledSize(16, 0.01f));

			Assert.AreEqual(LightBufferScaling.Min, LightBufferScaling.Clamp(0f));
			Assert.AreEqual(LightBufferScaling.Full, LightBufferScaling.Clamp(2f));
			Assert.AreEqual(LightBufferScaling.Full, LightBufferScaling.Clamp(float.NaN));
			Assert.IsFalse(LightBufferScaling.IsDownsampled(1f));
			Assert.IsTrue(LightBufferScaling.IsDownsampled(0.999f));
		}

		[Test]
		public void Feature_ChangingScaleBetweenDownsampledValues_KeepsThePass()
		{
			using var scene = new RenderScene();
			scene.UseLightBufferScale(0.5f);
			var pass = scene.Feature.SpotLightRenderPass;
			var lightBuffer = scene.Feature.LightBufferPass;
			Assert.AreEqual(0.5f, lightBuffer.Scale);

			scene.UseLightBufferScale(0.3f);
			Assert.AreSame(pass, scene.Feature.SpotLightRenderPass, "Moving between downsampled scales shouldn't recreate the pass.");
			Assert.AreSame(lightBuffer, scene.Feature.LightBufferPass);
			Assert.AreEqual(0.3f, lightBuffer.Scale);

			scene.UseLightBufferScale(1f);
			Assert.AreNotSame(pass, scene.Feature.SpotLightRenderPass, "Going to full resolution changes the depth source.");
			Assert.IsNull(scene.Feature.LightBufferPass);
			Assert.IsNull(pass.Material, "The old pass should be disposed.");
			Assert.IsNull(lightBuffer.LightBuffer, "The old light buffer should be disposed.");
		}

		[Test]
		public void LodData_DisposeIsSafeTwiceAndOnDefault()
		{
			var data = SpotLightProxyArrayData.CreateDefault(Allocator.Persistent);
			Assert.IsTrue(data.IsCreated);

			data.Dispose();
			Assert.IsFalse(data.IsCreated);
			Assert.DoesNotThrow(() => data.Dispose());
			Assert.DoesNotThrow(() => default(SpotLightProxyArrayData).Dispose());

			var descriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			var fromDescriptor = descriptor.CreateData(Allocator.Persistent);
			Assert.AreEqual(descriptor.LodCount, fromDescriptor.Length);
			fromDescriptor.Dispose();
			Object.DestroyImmediate(descriptor);
		}

		// ---------- End to end: the project's URP renderer (with FulumaRenderFeature) renders into a texture ----------

		[Test]
		public void Render_LightAcrossView_AddsGlowOnlyInsideTheCone()
		{
			using var scene = new RenderScene();

			// Apex left of the view, pointing right: the view axis crosses the cone around z = 6.
			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));

			var glow = scene.RenderLightContribution();

			Assert.Greater(Luminance(glow.Center), 1e-3f, "No glow where the view ray crosses the cone.");
			Assert.Less(Luminance(glow.LeftEdge), 1e-4f, "Glow on a ray that misses the cone.");
		}

		[Test]
		public void Render_OpaqueOccluder_BlocksTheGlowBehindIt()
		{
			using var scene = new RenderScene();

			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
			scene.AddOccluder(new Vector3(0f, 0f, 3f), new Vector3(4f, 4f, 0.2f));

			var glow = scene.RenderLightContribution();

			Assert.Less(Luminance(glow.Center), 1e-4f, "Glow leaked through opaque geometry in front of the cone.");
		}

		[Test]
		public void Render_CameraOutsideTheFeatureLayers_DrawsNothing_AndOffscreenLightsAreCulled()
		{
			using var scene = new RenderScene();

			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
			scene.AddLight(new Vector3(0f, 0f, -20f), Quaternion.LookRotation(Vector3.back)); // behind the camera

			var glow = scene.RenderLightContribution();
			Assert.Greater(glow.MaxLuminance, 1e-3f, "The light in view should glow.");
			Assert.AreEqual(1, scene.Feature.SpotLightRenderPass.Culler.Visible, "Only the light in view should survive culling.");
			Assert.IsTrue(scene.Feature.SpotLightRenderPass.LastCullingStartedEarly,
				"Culling should start in OnCameraPreCull, before URP's culling and the graph recording.");

			var layers = scene.Feature.CameraLayers;
			try
			{
				scene.Feature.CameraLayers = 0;
				glow = scene.RenderLightContribution();
				Assert.Less(glow.MaxLuminance, 1e-4f, "A camera whose culling mask misses the feature's layers drew lights.");
			}
			finally
			{
				scene.Feature.CameraLayers = layers;
			}
		}

		// Camera far outside the light, so the depth-tested front-face pass draws it: the wall must hide it completely.
		[Test]
		public void Render_DistantLightBehindWall_IsHidden()
		{
			using var scene = new RenderScene();

			scene.AddLight(new Vector3(-3f, 0f, 20f), Quaternion.LookRotation(Vector3.right));
			var visible = scene.RenderLightContribution();
			Assert.Greater(Luminance(visible.Center), 1e-3f, "The distant light should glow without the wall.");

			scene.AddOccluder(new Vector3(0f, 0f, 10f), new Vector3(30f, 30f, 0.2f));
			var hidden = scene.RenderLightContribution();
			Assert.Less(hidden.MaxLuminance, 1e-4f, "Glow leaked through the wall.");
		}

		[Test]
		public void Render_CameraInsideTheCone_StillGlows()
		{
			using var scene = new RenderScene();

			// Camera at the origin sits inside: 2 units along the axis of a cone that starts behind it.
			scene.AddLight(new Vector3(0f, 0f, -2f), Quaternion.LookRotation(Vector3.forward));

			var glow = scene.RenderLightContribution();

			Assert.Greater(Luminance(glow.Center), 1e-3f, "No glow with the camera inside the volume.");
		}

		// Regression: the first shader version took the angular falloff at the point closest to the axis, which for a
		// camera on the axis is the camera itself, clamped onto the outer surface: angular 0, a black view.
		[Test]
		public void Render_CameraBehindApex_LookingAlongAxis_Glows()
		{
			using var scene = new RenderScene();

			scene.SetCamera(new Vector3(0f, 0f, -6f), new Vector3(0f, 0f, 4f));
			scene.AddLight(Vector3.zero, Quaternion.LookRotation(Vector3.forward));

			var glow = scene.RenderLightContribution();

			Assert.Greater(Luminance(glow.Center), 1e-3f, "No glow looking down the axis from behind the apex.");
		}

		[Test]
		public void Render_ProducesFiniteGlow()
		{
			using var scene = new RenderScene(size: 256);

			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
			scene.AddOccluder(new Vector3(1.5f, -1.5f, 5f), new Vector3(1f, 1f, 1f));

			var glow = scene.RenderLightContribution();
			var center = Luminance(glow.Center);

			TestContext.WriteLine($"Center luminance {center:F4}, max {glow.MaxLuminance:F4}, " +
			                      $"depth input attachment: {scene.Feature.SpotLightRenderPass.UsesDepthInputAttachment}, " +
			                      $"device: {SystemInfo.graphicsDeviceType}");

			// Set FULUMA_TEST_IMAGE_DIR to keep a picture (Reinhard-tonemapped glow only).
			var imageDirectory = System.Environment.GetEnvironmentVariable(ImageDirectoryVariable);
			if (string.IsNullOrEmpty(imageDirectory) == false)
				glow.SavePng(System.IO.Path.Combine(imageDirectory, "SpotLight.png"));

			Assert.Greater(center, 1e-3f);
			Assert.IsFalse(float.IsNaN(glow.MaxLuminance) || float.IsInfinity(glow.MaxLuminance), $"Non-finite glow: {glow.MaxLuminance}");
		}

		[Test]
		public void Render_WithMsaa_StillGlows_AndRespectsOccluders()
		{
			using var scene = new RenderScene(msaaSamples: 4);

			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
			var open = scene.RenderLightContribution();
			Assert.Greater(Luminance(open.Center), 1e-3f, "No glow with MSAA on.");

			scene.AddOccluder(new Vector3(0f, 0f, 3f), new Vector3(4f, 4f, 0.2f));
			var blocked = scene.RenderLightContribution();
			Assert.Less(Luminance(blocked.Center), 1e-4f, "Glow leaked through an occluder with MSAA on.");
		}

		[Test]
		public void Render_Gallery_SavesViewsFromManyAngles()
		{
			var directory = ImageDirectoryOrIgnore("the gallery");
			var badViews = new List<string>();

			RenderGallerySheet(System.IO.Path.Combine(directory, "gallery.png"), badViews);

			Assert.IsEmpty(badViews, "Views with NaN, infinite or negative pixels: " + string.Join(", ", badViews));
		}

		// The light model's variants side by side: one row per model, one column per view (side, facing the lamp from inside
		// the beam, facing it straight on from outside the range, a lamp shining down onto a floor). Same intensity everywhere,
		// so the rows also compare brightness.
		[Test]
		public void Render_LightModelSheet_SavesEveryModel()
		{
			var directory = ImageDirectoryOrIgnore("the light model sheet");
			const int tile = 192;

			var models = new (string name, LightModel model)[]
			{
				("isotropic", new LightModel(ScatteringPhase.Isotropic, 0.7f, DistanceFalloff.RangeScaled, LampGlare.None)),
				("Henyey-Greenstein 0.7", new LightModel(ScatteringPhase.HenyeyGreenstein, 0.7f, DistanceFalloff.RangeScaled, LampGlare.None)),
				("isotropic, point lamp", new LightModel(ScatteringPhase.Isotropic, 0.7f, DistanceFalloff.RangeScaled, LampGlare.Point)),
				("Henyey-Greenstein 0.7, point lamp", new LightModel(ScatteringPhase.HenyeyGreenstein, 0.7f, DistanceFalloff.RangeScaled, LampGlare.Point)),
				("isotropic, Unity falloff", new LightModel(ScatteringPhase.Isotropic, 0.7f, DistanceFalloff.Unity, LampGlare.None)),
				("Henyey-Greenstein 0.7, Unity falloff, point lamp", new LightModel(ScatteringPhase.HenyeyGreenstein, 0.7f, DistanceFalloff.Unity, LampGlare.Point))
			};

			var facingOffAxis = Quaternion.LookRotation(new Vector3(math.sin(math.radians(12f)), 0f, -math.cos(math.radians(12f))));
			var views = new (Vector3 camera, Vector3 target, Vector3 light, Quaternion rotation, bool floor)[]
			{
				(Vector3.zero, Vector3.forward, new Vector3(-3f, 1f, 6f), Quaternion.LookRotation(new Vector3(1f, -0.3f, 0f)), false),
				(Vector3.zero, Vector3.forward, new Vector3(0f, 0f, 6f), facingOffAxis, false),
				(Vector3.zero, Vector3.forward, new Vector3(0f, 0f, 11f), Quaternion.LookRotation(Vector3.back), false),
				(new Vector3(0f, 2f, 0f), new Vector3(0f, 0f, 6f), new Vector3(0f, 4f, 6f), Quaternion.LookRotation(Vector3.down), true)
			};

			var sheet = new ContactSheet(tile, views.Length, models.Length);
			var badViews = new List<string>();

			for (var row = 0; row < models.Length; row++)
			for (var column = 0; column < views.Length; column++)
			{
				var (name, model) = models[row];
				var view = views[column];

				using var scene = new RenderScene(size: tile);
				scene.UseScattering(model.Phase, model.Anisotropy, model.Falloff, model.Glare);
				scene.SetCamera(view.camera, view.target);
				scene.AddLight(view.light, view.rotation, RenderScene.DefaultTestLight());
				if (view.floor)
					scene.AddOccluder(new Vector3(0f, -0.1f, 6f), new Vector3(30f, 0.2f, 30f));

				var glow = scene.RenderLightContribution();
				TestContext.WriteLine($"{name}, view {column}: max luminance {glow.MaxLuminance:F3}, bad pixels {glow.BadPixelCount}");
				if (glow.BadPixelCount > 0)
					badViews.Add($"{name}, view {column}");

				sheet.Place(column, row, glow.Tonemapped());
			}

			sheet.Save(System.IO.Path.Combine(directory, "light-models.png"));
			Assert.IsEmpty(badViews, "Views with NaN, infinite or negative pixels: " + string.Join(", ", badViews));
		}

		// The quadrature must match a brute-force numerical integral of the same model, pixel by pixel. This checks the HLSL
		// end to end (segments, depth clipping, normalization), not just that it renders.
		[TestCase(-3f, 0f, 6f, 1f, 0f, 0f)]          // side view across the beam
		[TestCase(0f, 0.8f, 2.9f, 0f, -0.42f, 0.9f)] // along the beam, 25 degrees off axis
		[TestCase(0f, 0f, -2f, 0f, 0f, 1f)]          // camera inside the cone
		[TestCase(-3f, 0f, 20f, 1f, 0f, 0f, 25f)]    // camera far outside, zoomed in: drawn by the depth-tested front-face pass
		public void Render_MatchesBruteForceIntegral(float lx, float ly, float lz, float dx, float dy, float dz, float fieldOfView = 60f)
		{
			// 3-point Gauss per segment: measured worst 2.5-7% per ray in Python, so allow 8% (or 0.0015 absolute).
			CompareWithBruteForce(lx, ly, lz, dx, dy, dz, fieldOfView, tolerance: 0.08f);
		}

		// Wide lights with the cancellation-free cone intersection (feature "Wide Cone Precision"): exact near the axis
		// too, up to the angle clamp. Views down the axis are where the default intersection loses its hits in float32.
		[TestCase(0f, 0f, 11f, 0f, 0f, -1f, 170f)]          // facing the light from outside its range, down the axis
		[TestCase(0f, 0f, 11f, 0f, 0f, -1f, 179.8f)]
		[TestCase(0f, 0f, 4f, 0f, 0f, 1f, 170f)]            // behind the apex, looking along the axis
		[TestCase(0f, 0f, 4f, 0f, 0f, 1f, 179.8f)]
		[TestCase(0.5f, -2f, 5f, 0.2f, 1f, -0.3f, 179.8f)]  // oblique
		[TestCase(0f, -3f, 6f, 0f, 1f, 0f, 179.8f)]         // side view across the flattened beam
		[TestCase(0f, 0f, -1f, 0f, 0f, 1f, 179.8f)]         // camera inside the volume, near the apex
		public void Render_WideConePrecision_MatchesBruteForceIntegral(float lx, float ly, float lz, float dx, float dy,
			float dz, float outerAngle)
		{
			CompareWithBruteForce(lx, ly, lz, dx, dy, dz, 60f, tolerance: 0.08f, innerAngle: outerAngle - 20f,
				outerAngle: outerAngle, wideConePrecision: true);
		}

		// The proxy only decides which pixels run the shader, so drawing through the coarsest LOD (a 3-sided pyramid with a
		// 3-face cap, inflated to enclose the volume) must give the same image. Lights the camera is outside of use it.
		[TestCase(-3f, 0f, 6f, 1f, 0f, 0f)]
		[TestCase(-3f, 0f, 20f, 1f, 0f, 0f, 25f)]
		[TestCase(2f, -3f, 12f, -0.3f, 1f, 0.2f, 40f)]
		public void Render_CoarsestLod_MatchesBruteForceIntegral(float lx, float ly, float lz, float dx, float dy, float dz,
			float fieldOfView = 60f)
		{
			var descriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			descriptor.SetLods(new[]
			{
				new SpotLightProxyDescriptor(float.MaxValue, 16, 12, 9, 7, 4), // never reached: only for the inside pass
				new SpotLightProxyDescriptor(0f, 3)
			});

			try
			{
				var drawnWithLod1 = 0;
				CompareWithBruteForce(lx, ly, lz, dx, dy, dz, fieldOfView, tolerance: 0.08f, descriptor,
					pass =>
					{
						Assert.AreEqual(2, pass.LodCount, "The test descriptor wasn't applied.");
						drawnWithLod1 = pass.Culler.OutsideDraw(LightTransformMode.Static, 1).length;
					});

				Assert.AreEqual(1, drawnWithLod1, "The light should have been drawn with the coarse LOD.");
			}
			finally
			{
				Object.DestroyImmediate(descriptor);
			}
		}

		// The orthographic path takes the scene distance straight from the (linear) depth, without a screen position.
		[TestCase(-3f, 0f, 6f, 1f, 0f, 0f, 4f)]
		[TestCase(0f, -2f, 3f, 0.2f, 1f, 0.6f, 6f)]
		public void Render_Orthographic_MatchesBruteForceIntegral(float lx, float ly, float lz, float dx, float dy, float dz,
			float orthographicSize)
		{
			CompareWithBruteForce(lx, ly, lz, dx, dy, dz, 60f, tolerance: 0.08f, orthographicSize: orthographicSize);
		}

		// The light model's variants (feature "Scattering"): phase functions, URP's falloff and the point lamp, each against
		// the brute-force integral of the same model. Views from the side, from behind the lamp along the beam, and facing the
		// lamp (where forward scattering and the glare peak). Dim views get a brighter feature, so enough pixels compare.
		[TestCase(ScatteringPhase.HenyeyGreenstein, 0.7f, DistanceFalloff.RangeScaled, LampGlare.None, -3f, 0f, 6f, 1f, 0f, 0f, 4f)]
		[TestCase(ScatteringPhase.HenyeyGreenstein, 0.7f, DistanceFalloff.RangeScaled, LampGlare.None, 0f, 0.8f, 2.9f, 0f, -0.42f, 0.9f, 4f)]
		[TestCase(ScatteringPhase.HenyeyGreenstein, 0.7f, DistanceFalloff.RangeScaled, LampGlare.None, 0.6f, 0.3f, 7f, -0.15f, -0.05f, -1f)]
		[TestCase(ScatteringPhase.Isotropic, 0.7f, DistanceFalloff.Unity, LampGlare.None, -3f, 0f, 6f, 1f, 0f, 0f)]
		[TestCase(ScatteringPhase.Isotropic, 0.7f, DistanceFalloff.Unity, LampGlare.None, 0f, 0.8f, 2.9f, 0f, -0.42f, 0.9f)]
		[TestCase(ScatteringPhase.Isotropic, 0.7f, DistanceFalloff.RangeScaled, LampGlare.Point, -3f, 0f, 6f, 1f, 0f, 0f)]
		[TestCase(ScatteringPhase.HenyeyGreenstein, 0.7f, DistanceFalloff.Unity, LampGlare.Point, 0.6f, 0.3f, 7f, -0.15f, -0.05f, -1f)]
		public void Render_LightModelVariant_MatchesBruteForceIntegral(ScatteringPhase phase, float anisotropy,
			DistanceFalloff falloff, LampGlare glare, float lx, float ly, float lz, float dx, float dy, float dz,
			float featureIntensity = 1f)
		{
			CompareWithBruteForce(lx, ly, lz, dx, dy, dz, 60f, tolerance: 0.08f,
				model: new LightModel(phase, anisotropy, falloff, glare), featureIntensity: featureIntensity);
		}

		// ---------- Prototype: the inner cone from the chord lookup table ----------

		/// <summary>
		/// The views of the light model tests with Henyey-Greenstein up to g 0.9 (and isotropic), drawn with the quadrature
		/// and with the inner cone from the chord table (<c>_FULUMA_SPOT_INNER_TABLE</c>), both against the brute force. Logs
		/// both; the table must stay within 3% per pixel (measured 2026-12-03: worst 2.3%, from the penumbra's quadrature;
		/// the quadrature's inner cone was up to 3.9% off at g 0.9 facing the lamp, the table 0.2%).
		/// </summary>
		[TestCase(0f, -3f, 0f, 6f, 1f, 0f, 0f, 4f)]
		[TestCase(0.7f, -3f, 0f, 6f, 1f, 0f, 0f, 4f)]
		[TestCase(0.9f, -3f, 0f, 6f, 1f, 0f, 0f, 4f)]
		[TestCase(0.7f, 0f, 0.8f, 2.9f, 0f, -0.42f, 0.9f, 4f)]
		[TestCase(0.7f, 0.6f, 0.3f, 7f, -0.15f, -0.05f, -1f, 1f)]
		[TestCase(0.9f, 0.6f, 0.3f, 7f, -0.15f, -0.05f, -1f, 1f)]
		[TestCase(0.8f, 0f, 0f, 4f, 0f, 0f, -1f, 1f)]                  // camera inside the cone, facing the lamp
		[TestCase(0.9f, 0f, 0f, 4f, 0f, 0f, -1f, 1f)]
		[TestCase(0.9f, 0.3f, 0.2f, 3f, -0.1f, -0.05f, -1f, 1f)]       // inside, the lamp off the view axis
		[TestCase(0f, 0f, 0f, 4f, 0f, 0f, -1f, 1f)]
		public void Render_InnerConeTable_AgainstQuadrature(float anisotropy, float lx, float ly, float lz, float dx, float dy,
			float dz, float featureIntensity)
		{
			var phase = anisotropy > 0f ? ScatteringPhase.HenyeyGreenstein : ScatteringPhase.Isotropic;
			var model = new LightModel(phase, anisotropy, DistanceFalloff.RangeScaled, LampGlare.None);
			foreach (var innerTable in new[] { false, true })
			{
				TestContext.WriteLine(innerTable ? "INNER TABLE" : "QUADRATURE");
				CompareWithBruteForce(lx, ly, lz, dx, dy, dz, 60f, tolerance: innerTable ? 0.03f : 1f, model: model,
					featureIntensity: featureIntensity,
					innerTable: innerTable, afterLitRender: pass =>
					{
						if (innerTable)
							Assert.IsNotNull(pass.InnerTable, "The table wasn't created.");
					});
			}
		}

		// ---------- Spot light profiles ----------

		/// <summary>
		/// A profiled spot light (Henyey-Greenstein from its profile, the feature isotropic; the default penumbra) draws
		/// through the chord table: the inner cone exactly, the penumbra from table differences times the angular profile
		/// (the continuous estimator measured as Balanced quality, 2026-12-03: worst 0.1-3.5% per pixel, mean 0.0-1.1%), in
		/// the views of <see cref="Render_InnerConeTable_AgainstQuadrature"/>.
		/// </summary>
		[TestCase(0f, -3f, 0f, 6f, 1f, 0f, 0f, 4f)]
		[TestCase(0.7f, -3f, 0f, 6f, 1f, 0f, 0f, 4f)]
		[TestCase(0.9f, -3f, 0f, 6f, 1f, 0f, 0f, 4f)]
		[TestCase(0.7f, 0f, 0.8f, 2.9f, 0f, -0.42f, 0.9f, 4f)]
		[TestCase(0.7f, 0.6f, 0.3f, 7f, -0.15f, -0.05f, -1f, 1f)]
		[TestCase(0.9f, 0.6f, 0.3f, 7f, -0.15f, -0.05f, -1f, 1f)]
		[TestCase(0.8f, 0f, 0f, 4f, 0f, 0f, -1f, 1f)]
		[TestCase(0.9f, 0.3f, 0.2f, 3f, -0.1f, -0.05f, -1f, 1f)]
		[TestCase(0f, 0f, 0f, 4f, 0f, 0f, -1f, 1f)]
		public void Render_SpotProfile_MatchesBruteForce(float anisotropy, float lx, float ly, float lz, float dx, float dy,
			float dz, float featureIntensity)
		{
			var profile = SpotProfile(anisotropy);
			try
			{
				var model = new LightModel(ScatteringPhase.HenyeyGreenstein, anisotropy, DistanceFalloff.RangeScaled, LampGlare.None);
				CompareWithBruteForce(lx, ly, lz, dx, dy, dz, 60f, tolerance: 0.05f, meanTolerance: 0.02f, model: model,
					featureModel: default(LightModel), featureIntensity: featureIntensity, spotProfiles: new[] { profile },
					lightProfile: 1, afterLitRender: AssertDrewProfiled());
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		/// <summary>
		/// A <see cref="SpotLightProfile"/>'s angular profile shapes the penumbra: linear, square root and fourth power
		/// against the brute force with that power.
		/// </summary>
		[TestCase(1f, 0f)]
		[TestCase(0.5f, 0.5f)]
		[TestCase(4f, 0.5f)]
		[TestCase(1f, 0.8f)]
		public void Render_SpotProfile_AngularProfile_MatchesBruteForce(float angularPower, float anisotropy)
		{
			var profile = SpotProfile(anisotropy, angularPower);
			try
			{
				var model = new LightModel(ScatteringPhase.HenyeyGreenstein, anisotropy, DistanceFalloff.RangeScaled, LampGlare.None);
				foreach (var (position, direction) in new[]
				         {
					         (new Vector3(-3f, 0f, 6f), new Vector3(1f, 0f, 0f)),
					         (new Vector3(0.6f, 0.3f, 7f), new Vector3(-0.15f, -0.05f, -1f)),
					         (new Vector3(0f, 0.8f, 2.9f), new Vector3(0f, -0.42f, 0.9f))
				         })
				{
					// Strong forward scattering leaves too few bright pixels behind the light to compare.
					if (anisotropy > 0.7f && direction.z > 0f)
						continue;

					CompareWithBruteForce(position.x, position.y, position.z, direction.x, direction.y, direction.z, 60f,
						tolerance: 0.06f, meanTolerance: 0.025f, model: model, spotProfiles: new[] { profile }, lightProfile: 1,
						angularPower: angularPower, afterLitRender: AssertDrewProfiled());
				}
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		/// <summary>
		/// The profile's own scattering sources: a Curve profile whose curve is the range-scaled window draws what the
		/// model draws, with the unity falloff and a point lamp from the feature.
		/// </summary>
		[TestCase(DistanceFalloff.RangeScaled, LampGlare.None)]
		[TestCase(DistanceFalloff.Unity, LampGlare.None)]
		[TestCase(DistanceFalloff.RangeScaled, LampGlare.Point)]
		public void Render_SpotProfile_Sources_MatchBruteForce(DistanceFalloff falloff, LampGlare glare)
		{
			var source = falloff == DistanceFalloff.RangeScaled && glare == LampGlare.None ? LightProfileSource.Curve : LightProfileSource.Model;
			var profile = SpotProfile(0.6f, source: source);
			try
			{
				var model = new LightModel(ScatteringPhase.HenyeyGreenstein, 0.6f, falloff, glare);
				CompareWithBruteForce(0.6f, 0.3f, 7f, -0.15f, -0.05f, -1f, 60f, tolerance: 0.05f, meanTolerance: 0.02f,
					model: model, featureModel: new LightModel(ScatteringPhase.Isotropic, 0f, falloff, glare),
					spotProfiles: new[] { profile }, lightProfile: 1, afterLitRender: AssertDrewProfiled());
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		/// <summary>
		/// Profiled lights always draw through the table, also with the feature's Spot Light Lookup Table off (unprofiled
		/// lights then take the quadrature), and through constant buffers (OpenGL ES 3's path).
		/// </summary>
		[TestCase(false, GpuBufferType.Auto)]
		[TestCase(true, GpuBufferType.Constant)]
		[TestCase(false, GpuBufferType.Constant)]
		public void Render_SpotProfile_WhateverTheInnerTableAndBuffers_MatchesBruteForce(bool innerTable, GpuBufferType bufferType)
		{
			var profile = SpotProfile(0.8f);
			try
			{
				var model = new LightModel(ScatteringPhase.HenyeyGreenstein, 0.8f, DistanceFalloff.RangeScaled, LampGlare.None);
				CompareWithBruteForce(0f, 0f, 4f, 0f, 0f, -1f, 60f, tolerance: 0.05f, meanTolerance: 0.02f, model: model,
					innerTable: innerTable, bufferType: bufferType, spotProfiles: new[] { profile }, lightProfile: 1,
					afterLitRender: AssertDrewProfiled());
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		/// <summary>
		/// Profiled lights limited by clip boxes: each piece of the region from the table penumbra, in the clip classes'
		/// variants (one box, keep minus subtract, the general walk).
		/// </summary>
		[TestCase("KeepLowerPart", ClipClasses.OneBox)]
		[TestCase("KeepMinusCutOut", ClipClasses.KeepMinusSubtract)]
		[TestCase("TwoCutOuts", ClipClasses.TwoSubtracts)]
		[TestCase("RoomTwoPillars", ClipClasses.General)]
		public void Render_SpotProfile_ClipBoxes_MatchBruteForce(string setup, int clipClass)
		{
			var boxes = ClipBoxSetup(setup);
			var profile = SpotProfile(0.5f, 1f);
			try
			{
				var model = new LightModel(ScatteringPhase.HenyeyGreenstein, 0.5f, DistanceFalloff.RangeScaled, LampGlare.None);
				CompareWithBruteForce(0f, -2.5f, 6f, 0f, 1f, 0f, 60f, tolerance: 0.08f, model: model,
					clipBoxes: scene =>
					{
						var references = new ClipBoxReference[boxes.Length];
						for (var i = 0; i < boxes.Length; i++)
							references[i] = new ClipBoxReference(scene.AddClipBox(boxes[i].placement, boxes[i].box), boxes[i].role);
						return references;
					},
					region: ClipRegion.From(boxes), spotProfiles: new[] { profile }, lightProfile: 1, angularPower: 1f,
					afterLitRender: AssertDrewProfiled(clipClass: clipClass));
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		/// <summary>
		/// A light without a profile, with Spot Light Profiles off, or whose profile was destroyed after it was set, draws
		/// unprofiled: exactly as the light without a profile; with the profile drawn, its own glow.
		/// </summary>
		[Test]
		public void Render_SpotProfile_NoneOffOrDestroyed_DrawUnprofiled()
		{
			var profile = SpotProfile(0.9f, 1f);
			try
			{
				double Render(int lightProfile, bool profiles, System.Func<LightProfile> replacement = null)
				{
					using var scene = new RenderScene(size: 48);
					scene.SetCamera(Vector3.zero, Vector3.forward);
					scene.UseSpotLightProfiles(profile);
					scene.UseProfileFeatures(profiles, true, true, true);
					scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right), RenderScene.DefaultTestLight(),
						lightProfile);
					var partitioned = false;
					var glow = scene.RenderFrames(1, (_, lights) =>
					{
						if (replacement == null)
							return;

						// Set, then destroyed before the frame: the store reads it as none.
						var doomed = replacement();
						Assert.IsTrue(scene.Feature.Store.SetProfile(lights[0], doomed));
						Object.DestroyImmediate(doomed);
						Assert.IsTrue(scene.Feature.Store.TryGetProfile(lights[0], out var read));
						Assert.IsNull(read, "A destroyed profile reads as none.");
					}, _ => partitioned = scene.Feature.SpotLightRenderPass.Culler.PartitionedByProfile)[0];
					Assert.AreEqual(lightProfile == 1 && profiles && replacement == null, partitioned, "Profiled lights drawn apart.");
					Assert.AreEqual(0, glow.BadPixelCount);
					return Total(glow);
				}

				var unprofiled = Render(0, true);
				Assert.Greater(unprofiled, 0.0);
				Assert.AreEqual(unprofiled, Render(1, false), unprofiled * 1e-6, "Spot Light Profiles off.");
				Assert.AreEqual(unprofiled, Render(1, true, () => SpotProfile(0.5f, 1f)), unprofiled * 1e-6, "A destroyed profile.");
				Assert.AreNotEqual(unprofiled, Render(1, true), "The profile's own glow (linear penumbra, g 0.9).");
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		/// <summary>
		/// A profile on a high slot of the store's table (taken after 299 others, by point lights whose profiles the spot pass
		/// ignores: past the remap's first row of 256 slots) draws exactly as on a low one (the shader's per-profile rows are
		/// keyed by table slice, not by slot; the remap is laid out in rows of 256 slots).
		/// </summary>
		[Test]
		public void Render_SpotProfile_OnAHighSlot_DrawsAsOnALowOne()
		{
			var profile = SpotProfile(0.7f, 1f);
			var others = new LightProfile[299];
			for (var i = 0; i < others.Length; i++)
				others[i] = ScriptableObject.CreateInstance<LightProfile>();

			try
			{
				double Render(bool highSlot)
				{
					using var scene = new RenderScene(size: 48);
					scene.SetCamera(Vector3.zero, Vector3.forward);
					scene.UseProfileFeatures(true, true, false, true);
					scene.UseSpotLightProfiles(profile);
					var store = scene.Feature.Store;
					var behind = new System.Collections.Generic.List<LightHandle>();
					if (highSlot)
					{
						foreach (var other in others)
						{
							var light = store.AddPointLight(new float3(0f, 0f, -20f), RenderScene.DefaultTestPointLight());
							Assert.IsTrue(store.SetProfile(light, other));
							behind.Add(light);
						}
					}

					scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right), RenderScene.DefaultTestLight(), 1);
					var slot = 0;
					var glow = scene.RenderLightContribution(() =>
					{
						var pass = scene.Feature.SpotLightRenderPass;
						AssertDrewProfiled()(pass);
						slot = store.ProfileSlotOf(profile);
						Assert.GreaterOrEqual(pass.SliceOfProfile(slot), 0);
					});

					foreach (var light in behind)
						store.Remove(light);

					// Slots are reused (the store is the renderer's, shared by every test): the 300th one taken is past the first row.
					if (highSlot)
						Assert.Greater(slot, 256, "The profile's slot.");
					Assert.AreEqual(0, glow.BadPixelCount);
					return Total(glow);
				}

				var first = Render(false);
				Assert.Greater(first, 0.0);
				Assert.AreEqual(first, Render(true), first * 1e-6);
			}
			finally
			{
				Object.DestroyImmediate(profile);
				foreach (var other in others)
					Object.DestroyImmediate(other);
			}
		}

		/// <summary>
		/// Spot Light Profile Colors off: a two-color profile draws monochrome, its own integral in the light's color (what
		/// the same profile without color draws), with the profiled (not the two-color) variant.
		/// </summary>
		[Test]
		public void Render_SpotProfile_ColorsOff_DrawsMonochrome()
		{
			var colored = SpotProfile(0.6f, 1f);
			colored.ColorMode = LightProfileColorMode.TwoColorGradient;
			colored.CoreColor = new Color(1f, 0.45f, 0.1f);
			colored.EdgeColor = new Color(0.15f, 0.4f, 1f);
			var monochrome = SpotProfile(0.6f, 1f);
			try
			{
				LightContribution Render(LightProfile profile, bool colors)
				{
					using var scene = new RenderScene(size: 48);
					scene.SetCamera(Vector3.zero, Vector3.forward);
					scene.UseProfileFeatures(true, colors, true, true);
					scene.UseSpotLightProfiles(profile);
					scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right), RenderScene.DefaultTestLight(), 1);
					return scene.RenderLightContribution(() =>
					{
						var pass = scene.Feature.SpotLightRenderPass;
						AssertDrewProfiled()(pass);
						Assert.AreEqual(-1, pass.ColoredSliceOfProfile(profile), "No gradient slice.");
					});
				}

				var degraded = Render(colored, false);
				var plain = Render(monochrome, true);
				Assert.Greater(Total(plain), 0.0);
				Assert.AreEqual(0, degraded.BadPixelCount);
				for (var y = 0; y < 48; y++)
				for (var x = 0; x < 48; x++)
				{
					var a = degraded.Pixel(x, y);
					var b = plain.Pixel(x, y);
					Assert.AreEqual(b.r, a.r, 1e-3f + 1e-3f * b.r, $"({x}, {y}) red");
					Assert.AreEqual(b.g, a.g, 1e-3f + 1e-3f * b.g, $"({x}, {y}) green");
					Assert.AreEqual(b.b, a.b, 1e-3f + 1e-3f * b.b, $"({x}, {y}) blue");
				}
			}
			finally
			{
				Object.DestroyImmediate(colored);
				Object.DestroyImmediate(monochrome);
			}
		}

		/// <summary>
		/// The profiled glow has no seam where view rays start touching the inner cone (the user saw one in the first
		/// table penumbra, 2026-12-03): its ratio to the brute force, smooth for a smooth estimate, may not jump between
		/// neighboring pixels. 128 x 128, pixels above 10% of the brightest; side view, along the beam toward the lamp, from
		/// behind and above, inside the cone off the axis.
		/// </summary>
		[TestCase(0.7f, -3f, 0f, 6f, 1f, 0f, 0f, 60f)]
		[TestCase(0.7f, 0.6f, 0.3f, 7f, -0.15f, -0.05f, -1f, 60f)]
		[TestCase(0.7f, 0f, 0.8f, 2.9f, 0f, -0.42f, 0.9f, 60f)]
		[TestCase(0f, 0.3f, 0.2f, 3f, -0.1f, -0.05f, -1f, 60f)]
		[TestCase(0.9f, -3f, 0f, 6f, 1f, 0f, 0f, 30f)]
		public void Render_SpotProfile_IsContinuous(float anisotropy, float lx, float ly, float lz, float dx, float dy,
			float dz, float fieldOfView)
		{
			const int size = 128;
			const float maximumStep = 0.03f;
			var model = new LightModel(ScatteringPhase.HenyeyGreenstein, anisotropy, DistanceFalloff.RangeScaled, LampGlare.None);
			var lightPosition = new Vector3(lx, ly, lz);
			var lightDirection = new Vector3(dx, dy, dz).normalized;
			var data = RenderScene.DefaultTestLight();
			var rays = new List<Ray>();
			var profile = SpotProfile(anisotropy);
			try
			{
				LightContribution glow;
				using (var scene = new RenderScene(size: size))
				{
					scene.SetCamera(Vector3.zero, Vector3.forward, fieldOfView);
					scene.UseSpotLightProfiles(profile);
					scene.AddLight(lightPosition, Quaternion.LookRotation(lightDirection), data, 1);
					for (var y = 0; y < size; y++)
					for (var x = 0; x < size; x++)
						rays.Add(scene.PixelRay(x, y));

					glow = scene.RenderLightContribution(() => AssertDrewProfiled()(scene.Feature.SpotLightRenderPass));
				}

				var reference = BruteForceGlow.Spot(rays, new BruteForceSpotLight(lightPosition, lightDirection, data), model, default);
				var threshold = 0.1f * reference.Max();
				var worst = 0f;
				var at = Vector2Int.zero;
				float Ratio(int x, int y)
				{
					var expected = reference[y * size + x];
					return expected > threshold ? glow.Pixel(x, y).g / expected : float.NaN;
				}

				for (var y = 0; y < size; y++)
				for (var x = 0; x < size; x++)
				{
					var here = Ratio(x, y);
					if (float.IsNaN(here))
						continue;

					var step = 0f;
					if (x + 1 < size && float.IsNaN(Ratio(x + 1, y)) == false)
						step = math.max(step, math.abs(Ratio(x + 1, y) - here));
					if (y + 1 < size && float.IsNaN(Ratio(x, y + 1)) == false)
						step = math.max(step, math.abs(Ratio(x, y + 1) - here));
					if (step > worst)
					{
						worst = step;
						at = new Vector2Int(x, y);
					}
				}

				TestContext.WriteLine($"CONTINUITY worst step of the profiled glow over the brute force: {worst:P2} at {at}");
				Assert.Less(worst, maximumStep, $"A jump in the profiled glow at {at}: a seam.");
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		/// <summary>
		/// Fast LODs of profiled lights, both candidates against the brute force, every LOD Fast: one table difference times
		/// the angular profile's mean (the default), and the table penumbra at every LOD
		/// (<see cref="FulumaSpotLightRenderPass.ProfiledFastAsAccurate"/>). Logs both (ACCURACY lines); the tolerances
		/// only catch a broken draw (the user's pick of the default rests on these numbers and the phones').
		/// </summary>
		[TestCase(0.7f, -3f, 0f, 6f, 1f, 0f, 0f, 4f)]
		[TestCase(0.7f, 0.6f, 0.3f, 7f, -0.15f, -0.05f, -1f, 1f)]
		[TestCase(0.7f, 0f, 0.8f, 2.9f, 0f, -0.42f, 0.9f, 4f)]
		[TestCase(0f, 0.3f, 0.2f, 3f, -0.1f, -0.05f, -1f, 1f)]
		[TestCase(0.9f, 0f, 0f, 4f, 0f, 0f, -1f, 1f)]
		public void Render_SpotProfile_Fast_BothCandidates(float anisotropy, float lx, float ly, float lz, float dx, float dy,
			float dz, float featureIntensity)
		{
			var profile = SpotProfile(anisotropy);
			var descriptor = BuiltInLodsWith(LightQuality.Fast);
			try
			{
				var model = new LightModel(ScatteringPhase.HenyeyGreenstein, anisotropy, DistanceFalloff.RangeScaled, LampGlare.None);
				foreach (var asAccurate in new[] { false, true })
				{
					TestContext.WriteLine(asAccurate ? "FAST AS ACCURATE (table penumbra)" : "FAST (one table difference x mean)");
					CompareWithBruteForce(lx, ly, lz, dx, dy, dz, 60f, tolerance: 1f, meanTolerance: asAccurate ? 0.03f : 0.6f,
						model: model, featureIntensity: featureIntensity, descriptor: descriptor, spotProfiles: new[] { profile },
						lightProfile: 1, profiledFastAsAccurate: asAccurate, afterLitRender: pass =>
						{
							Assert.AreEqual(asAccurate, pass.ProfiledFastAsAccurate);
							AssertDrewProfiled(LightQuality.Fast)(pass);
						});
				}
			}
			finally
			{
				Object.DestroyImmediate(descriptor);
				Object.DestroyImmediate(profile);
			}
		}

		/// <summary>
		/// The inner cone table through constant buffers (OpenGL ES 3's path), Henyey-Greenstein facing the lamp, against
		/// the brute force like the structured-buffer case.
		/// </summary>
		[Test]
		public void Render_InnerConeTable_ConstantBuffers_MatchesBruteForce()
		{
			var model = new LightModel(ScatteringPhase.HenyeyGreenstein, 0.8f, DistanceFalloff.RangeScaled, LampGlare.None);
			CompareWithBruteForce(0f, 0f, 4f, 0f, 0f, -1f, 60f, tolerance: 0.03f, model: model, bufferType: GpuBufferType.Constant,
				afterLitRender: pass => Assert.IsNotNull(pass.InnerTable, "Drawn with the table."));
		}

		/// <summary>
		/// The table turned on between the settle and a camera, with no slice for the spot lights yet: like point lights,
		/// they are skipped for that frame (no quadrature fallback: players keep only the table variant when it is on), and
		/// drawn with the table from the next frame, close to the quadrature picture.
		/// </summary>
		[Test]
		public void Render_InnerTableTurnedOnBetweenCameras_SkipsTheFrameThenDrawsWithIt()
		{
			using var scene = new RenderScene(size: 48);
			scene.SetCamera(Vector3.zero, Vector3.forward);
			scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.7f, DistanceFalloff.RangeScaled, LampGlare.None);
			scene.UseSpotLightLookupTable(false);
			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));

			var quadrature = scene.RenderLightContribution();

			Texture table = null;
			scene.OnNextCamera(() => scene.UseSpotLightLookupTable(true));
			var skipped = scene.RenderLightContribution(() => table = scene.Feature.SpotLightRenderPass.InnerTable);
			Assert.IsNull(table, "No slice yet.");
			Assert.AreEqual(0.0, Total(skipped), 1e-6, "Skipped for the frame.");

			var drawn = scene.RenderLightContribution(() => table = scene.Feature.SpotLightRenderPass.InnerTable);
			Assert.IsNotNull(table, "Drawn with the table from the next frame.");
			Assert.Greater(Total(quadrature), 0.0);
			Assert.AreEqual(Total(quadrature), Total(drawn), Total(quadrature) * 0.03);
		}

		// ---------- Spot light quality ----------

		// The views of Render_MatchesBruteForceIntegral. Tolerances (per pixel, mean) sit a little above the measured errors
		// (2026-11-30, worst / mean): side 8.2 / 3.5%, along 11.3 / 5.1%, inside 26.3 / 23.2% (dimmer: the ray starts
		// inside the cone, not on it), far 10.2 / 3.6%.
		[TestCase(-3f, 0f, 6f, 1f, 0f, 0f, 60f, 0.12f, 0.05f)]          // side view across the beam
		[TestCase(0f, 0.8f, 2.9f, 0f, -0.42f, 0.9f, 60f, 0.15f, 0.07f)] // along the beam, 25 degrees off axis
		[TestCase(0f, 0f, -2f, 0f, 0f, 1f, 60f, 0.30f, 0.26f)]          // camera inside the cone
		[TestCase(-3f, 0f, 20f, 1f, 0f, 0f, 25f, 0.14f, 0.05f)]         // camera far outside, zoomed in
		public void Render_Fast_MatchesBruteForceIntegral(float lx, float ly, float lz, float dx, float dy, float dz,
			float fieldOfView, float tolerance, float meanTolerance)
		{
			CompareFastWithBruteForce(lx, ly, lz, dx, dy, dz, fieldOfView, tolerance, meanTolerance);
		}

		// Drawn through the coarsest LOD: the ray's entry comes from the cone, not the inflated proxy.
		[TestCase(-3f, 0f, 6f, 1f, 0f, 0f)]
		[TestCase(-3f, 0f, 20f, 1f, 0f, 0f, 25f)]
		[TestCase(2f, -3f, 12f, -0.3f, 1f, 0.2f, 40f)]
		public void Render_FastCoarsestLod_MatchesBruteForceIntegral(float lx, float ly, float lz, float dx, float dy, float dz,
			float fieldOfView = 60f)
		{
			var descriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			descriptor.SetLods(new[]
			{
				new SpotLightProxyDescriptor(float.MaxValue, LightQuality.Fast, 16, 12, 9, 7, 4),
				new SpotLightProxyDescriptor(0f, LightQuality.Fast, 3)
			});

			try
			{
				// Measured: worst 8.2-10.2%, mean 3.5-3.9% (as with the finest LOD).
				CompareFastWithBruteForce(lx, ly, lz, dx, dy, dz, fieldOfView, 0.14f, 0.06f, descriptor);
			}
			finally
			{
				Object.DestroyImmediate(descriptor);
			}
		}

		[TestCase(-3f, 0f, 6f, 1f, 0f, 0f, 4f)]
		[TestCase(0f, -2f, 3f, 0.2f, 1f, 0.6f, 6f)]
		public void Render_FastOrthographic_MatchesBruteForceIntegral(float lx, float ly, float lz, float dx, float dy, float dz,
			float orthographicSize)
		{
			// Measured: worst 8.6-9.0%, mean 3.6-4.6%.
			CompareFastWithBruteForce(lx, ly, lz, dx, dy, dz, 60f, 0.13f, 0.06f, orthographicSize: orthographicSize);
		}

		// The views of Render_WideConePrecision_MatchesBruteForceIntegral. Measured: worst 6.5-38%, mean 6.2-25%: rays
		// through a wide cone mostly end on its range cap, not its side, where the one-sample profile is too dim.
		[TestCase(0f, 0f, 11f, 0f, 0f, -1f, 170f)]
		[TestCase(0f, 0f, 11f, 0f, 0f, -1f, 179.8f)]
		[TestCase(0f, 0f, 4f, 0f, 0f, 1f, 170f)]
		[TestCase(0f, 0f, 4f, 0f, 0f, 1f, 179.8f)]
		[TestCase(0.5f, -2f, 5f, 0.2f, 1f, -0.3f, 179.8f)]
		[TestCase(0f, -3f, 6f, 0f, 1f, 0f, 179.8f)]
		[TestCase(0f, 0f, -1f, 0f, 0f, 1f, 179.8f)]
		public void Render_FastWideConePrecision_MatchesBruteForceIntegral(float lx, float ly, float lz, float dx, float dy,
			float dz, float outerAngle)
		{
			CompareFastWithBruteForce(lx, ly, lz, dx, dy, dz, 60f, 0.42f, 0.28f, innerAngle: outerAngle - 20f,
				outerAngle: outerAngle, wideConePrecision: true);
		}

		// The cases of Render_LightModelVariant_MatchesBruteForceIntegral, with tolerances (per pixel, mean) a little above
		// the measured errors. Facing the lamp, Henyey-Greenstein's phase peaks inside the ray, where one sample misses it.
		[TestCase(ScatteringPhase.HenyeyGreenstein, 0.7f, DistanceFalloff.RangeScaled, LampGlare.None, -3f, 0f, 6f, 1f, 0f, 0f, 4f, 0.13f, 0.06f)]          // 8.9 / 3.7%
		[TestCase(ScatteringPhase.HenyeyGreenstein, 0.7f, DistanceFalloff.RangeScaled, LampGlare.None, 0f, 0.8f, 2.9f, 0f, -0.42f, 0.9f, 4f, 0.15f, 0.07f)] // 10.5 / 4.4%
		[TestCase(ScatteringPhase.HenyeyGreenstein, 0.7f, DistanceFalloff.RangeScaled, LampGlare.None, 0.6f, 0.3f, 7f, -0.15f, -0.05f, -1f, 1f, 0.38f, 0.19f)] // 33.5 / 15.7%
		[TestCase(ScatteringPhase.Isotropic, 0.7f, DistanceFalloff.Unity, LampGlare.None, -3f, 0f, 6f, 1f, 0f, 0f, 1f, 0.18f, 0.07f)]                    // 13.8 / 4.3%
		[TestCase(ScatteringPhase.Isotropic, 0.7f, DistanceFalloff.Unity, LampGlare.None, 0f, 0.8f, 2.9f, 0f, -0.42f, 0.9f, 1f, 0.27f, 0.16f)]           // 22.3 / 12.6%
		[TestCase(ScatteringPhase.Isotropic, 0.7f, DistanceFalloff.RangeScaled, LampGlare.Point, -3f, 0f, 6f, 1f, 0f, 0f, 1f, 0.12f, 0.06f)]             // 8.3 / 3.6%
		[TestCase(ScatteringPhase.HenyeyGreenstein, 0.7f, DistanceFalloff.Unity, LampGlare.Point, 0.6f, 0.3f, 7f, -0.15f, -0.05f, -1f, 1f, 0.47f, 0.30f)] // 42.6 / 25.9%
		public void Render_FastLightModelVariant_MatchesBruteForceIntegral(ScatteringPhase phase, float anisotropy,
			DistanceFalloff falloff, LampGlare glare, float lx, float ly, float lz, float dx, float dy, float dz,
			float featureIntensity, float tolerance, float meanTolerance)
		{
			CompareFastWithBruteForce(lx, ly, lz, dx, dy, dz, 60f, tolerance, meanTolerance,
				model: new LightModel(phase, anisotropy, falloff, glare), featureIntensity: featureIntensity);
		}

		// The setups of Render_ClipBoxes_MatchBruteForceIntegral: one sample per piece of the region. A piece that ends on
		// a box face breaks the one-sample profile's assumption (the angular falloff is 0 at both ends), so glow next to a
		// face is too dim. Tolerances (per pixel, mean) a little above the measured errors (worst / mean).
		[TestCase("KeepLowerPart", 0.40f, 0.07f)]     // 35.2 / 4.8%
		[TestCase("SubtractMiddle", 0.50f, 0.11f)]    // 45.7 / 8.6%
		[TestCase("LShapedRoom", 0.12f, 0.04f)]       // 8.5 / 2.4%
		[TestCase("KeepMinusCutOut", 0.55f, 0.13f)]   // 50.4 / 10.4%
		[TestCase("CutOutThenKeep", 0.55f, 0.13f)]    // 50.4 / 10.4%
		[TestCase("CutOutOutsideRoom", 0.40f, 0.07f)] // 35.2 / 4.8%
		[TestCase("TwoRoomsApart", 0.60f, 0.46f)]     // 55.8 / 42.8%
		[TestCase("TwoCutOuts", 0.42f, 0.10f)]        // 37.7 / 7.4%
		[TestCase("RoomTwoPillars", 0.50f, 0.15f)]    // 45.1 / 12.4%
		public void Render_FastClipBoxes_MatchBruteForceIntegral(string setup, float tolerance, float meanTolerance)
		{
			var boxes = ClipBoxSetup(setup);
			CompareFastWithBruteForce(0f, -2.5f, 6f, 0f, 1f, 0f, 60f, tolerance, meanTolerance,
				clipBoxes: scene => AddClipBoxes(scene, boxes), region: ClipRegion.From(boxes));
		}

		[TestCase("KeepLowerPart", 0.05f, 0.03f)]     // 2.1 / 1.0%
		[TestCase("KeepMinusCutOut", 0.54f, 0.15f)]   // 49.3 / 12.6%
		[TestCase("TwoCutOuts", 0.10f, 0.04f)]        // 6.2 / 2.7%
		[TestCase("RoomTwoPillars", 0.50f, 0.13f)]    // 44.9 / 10.9%
		public void Render_FastClipBoxesOrthographic_MatchBruteForceIntegral(string setup, float tolerance, float meanTolerance)
		{
			var boxes = ClipBoxSetup(setup);
			CompareFastWithBruteForce(0f, -2.5f, 6f, 0f, 1f, 0f, 60f, tolerance, meanTolerance, orthographicSize: 4f,
				clipBoxes: scene => AddClipBoxes(scene, boxes), region: ClipRegion.From(boxes));
		}

		// The general variant integrates the same pieces as the dedicated ones: the same errors.
		[TestCase("KeepLowerPart", 0.40f, 0.07f)]
		[TestCase("KeepMinusCutOut", 0.55f, 0.13f)]
		[TestCase("TwoCutOuts", 0.42f, 0.10f)]
		public void Render_FastGeneralClipVariant_MatchesBruteForceIntegral(string setup, float tolerance, float meanTolerance)
		{
			var boxes = ClipBoxSetup(setup);
			CompareFastWithBruteForce(0f, -2.5f, 6f, 0f, 1f, 0f, 60f, tolerance, meanTolerance,
				clipBoxes: scene => AddClipBoxes(scene, boxes), region: ClipRegion.From(boxes),
				forceGeneralClipVariant: true);
		}

		/// <summary>
		/// LOD 0 Accurate, LOD 1 Fast: a far light draws with LOD 1's Fast material and a near one with LOD 0's Accurate
		/// one, and together they match the sum of the single-quality renders.
		/// </summary>
		[Test]
		public void Render_MixedQualities_DrawEachLodWithItsQuality()
		{
			const int size = 64;
			var mixed = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			mixed.SetLods(new[]
			{
				new SpotLightProxyDescriptor(1.0f, LightQuality.Accurate, 16, 12, 9, 7, 4),
				new SpotLightProxyDescriptor(0f, LightQuality.Fast, 10, 7, 4)
			});
			var accurate = BuiltInLodsWith(LightQuality.Accurate);
			var fast = BuiltInLodsWith(LightQuality.Fast);

			try
			{
				LightContribution Render(SpotLightProxyArrayDescriptor descriptor, bool near, bool far,
					System.Action<FulumaSpotLightRenderPass> check = null)
				{
					using var scene = new RenderScene(size: size);
					scene.UseProxyDescriptor(descriptor);
					if (near)
						scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
					if (far)
						scene.AddLight(new Vector3(2f, 1f, 25f), Quaternion.LookRotation(new Vector3(-0.3f, 1f, 0.2f)));

					return scene.RenderLightContribution(() => check?.Invoke(scene.Feature.SpotLightRenderPass));
				}

				var both = Render(mixed, true, true, pass =>
				{
					Assert.AreEqual(LightQuality.Accurate, pass.LodQuality(0));
					Assert.AreEqual(LightQuality.Fast, pass.LodQuality(1));
					TestContext.WriteLine($"LOD 0: {pass.Culler.OutsideDraw(LightTransformMode.Static, 0).length}, " +
					                      $"LOD 1: {pass.Culler.OutsideDraw(LightTransformMode.Static, 1).length}, " +
					                      $"inside: {pass.Culler.InsideDraw(LightTransformMode.Static, out _).length}");
					Assert.AreEqual(1, pass.Culler.OutsideDraw(LightTransformMode.Static, 0).length, "The near light should use LOD 0.");
					Assert.AreEqual(1, pass.Culler.OutsideDraw(LightTransformMode.Static, 1).length, "The far light should use LOD 1.");
					Assert.IsFalse(pass.StaticMaterial(LightQuality.Accurate, 0).IsKeywordEnabled("_FULUMA_ONE_SAMPLE"));
					Assert.IsTrue(pass.StaticMaterial(LightQuality.Fast, 0).IsKeywordEnabled("_FULUMA_ONE_SAMPLE"));
				});
				var nearAccurate = Render(accurate, true, false);
				var farFast = Render(fast, false, true);
				var nearFast = Render(fast, true, false);

				var mismatch = 0;
				var nearDiffers = 0;
				for (var y = 0; y < size; y++)
				for (var x = 0; x < size; x++)
				{
					var expected = nearAccurate.Pixel(x, y).g + farFast.Pixel(x, y).g;
					if (math.abs(both.Pixel(x, y).g - expected) > 1e-3f + 1e-3f * expected)
						mismatch++;
					if (math.abs(nearAccurate.Pixel(x, y).g - nearFast.Pixel(x, y).g) > 0.01f)
						nearDiffers++;
				}

				Assert.AreEqual(0, mismatch, "Pixels that differ from near (Accurate) + far (Fast).");
				Assert.Greater(nearDiffers, 0, "Accurate and Fast renders of the near light should differ somewhere.");
			}
			finally
			{
				Object.DestroyImmediate(mixed);
				Object.DestroyImmediate(accurate);
				Object.DestroyImmediate(fast);
			}
		}

		// ---------- Downsampled light buffer ----------

		/// <summary>
		/// The glow is smooth, so shading it at a fraction of the resolution and upscaling it should keep its overall
		/// brightness, and differ per pixel only by the upscale's blur. Open scene (no occluders), compared with a
		/// full-resolution render at 128x128. Measured (phase 1, bilinear): energy 98.3 / 97.7 / 95.3 / 89.8 %, mean
		/// absolute difference 5.4 / 11.2 / 23.5 / 49.2 % of the mean glow for 2x / 4x / 8x / 16x (scales 0.5 / 0.25 /
		/// 0.125 / 0.0625). Fractional ratios (0.75, 0.3) check that any scale works.
		/// </summary>
		[TestCase(0.75f, LightBufferUpsample.Bilinear, 0.03f, 0.08f)]
		[TestCase(0.5f, LightBufferUpsample.Bilinear, 0.03f, 0.08f)]
		[TestCase(0.3f, LightBufferUpsample.Bilinear, 0.05f, 0.15f)]
		[TestCase(0.25f, LightBufferUpsample.Bilinear, 0.05f, 0.15f)]
		[TestCase(0.125f, LightBufferUpsample.Bilinear, 0.08f, 0.30f)]
		[TestCase(0.0625f, LightBufferUpsample.Bilinear, 0.15f, 0.60f)]
		[TestCase(0.75f, LightBufferUpsample.DepthAware, 0.03f, 0.08f)]
		[TestCase(0.5f, LightBufferUpsample.DepthAware, 0.03f, 0.08f)]
		[TestCase(0.3f, LightBufferUpsample.DepthAware, 0.05f, 0.15f)]
		[TestCase(0.25f, LightBufferUpsample.DepthAware, 0.05f, 0.15f)]
		[TestCase(0.125f, LightBufferUpsample.DepthAware, 0.08f, 0.30f)]
		[TestCase(0.0625f, LightBufferUpsample.DepthAware, 0.15f, 0.60f)]
		public void Render_Downsampled_MatchesFullResolution(float scale, LightBufferUpsample upsample,
			float energyTolerance, float meanErrorTolerance)
		{
			const int size = 128;
			using var scene = new RenderScene(size: size);
			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
			scene.AddLight(new Vector3(2f, 1.5f, 9f), Quaternion.LookRotation(new Vector3(-0.3f, -1f, 0.4f)));

			var full = scene.RenderLightContribution();

			scene.UseLightBufferScale(scale);
			scene.UseLightBufferUpsample(upsample);
			var drawnWith = 0f;
			var low = scene.RenderLightContribution(() => drawnWith = scene.Feature.LightBufferPass?.Scale ?? LightBufferScaling.Full);

			var imageDirectory = System.Environment.GetEnvironmentVariable(ImageDirectoryVariable);
			if (string.IsNullOrEmpty(imageDirectory) == false)
			{
				full.SavePng(System.IO.Path.Combine(imageDirectory, "downsample_full.png"));
				low.SavePng(System.IO.Path.Combine(imageDirectory, $"downsample_{scale:0.####}_{upsample}.png"));
			}

			Assert.AreEqual(scale, drawnWith, "The pass should draw into the downsampled buffer.");
			Assert.AreEqual(0, low.BadPixelCount, "NaN, infinite or negative pixels.");

			double fullEnergy = 0, lowEnergy = 0, difference = 0;
			for (var y = 0; y < size; y++)
			for (var x = 0; x < size; x++)
			{
				var a = Luminance(full.Pixel(x, y));
				var b = Luminance(low.Pixel(x, y));
				fullEnergy += a;
				lowEnergy += b;
				difference += math.abs(a - b);
			}

			var energyError = math.abs((float)(lowEnergy / fullEnergy) - 1f);
			var meanError = (float)(difference / fullEnergy);
			TestContext.WriteLine($"DOWNSAMPLE {scale} {upsample}: energy {lowEnergy / fullEnergy:P1} of full resolution, " +
			                      $"mean absolute difference {meanError:P1} of the mean glow");

			Assert.Greater(fullEnergy, 1.0, "The test scene should glow.");
			Assert.Less(energyError, energyTolerance, "Total glow differs from full resolution.");
			Assert.Less(meanError, meanErrorTolerance, "Glow shape differs from full resolution.");
		}

		/// <summary>
		/// A wall in front of part of the beam: where the full-resolution image shows the wall (no glow), a downsampled
		/// buffer bleeds glow over it near the edge. The depth-aware upsample should cut that bleed well below bilinear's.
		/// </summary>
		[Test]
		public void Render_Downsampled_DepthAwareUpsample_BleedsLessOverEdges([Values(0.5f, 0.3f, 0.25f, 0.125f)] float scale)
		{
			const int size = 128;
			using var scene = new RenderScene(size: size);
			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
			scene.AddLight(new Vector3(1f, -2.5f, 7f), Quaternion.LookRotation(new Vector3(0.2f, 1f, 0.1f)));

			// Covers the left half of the view in front of both beams.
			scene.AddOccluder(new Vector3(-1.6f, 0f, 3f), new Vector3(3f, 8f, 0.2f));

			var full = scene.RenderLightContribution();

			scene.UseLightBufferScale(scale);
			scene.UseLightBufferUpsample(LightBufferUpsample.Bilinear);
			var bilinear = scene.RenderLightContribution();

			scene.UseLightBufferUpsample(LightBufferUpsample.DepthAware);
			var depthAware = scene.RenderLightContribution();

			var (bilinearBleed, bilinearError) = CompareWithReference(full, bilinear, size);
			var (depthAwareBleed, depthAwareError) = CompareWithReference(full, depthAware, size);

			TestContext.WriteLine($"EDGES {scale}: bleed over the wall (fraction of the total glow) bilinear {bilinearBleed:P2}, " +
			                      $"depth-aware {depthAwareBleed:P2}; mean absolute difference bilinear {bilinearError:P1}, depth-aware {depthAwareError:P1}");

			var imageDirectory = System.Environment.GetEnvironmentVariable(ImageDirectoryVariable);
			if (string.IsNullOrEmpty(imageDirectory) == false)
			{
				full.SavePng(System.IO.Path.Combine(imageDirectory, "edges_full.png"));
				bilinear.SavePng(System.IO.Path.Combine(imageDirectory, $"edges_{scale:0.####}_bilinear.png"));
				depthAware.SavePng(System.IO.Path.Combine(imageDirectory, $"edges_{scale:0.####}_depthaware.png"));
			}

			Assert.Greater(bilinearBleed, 0.001f, "The scene should make a bilinear upscale bleed over the wall.");
			Assert.Less(depthAwareBleed, bilinearBleed * 0.5f, "The depth-aware upsample should bleed far less over the wall.");
			Assert.LessOrEqual(depthAwareError, bilinearError, "The depth-aware upsample should be at least as close to full resolution.");
		}

		/// <summary>
		/// The downsampled depth keeps each block's farthest surface (or nearest, on half the texels with the depth-aware
		/// upsample), so a wall covering whole blocks still hides the light (only blocks straddling its edges can leak).
		/// </summary>
		[Test]
		public void Render_Downsampled_OccluderStillHidesTheLight([Values(0.5f, 0.3f, 0.25f, 0.125f, 0.0625f)] float scale)
		{
			using var scene = new RenderScene(size: 128);
			scene.UseLightBufferScale(scale);

			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
			scene.AddOccluder(new Vector3(0f, 0f, 3f), new Vector3(4f, 4f, 0.2f));

			var glow = scene.RenderLightContribution();

			Assert.Less(Luminance(glow.Center), 1e-4f, "Glow leaked through the wall in the middle of it.");
		}

		[Test]
		public void Render_Downsampled_WithMsaa_StillGlows()
		{
			using var scene = new RenderScene(msaaSamples: 4, size: 128);
			scene.UseLightBufferScale(0.25f);
			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));

			var glow = scene.RenderLightContribution();

			Assert.Greater(Luminance(glow.Center), 1e-3f);
			Assert.AreEqual(0, glow.BadPixelCount);
		}

		// ---------- Near-plane fade ----------

		[Test]
		public void NearPlaneFade_SetsTheScaleOnBothMaterials()
		{
			using var scene = new RenderScene();
			scene.UseLightBufferScale(0.5f);
			var pass = scene.Feature.SpotLightRenderPass;

			scene.UseNearPlaneFade(true, 0.25f);
			Assert.AreEqual(4f, pass.Material.GetFloat("_FulumaNearFadeScale"));
			Assert.AreEqual(4f, pass.LowResolutionMaterial.GetFloat("_FulumaNearFadeScale"));

			scene.UseNearPlaneFade(false, 0.25f);
			Assert.AreEqual(1e9f, pass.Material.GetFloat("_FulumaNearFadeScale"));
			Assert.AreEqual(1e9f, pass.LowResolutionMaterial.GetFloat("_FulumaNearFadeScale"));
		}

		/// <summary>
		/// The fade only touches proxy fragments within its distance of the near plane: lights away from the camera
		/// look exactly the same with it on.
		/// </summary>
		[Test]
		public void NearPlaneFade_LeavesLightsAwayFromTheCameraUnchanged()
		{
			using var scene = new RenderScene(size: 128);
			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
			scene.AddLight(new Vector3(2f, 1.5f, 9f), Quaternion.LookRotation(new Vector3(-0.3f, -1f, 0.4f)));

			var off = scene.RenderLightContribution();
			scene.UseNearPlaneFade(true, 0.5f);
			var on = scene.RenderLightContribution();

			var (_, difference) = CompareWithReference(off, on, 128);
			Assert.Less(difference, 1e-4f, "Lights away from the near plane shouldn't change.");
		}

		/// <summary>
		/// A short light whose apex is at the camera: its proxy (inside pass) lies within the fade distance of the near
		/// plane, so the fade dims it, smoothly and without invalid pixels.
		/// </summary>
		[Test]
		public void NearPlaneFade_DimsALightAtTheCamera()
		{
			using var scene = new RenderScene(size: 128);
			var data = RenderScene.DefaultTestLight();
			data.Range = 0.5f;
			data.Intensity = 20f;
			scene.AddLight(new Vector3(0f, 0f, 0.05f), Quaternion.LookRotation(Vector3.forward), data);

			var off = scene.RenderLightContribution();
			scene.UseNearPlaneFade(true, 0.5f);
			var on = scene.RenderLightContribution();

			double offEnergy = 0, onEnergy = 0;
			for (var y = 0; y < 128; y++)
			for (var x = 0; x < 128; x++)
			{
				offEnergy += Luminance(off.Pixel(x, y));
				onEnergy += Luminance(on.Pixel(x, y));
			}

			TestContext.WriteLine($"NEAR FADE: glow with the fade {onEnergy / offEnergy:P1} of without");
			Assert.Greater(offEnergy, 1.0, "The test light should glow.");
			Assert.AreEqual(0, on.BadPixelCount);
			Assert.Less(onEnergy, offEnergy * 0.95, "The fade should dim a light right at the near plane.");
			Assert.Greater(onEnergy, 0.0, "The fade shouldn't remove the light entirely.");
		}

		/// <summary>
		/// With LargeOnly, small lights draw at full resolution and large ones through the downsampled buffer: the image is
		/// the small light rendered at full resolution plus the large light rendered downsampled.
		/// </summary>
		[Test]
		public void Render_LargeLightsOnly_IsSmallLightsAtFullResolutionPlusLargeLightsDownsampled()
		{
			const int size = 128;
			const float scale = 0.25f;

			LightContribution smallFull, largeDownsampled, split;
			var lowResolutionRecorded = false;

			using (var scene = new RenderScene(size: size))
			{
				AddSmallTestLight(scene);
				smallFull = scene.RenderLightContribution();
			}

			using (var scene = new RenderScene(size: size))
			{
				scene.UseLightBufferScale(scale);
				AddLargeTestLight(scene);
				largeDownsampled = scene.RenderLightContribution();
			}

			using (var scene = new RenderScene(size: size))
			{
				scene.UseLightBufferScale(scale);
				scene.UseLightBufferLights(LightBufferLights.LargeOnly);
				AddSmallTestLight(scene);
				AddLargeTestLight(scene);
				split = scene.RenderLightContribution(() =>
					lowResolutionRecorded = scene.Feature.LightBufferPass?.LastRecordedLowResolutionPasses ?? false);
			}

			double expectedTotal = 0, difference = 0, smallTotal = 0;
			for (var y = 0; y < size; y++)
			for (var x = 0; x < size; x++)
			{
				var small = Luminance(smallFull.Pixel(x, y));
				var expected = small + Luminance(largeDownsampled.Pixel(x, y));
				expectedTotal += expected;
				smallTotal += small;
				difference += math.abs(Luminance(split.Pixel(x, y)) - expected);
			}

			var error = (float)(difference / expectedTotal);
			TestContext.WriteLine($"LARGE ONLY: small light {smallTotal / expectedTotal:P1} of the glow, " +
			                      $"difference from small at full res + large downsampled {error:P3}");

			Assert.IsTrue(lowResolutionRecorded, "A camera seen for the first time should get the downsampled buffer's passes.");
			Assert.AreEqual(0, split.BadPixelCount, "NaN, infinite or negative pixels.");
			Assert.Greater(smallTotal, 0.01 * expectedTotal, "The small light should glow visibly.");
			Assert.Less(error, 0.005f, "The split render should equal its two halves.");
		}

		/// <summary>
		/// RenderGraph: culling finishes after the graph is recorded, so whether the downsampled buffer's passes are
		/// recorded depends on the camera's previous culling. Without large lights there, they're skipped and the
		/// full-resolution pass draws everything: a large light appearing in that frame is drawn at full resolution, never
		/// lost; the frame after, it goes through the buffer. Compatibility path: the pass waits for this frame's culling,
		/// so the buffer's passes are recorded exactly in the frames with large lights.
		/// </summary>
		[Test]
		public void Render_LargeLightsOnly_SkipsTheBufferWithoutLargeLights()
		{
			const int size = 128;

			LightContribution smallReference, bothReference;

			using (var scene = new RenderScene(size: size))
			{
				AddSmallTestLight(scene);
				smallReference = scene.RenderLightContribution();
				AddLargeTestLight(scene);
				bothReference = scene.RenderLightContribution();
			}

			using var split = new RenderScene(size: size);
			split.UseLightBufferScale(0.25f);
			split.UseLightBufferLights(LightBufferLights.LargeOnly);
			AddSmallTestLight(split);

			var recorded = false;
			var compatibility = false;
			LightContribution Render() => split.RenderLightContribution(() =>
			{
				recorded = split.Feature.LightBufferPass?.LastRecordedLowResolutionPasses ?? false;
				compatibility = split.Feature.SpotLightRenderPass.UsesCompatibilityPath;
			});

			var first = Render();
			Assert.AreEqual(compatibility == false, recorded,
				compatibility ? "No large lights: no buffer passes." : "First frame of a camera: the buffer's passes are recorded.");
			AssertMatches(smallReference, first, size, 0.005f, "First frame");

			var second = Render();
			Assert.IsFalse(recorded, "No large lights (in the last frame): no buffer passes.");
			AssertMatches(smallReference, second, size, 0.005f, "Without buffer passes");

			AddLargeTestLight(split);
			var third = Render();
			if (compatibility)
			{
				Assert.IsTrue(recorded, "A large light this frame: the buffer's passes are recorded.");
				AssertMatches(bothReference, third, size, 0.15f, "A large light appearing, through the buffer");
				return;
			}

			Assert.IsFalse(recorded, "The last frame still had no large lights.");
			AssertMatches(bothReference, third, size, 0.005f, "A large light appearing without buffer passes (full resolution)");

			var fourth = Render();
			Assert.IsTrue(recorded, "The last frame had a large light: the buffer's passes are back.");
			AssertMatches(bothReference, fourth, size, 0.15f, "The large light through the buffer");
		}

		/// <summary>
		/// Light Intensity 0 skips the feature for every camera: no culling runs and nothing is drawn. Turning it back up
		/// draws the same picture as before, from the next frame, without recreating the pass.
		/// </summary>
		[Test]
		public void Render_ZeroLightIntensity_SkipsTheFeature()
		{
			const int size = 64;
			using var scene = new RenderScene(size: size);
			AddLargeTestLight(scene);
			var lit = scene.RenderLightContribution();
			var pass = scene.Feature.SpotLightRenderPass;

			scene.Feature.LightIntensity = 0f;
			Saesentsessis.Fuluma.Profiling.FulumaProfiling.LastVisibleSpotLights = -1;
			var dark = scene.RenderLightContribution();

			Assert.AreEqual(-1, Saesentsessis.Fuluma.Profiling.FulumaProfiling.LastVisibleSpotLights, "No culling should run.");
			var brightest = 0f;
			for (var y = 0; y < size; y++)
			for (var x = 0; x < size; x++)
				brightest = math.max(brightest, Luminance(dark.Pixel(x, y)));
			Assert.AreEqual(0f, brightest, "Nothing should be drawn.");

			scene.Feature.LightIntensity = 1f;
			var again = scene.RenderLightContribution();
			Assert.AreSame(pass, scene.Feature.SpotLightRenderPass, "The intensity shouldn't recreate the pass.");
			AssertMatches(lit, again, size, 0.005f, "Light Intensity back to 1");
		}

		/// <summary>
		/// With every light in the buffer: a camera that sees no lights skips the buffer's passes (its downsample and
		/// composite are whole-screen work). Compatibility path: decided from this frame's culling. RenderGraph: from the
		/// last frame's, and only where the full-resolution pass that stands in has its scene depth without an extra copy
		/// (depth input attachment); a light appearing then is drawn at full resolution for one frame.
		/// </summary>
		[Test]
		public void Render_LightBuffer_SkippedWhileNoLightIsVisible()
		{
			const int size = 128;

			LightContribution fullReference, bufferReference;
			using (var scene = new RenderScene(size: size))
			{
				AddLargeTestLight(scene);
				fullReference = scene.RenderLightContribution();
				scene.UseLightBufferScale(0.25f);
				bufferReference = scene.RenderLightContribution();
			}

			using var buffered = new RenderScene(size: size);
			buffered.UseLightBufferScale(0.25f);

			// Behind the camera, pointing away: in the store, never visible.
			buffered.AddLight(new Vector3(0f, 0f, -40f), Quaternion.LookRotation(Vector3.back));

			var recorded = false;
			var compatibility = false;
			var fallback = false;
			LightContribution Render() => buffered.RenderLightContribution(() =>
			{
				var pass = buffered.Feature.SpotLightRenderPass;
				recorded = buffered.Feature.LightBufferPass?.LastRecordedLowResolutionPasses ?? false;
				compatibility = pass.UsesCompatibilityPath;
				fallback = pass.UsesDepthInputAttachment || pass.UsesSceneDepth == false;
			});

			var first = Render();
			Assert.AreEqual(compatibility == false, recorded,
				compatibility ? "Nothing visible: no buffer passes." : "First frame of a camera: the buffer's passes are recorded.");
			Assert.AreEqual(0, first.BadPixelCount);

			Render();
			Assert.AreEqual(compatibility == false && fallback == false, recorded,
				"Nothing visible (in the last frame): no buffer passes, unless the full-resolution stand-in would need a depth copy.");

			AddLargeTestLight(buffered);
			var appearing = Render();
			if (compatibility || fallback == false)
			{
				Assert.IsTrue(recorded, "The buffer's passes are recorded.");
				AssertMatches(bufferReference, appearing, size, 0.01f, "A light appearing, through the buffer");
				return;
			}

			Assert.IsFalse(recorded, "The last frame had no visible light: full resolution.");
			AssertMatches(fullReference, appearing, size, 0.005f, "A light appearing at full resolution");

			var next = Render();
			Assert.IsTrue(recorded, "The last frame had a visible light: the buffer's passes are back.");
			AssertMatches(bufferReference, next, size, 0.01f, "The light through the buffer");
		}

		// Looking along the beam from behind the light, view direction pitched 25 degrees from the light axis
		// (reported artifact setup). Only runs when FULUMA_TEST_IMAGE_DIR is set.
		[Test]
		public void Render_ShallowAngleViews_SavesSheet()
		{
			var directory = ImageDirectoryOrIgnore("the shallow-angle views");

			const int tile = 384;
			float[] distances = { 1f, 3f, 6f };
			(float inner, float outer)[] angles = { (30f, 60f), (20f, 30f) };

			var sheet = new ContactSheet(tile, columns: distances.Length, rows: angles.Length);

			var viewDirection = new Vector3(0f, -math.sin(math.radians(25f)), math.cos(math.radians(25f)));
			var toApex = new Vector3(0f, -math.sin(math.radians(15f)), math.cos(math.radians(15f)));

			for (var row = 0; row < angles.Length; row++)
			for (var column = 0; column < distances.Length; column++)
			{
				using var scene = new RenderScene(size: tile);

				// The apex sits 10 degrees above the view center.
				var cameraPosition = -toApex * distances[column];
				scene.SetCamera(cameraPosition, cameraPosition + viewDirection);

				var data = RenderScene.DefaultTestLight();
				data.InnerAngleDegrees = angles[row].inner;
				data.OuterAngleDegrees = angles[row].outer;
				data.Color = new Color32(255, 170, 60, 255);
				scene.AddLight(Vector3.zero, Quaternion.LookRotation(Vector3.forward), data);

				var glow = scene.RenderLightContribution();
				TestContext.WriteLine($"Distance {distances[column]} angles {angles[row]}: max {glow.MaxLuminance:F3}, bad {glow.BadPixelCount}");

				sheet.Place(column, row, glow.Tonemapped());
			}

			sheet.Save(System.IO.Path.Combine(directory, "shallow.png"));
		}

		// ---------- Benchmark (only runs when FULUMA_BENCHMARK is set) ----------

		/// <summary>
		/// GPU cost of many large overlapping lights: 64 lights fill a 1024x1024 HDR target from inside and outside their
		/// cones. Reports the median per-frame time with lights minus without, over several runs. For comparing shader
		/// changes on one machine, not an absolute budget. Downsampled, the time includes the depth downsample and the
		/// composite (neither runs without lights).
		/// </summary>
		[Test]
		public void Benchmark_ManyOverlappingLights([Values(1f, 0.75f, 0.5f, 0.3f, 0.25f, 0.125f, 0.0625f, 0.03f, 0.01f)] float scale,
			[Values(LightBufferUpsample.DepthAware, LightBufferUpsample.Bilinear)] LightBufferUpsample upsample)
		{
			IgnoreUnlessBenchmarking();
			var downsampled = LightBufferScaling.IsDownsampled(scale);
			if (downsampled == false && upsample != LightBufferUpsample.DepthAware)
				Assert.Ignore("Full resolution has no upsample.");

			using var scene = new RenderScene(size: 1024);
			scene.SetCamera(new Vector3(0f, 0f, -1f), new Vector3(0f, 0f, 6f), 70f);
			if (downsampled)
			{
				scene.UseLightBufferScale(scale);
				scene.UseLightBufferUpsample(upsample);
			}

			var data = RenderScene.DefaultTestLight();
			data.InnerAngleDegrees = 30f;
			data.OuterAngleDegrees = 60f;

			var random = new System.Random(1234);
			for (var i = 0; i < 64; i++)
			{
				var position = new Vector3((float)random.NextDouble() * 8f - 4f, (float)random.NextDouble() * 6f - 3f, (float)random.NextDouble() * 6f - 2f);
				var direction = new Vector3((float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.5f, (float)random.NextDouble() + 0.2f);
				scene.AddLight(position, Quaternion.LookRotation(direction), data);
			}

			var samples = MeasureLightCost(scene);
			var median = samples[samples.Count / 2];
			TestContext.WriteLine($"BENCHMARK 64 lights @1024x1024, light buffer scale {scale} {upsample}, on {SystemInfo.graphicsDeviceName} ({SystemInfo.graphicsDeviceType}): " +
			                      $"median {median:F3} ms/frame for the lights, runs [{string.Join(", ", samples.Select(x => x.ToString("F3")))}]");
		}

		/// <summary>
		/// GPU cost of the wide-cone intersection variant: the 64 overlapping lights of
		/// <see cref="Benchmark_ManyOverlappingLights"/> at full resolution, with the variant off and on (alternating runs,
		/// so drift affects both), and with every light widened to 170 degrees.
		/// </summary>
		[Test]
		public void Benchmark_WideConePrecision([Values(60f, 170f)] float outerAngle)
		{
			IgnoreUnlessBenchmarking();

			using var scene = new RenderScene(size: 1024);
			scene.SetCamera(new Vector3(0f, 0f, -1f), new Vector3(0f, 0f, 6f), 70f);

			var data = RenderScene.DefaultTestLight();
			data.OuterAngleDegrees = outerAngle;
			data.InnerAngleDegrees = outerAngle * 0.5f;

			var random = new System.Random(1234);
			for (var i = 0; i < 64; i++)
			{
				var position = new Vector3((float)random.NextDouble() * 8f - 4f, (float)random.NextDouble() * 6f - 3f, (float)random.NextDouble() * 6f - 2f);
				var direction = new Vector3((float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.5f, (float)random.NextDouble() + 0.2f);
				scene.AddLight(position, Quaternion.LookRotation(direction), data);
			}

			var off = new List<double>();
			var on = new List<double>();
			for (var round = 0; round < 3; round++)
			{
				scene.UseWideConePrecision(false);
				off.AddRange(MeasureLightCost(scene, runs: 3));
				scene.UseWideConePrecision(true);
				on.AddRange(MeasureLightCost(scene, runs: 3));
			}

			off.Sort();
			on.Sort();
			var medianOff = off[off.Count / 2];
			var medianOn = on[on.Count / 2];
			TestContext.WriteLine($"BENCHMARK wide cone precision, 64 lights {outerAngle} degrees @1024x1024 on {SystemInfo.graphicsDeviceName}: " +
			                      $"off {medianOff:F3} ms, on {medianOn:F3} ms ({(medianOn / medianOff - 1) * 100:+0.0;-0.0}%)");
		}

		/// <summary>
		/// 64 lights 10-16 units away (the camera is outside every light volume) behind a wall that hides most of them.
		/// Measures how much work is spent on light pixels that end up occluded.
		/// </summary>
		[Test]
		public void Benchmark_LightsBehindWall()
		{
			IgnoreUnlessBenchmarking();

			using var scene = new RenderScene(size: 1024);
			scene.SetCamera(new Vector3(0f, 0f, -1f), new Vector3(0f, 0f, 6f), 70f);
			scene.AddOccluder(new Vector3(-1.5f, 0f, 6f), new Vector3(14f, 12f, 0.2f));

			var data = RenderScene.DefaultTestLight();
			data.Range = 6f;
			data.InnerAngleDegrees = 30f;
			data.OuterAngleDegrees = 60f;

			var random = new System.Random(4321);
			for (var i = 0; i < 64; i++)
			{
				var position = new Vector3((float)random.NextDouble() * 12f - 6f, (float)random.NextDouble() * 8f - 4f, (float)random.NextDouble() * 6f + 10f);
				var direction = new Vector3((float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 1.2f);
				scene.AddLight(position, Quaternion.LookRotation(direction), data);
			}

			var samples = MeasureLightCost(scene);
			var median = samples[samples.Count / 2];
			TestContext.WriteLine($"BENCHMARK behind wall, 64 lights @1024x1024 on {SystemInfo.graphicsDeviceName} ({SystemInfo.graphicsDeviceType}): " +
			                      $"median {median:F3} ms/frame for the lights, runs [{string.Join(", ", samples.Select(x => x.ToString("F3")))}]");
		}

		private int CountMaterials()
			=> Resources.FindObjectsOfTypeAll<Material>().Count(m => m.shader == _shader);
	}
}

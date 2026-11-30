using System.Linq;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Buffers;
using Saesentsessis.Fuluma.Rendering.Culling;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// <see cref="FulumaPointLightRenderPass"/>: building and releasing it, and point lights drawn through the project's
	/// renderer against a brute-force integral of the model, at full resolution, through the light buffer, next to spot
	/// lights, dynamic, through a coarse LOD and with Fast shading.
	/// </summary>
	public class FulumaPointLightRenderPassTests
	{
		private const string ShaderName = "Hidden/Fuluma/Analytical/PointLight";
		private const int Size = 48;

		private LightStore _store;
		private Shader _shader;

		private static int CountProxyMeshes()
			=> Resources.FindObjectsOfTypeAll<Mesh>().Count(m => m.name == PointLightProxyMeshBuilder.MeshName);

		private int CountMaterials() => Resources.FindObjectsOfTypeAll<Material>().Count(m => m.shader == _shader);

		/// <summary>
		/// The glow along a ray by brute force (midpoint rule in s, 20000 steps over the chord in front of the camera): the
		/// shader's model for a white light of intensity 1 at <paramref name="lightPosition"/>.
		/// </summary>
		private static double BruteForce(Ray ray, Vector3 lightPosition, float range, double g, bool unityFalloff, bool pointLamp,
			System.Func<Vector3, bool> inRegion = null)
		{
			var origin = (double3)(float3)(ray.origin - lightPosition);
			var direction = math.normalize((double3)(float3)ray.direction);
			double r = range;

			var tClosest = -math.dot(origin, direction);
			var closest = origin + direction * tClosest;
			var h2 = math.dot(closest, closest);
			if (h2 >= r * r)
				return 0.0;

			var half = math.sqrt(r * r - h2);
			var near = math.max(tClosest - half, 0.0);
			var far = tClosest + half;
			if (far <= near)
				return 0.0;

			// The lamp size pads h (FULUMA_SOURCE_RADIUS), or keeps it above FULUMA_POINT_LAMP_MIN_H for a point lamp.
			var paddedH2 = pointLamp ? math.max(h2, 1e-8 * r * r) : h2 + 0.02 * 0.02 * r * r;

			const int steps = 20000;
			var ds = (far - near) / steps;
			var sum = 0.0;
			for (var i = 0; i < steps; i++)
			{
				var t = near + (i + 0.5) * ds;
				var s = t - tClosest;
				if (inRegion != null && inRegion(ray.origin + ray.direction.normalized * (float)t) == false)
					continue;

				var d2 = h2 + s * s;
				var x = d2 / (r * r);
				var window = unityFalloff ? math.saturate(1.0 - x * x) : math.saturate(1.0 - x);
				var phase = 1.0;
				if (g > 0.0)
				{
					var cos = -s / math.sqrt(math.max(d2, 1e-24));
					phase = (1.0 - g * g) / math.pow(1.0 + g * g - 2.0 * g * cos, 1.5);
				}

				sum += window * window * phase / (paddedH2 + s * s) * ds;
			}

			return unityFalloff ? sum : sum * r / (4.0 * math.PI_DBL);
		}

		/// <summary>
		/// One white point light seen from the origin along +z, against <see cref="BruteForce"/> on a grid of pixels: the
		/// worst relative error where the glow is at least 2% of the brightest compared pixel, fainter pixels within 1% of it.
		/// </summary>
		private static void CompareWithBruteForce(Vector3 lightPosition, float tolerance, float anisotropy = 0f,
			DistanceFalloff falloff = DistanceFalloff.RangeScaled, LampGlare glare = LampGlare.None,
			PointLightProxyArrayDescriptor descriptor = null, System.Action<FulumaPointLightRenderPass> afterLitRender = null,
			GpuBufferType? bufferType = null, bool smallConstantWindow = false, string clipBoxSetup = null,
			int clipBoxPieceLimit = FulumaSpotLightRenderPass.MinClipBoxPieces, float orthographicSize = 0f,
			bool forceGeneralClipVariant = false, float range = 4f, float totalTolerance = 0.01f, int msaaSamples = 1)
		{
			using var scene = new RenderScene(msaaSamples, Size);
			if (orthographicSize > 0f)
				scene.SetOrthographicCamera(Vector3.zero, Vector3.forward, orthographicSize);
			else
				scene.SetCamera(Vector3.zero, Vector3.forward);

			if (bufferType.HasValue)
				scene.UseGpuBufferType(bufferType.Value, smallConstantWindow);

			var phase = anisotropy > 0f ? ScatteringPhase.HenyeyGreenstein : ScatteringPhase.Isotropic;
			scene.UseScattering(phase, anisotropy, falloff, glare);
			if (descriptor != null)
			{
				scene.UsePointLightLods(true);
				scene.UsePointLightDescriptor(descriptor);
			}

			var data = RenderScene.DefaultTestPointLight();
			data.Range = range;
			System.Func<Vector3, bool> inRegion = null;
			if (clipBoxSetup != null)
			{
				var boxes = FulumaSpotLightRenderPassTests.ClipBoxSetup(clipBoxSetup);
				var references = new ClipBoxReference[boxes.Length];
				for (var i = 0; i < boxes.Length; i++)
					references[i] = new ClipBoxReference(scene.AddClipBox(boxes[i].placement, boxes[i].box), boxes[i].role);

				scene.UseClipBoxes(true, clipBoxPieceLimit);
				scene.AddPointLight(lightPosition, data, references);
				inRegion = point => FulumaSpotLightRenderPassTests.InClipRegion(boxes, point);
			}
			else
			{
				scene.AddPointLight(lightPosition, data);
			}

			scene.Feature.ForceGeneralClipVariant = forceGeneralClipVariant;
			var glow = scene.RenderLightContribution(() => afterLitRender?.Invoke(scene.Feature.PointLightRenderPass));
			scene.Feature.ForceGeneralClipVariant = false;

			// The compared pixels only (the brute force is the slow part).
			var expected = new double[Size * Size];
			for (var y = 1; y < Size; y += 3)
			for (var x = 1; x < Size; x += 3)
			{
				expected[y * Size + x] = BruteForce(scene.PixelRay(x, y), lightPosition, data.Range,
					phase == ScatteringPhase.HenyeyGreenstein ? scene.Feature.ScatteringAnisotropy : 0.0,
					falloff == DistanceFalloff.Unity, glare == LampGlare.Point, inRegion);
			}

			var brightest = expected.Max();
			Assert.Greater(brightest, 0.0, "The light should be in view.");

			var compared = 0;
			var worst = 0.0;
			var worstPixel = "";
			double renderedTotal = 0, expectedTotal = 0;
			for (var y = 1; y < Size; y += 3)
			for (var x = 1; x < Size; x += 3)
			{
				var reference = expected[y * Size + x];
				var rendered = (double)glow.Pixel(x, y).g; // white light: every channel carries the same value
				renderedTotal += rendered;
				expectedTotal += reference;
				if (reference < 0.02 * brightest)
				{
					Assert.Less(math.abs(rendered - reference), 0.01 * brightest, $"Pixel ({x}, {y}): {rendered:G5} vs {reference:G5}");
					continue;
				}

				compared++;
				var error = math.abs(rendered / reference - 1.0);
				if (error > worst)
				{
					worst = error;
					worstPixel = $"({x}, {y}): {rendered:G5} vs {reference:G5}";
				}
			}

			// The total too: below 2% of the brightest pixel only an absolute check applies, which a bright lamp makes loose.
			var totalError = math.abs(renderedTotal / expectedTotal - 1.0);
			TestContext.WriteLine($"{compared} pixels compared, worst relative error {worst:P2} at {worstPixel}, total {totalError:P3}");
			Assert.Greater(compared, 20, "The light should cover many pixels.");
			Assert.Less(worst, tolerance, $"Worst pixel {worstPixel}");
			Assert.Less(totalError, totalTolerance, "Total glow of the compared pixels.");
			Assert.AreEqual(0, glow.BadPixelCount, "NaN, infinite or negative pixels.");
		}

		/// <summary>
		/// The sum of the green channel: the total glow of white lights.
		/// </summary>
		private static double Total(LightContribution glow)
		{
			var total = 0.0;
			for (var y = 0; y < Size; y++)
			for (var x = 0; x < Size; x++)
				total += glow.Pixel(x, y).g;

			return total;
		}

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

		// ---------- Pass ----------

		[Test]
		public void Pass_CreateAndDispose_LeavesNothingBehind()
		{
			var meshes = CountProxyMeshes();
			var materials = CountMaterials();
			var mirrors = LightGpuMirror.MirrorCount;

			for (var i = 0; i < 10; i++)
			{
				var pass = new FulumaPointLightRenderPass(_store, _shader);
				Assert.IsTrue(pass.IsCreated);
				Assert.AreEqual(mirrors + 1, LightGpuMirror.MirrorCount);
				Assert.AreEqual(3, pass.LodCount, "The built-in set has three LODs.");
				pass.Dispose();
			}

			Assert.AreEqual(meshes, CountProxyMeshes());
			Assert.AreEqual(materials, CountMaterials());
			Assert.AreEqual(mirrors, LightGpuMirror.MirrorCount);
		}

		[Test]
		public void Pass_SharesTheStoresMirrorWithTheSpotLightPass()
		{
			var spot = new FulumaSpotLightRenderPass(_store, Shader.Find("Hidden/Fuluma/Analytical/SpotLight"));
			var point = new FulumaPointLightRenderPass(_store, _shader);
			try
			{
				Assert.AreSame(spot.Mirror, point.Mirror);
			}
			finally
			{
				point.Dispose();
				spot.Dispose();
			}
		}

		[Test]
		public void Pass_WithoutShader_LogsAnError_AndDrawsNothing()
		{
			LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("need a point light shader"));

			var pass = new FulumaPointLightRenderPass(_store, null);
			Assert.IsFalse(pass.IsCreated);
			pass.Dispose();
		}

		[Test]
		public void Pass_WithInvalidDescriptor_LogsAnError_AndUsesTheBuiltInLods()
		{
			var descriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
			descriptor.SetLods(new[] { PointLightProxyDescriptor.Banded(0f, LightQuality.Accurate, 2) }); // a band below 3 vertices
			LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("proxy descriptor is invalid"));

			var pass = new FulumaPointLightRenderPass(_store, _shader, proxyDescriptor: descriptor);
			try
			{
				Assert.IsTrue(pass.IsCreated);
				Assert.AreEqual(3, pass.LodCount);
			}
			finally
			{
				pass.Dispose();
				Object.DestroyImmediate(descriptor);
			}
		}

		[Test]
		public void Pass_WithoutLods_BuildsOneLod()
		{
			var pass = new FulumaPointLightRenderPass(_store, _shader, useLods: false);
			try
			{
				Assert.AreEqual(1, pass.LodCount);
				Assert.AreEqual(1, pass.ProxyMesh.subMeshCount);
			}
			finally
			{
				pass.Dispose();
			}
		}

		[Test]
		public void Pass_WithLightBuffer_AllLights_ReadsNoSceneDepthAtFullResolution()
		{
			var lightBuffer = FulumaLightBufferPass.TryCreate(null, 0.5f, LightBufferUpsample.DepthAware, LightBufferLights.All,
				LightBufferScaling.DefaultLargeLightScreenSize, useSceneDepth: true);
			var pass = new FulumaPointLightRenderPass(_store, _shader, lightBuffer: lightBuffer);
			try
			{
				Assert.IsFalse(pass.UsesDepthInputAttachment);
				Assert.AreEqual(UnityEngine.Rendering.Universal.ScriptableRenderPassInput.None,
					pass.input & UnityEngine.Rendering.Universal.ScriptableRenderPassInput.Depth);
				Assert.IsNotNull(pass.LowResolutionMaterial);
			}
			finally
			{
				pass.Dispose();
				lightBuffer.Dispose();
			}
		}

		// ---------- Rendering ----------

		// Isotropic scattering is exact in closed form; what's left is the half-float target (and the GPU's ~0.2%, see
		// PointLightShaderTests).
		[TestCase(0f, 0f, 7f, TestName = "Render_MatchesBruteForce(outside)")]
		[TestCase(1.5f, -0.5f, 9f, TestName = "Render_MatchesBruteForce(off axis)")]
		[TestCase(0.5f, -0.3f, 1.5f, TestName = "Render_MatchesBruteForce(camera inside)")]
		public void Render_MatchesBruteForce(float x, float y, float z)
		{
			CompareWithBruteForce(new Vector3(x, y, z), tolerance: 0.01f);
		}

		[Test]
		public void Render_UnityFalloffAndPointLamp_MatchBruteForce()
		{
			CompareWithBruteForce(new Vector3(0.5f, 0f, 7f), tolerance: 0.01f, falloff: DistanceFalloff.Unity);
			CompareWithBruteForce(new Vector3(0.5f, 0f, 7f), tolerance: 0.01f, glare: LampGlare.Point);
		}

		// Henyey-Greenstein: the closed form plus a 5-point estimate of the deviation (within 4% at g = 0.3 in
		// PointLightShaderTests).
		[TestCase(0f, 0f, 7f, TestName = "Render_HenyeyGreenstein_MatchesBruteForce(outside)")]
		[TestCase(0.5f, -0.3f, 1.5f, TestName = "Render_HenyeyGreenstein_MatchesBruteForce(camera inside)")]
		public void Render_HenyeyGreenstein_MatchesBruteForce(float x, float y, float z)
		{
			CompareWithBruteForce(new Vector3(x, y, z), tolerance: 0.05f, anisotropy: 0.3f);
		}

		// The proxy only decides which pixels run the shader: the coarsest octahedron (8 faces, inflated by sqrt 3) gives the
		// same picture. The light is far enough that the camera is outside the inflated proxy (range 4 x 1.73 plus the near
		// padding), else the inside pass draws it with LOD 0.
		[Test]
		public void Render_CoarsestLod_MatchesBruteForce()
		{
			var descriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
			descriptor.SetLods(new[]
			{
				PointLightProxyDescriptor.Octahedron(float.MaxValue, 3), // never reached: only for the inside pass
				PointLightProxyDescriptor.Octahedron(0f, 0)
			});

			try
			{
				var drawnWithLod1 = 0;
				CompareWithBruteForce(new Vector3(0f, 0f, 12f), tolerance: 0.01f, descriptor: descriptor,
					afterLitRender: pass => drawnWithLod1 = pass.Culler.OutsideDraw(LightTransformMode.Static, 1).length);
				Assert.AreEqual(1, drawnWithLod1, "The light should have been drawn with LOD 1.");
			}
			finally
			{
				Object.DestroyImmediate(descriptor);
			}
		}

		// Fast differs only in the Henyey-Greenstein estimate (3 points instead of 5). With g = 0.3 and the camera inside the
		// light, measured 8.5% at the worst pixel (2026-11-30; Accurate: 3.2%).
		[Test]
		public void Render_Fast_MatchesBruteForce()
		{
			var descriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
			descriptor.SetLods(new[] { PointLightProxyDescriptor.Octahedron(0f, 2, LightQuality.Fast) });

			try
			{
				var fast = false;
				CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.12f, anisotropy: 0.3f, descriptor: descriptor,
					totalTolerance: 0.05f, afterLitRender: pass => fast = pass.StaticMaterial(LightQuality.Fast, 0) != null);
				Assert.IsTrue(fast, "Henyey-Greenstein: the Fast LOD draws with the Fast variant.");
			}
			finally
			{
				Object.DestroyImmediate(descriptor);
			}
		}

		// Isotropic scattering is exact either way, so Fast LODs draw with the Accurate variant: no Fast material.
		[Test]
		public void Render_FastLod_Isotropic_DrawsWithTheAccurateVariant()
		{
			var descriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
			descriptor.SetLods(new[] { PointLightProxyDescriptor.Octahedron(0f, 2, LightQuality.Fast) });

			try
			{
				LightQuality quality = default;
				var fastMaterial = true;
				CompareWithBruteForce(new Vector3(0f, 0f, 7f), tolerance: 0.01f, descriptor: descriptor, afterLitRender: pass =>
				{
					quality = pass.LodQuality(0);
					fastMaterial = pass.StaticMaterial(LightQuality.Fast, 0) != null;
				});

				Assert.AreEqual(LightQuality.Accurate, quality);
				Assert.IsFalse(fastMaterial, "No Fast material with isotropic scattering.");
			}
			finally
			{
				Object.DestroyImmediate(descriptor);
			}
		}

		// The same model through constant buffers (OpenGL ES 3 and the like): records gathered per camera, bound in windows.
		[TestCase(false, TestName = "Render_ConstantBuffers_MatchBruteForce(device window)")]
		[TestCase(true, TestName = "Render_ConstantBuffers_MatchBruteForce(16 KB window)")]
		public void Render_ConstantBuffers_MatchBruteForce(bool smallWindow)
		{
			var storage = GpuBufferStorage.None;
			CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.01f, bufferType: GpuBufferType.Constant,
				smallConstantWindow: smallWindow, afterLitRender: pass => storage = pass.BufferStorage);
			Assert.AreEqual(GpuBufferStorage.Constant, storage);
			CompareWithBruteForce(new Vector3(0f, 0f, 7f), tolerance: 0.05f, anisotropy: 0.3f, bufferType: GpuBufferType.Constant,
				smallConstantWindow: smallWindow);
		}

		// More lights than one 16 KB window holds (512 records of 2 rows), static and dynamic, at every LOD: the draws split
		// into windows and give the picture structured buffers give.
		[TestCase(false, TestName = "Render_ConstantBuffers_ManyLights_MatchStructuredBuffers(static)")]
		[TestCase(true, TestName = "Render_ConstantBuffers_ManyLights_MatchStructuredBuffers(dynamic)")]
		public void Render_ConstantBuffers_ManyLights_MatchStructuredBuffers(bool dynamic)
		{
			LightContribution Render(GpuBufferType type, bool smallWindow, out int visible)
			{
				using var scene = new RenderScene(size: Size);
				scene.UseGpuBufferType(type, smallWindow);
				scene.UsePointLightLods(true);
				scene.UseDynamicLights(dynamic);

				var data = RenderScene.DefaultTestPointLight();
				data.Range = 0.4f;
				data.Intensity = 0.05f;
				for (var y = 0; y < 26; y++)
				for (var x = 0; x < 26; x++)
					scene.AddPointLight(new Vector3((x - 12.5f) * 0.5f, (y - 12.5f) * 0.5f, 8f + (x + y) % 5 * 3f), data);

				var count = 0;
				var glow = scene.RenderLightContribution(() => count = scene.Feature.PointLightRenderPass.Culler.Visible);
				visible = count;
				return glow;
			}

			var structured = Render(GpuBufferType.PreferStructured, false, out var structuredVisible);
			var constant = Render(GpuBufferType.Constant, true, out var constantVisible);

			Assert.AreEqual(structuredVisible, constantVisible);
			Assert.Greater(constantVisible, 512, "More lights than one 16 KB window holds.");
			for (var y = 0; y < Size; y++)
			for (var x = 0; x < Size; x++)
			{
				var expected = structured.Pixel(x, y).g;
				Assert.AreEqual(expected, constant.Pixel(x, y).g, 1e-3f + 0.002f * expected, $"Pixel ({x}, {y})");
			}
		}

		// ---------- Clip boxes ----------

		// The spot light tests' box setups around (0, 0, 6), on a point light there: each clip class's variant (and the
		// general walk) against the brute force over the same region. Every piece is integrated in closed form.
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
		public void Render_ClipBoxes_MatchBruteForce(string setup, int pieceLimit = FulumaSpotLightRenderPass.MinClipBoxPieces)
		{
			var clipped = false;
			CompareWithBruteForce(new Vector3(0f, 0.3f, 6f), tolerance: 0.02f, range: 3f, clipBoxSetup: setup,
				clipBoxPieceLimit: pieceLimit, afterLitRender: pass => clipped = pass.LastRecordedClipBoxes);
			Assert.IsTrue(clipped, "The clip box variants should have drawn the light.");
		}

		// Orthographic: the one- and two-box variants take the box-space ray origin from the interpolated term.
		[TestCase("KeepLowerPart")]
		[TestCase("KeepMinusCutOut")]
		[TestCase("TwoRoomsApart")]
		[TestCase("TwoCutOuts")]
		[TestCase("RoomTwoPillars")]
		public void Render_ClipBoxesOrthographic_MatchBruteForce(string setup)
		{
			CompareWithBruteForce(new Vector3(0f, 0.3f, 6f), tolerance: 0.02f, range: 3f, clipBoxSetup: setup,
				orthographicSize: 4f);
		}

		// Every class drawn with the general variant (as when culling doesn't sort by class): the same picture.
		[TestCase("KeepMinusCutOut")]
		[TestCase("TwoCutOuts")]
		public void Render_ClipBoxesGeneralVariant_MatchBruteForce(string setup)
		{
			CompareWithBruteForce(new Vector3(0f, 0.3f, 6f), tolerance: 0.02f, range: 3f, clipBoxSetup: setup,
				forceGeneralClipVariant: true);
		}

		// Through constant buffers: the camera's box table, references rewritten to it.
		[TestCase("KeepMinusCutOut", false)]
		[TestCase("RoomTwoPillars", false)]
		[TestCase("RoomTwoPillars", true)]
		public void Render_ClipBoxesConstantBuffers_MatchBruteForce(string setup, bool smallWindow)
		{
			CompareWithBruteForce(new Vector3(0f, 0.3f, 6f), tolerance: 0.02f, range: 3f, clipBoxSetup: setup,
				bufferType: GpuBufferType.Constant, smallConstantWindow: smallWindow);
		}

		// ---------- Audit follow-ups (2026-11-30) ----------

		// MSAA: the full-resolution draw reads the nearest of the depth samples; the glow is the same.
		[Test]
		public void Render_Msaa_MatchesBruteForce()
		{
			CompareWithBruteForce(new Vector3(0.5f, -0.3f, 6f), tolerance: 0.01f, msaaSamples: 4);
			CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.01f, msaaSamples: 4);
		}

		// Static and dynamic lights in one render through constant buffers: the record gather maps each kept light to its
		// pool across the pool boundary.
		[Test]
		public void Render_ConstantBuffers_MixedPools_MatchStructuredBuffers()
		{
			LightContribution Render(GpuBufferType type, out int visible)
			{
				using var scene = new RenderScene(size: Size);
				scene.UseGpuBufferType(type, smallConstantWindow: true);
				var data = RenderScene.DefaultTestPointLight();
				data.Range = 0.4f;
				data.Intensity = 0.05f;
				for (var y = 0; y < 26; y++)
				for (var x = 0; x < 26; x++)
				{
					var position = new Vector3((x - 12.5f) * 0.5f, (y - 12.5f) * 0.5f, 8f + (x + y) % 5 * 3f);
					if ((x + y) % 2 == 0)
						scene.AddPointLight(position, data);
					else
						scene.AddDynamicPointLight(position, data);
				}

				var count = 0;
				var glow = scene.RenderLightContribution(() => count = scene.Feature.PointLightRenderPass.Culler.Visible);
				visible = count;
				return glow;
			}

			var structured = Render(GpuBufferType.PreferStructured, out var structuredVisible);
			var constant = Render(GpuBufferType.Constant, out var constantVisible);

			Assert.AreEqual(structuredVisible, constantVisible);
			Assert.Greater(constantVisible, 512, "More lights than one 16 KB window holds.");
			AssertSameGlow(structured, constant, 0.002f);
		}

		// Max Point Lights cutting inside a clip class: the kept lights' class counts are trimmed, structured and constant
		// buffers draw the same lights the same way.
		[Test]
		public void Render_MaxPointLightsInsideAClipClass_MatchesAcrossBufferTypes()
		{
			LightContribution Render(GpuBufferType type, out int visible, out bool clipped)
			{
				using var scene = new RenderScene(size: Size);
				scene.UseGpuBufferType(type, smallConstantWindow: true);
				scene.UseClipBoxes(true);
				var previous = scene.Feature.MaxPointLights;
				try
				{
					var data = RenderScene.DefaultTestPointLight();
					data.Range = 1f;
					var keep = scene.AddClipBox(Matrix4x4.TRS(new Vector3(0f, -0.5f, 8f), Quaternion.identity, Vector3.one),
						new ClipBoxData { Size = new Vector3(20f, 3f, 20f) });
					var cut = scene.AddClipBox(Matrix4x4.TRS(new Vector3(0f, 0f, 8f), Quaternion.identity, Vector3.one),
						new ClipBoxData { Size = new Vector3(20f, 0.3f, 20f) });

					// 12 lights per class: no boxes, one box, keep minus subtract; a cap of 17 cuts inside the second.
					for (var i = 0; i < 36; i++)
					{
						var position = new Vector3((i % 12 - 5.5f) * 0.7f, (i / 12 - 1f) * 1.2f, 8f);
						switch (i / 12)
						{
							case 0:
								scene.AddPointLight(position, data);
								break;
							case 1:
								scene.AddPointLight(position, data, new ClipBoxReference(keep, ClipBoxRole.Keep));
								break;
							default:
								scene.AddPointLight(position, data, new ClipBoxReference(keep, ClipBoxRole.Keep),
									new ClipBoxReference(cut, ClipBoxRole.Subtract));
								break;
						}
					}

					scene.Feature.MaxPointLights = 17;
					var count = 0;
					var classes = false;
					var glow = scene.RenderLightContribution(() =>
					{
						count = scene.Feature.PointLightRenderPass.Culler.Visible;
						classes = scene.Feature.PointLightRenderPass.LastRecordedClipBoxes;
					});
					visible = count;
					clipped = classes;
					return glow;
				}
				finally
				{
					scene.Feature.MaxPointLights = previous;
				}
			}

			var structured = Render(GpuBufferType.PreferStructured, out var structuredVisible, out var structuredClipped);
			var constant = Render(GpuBufferType.Constant, out var constantVisible, out var constantClipped);

			Assert.AreEqual(17, structuredVisible);
			Assert.AreEqual(17, constantVisible);
			Assert.IsTrue(structuredClipped && constantClipped, "The clip box variants should have drawn.");
			Assert.AreEqual(0, constant.BadPixelCount);
			AssertSameGlow(structured, constant, 0.002f);
		}

		// The camera's box table overflows (more distinct boxes than a 16 KB table holds): the lights whose boxes don't fit
		// are skipped with one warning, the others draw.
		[Test]
		public void Render_ConstantBuffers_ClipBoxTableOverflow_SkipsTheLightsThatDontFit()
		{
			using var scene = new RenderScene(size: Size);
			scene.UseGpuBufferType(GpuBufferType.Constant, smallConstantWindow: true);
			scene.UseClipBoxes(true);

			var data = RenderScene.DefaultTestPointLight();
			data.Range = 0.2f;
			data.Intensity = 0.2f;
			for (var y = 0; y < 20; y++)
			for (var x = 0; x < 20; x++)
			{
				var position = new Vector3((x - 9.5f) * 0.35f, (y - 9.5f) * 0.35f, 7f);
				var box = scene.AddClipBox(Matrix4x4.TRS(position, Quaternion.identity, Vector3.one),
					new ClipBoxData { Size = new Vector3(0.3f, 0.3f, 0.3f) });
				scene.AddPointLight(position, data, new ClipBoxReference(box, ClipBoxRole.Keep));
			}

			LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("fake point lights were not drawn"));
			int skipped = 0, needed = 0, visible = 0;
			var glow = scene.RenderLightContribution(() =>
			{
				var culler = scene.Feature.PointLightRenderPass.Culler;
				skipped = culler.SkippedClipBoxLights;
				needed = culler.NeededClipBoxes;
				visible = culler.Visible;
			});

			Assert.AreEqual(400, visible);
			Assert.AreEqual(400, needed);
			Assert.AreEqual(400 - PointLightRecords.BoxCapacity(1024), skipped);
			Assert.Greater(Total(glow), 0.0, "The lights whose boxes fit still draw.");
			Assert.AreEqual(0, glow.BadPixelCount);
		}

		// Light Buffer Timing before the opaques draws the point lights into the buffer from the depth prepass: the same
		// picture as after the opaques, alone and next to spot lights.
		[TestCase(0.25f, LightBufferLights.All, false)]
		[TestCase(0.5f, LightBufferLights.LargeOnly, false)]
		[TestCase(0.25f, LightBufferLights.All, true)]
		public void Render_LightBufferBeforeOpaques_MatchesTheBufferAfterOpaques(float scale, LightBufferLights lights,
			bool withSpotLights)
		{
			using var scene = CreateTimingScene(scale, lights, withSpotLights);
			var after = FulumaSpotLightRenderPassTests.RenderWithTiming(scene, LightBufferTiming.AfterOpaques, false);
			var before = FulumaSpotLightRenderPassTests.RenderWithTiming(scene, LightBufferTiming.BeforeOpaques, true);
			FulumaSpotLightRenderPassTests.AssertSamePicture(after, before, $"POINT BEFORE OPAQUES {scale} {lights} {withSpotLights}");
		}

		// Auto uses a prepass the renderer makes anyway (here a forced one).
		[Test]
		public void Render_LightBufferTimingAuto_UsesTheForcedPrepass()
		{
			using var scene = CreateTimingScene(0.25f, LightBufferLights.All, false);
			var after = FulumaSpotLightRenderPassTests.RenderWithTiming(scene, LightBufferTiming.AfterOpaques, false);
			scene.UseDepthPrepassSettings(true, UnityEngine.Rendering.Universal.CopyDepthMode.ForcePrepass,
				UnityEngine.Rendering.Universal.DepthPrimingMode.Disabled);
			var auto = FulumaSpotLightRenderPassTests.RenderWithTiming(scene, LightBufferTiming.Auto,
				expectBeforeOpaques: scene.RendersDeferred == false);
			FulumaSpotLightRenderPassTests.AssertSamePicture(after, auto, "POINT AUTO");
		}

		// Two cameras in one frame: a second camera, looking away and with an MSAA target, renders between the first one's
		// frames; the per-camera state (prepared context, last frame's buffer lights, culling) keeps the first camera's
		// picture unchanged.
		[TestCase(1f)]
		[TestCase(0.5f)]
		public void Render_SecondCameraInBetween_LeavesTheFirstCamerasPictureUnchanged(float scale)
		{
			using var scene = new RenderScene(size: Size);
			scene.UseLightBufferScale(scale);
			scene.AddPointLight(new Vector3(0.5f, -0.3f, 6f));
			scene.AddPointLight(new Vector3(0f, 0.2f, 1.5f));
			var alone = scene.RenderLightContribution();

			var target = new RenderTexture(32, 32, 24, RenderTextureFormat.ARGBHalf) { antiAliasing = 4 };
			var go = new GameObject("Fuluma Second Test Camera") { hideFlags = HideFlags.HideAndDontSave };
			try
			{
				var camera = go.AddComponent<Camera>();
				camera.enabled = false;
				camera.targetTexture = target;
				camera.allowMSAA = true;
				go.transform.SetPositionAndRotation(new Vector3(0f, 0f, -2f), Quaternion.LookRotation(Vector3.back));

				void RenderSecond()
				{
					LightGpuMirror.ForgetFrameGuardsForTests();
					camera.Render();
				}

				for (var i = 0; i < 2; i++)
				{
					var withSecond = scene.RenderLightContribution(RenderSecond);
					AssertSameGlow(alone, withSecond, 1e-4f);
				}
			}
			finally
			{
				Object.DestroyImmediate(go);
				target.Release();
				Object.DestroyImmediate(target);
			}
		}

		// Scene depth off: occluders hide nothing (the picture is the one without them); on: a wall in front hides glow.
		[TestCase(1f, LightBufferLights.All)]
		[TestCase(0.25f, LightBufferLights.All)]
		[TestCase(0.5f, LightBufferLights.LargeOnly)]
		public void Render_SceneDepth_OccludersHideGlowOnlyWithIt(float scale, LightBufferLights lights)
		{
			LightContribution Render(bool useSceneDepth, bool withWall)
			{
				using var scene = CreateTimingScene(scale, lights, false, withWall);
				scene.UseSceneDepth(useSceneDepth);
				scene.RenderLightContribution();
				var picture = scene.RenderLightContribution();
				Assert.AreEqual(0, picture.BadPixelCount, "NaN, infinite or negative pixels.");
				return picture;
			}

			var noWall = Render(false, false);
			FulumaSpotLightRenderPassTests.AssertSamePicture(noWall, Render(false, true), $"POINT NO SCENE DEPTH {scale} {lights}");

			var occluded = Render(true, true);
			var free = Total(noWall);
			Assert.Greater((free - Total(occluded)) / free, 0.05, "With scene depth the wall should hide part of the glow.");
		}

		// The near-plane fade dims a point light the camera is at, smoothly; lights away from the camera stay the same.
		[Test]
		public void NearPlaneFade_DimsAPointLightAtTheCamera_AndLeavesOthersUnchanged()
		{
			using (var scene = new RenderScene(size: Size))
			{
				var data = RenderScene.DefaultTestPointLight();
				data.Range = 0.5f;
				data.Intensity = 20f;
				scene.AddPointLight(new Vector3(0f, 0f, 0.1f), data);

				var off = scene.RenderLightContribution();
				scene.UseNearPlaneFade(true, 0.5f);
				var on = scene.RenderLightContribution();

				Assert.AreEqual(0, on.BadPixelCount);
				Assert.Less(Total(on), 0.95 * Total(off), "The fade should dim a light at the camera.");
				Assert.Greater(Total(on), 0.0);
			}

			using (var scene = new RenderScene(size: Size))
			{
				scene.AddPointLight(new Vector3(0.5f, -0.3f, 6f));
				var off = scene.RenderLightContribution();
				scene.UseNearPlaneFade(true, 0.5f);
				var on = scene.RenderLightContribution();
				AssertSameGlow(off, on, 1e-4f);
			}
		}

		/// <summary>
		/// Point lights (one the camera is inside of, one far and small), optionally next to the spot light tests' beams and
		/// behind their wall, for the light buffer and scene depth tests.
		/// </summary>
		private static RenderScene CreateTimingScene(float scale, LightBufferLights lights, bool withSpotLights, bool withWall = true)
		{
			var scene = new RenderScene(size: FulumaSpotLightRenderPassTests.TimingSceneSize);
			scene.AddPointLight(new Vector3(-0.5f, 0.2f, 2f));
			var small = RenderScene.DefaultTestPointLight();
			small.Range = 0.6f;
			scene.AddPointLight(new Vector3(1.5f, -0.5f, 9f), small);
			if (withSpotLights)
				scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));

			if (withWall)
				scene.AddOccluder(new Vector3(-1.6f, 0f, 3f), new Vector3(3f, 8f, 0.2f));

			scene.UseLightBufferScale(scale);
			scene.UseLightBufferUpsample(LightBufferUpsample.DepthAware);
			scene.UseLightBufferLights(lights, 0.05f);
			return scene;
		}

		private static void AssertSameGlow(LightContribution expected, LightContribution actual, float relative)
		{
			for (var y = 0; y < Size; y++)
			for (var x = 0; x < Size; x++)
			{
				var e = expected.Pixel(x, y).g;
				Assert.AreEqual(e, actual.Pixel(x, y).g, 1e-3f + relative * e, $"Pixel ({x}, {y})");
			}
		}

		[Test]
		public void Render_DynamicLights_MatchStaticLights()
		{
			using var scene = new RenderScene(size: Size);
			scene.AddPointLight(new Vector3(0.5f, 0f, 6f));
			scene.AddPointLight(new Vector3(-0.3f, 0.2f, 1f));
			var staticGlow = scene.RenderLightContribution();

			scene.UseDynamicLights(true);
			var dynamicGlow = scene.RenderLightContribution();

			for (var y = 0; y < Size; y++)
			for (var x = 0; x < Size; x++)
				Assert.AreEqual(staticGlow.Pixel(x, y).g, dynamicGlow.Pixel(x, y).g, 1e-3f, $"Pixel ({x}, {y})");
		}

		// Spot and point lights draw from separate passes into the same targets: together, the sum of each alone. Through
		// the light buffer within 3%: its B10G11R11 format rounds to 6-bit mantissas (about 0.8% steps), so rounding each
		// picture alone differs from rounding their sum (measured 1.1%).
		[TestCase(1f, LightBufferLights.All, TestName = "Render_SpotAndPointLights_Add(full resolution)")]
		[TestCase(0.5f, LightBufferLights.All, TestName = "Render_SpotAndPointLights_Add(light buffer)")]
		[TestCase(0.5f, LightBufferLights.LargeOnly, TestName = "Render_SpotAndPointLights_Add(large only)")]
		public void Render_SpotAndPointLights_Add(float scale, LightBufferLights lights)
		{
			LightContribution Render(bool spot, bool point)
			{
				using var scene = new RenderScene(size: Size);
				scene.UseLightBufferScale(scale);
				scene.UseLightBufferLights(lights);
				if (spot)
					scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));

				if (point)
				{
					scene.AddPointLight(new Vector3(1f, 0.5f, 7f)); // small: full resolution with Large Only
					scene.AddPointLight(new Vector3(0f, -0.2f, 1.5f)); // the camera inside: always through the buffer
				}

				return scene.RenderLightContribution();
			}

			var spotOnly = Render(true, false);
			var pointOnly = Render(false, true);
			var both = Render(true, true);
			var relative = scale < 1f ? 0.03f : 0.01f;

			Assert.Greater(Total(pointOnly), 0.0);
			for (var y = 0; y < Size; y++)
			for (var x = 0; x < Size; x++)
			{
				var expected = spotOnly.Pixel(x, y).g + pointOnly.Pixel(x, y).g;
				Assert.AreEqual(expected, both.Pixel(x, y).g, 1e-3f + relative * expected, $"Pixel ({x}, {y})");
			}
		}

		// The light buffer with only point lights in the store: its passes are recorded for them, and the picture matches
		// full resolution in total (the buffer only blurs it).
		[TestCase(LightBufferLights.All)]
		[TestCase(LightBufferLights.LargeOnly)]
		public void Render_PointLightsOnly_ThroughTheLightBuffer(LightBufferLights lights)
		{
			LightContribution full;
			using (var scene = new RenderScene(size: Size))
			{
				scene.AddPointLight(new Vector3(0f, -0.2f, 1.5f));
				scene.AddPointLight(new Vector3(1f, 0.5f, 7f));
				full = scene.RenderLightContribution();
			}

			using var buffered = new RenderScene(size: Size);
			buffered.UseLightBufferScale(0.5f);
			buffered.UseLightBufferLights(lights);
			buffered.AddPointLight(new Vector3(0f, -0.2f, 1.5f));
			buffered.AddPointLight(new Vector3(1f, 0.5f, 7f));

			var recorded = false;
			var low = buffered.RenderLightContribution(() =>
				recorded = buffered.Feature.LightBufferPass?.LastRecordedLowResolutionPasses ?? false);

			Assert.IsTrue(recorded, "The camera-inside point light goes through the buffer.");
			Assert.AreEqual(0, low.BadPixelCount);
			Assert.AreEqual(Total(full), Total(low), 0.05 * Total(full), "The buffer should keep the total glow.");
		}

		[Test]
		public void Render_CullingStartsBeforeRecording()
		{
			using var scene = new RenderScene(size: Size);
			scene.AddPointLight(new Vector3(0f, 0f, 6f));

			var early = false;
			scene.RenderLightContribution(() => early = scene.Feature.PointLightRenderPass.LastCullingStartedEarly);
			Assert.IsTrue(early, "OnCameraPreCull should have started the point light culling.");
		}

		[Test]
		public void Feature_MaxPointLights_CapsTheVisibleLights()
		{
			using var scene = new RenderScene(size: Size);
			var previous = scene.Feature.MaxPointLights;
			try
			{
				scene.Feature.MaxPointLights = 1;
				for (var i = 0; i < 3; i++)
					scene.AddPointLight(new Vector3(i - 1f, 0f, 6f));

				LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("More fake point lights are visible"));
				var visible = 0;
				scene.RenderLightContribution(() => visible = scene.Feature.PointLightRenderPass.Culler.Visible);
				Assert.AreEqual(1, visible);
			}
			finally
			{
				scene.Feature.MaxPointLights = previous;
			}
		}
	}
}

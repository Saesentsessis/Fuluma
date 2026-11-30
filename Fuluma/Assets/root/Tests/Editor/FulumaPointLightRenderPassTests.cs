using System.Linq;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Buffers;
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
		private static double BruteForce(Ray ray, Vector3 lightPosition, float range, double g, bool unityFalloff, bool pointLamp)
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
				var s = near + (i + 0.5) * ds - tClosest;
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
			PointLightProxyArrayDescriptor descriptor = null, System.Action<FulumaPointLightRenderPass> afterLitRender = null)
		{
			using var scene = new RenderScene(size: Size);
			scene.SetCamera(Vector3.zero, Vector3.forward);
			var phase = anisotropy > 0f ? ScatteringPhase.HenyeyGreenstein : ScatteringPhase.Isotropic;
			scene.UseScattering(phase, anisotropy, falloff, glare);
			if (descriptor != null)
			{
				scene.UsePointLightLods(true);
				scene.UsePointLightDescriptor(descriptor);
			}

			var data = RenderScene.DefaultTestPointLight();
			scene.AddPointLight(lightPosition, data);
			var glow = scene.RenderLightContribution(() => afterLitRender?.Invoke(scene.Feature.PointLightRenderPass));

			var expected = new double[Size * Size];
			for (var y = 0; y < Size; y++)
			for (var x = 0; x < Size; x++)
			{
				expected[y * Size + x] = BruteForce(scene.PixelRay(x, y), lightPosition, data.Range,
					phase == ScatteringPhase.HenyeyGreenstein ? scene.Feature.ScatteringAnisotropy : 0.0,
					falloff == DistanceFalloff.Unity, glare == LampGlare.Point);
			}

			var brightest = expected.Max();
			Assert.Greater(brightest, 0.0, "The light should be in view.");

			var compared = 0;
			var worst = 0.0;
			var worstPixel = "";
			for (var y = 1; y < Size; y += 3)
			for (var x = 1; x < Size; x += 3)
			{
				var reference = expected[y * Size + x];
				var rendered = (double)glow.Pixel(x, y).g; // white light: every channel carries the same value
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

			TestContext.WriteLine($"{compared} pixels compared, worst relative error {worst:P2} at {worstPixel}");
			Assert.Greater(compared, 20, "The light should cover many pixels.");
			Assert.Less(worst, tolerance, $"Worst pixel {worstPixel}");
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

		// Fast differs only in the Henyey-Greenstein estimate (3 points instead of 5): isotropic is exact either way. With
		// g = 0.3 and the camera inside the light, measured 8.5% at the worst pixel (2026-11-30; Accurate: 3.2%).
		[Test]
		public void Render_Fast_MatchesBruteForce()
		{
			var descriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
			descriptor.SetLods(new[] { PointLightProxyDescriptor.Octahedron(0f, 2, LightQuality.Fast) });

			try
			{
				CompareWithBruteForce(new Vector3(0f, 0f, 7f), tolerance: 0.01f, descriptor: descriptor);
				CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.12f, anisotropy: 0.3f, descriptor: descriptor);
			}
			finally
			{
				Object.DestroyImmediate(descriptor);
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

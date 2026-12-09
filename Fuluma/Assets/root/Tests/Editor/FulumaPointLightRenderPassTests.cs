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
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// <see cref="FulumaPointLightRenderPass"/>: building and releasing it, and point lights drawn through the project's
	/// renderer against a brute-force integral of the model, at full resolution, through the light buffer, next to spot
	/// lights, dynamic and through a coarse LOD. Point lights draw through the chord lookup table, unprofiled ones in
	/// closed form with the feature's Point Light Lookup Table off ("Closed form" below).
	/// </summary>
	public class FulumaPointLightRenderPassTests
	{
		private const string ShaderName = "Hidden/Fuluma/Analytical/PointLight";
		private const int Size = 48;

		private static int CountProxyMeshes()
			=> Resources.FindObjectsOfTypeAll<Mesh>().Count(m => m.name == PointLightProxyMeshBuilder.MeshName);

		/// <summary>
		/// One white point light seen from the origin along +z, against <see cref="BruteForceGlow"/>
		/// on a grid of pixels: the
		/// worst relative error where the glow is at least 2% of the brightest compared pixel, fainter pixels within 1% of it.
		/// </summary>
		private static void CompareWithBruteForce(Vector3 lightPosition, float tolerance, float anisotropy = 0f,
			DistanceFalloff falloff = DistanceFalloff.RangeScaled, LampGlare glare = LampGlare.None,
			PointLightProxyArrayDescriptor descriptor = null, System.Action<FulumaPointLightRenderPass> afterLitRender = null,
			GpuBufferType? bufferType = null, bool smallConstantWindow = false, string clipBoxSetup = null,
			int clipBoxPieceLimit = FulumaSpotLightRenderPass.MinClipBoxPieces, float orthographicSize = 0f,
			bool forceGeneralClipVariant = false, float range = 4f, float totalTolerance = 0.01f, int msaaSamples = 1,
			int lookupRows = PointLightChordTable.Rows,
			LookupTableBaking lookupBaking = LookupTableBaking.PreferGpuCompute, LightProfile[] profiles = null,
			ushort lightProfile = 0, double? expectedAnisotropy = null, bool recreatePasses = false,
			PointLightLookupAccuracy accuracy = PointLightLookupAccuracy.SqrtChordColumns, bool closedForm = false,
			bool profilesEnabled = true)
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
			scene.UsePointLightLookupTable(lookupRows, lookupBaking);
			scene.UsePointLightLookupAccuracy(accuracy);
			scene.UsePointLightClosedForm(closedForm);
			if (profiles != null)
				scene.UsePointLightProfiles(profiles);
			if (profilesEnabled == false)
				scene.UseProfileFeatures(true, true, false, true);
			if (recreatePasses)
				scene.Feature.Create();
			if (descriptor != null)
			{
				scene.UsePointLightLods(true);
				scene.UsePointLightDescriptor(descriptor);
			}

			var data = RenderScene.DefaultTestPointLight();
			data.Range = range;
			var region = default(ClipRegion);
			if (clipBoxSetup != null)
			{
				var boxes = FulumaSpotLightRenderPassTests.ClipBoxSetup(clipBoxSetup);
				var references = new ClipBoxReference[boxes.Length];
				for (var i = 0; i < boxes.Length; i++)
					references[i] = new ClipBoxReference(scene.AddClipBox(boxes[i].placement, boxes[i].box), boxes[i].role);

				scene.UseClipBoxes(true, clipBoxPieceLimit);
				scene.AddPointLight(lightPosition, data, lightProfile, references);
				region = ClipRegion.From(boxes);
			}
			else
			{
				scene.AddPointLight(lightPosition, data, lightProfile);
			}

			scene.Feature.ForceGeneralClipVariant = forceGeneralClipVariant;
			var glow = scene.RenderLightContribution(() => afterLitRender?.Invoke(scene.Feature.PointLightRenderPass));
			scene.Feature.ForceGeneralClipVariant = false;

			// The compared pixels only, every ray in one batch (BruteForceGlow's Burst jobs).
			var rays = new System.Collections.Generic.List<Ray>();
			for (var y = 1; y < Size; y += 3)
			for (var x = 1; x < Size; x += 3)
				rays.Add(scene.PixelRay(x, y));

			var light = new BruteForcePointLight(lightPosition, data.Range,
				expectedAnisotropy ?? (phase == ScatteringPhase.HenyeyGreenstein ? scene.Feature.ScatteringAnisotropy : 0.0),
				falloff == DistanceFalloff.Unity, glare == LampGlare.Point);
			var integrals = BruteForceGlow.Point(rays, light, region);

			var expected = new double[Size * Size];
			var ray = 0;
			for (var y = 1; y < Size; y += 3)
			for (var x = 1; x < Size; x += 3)
				expected[y * Size + x] = integrals[ray++];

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
					// A plain comparison per pixel; the message is formatted only on a failure.
					if (math.abs(rendered - reference) >= 0.01 * brightest)
						Assert.Fail($"Pixel ({x}, {y}): {rendered:G5} vs {reference:G5}, more than 1% of the brightest pixel apart.");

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

		private static LightProfile Profile(LightProfileSource source, float anisotropy, Texture2D rawTable = null)
		{
			var profile = ScriptableObject.CreateInstance<LightProfile>();
			profile.Source = source;
			profile.Anisotropy = anisotropy;
			profile.RawTable = rawTable;

			// The Curve case reproduces the range-scaled window exactly, so the brute force applies unchanged.
			var curve = new AnimationCurve();
			for (var i = 0; i <= 64; i++)
			{
				var x = i / 64f;
				curve.AddKey(new Keyframe(x, (1f - x * x) * (1f - x * x)));
			}

			for (var i = 0; i < curve.length; i++)
				curve.SmoothTangents(i, 0f);

			profile.RadialProfile = curve;
			return profile;
		}

		private static int TextureSlices(Texture texture) => texture switch
		{
			Texture2DArray array => array.depth,
			RenderTexture render => render.volumeDepth,
			_ => 1
		};

		/// <summary>
		/// <paramref name="source"/>'s red channel (a table from <see cref="PointLightChordTable.Create"/>) in a readable
		/// texture of <paramref name="format"/> (the other channels zero).
		/// </summary>
		private static Texture2D RawTableIn(Texture2D source, UnityEngine.Experimental.Rendering.GraphicsFormat format)
		{
			var texels = source.GetPixelData<Unity.Mathematics.half2>(0);
			var raw = new Texture2D(source.width, source.height, format, UnityEngine.Experimental.Rendering.TextureCreationFlags.None);
			switch (format)
			{
				case UnityEngine.Experimental.Rendering.GraphicsFormat.R32_SFloat:
				{
					var data = raw.GetPixelData<float>(0);
					for (var i = 0; i < texels.Length; i++)
						data[i] = texels[i].x;
					break;
				}
				case UnityEngine.Experimental.Rendering.GraphicsFormat.R16_SFloat:
				{
					var data = raw.GetPixelData<Unity.Mathematics.half>(0);
					for (var i = 0; i < texels.Length; i++)
						data[i] = texels[i].x;
					break;
				}
				default:
				{
					var data = raw.GetPixelData<float4>(0);
					for (var i = 0; i < texels.Length; i++)
						data[i] = new float4(texels[i].x, 0f, 0f, 0f);
					break;
				}
			}

			raw.Apply(false, false);
			return raw;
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
				// A plain comparison per pixel; the assertion (and its message) only on a mismatch.
				if (math.abs(actual.Pixel(x, y).g - e) > 1e-3f + relative * e)
					Assert.AreEqual(e, actual.Pixel(x, y).g, 1e-3f + relative * e, $"Pixel ({x}, {y})");
			}
		}

		private LightStore _store;
		private Shader _shader;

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

		/// <summary>
		/// A camera inside the light, far from the lamp, looking away from it: only the outer part of each ray is in front of
		/// the camera, which the table's columns must resolve along rays passing close to the lamp. Angle columns (archived)
		/// left those to two or three texels and drew rings around the direction straight away from the lamp (90% off at
		/// 128 rows with the camera at 0.8 of the range); the chord columns follow every row's chord.
		/// </summary>
		[TestCase(PointLightLookupAccuracy.AccurateChordColumns, 0.8f, 0f, 0.035f)]
		[TestCase(PointLightLookupAccuracy.AccurateChordColumns, 0.8f, 0.8f, 0.035f)]
		[TestCase(PointLightLookupAccuracy.AccurateChordColumns, 0.5f, 0f, 0.01f)]
		[TestCase(PointLightLookupAccuracy.SqrtChordColumns, 0.8f, 0f, 0.035f)]
		[TestCase(PointLightLookupAccuracy.SqrtChordColumns, 0.8f, 0.8f, 0.035f)]
		[TestCase(PointLightLookupAccuracy.SqrtChordColumns, 0.5f, 0f, 0.01f)]
		public void Render_ChordColumns_CameraInsideLookingAway_MatchesBruteForce(PointLightLookupAccuracy layout,
			float cameraFraction, float anisotropy, float tolerance)
		{
			const float range = 4f;
			CompareWithBruteForce(new Vector3(0f, 0f, -cameraFraction * range), tolerance, anisotropy: anisotropy, range: range,
				totalTolerance: 0.01f, accuracy: layout);
		}

		/// <summary>
		/// Every column layout elsewhere: a light in front of the camera, isotropic and forward scattering, each baking type,
		/// within the default cases' tolerances.
		/// </summary>
		[Test]
		public void Render_EveryLayout_MatchesBruteForce(
			[Values(PointLightLookupAccuracy.SqrtChordColumns, PointLightLookupAccuracy.AccurateChordColumns)] PointLightLookupAccuracy layout,
			[Values(0f, 0.8f)] float anisotropy,
			[Values(LookupTableBaking.Cpu, LookupTableBaking.PreferGpuCompute, LookupTableBaking.GpuRaster)] LookupTableBaking baking)
		{
			CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), anisotropy > 0f ? 0.03f : 0.01f, anisotropy: anisotropy,
				lookupBaking: baking, totalTolerance: 0.01f, accuracy: layout);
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

		/// <summary>
		/// Without LODs the pass draws LOD0 only, but its mesh holds every LOD, so turning them on builds nothing.
		/// </summary>
		[Test]
		public void Pass_WithoutLods_DrawsLod0_AndTurnsLodsOnInPlace()
		{
			var pass = new FulumaPointLightRenderPass(_store, _shader, useLods: false);
			try
			{
				var mesh = pass.ProxyMesh;
				Assert.AreEqual(1, pass.LodCount);
				Assert.AreEqual(3, mesh.subMeshCount, "The built-in set's three LODs are built either way.");

				pass.SetLods(true);
				Assert.AreEqual(3, pass.LodCount);
				Assert.AreSame(mesh, pass.ProxyMesh);

				pass.SetLods(false);
				Assert.AreEqual(1, pass.LodCount);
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

		// Isotropic scattering through the table (slice 0 baked with g 0); accuracy of the table itself:
		// PointLightChordTableTests.
		[TestCase(0f, 0f, 7f, TestName = "Render_MatchesBruteForce(outside)")]
		[TestCase(1.5f, -0.5f, 9f, TestName = "Render_MatchesBruteForce(off axis)")]
		[TestCase(0.5f, -0.3f, 1.5f, TestName = "Render_MatchesBruteForce(camera inside)")]
		public void Render_MatchesBruteForce(float x, float y, float z)
		{
			CompareWithBruteForce(new Vector3(x, y, z), tolerance: 0.01f);
		}

		/// <summary>
		/// An orthographic camera: every pixel's ray has its own origin and the same direction, which the shader
		/// recomputes per pixel instead of taking the perspective shortcut from the vertex stage; the culler picks the
		/// inside pass only when the near plane cuts the proxy. Light in front of the camera, off axis, and with the
		/// camera's near plane inside it: each against the brute force, like the perspective cases.
		/// <para>Guards point lights in orthographic views (2D games, the Scene view's Iso mode), which no unclipped
		/// point test rendered.</para>
		/// </summary>
		[TestCase(0f, 0f, 7f, TestName = "Render_Orthographic_MatchesBruteForce(outside)")]
		[TestCase(1.5f, -0.5f, 9f, TestName = "Render_Orthographic_MatchesBruteForce(off axis)")]
		[TestCase(0.5f, -0.3f, 1.5f, TestName = "Render_Orthographic_MatchesBruteForce(near plane inside)")]
		public void Render_Orthographic_MatchesBruteForce(float x, float y, float z)
		{
			CompareWithBruteForce(new Vector3(x, y, z), tolerance: 0.01f, orthographicSize: 4.5f);
		}

		/// <summary>
		/// The model scales with the range (source radius, point lamp limit, falloff window are all fractions of it), so a
		/// lamp of 5 cm and one of 30 m must match the brute force as well as the 4 m lamp of the other tests: the tiny one
		/// seen from 20 cm (terms like 1/range² are at their largest), the huge one from inside (the longest chords).
		/// <para>Guards precision loss at the ends of the range scale (half-precision per-light terms, the 1/range²
		/// varying), invisible at the one range every other test uses.</para>
		/// </summary>
		[TestCase(0.05f, 0f, 0f, 0.2f, TestName = "Render_RangeExtremes_MatchBruteForce(5 cm)")]
		[TestCase(30f, 6f, -4f, 20f, TestName = "Render_RangeExtremes_MatchBruteForce(30 m, camera inside)")]
		[TestCase(30f, 0f, 0f, 45f, TestName = "Render_RangeExtremes_MatchBruteForce(30 m, outside)")]
		public void Render_RangeExtremes_MatchBruteForce(float range, float x, float y, float z)
		{
			CompareWithBruteForce(new Vector3(x, y, z), tolerance: 0.01f, range: range);
		}

		[Test]
		public void Render_UnityFalloffAndPointLamp_MatchBruteForce()
		{
			CompareWithBruteForce(new Vector3(0.5f, 0f, 7f), tolerance: 0.01f, falloff: DistanceFalloff.Unity);
			CompareWithBruteForce(new Vector3(0.5f, 0f, 7f), tolerance: 0.01f, glare: LampGlare.Point);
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

		// ---------- Closed form (Point Light Lookup Table off) ----------

		/// <summary>
		/// Renders <paramref name="lightPosition"/>'s unprofiled light in closed form against the brute force, checking that
		/// the pass drew it with the closed-form variant (of <paramref name="quality"/>) and held no lookup table.
		/// </summary>
		private static void CompareClosedFormWithBruteForce(Vector3 lightPosition, float tolerance, float anisotropy = 0f,
			DistanceFalloff falloff = DistanceFalloff.RangeScaled, LampGlare glare = LampGlare.None,
			PointLightProxyArrayDescriptor descriptor = null, GpuBufferType? bufferType = null, bool smallConstantWindow = false,
			string clipBoxSetup = null, int clipBoxPieceLimit = FulumaSpotLightRenderPass.MinClipBoxPieces,
			float orthographicSize = 0f, float range = 4f, float totalTolerance = 0.01f,
			LightQuality quality = LightQuality.Accurate)
		{
			var closedForm = false;
			var holdsTable = true;
			var drawnWithVariant = false;
			var clipped = false;
			CompareWithBruteForce(lightPosition, tolerance, anisotropy, falloff, glare, descriptor, pass =>
				{
					closedForm = pass.UsesClosedForm;
					holdsTable = pass.HoldsLookupTables;
					clipped = pass.LastRecordedClipBoxes;

					// The variant of the light's clip class (the one-box variant for the general walk's setups too: any material
					// of the quality with the closed form keyword).
					for (var clipClass = 0; clipClass < ClipClasses.Count; clipClass++)
					{
						var material = pass.StaticMaterial(quality, clipClass);
						drawnWithVariant |= material != null && material.IsKeywordEnabled("_FULUMA_POINT_CLOSED_FORM")
						                    && material.IsKeywordEnabled("_FULUMA_ONE_SAMPLE") == (quality == LightQuality.Fast)
						                    && material.IsKeywordEnabled("_FULUMA_PHASE_HG") == (anisotropy > 0f);
					}
				}, bufferType, smallConstantWindow, clipBoxSetup, clipBoxPieceLimit, orthographicSize, range: range,
				totalTolerance: totalTolerance, profiles: System.Array.Empty<LightProfile>(), closedForm: true);

			Assert.IsTrue(closedForm, "Point Light Lookup Table off: unprofiled lights in closed form.");
			Assert.IsFalse(holdsTable, "No profile is set: the point pass holds no lookup table.");
			Assert.IsTrue(drawnWithVariant, $"The light drew with the closed form's {quality} variant.");
			Assert.AreEqual(clipBoxSetup != null, clipped, "Clip box variants exactly with clip boxes.");
		}

		// Isotropic scattering is exact in closed form; what's left is the half-float target (and the GPU's ~0.2%, see
		// PointLightShaderTests).
		[TestCase(0f, 0f, 7f, TestName = "Render_ClosedForm_MatchesBruteForce(outside)")]
		[TestCase(1.5f, -0.5f, 9f, TestName = "Render_ClosedForm_MatchesBruteForce(off axis)")]
		[TestCase(0.5f, -0.3f, 1.5f, TestName = "Render_ClosedForm_MatchesBruteForce(camera inside)")]
		public void Render_ClosedForm_MatchesBruteForce(float x, float y, float z)
		{
			CompareClosedFormWithBruteForce(new Vector3(x, y, z), tolerance: 0.01f);
		}

		[TestCase(0f, 0f, 7f, TestName = "Render_ClosedForm_Orthographic_MatchesBruteForce(outside)")]
		[TestCase(0.5f, -0.3f, 1.5f, TestName = "Render_ClosedForm_Orthographic_MatchesBruteForce(near plane inside)")]
		public void Render_ClosedForm_Orthographic_MatchesBruteForce(float x, float y, float z)
		{
			CompareClosedFormWithBruteForce(new Vector3(x, y, z), tolerance: 0.01f, orthographicSize: 4.5f);
		}

		[TestCase(0.05f, 0f, 0f, 0.2f, TestName = "Render_ClosedForm_RangeExtremes_MatchBruteForce(5 cm)")]
		[TestCase(30f, 6f, -4f, 20f, TestName = "Render_ClosedForm_RangeExtremes_MatchBruteForce(30 m, camera inside)")]
		public void Render_ClosedForm_RangeExtremes_MatchBruteForce(float range, float x, float y, float z)
		{
			CompareClosedFormWithBruteForce(new Vector3(x, y, z), tolerance: 0.01f, range: range);
		}

		/// <summary>
		/// The falloff is a material value: the closed form picks URP's window polynomial with a branch on it, the window in
		/// the phase samples with a blend. Both falloffs and both lamps, isotropic and Henyey-Greenstein.
		/// <para>Guards the closed form reading the wrong window (the falloff had its own keyword when this path was
		/// archived).</para>
		/// </summary>
		[TestCase(DistanceFalloff.Unity, LampGlare.None, 0f)]
		[TestCase(DistanceFalloff.RangeScaled, LampGlare.Point, 0f)]
		[TestCase(DistanceFalloff.Unity, LampGlare.Point, 0f)]
		[TestCase(DistanceFalloff.Unity, LampGlare.None, 0.3f)]
		public void Render_ClosedForm_FalloffAndLamp_MatchBruteForce(DistanceFalloff falloff, LampGlare glare, float anisotropy)
		{
			CompareClosedFormWithBruteForce(new Vector3(0.5f, 0f, 7f), tolerance: anisotropy > 0f ? 0.05f : 0.01f,
				anisotropy: anisotropy, falloff: falloff, glare: glare);
			CompareClosedFormWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: anisotropy > 0f ? 0.05f : 0.01f,
				anisotropy: anisotropy, falloff: falloff, glare: glare);
		}

		// Henyey-Greenstein: p_min times the closed form plus 3 samples of the rest (2026-12-04, measured 1.6% outside and 0.5%
		// inside at the worst pixel; the 5 phi samples of before: 0.5% and 2.3%, docs/dev/PointLightClosedFormStudy.md).
		[TestCase(0f, 0f, 7f, TestName = "Render_ClosedForm_HenyeyGreenstein_MatchesBruteForce(outside)")]
		[TestCase(0.5f, -0.3f, 1.5f, TestName = "Render_ClosedForm_HenyeyGreenstein_MatchesBruteForce(camera inside)")]
		public void Render_ClosedForm_HenyeyGreenstein_MatchesBruteForce(float x, float y, float z)
		{
			CompareClosedFormWithBruteForce(new Vector3(x, y, z), tolerance: 0.05f, anisotropy: 0.3f);
		}

		// Fast differs only in the Henyey-Greenstein estimate (3 nodes in phi of the deviation from isotropic instead of 3 in
		// the rational variable). With g = 0.3 and the camera inside the light, measured 8.5% at the worst pixel, 0.55% in
		// total (2026-11-30; Accurate: 0.5%).
		[Test]
		public void Render_ClosedForm_Fast_MatchesBruteForce()
		{
			var descriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
			descriptor.SetLods(new[] { PointLightProxyDescriptor.Octahedron(0f, 2, LightQuality.Fast) });

			try
			{
				CompareClosedFormWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.12f, anisotropy: 0.3f,
					descriptor: descriptor, totalTolerance: 0.05f, quality: LightQuality.Fast);
			}
			finally
			{
				Object.DestroyImmediate(descriptor);
			}
		}

		/// <summary>
		/// Strong forward scattering (g = 0.8): Accurate's samples in the rational variable follow the phase's forward peak,
		/// which Fast's phi samples miss by 15-30% (docs/dev/PointLightClosedFormStudy.md; a 2-sample rational Fast was within
		/// 3-14% but cost 3-10% more on the phones: Fuluma/Assets/Archive/PointLightHgFast). The camera outside, inside, and
		/// inside at 0.06 range from the lamp (rays through its core). Measured 2026-12-04 (worst pixel / total): Accurate
		/// 3.0 / 2.7%, 0.9 / 0.1%, 2.2 / 0.9%; Fast 19.3 / 4.5%, 27.4 / 15.7%, 13.8 / 4.0% (Fast's tolerances guard its known
		/// error against regressions).
		/// </summary>
		[TestCase(0f, 0f, 7f, LightQuality.Accurate, 0.05f, 0.04f)]
		[TestCase(0.5f, -0.3f, 1.5f, LightQuality.Accurate, 0.02f, 0.01f)]
		[TestCase(0.12f, 0.08f, 0.2f, LightQuality.Accurate, 0.04f, 0.015f)]
		[TestCase(0f, 0f, 7f, LightQuality.Fast, 0.25f, 0.07f)]
		[TestCase(0.5f, -0.3f, 1.5f, LightQuality.Fast, 0.35f, 0.2f)]
		[TestCase(0.12f, 0.08f, 0.2f, LightQuality.Fast, 0.2f, 0.06f)]
		public void Render_ClosedForm_StrongForwardScattering_MatchesBruteForce(float x, float y, float z, LightQuality quality,
			float tolerance, float totalTolerance)
		{
			var descriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
			descriptor.SetLods(new[] { PointLightProxyDescriptor.Octahedron(0f, 2, quality) });

			try
			{
				CompareClosedFormWithBruteForce(new Vector3(x, y, z), tolerance, anisotropy: 0.8f, descriptor: descriptor,
					totalTolerance: totalTolerance, quality: quality);
			}
			finally
			{
				Object.DestroyImmediate(descriptor);
			}
		}

		/// <summary>
		/// Isotropic scattering in closed form is exact up to float32 rounding (within 1.5e-6 of the form in u = s / H it
		/// replaced on 2026-12-04): what is left against the brute force is the GPU's ~0.2% (see PointLightShaderTests), for
		/// both falloffs and both lamps, also with the camera 0.06 range from the lamp (rays through its core).
		/// </summary>
		[TestCase(DistanceFalloff.RangeScaled, LampGlare.None)]
		[TestCase(DistanceFalloff.RangeScaled, LampGlare.Point)]
		[TestCase(DistanceFalloff.Unity, LampGlare.None)]
		[TestCase(DistanceFalloff.Unity, LampGlare.Point)]
		public void Render_ClosedForm_Isotropic_MatchesBruteForceWithinTheGpusRounding(DistanceFalloff falloff, LampGlare glare)
		{
			// Measured 2026-12-04: worst pixel 0.19-0.20%, total 0.12-0.15% in every case.
			CompareClosedFormWithBruteForce(new Vector3(0.12f, 0.08f, 0.2f), tolerance: 0.005f, falloff: falloff, glare: glare,
				totalTolerance: 0.003f);
			CompareClosedFormWithBruteForce(new Vector3(1.5f, -0.5f, 9f), tolerance: 0.005f, falloff: falloff, glare: glare,
				totalTolerance: 0.003f);
		}

		/// <summary>
		/// Isotropic scattering is exact in closed form at any quality: a Fast LOD draws with the Accurate variant (no Fast
		/// material is made), and the lookup table's Fast LODs too.
		/// </summary>
		[Test]
		public void Render_ClosedForm_IsotropicFastLod_DrawsWithTheAccurateVariant()
		{
			var descriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
			descriptor.SetLods(new[] { PointLightProxyDescriptor.Octahedron(0f, 2, LightQuality.Fast) });

			try
			{
				var fastMaterial = true;
				CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.01f, descriptor: descriptor, closedForm: true,
					afterLitRender: pass => fastMaterial = pass.StaticMaterial(LightQuality.Fast, 0) != null);
				Assert.IsFalse(fastMaterial, "Isotropic: no Fast closed-form material.");

				CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.03f, anisotropy: 0.3f, descriptor: descriptor,
					totalTolerance: 0.03f, afterLitRender: pass => fastMaterial = pass.StaticMaterial(LightQuality.Fast, 0) != null);
				Assert.IsFalse(fastMaterial, "The table has no Fast variant.");
			}
			finally
			{
				Object.DestroyImmediate(descriptor);
			}
		}

		// Every clip class's variant (and the general walk with its piece limit) integrates its pieces in closed form, as the
		// table does (Render_ClipBoxes_MatchBruteForce).
		[TestCase("KeepLowerPart")]
		[TestCase("SubtractMiddle")]
		[TestCase("KeepMinusCutOut")]
		[TestCase("TwoRoomsApart")]
		[TestCase("TwoCutOuts")]
		[TestCase("RoomTwoPillars")]
		[TestCase("FourPiecesExact", 5)]
		public void Render_ClosedForm_ClipBoxes_MatchBruteForce(string setup, int pieceLimit = FulumaSpotLightRenderPass.MinClipBoxPieces)
		{
			CompareClosedFormWithBruteForce(new Vector3(0f, 0.3f, 6f), tolerance: 0.02f, range: 3f, clipBoxSetup: setup,
				clipBoxPieceLimit: pieceLimit);
		}

		[TestCase("KeepMinusCutOut")]
		[TestCase("RoomTwoPillars")]
		public void Render_ClosedForm_ClipBoxesHenyeyGreenstein_MatchBruteForce(string setup)
		{
			CompareClosedFormWithBruteForce(new Vector3(0f, 0.3f, 6f), tolerance: 0.05f, range: 3f, clipBoxSetup: setup,
				anisotropy: 0.3f, totalTolerance: 0.03f);
		}

		// Through constant buffers (OpenGL ES 3 and the like): the closed form's vertex stage reads no remap.
		[TestCase(false, TestName = "Render_ClosedForm_ConstantBuffers_MatchBruteForce(device window)")]
		[TestCase(true, TestName = "Render_ClosedForm_ConstantBuffers_MatchBruteForce(16 KB window)")]
		public void Render_ClosedForm_ConstantBuffers_MatchBruteForce(bool smallWindow)
		{
			CompareClosedFormWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.01f, bufferType: GpuBufferType.Constant,
				smallConstantWindow: smallWindow);
			CompareClosedFormWithBruteForce(new Vector3(0f, 0.3f, 6f), tolerance: 0.02f, range: 3f, clipBoxSetup: "KeepMinusCutOut",
				bufferType: GpuBufferType.Constant, smallConstantWindow: smallWindow);
		}

		// The light buffer's low-resolution draws in closed form: the same total as full resolution (the buffer only blurs
		// it), with and without the large-light split.
		[TestCase(LightBufferLights.All)]
		[TestCase(LightBufferLights.LargeOnly)]
		public void Render_ClosedForm_ThroughTheLightBuffer_KeepsTheTotal(LightBufferLights lights)
		{
			LightContribution full;
			using (var scene = new RenderScene(size: Size))
			{
				scene.UsePointLightClosedForm(true);
				scene.AddPointLight(new Vector3(0f, -0.2f, 1.5f));
				scene.AddPointLight(new Vector3(1f, 0.5f, 7f));
				full = scene.RenderLightContribution();
			}

			using var buffered = new RenderScene(size: Size);
			buffered.UsePointLightClosedForm(true);
			buffered.UseLightBufferScale(0.5f);
			buffered.UseLightBufferLights(lights);
			buffered.AddPointLight(new Vector3(0f, -0.2f, 1.5f));
			buffered.AddPointLight(new Vector3(1f, 0.5f, 7f));

			var recorded = false;
			var closedForm = false;
			var low = buffered.RenderLightContribution(() =>
			{
				recorded = buffered.Feature.LightBufferPass?.LastRecordedLowResolutionPasses ?? false;
				closedForm = buffered.Feature.PointLightRenderPass.LowResolutionMaterial.IsKeywordEnabled("_FULUMA_POINT_CLOSED_FORM");
			});

			Assert.IsTrue(recorded, "The camera-inside point light goes through the buffer.");
			Assert.IsTrue(closedForm, "The buffer's holder draws in closed form.");
			Assert.AreEqual(0, low.BadPixelCount);
			Assert.Greater(Total(full), 0.0);
			Assert.AreEqual(Total(full), Total(low), 0.05 * Total(full), "The buffer should keep the total glow.");
		}

		/// <summary>
		/// A profiled point light draws through the lookup table whatever Point Light Lookup Table says: with the table off,
		/// its profile (Henyey-Greenstein g 0.8 under an isotropic feature) still matches the brute force, with the profile's
		/// slice only (unprofiled lights take none).
		/// </summary>
		[Test]
		public void Render_ClosedForm_ProfiledLight_DrawsThroughTheTable()
		{
			var profile = Profile(LightProfileSource.Model, 0.8f);
			try
			{
				var slices = -1;
				var holdsTable = false;
				var tableMaterial = false;
				CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.03f, profiles: new[] { profile }, lightProfile: 1,
					expectedAnisotropy: 0.8, totalTolerance: 0.03f, closedForm: true, afterLitRender: pass =>
					{
						holdsTable = pass.HoldsLookupTables;
						slices = pass.OccupiedProfileSlices;
						var material = pass.StaticMaterial(LightQuality.Accurate, 0, LightClasses.PointProfiled);
						tableMaterial = material != null && material.IsKeywordEnabled("_FULUMA_POINT_CLOSED_FORM") == false;
					});

				Assert.IsTrue(holdsTable, "A profile is set: the table is held.");
				Assert.AreEqual(1, slices, "Only the profile's slice: unprofiled lights draw in closed form.");
				Assert.IsTrue(tableMaterial, "The profiled light drew with the table's variant.");
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		/// <summary>
		/// Profiled and unprofiled point lights in one scene with the table off: culling draws them apart, the unprofiled in
		/// closed form, the profiled through the table, and the picture is the one the table draws for both (an isotropic
		/// profile is the Scattering settings' model).
		/// </summary>
		[Test]
		public void Render_ClosedForm_MixedWithProfiledLights_MatchesTheTable()
		{
			var profile = Profile(LightProfileSource.Model, 0f);
			try
			{
				LightContribution Render(bool closedForm, out bool partitioned)
				{
					using var scene = new RenderScene(size: Size);
					scene.SetCamera(Vector3.zero, Vector3.forward);
					scene.UsePointLightProfiles(profile);
					scene.UsePointLightClosedForm(closedForm);
					scene.AddPointLight(new Vector3(-1f, 0f, 7f));
					scene.AddPointLight(new Vector3(1.5f, 0.5f, 8f), RenderScene.DefaultTestPointLight(), 1);

					var byFlag = false;
					var picture = scene.RenderLightContribution(() => byFlag = scene.Feature.PointLightRenderPass.LastCullingPartitionedByProfile);
					partitioned = byFlag;
					return picture;
				}

				var table = Render(false, out var tablePartitioned);
				var mixed = Render(true, out var mixedPartitioned);

				Assert.IsFalse(tablePartitioned, "Table on, monochrome profiles: one class.");
				Assert.IsTrue(mixedPartitioned, "Table off: profiled lights in a class of their own.");
				Assert.AreEqual(0, mixed.BadPixelCount);
				Assert.Greater(Total(table), 0.0);
				Assert.AreEqual(Total(table), Total(mixed), 0.02 * Total(table), "Closed form and table agree on isotropic lights.");
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		/// <summary>
		/// Point Light Lookup Table off and no profile set: the point pass holds no table (no slice, no bake), and lets it go
		/// when the setting changes at runtime; on again, it holds it again.
		/// </summary>
		[Test]
		public void Render_ClosedFormWithoutProfiles_HoldsNoTable()
		{
			using var scene = new RenderScene(1, Size);
			scene.SetCamera(Vector3.zero, Vector3.forward);
			scene.UseLightProfileSlots(1000f, LookupTableStrategy.LeastMemory);
			scene.UsePointLightProfiles();
			scene.AddPointLight(new Vector3(0.5f, -0.3f, 6f));

			var holds = false;
			var occupied = -1;
			void Read()
			{
				holds = scene.Feature.PointLightRenderPass.HoldsLookupTables;
				occupied = scene.Feature.PointLightRenderPass.OccupiedProfileSlices;
			}

			var table = scene.RenderLightContribution(Read);
			Assert.IsTrue(holds, "On: the table is held.");
			Assert.AreEqual(1, occupied, "On: the Scattering settings' slice.");

			scene.UsePointLightClosedForm(true);
			var closedForm = scene.RenderLightContribution(Read);
			Assert.IsFalse(holds, "Off without profiles: no table held.");
			Assert.AreEqual(0, occupied);
			Assert.IsNull(scene.Feature.PointLightRenderPass.ChordTable, "No table texture either.");
			Assert.AreEqual(Total(table), Total(closedForm), 0.02 * Total(table), "The same light in closed form.");

			scene.UsePointLightClosedForm(false);
			var again = scene.RenderLightContribution(Read);
			Assert.IsTrue(holds, "On again: the table is held again.");
			Assert.AreEqual(1, occupied);
			Assert.AreEqual(Total(table), Total(again), 1e-3 * Total(table), "The table's picture again.");
		}

		/// <summary>
		/// Switching Point Light Lookup Table at runtime takes the other path from the next frame, through the same pass
		/// (no rebuild), static and dynamic lights alike.
		/// </summary>
		[TestCase(false)]
		[TestCase(true)]
		public void Render_TogglingTheLookupTable_SwitchesPathFromTheNextFrame_WithoutARebuild(bool dynamic)
		{
			using var scene = new RenderScene(1, Size);
			scene.SetCamera(Vector3.zero, Vector3.forward);
			scene.UseDynamicLights(dynamic);
			scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.3f, DistanceFalloff.RangeScaled, LampGlare.None);
			scene.AddPointLight(new Vector3(0.5f, -0.3f, 6f));
			scene.AddPointLight(new Vector3(-0.5f, 0.2f, 1.5f));

			FulumaPointLightRenderPass drawn = null;
			var closedFormDrawn = false;
			void Read()
			{
				drawn = scene.Feature.PointLightRenderPass;
				var material = dynamic ? null : drawn.StaticMaterial(LightQuality.Accurate, 0);
				closedFormDrawn = drawn.UsesClosedForm && (dynamic || material.IsKeywordEnabled("_FULUMA_POINT_CLOSED_FORM"));
			}

			var table = scene.RenderLightContribution(Read);
			var pass = drawn;
			Assert.IsFalse(closedFormDrawn);

			scene.Feature.UsePointLightLookupTable = false;
			var closedForm = scene.RenderLightContribution(Read);
			Assert.AreSame(pass, drawn, "The same pass: no rebuild.");
			Assert.IsTrue(closedFormDrawn, "The next frame draws in closed form.");
			Assert.AreEqual(0, closedForm.BadPixelCount);
			Assert.AreEqual(Total(table), Total(closedForm), 0.02 * Total(table), "Both paths agree within the closed form's phase estimate.");

			scene.Feature.UsePointLightLookupTable = true;
			var again = scene.RenderLightContribution(Read);
			Assert.AreSame(pass, drawn, "Still the same pass.");
			Assert.IsFalse(closedFormDrawn, "The table again.");
			Assert.AreEqual(Total(table), Total(again), 1e-3 * Total(table));
		}

		// ---------- Chord lookup table ----------

		// The camera inside a forward-scattering light, looking away from the lamp (behind the camera): every ray covers only
		// the back-scatter half of the angle axis, where the glow is a small difference of large 16-bit values unless the
		// table subtracts from its other end (the G channel). Accumulated from -90 degrees alone this was 20-1400% off, with
		// rings and black pixels (docs/dev/LookupTextures.md, "Two-sided table"). Deeper inside, rays near the axis cover
		// less than a column near 90 degrees: the table's resolution limit there, in float too.
		[TestCase(0f, 0f, -1.5f, 0.7f, LookupTableBaking.PreferGpuCompute, 0.03f, TestName = "Render_LookupTable_InsideLookingAway_MatchesBruteForce(g 0.7, compute)")]
		[TestCase(0f, 0f, -1.5f, 0.7f, LookupTableBaking.GpuRaster, 0.03f, TestName = "Render_LookupTable_InsideLookingAway_MatchesBruteForce(g 0.7, raster)")]
		[TestCase(0f, 0f, -1.5f, 0.7f, LookupTableBaking.Cpu, 0.03f, TestName = "Render_LookupTable_InsideLookingAway_MatchesBruteForce(g 0.7, CPU)")]
		[TestCase(0f, 0f, -1.5f, 0.95f, LookupTableBaking.PreferGpuCompute, 0.03f, TestName = "Render_LookupTable_InsideLookingAway_MatchesBruteForce(g 0.95)")]
		[TestCase(0f, 0f, -1.5f, 0f, LookupTableBaking.PreferGpuCompute, 0.03f, TestName = "Render_LookupTable_InsideLookingAway_MatchesBruteForce(isotropic)")]
		[TestCase(0.3f, -0.2f, -2.4f, 0.7f, LookupTableBaking.PreferGpuCompute, 0.1f, TestName = "Render_LookupTable_InsideLookingAway_MatchesBruteForce(g 0.7, deeper, off axis)")]
		public void Render_LookupTable_InsideLookingAway_MatchesBruteForce(float x, float y, float z, float anisotropy,
			LookupTableBaking baking, float tolerance)
		{
			CompareWithBruteForce(new Vector3(x, y, z), tolerance, anisotropy: anisotropy, lookupBaking: baking,
				totalTolerance: tolerance);
		}

		// Henyey-Greenstein through the pre-integrated chord table (g 0 included: the table is then the plain window integral).
		// Accuracy of the table itself: PointLightChordTableTests.
		[TestCase(0f, 0f, 7f, 0f, 0.01f, TestName = "Render_LookupTable_MatchesBruteForce(g 0, outside)")]
		[TestCase(0.5f, -0.3f, 1.5f, 0f, 0.01f, TestName = "Render_LookupTable_MatchesBruteForce(g 0, camera inside)")]
		[TestCase(0f, 0f, 7f, 0.3f, 0.02f, TestName = "Render_LookupTable_MatchesBruteForce(g 0.3, outside)")]
		[TestCase(0.5f, -0.3f, 1.5f, 0.3f, 0.02f, TestName = "Render_LookupTable_MatchesBruteForce(g 0.3, camera inside)")]
		[TestCase(1.5f, -0.5f, 9f, 0.6f, 0.03f, TestName = "Render_LookupTable_MatchesBruteForce(g 0.6, off axis)")]
		[TestCase(0.5f, -0.3f, 1.5f, 0.8f, 0.05f, TestName = "Render_LookupTable_MatchesBruteForce(g 0.8, camera inside)")]
		[TestCase(0f, 0f, 7f, 0.9f, 0.1f, TestName = "Render_LookupTable_MatchesBruteForce(g 0.9, outside)")]
		public void Render_LookupTable_MatchesBruteForce(float x, float y, float z, float anisotropy, float tolerance)
		{
			CompareWithBruteForce(new Vector3(x, y, z), tolerance, anisotropy: anisotropy, totalTolerance: tolerance);
		}

		// The resolution is one number, rows; the table is twice as wide (also for odd and tiny sizes). The finer, the closer to
		// the brute force; accuracy by size: docs/dev/LookupTextures.md. 16 rows with the sqrt columns: 15.4% at a ray passing
		// near the lamp (the angle columns were inside 15%).
		[TestCase(16, 0.2f)]
		[TestCase(50, 0.03f)]
		[TestCase(64, 0.03f)]
		[TestCase(256, 0.02f)]
		[TestCase(512, 0.02f)]
		public void Render_LookupTable_CustomResolution(int rows, float tolerance)
		{
			// Read inside the callback: the pass (and its table) is rebuilt when the scene is disposed.
			var size = Vector2Int.zero;
			CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance, anisotropy: 0.8f, lookupRows: rows,
				totalTolerance: tolerance, afterLitRender: pass => size = pass.ChordTable != null ? new Vector2Int(pass.ChordTable.width, pass.ChordTable.height) : size);

			Assert.AreEqual(new Vector2Int(2 * rows, rows), size);
		}

		// Each baking type draws the same picture within the table's own accuracy, and reports what really baked it (the device
		// here has compute shaders and float render targets, so nothing falls back).
		[TestCase(LookupTableBaking.PreferGpuCompute)]
		[TestCase(LookupTableBaking.GpuRaster)]
		[TestCase(LookupTableBaking.Cpu)]
		public void Render_LookupTable_Baking_MatchesBruteForce(LookupTableBaking baking)
		{
			var used = LookupTableBaking.Cpu;
			var texture = "";
			CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.03f, anisotropy: 0.8f, lookupBaking: baking,
				totalTolerance: 0.03f, afterLitRender: pass =>
				{
					used = pass.LookupBaking;
					texture = pass.ChordTable.GetType().Name;
				});

			Assert.AreEqual(baking, used);
			Assert.AreEqual(baking == LookupTableBaking.Cpu ? "Texture2DArray" : "RenderTexture", texture);
		}

		// Switching the baking type, the rows and the model recreates / rebakes the table without a pass rebuild; the draws
		// stay right.
		[Test]
		public void Render_LookupTable_SwitchingBakingAndRows_KeepsDrawing()
		{
			using var scene = new RenderScene(1, Size);
			scene.SetCamera(Vector3.zero, Vector3.forward);
			scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.6f, DistanceFalloff.RangeScaled, LampGlare.None);
			scene.UsePointLightLookupTable(128, LookupTableBaking.Cpu);
			scene.AddPointLight(new Vector3(0f, 0f, 7f), RenderScene.DefaultTestPointLight());

			var reference = Total(scene.RenderLightContribution());
			Assert.Greater(reference, 0.0);

			foreach (var baking in new[] { LookupTableBaking.GpuRaster, LookupTableBaking.PreferGpuCompute, LookupTableBaking.Cpu })
			foreach (var rows in new[] { 128, 64 })
			{
				scene.Feature.LookupTableBaking = baking;
				scene.Feature.LookupTableRows = rows;
				scene.Feature.ScatteringAnisotropy = 0.6f;
				var total = Total(scene.RenderLightContribution());
				Assert.AreEqual(reference, total, reference * 0.01, $"{baking}, {rows} rows");
			}

			// A new model rebakes (GPU too): a different g changes the picture.
			scene.Feature.LookupTableBaking = LookupTableBaking.PreferGpuCompute;
			scene.Feature.ScatteringAnisotropy = 0.9f;
			Assert.Greater(math.abs(Total(scene.RenderLightContribution()) - reference), reference * 0.05, "g 0.9 should change the picture.");
		}

		// A table's LayoutVersion counts within that table only. Switching to a fresh table that is at the version the
		// previous one was bound at must still rebind: 0.4.1 kept the previous table's texture, destroyed once nothing held
		// that table, and no light drew until some other change rebaked. Row counts no other test uses, so every switch
		// goes to a table created for it.
		[Test]
		public void Render_LookupTable_SwitchingToFreshTablesRepeatedly_KeepsDrawing()
		{
			using var scene = new RenderScene(1, Size);
			scene.SetCamera(Vector3.zero, Vector3.forward);
			scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.6f, DistanceFalloff.RangeScaled, LampGlare.None);
			scene.UsePointLightLookupTable(128, LookupTableBaking.Cpu);
			scene.AddPointLight(new Vector3(0f, 0f, 7f), RenderScene.DefaultTestPointLight());

			var reference = Total(scene.RenderLightContribution());
			Assert.Greater(reference, 0.0);

			foreach (var rows in new[] { 97, 98, 99, 100, 101 })
			{
				scene.Feature.LookupTableRows = rows;
				var total = Total(scene.RenderLightContribution());
				Assert.AreEqual(reference, total, reference * 0.02, $"{rows} rows");
			}
		}

		[Test]
		public void Render_LookupTable_Resolution_IsClamped()
		{
			using var scene = new RenderScene(1, Size);
			scene.SetCamera(Vector3.zero, Vector3.forward);
			scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.6f, DistanceFalloff.RangeScaled, LampGlare.None);
			scene.UsePointLightLookupTable(100000);
			scene.AddPointLight(new Vector3(0f, 0f, 7f), RenderScene.DefaultTestPointLight());

			var size = Vector2Int.zero;
			scene.RenderLightContribution(() => size = new Vector2Int(scene.Feature.PointLightRenderPass.ChordTable.width, scene.Feature.PointLightRenderPass.ChordTable.height));
			Assert.AreEqual(new Vector2Int(1024, 512), size);

			scene.Feature.LookupTableRows = 1;
			scene.RenderLightContribution(() => size = new Vector2Int(scene.Feature.PointLightRenderPass.ChordTable.width, scene.Feature.PointLightRenderPass.ChordTable.height));
			Assert.AreEqual(new Vector2Int(16, 8), size);
		}

		[Test]
		public void Render_LookupTable_FollowsTheScatteringSettings()
		{
			CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.03f, anisotropy: 0.6f, falloff: DistanceFalloff.Unity,
				totalTolerance: 0.03f);
			CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.03f, anisotropy: 0.6f, glare: LampGlare.Point,
				totalTolerance: 0.03f);
		}

		// ---------- Light profiles (slices of the table array) ----------

		// A light whose profile is Henyey-Greenstein g 0.8 under an isotropic feature: per light phase, in every baking type.
		[TestCase(LookupTableBaking.PreferGpuCompute)]
		[TestCase(LookupTableBaking.GpuRaster)]
		[TestCase(LookupTableBaking.Cpu)]
		public void Render_LookupTable_LightProfile_MatchesBruteForce(LookupTableBaking baking)
		{
			var profile = Profile(LightProfileSource.Model, 0.8f);
			try
			{
				var slices = 0;
				CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.03f, lookupBaking: baking,
					profiles: new[] { profile }, lightProfile: 1, expectedAnisotropy: 0.8, totalTolerance: 0.03f,
					afterLitRender: pass => slices = pass.ChordTable != null ? TextureSlices(pass.ChordTable) : 0);
				Assert.AreEqual(1, slices, "Only the profile's slice: no light uses the Scattering settings.");
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		// Only used profiles have slices, and a resize keeps the finished ones: a light of profile 1 draws the same picture
		// before and after a light of profile 2 (behind the camera) makes the array grow (Least Memory: 1 -> 2 slices), the
		// kept slice copied on the GPU (or between readable arrays) instead of rebaked.
		[TestCase(LookupTableBaking.PreferGpuCompute)]
		[TestCase(LookupTableBaking.GpuRaster)]
		[TestCase(LookupTableBaking.Cpu)]
		public void Render_LightProfiles_GrowingTheArray_KeepsTheBakedSlices(LookupTableBaking baking)
		{
			var first = Profile(LightProfileSource.Model, 0.8f);
			var second = Profile(LightProfileSource.Model, 0.3f);
			try
			{
				using var scene = new RenderScene(1, Size);
				scene.SetCamera(Vector3.zero, Vector3.forward);
				scene.UseScattering(ScatteringPhase.Isotropic, 0f, DistanceFalloff.RangeScaled, LampGlare.None);
				scene.UsePointLightLookupTable(PointLightChordTable.Rows, baking);
				scene.UsePointLightProfiles(first, second);
				scene.UseLightProfileSlots(1000f, LookupTableStrategy.LeastMemory);

				var data = RenderScene.DefaultTestPointLight();
				scene.AddPointLight(new Vector3(0.5f, -0.3f, 6f), data, 1);

				var capacity = 0;
				var slices = "";
				var before = scene.RenderLightContribution(() =>
				{
					capacity = scene.Feature.PointLightRenderPass.ProfileSliceCapacity;
					slices = scene.Feature.PointLightRenderPass.DescribeChordSlices();
				});
				Assert.AreEqual(1, capacity, slices);

				var behind = scene.Feature.Store.AddPointLight(new float3(0f, 0f, -20f), data);
				Assert.IsTrue(scene.Feature.Store.SetProfile(behind, second));
				var after = scene.RenderLightContribution(() => capacity = scene.Feature.PointLightRenderPass.ProfileSliceCapacity);
				Assert.IsTrue(scene.Feature.Store.Remove(behind), "The light behind the camera was removed.");

				Assert.AreEqual(2, capacity, "The array grew for profile 2.");
				Assert.Greater(Total(before), 0.0);
				Assert.AreEqual(Total(before), Total(after), Total(before) * 1e-3, "Profile 1's slice kept its content.");
			}
			finally
			{
				Object.DestroyImmediate(first);
				Object.DestroyImmediate(second);
			}
		}

		/// <summary>
		/// Two features on one renderer, one at full resolution and one through its light buffer: each feature's light-buffer
		/// state is its own (the camera context keys it per feature), so the second feature neither drops nor doubles the
		/// first one's lights, its own lights draw like the first one's, and both point passes read one shared table.
		/// </summary>
		[Test]
		public void Render_TwoFeatures_ShareTheTable_EachWithItsOwnLightBuffer()
		{
			var store = ScriptableObject.CreateInstance<LightStore>();
			try
			{
				using var scene = new RenderScene(1, Size);
				scene.SetCamera(Vector3.zero, Vector3.forward);
				scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.5f, DistanceFalloff.RangeScaled, LampGlare.None);
				var position = new Vector3(0.5f, -0.3f, 6f);
				scene.AddPointLight(position);

				var alone = scene.RenderLightContribution();

				var second = scene.AddSecondFeature(store);
				second.LightBufferScale = 0.5f;
				var light = LightHandle.Null;
				var otherFeatureLight = scene.RenderContribution(
					() => light = store.AddPointLight((float3)position, RenderScene.DefaultTestPointLight()),
					() => store.Remove(light));

				// The first feature's lights, now drawn next to the second feature's (its light kept in both renders).
				light = store.AddPointLight((float3)position, RenderScene.DefaultTestPointLight());
				Texture firstTable = null, secondTable = null;
				var withSecond = scene.RenderLightContribution(() =>
				{
					firstTable = scene.Feature.PointLightRenderPass.ChordTable;
					secondTable = second.PointLightRenderPass.ChordTable;
				});
				store.Remove(light);

				Assert.Greater(Total(alone), 0.0);
				Assert.AreEqual(Total(alone), Total(withSecond), Total(alone) * 1e-3,
					"The second feature changed what the first one's lights add.");
				Assert.AreEqual(Total(alone), Total(otherFeatureLight), Total(alone) * 0.05,
					"The second feature's light (through its light buffer) differs from the first one's.");
				Assert.IsNotNull(firstTable);
				Assert.AreSame(firstTable, secondTable, "Both features read one shared table.");
			}
			finally
			{
				Object.DestroyImmediate(store);
			}
		}

		/// <summary>
		/// A deactivated feature asks the lookup tables for nothing: its slices go (here at once, released explicitly), and
		/// come back with the same picture when it is active again.
		/// </summary>
		[Test]
		public void Render_InactiveFeature_HoldsNoSlices()
		{
			using var scene = new RenderScene(1, Size);
			var wasActive = scene.Feature.isActive;
			try
			{
				scene.SetCamera(Vector3.zero, Vector3.forward);
				scene.UseLightProfileSlots(1000f, LookupTableStrategy.LeastMemory);
				scene.AddPointLight(new Vector3(0.5f, -0.3f, 6f));

				var occupied = 0;
				var before = scene.RenderLightContribution(() => occupied = scene.Feature.PointLightRenderPass.OccupiedProfileSlices);
				Assert.AreEqual(1, occupied, "Active: the Scattering settings' slice.");

				scene.Feature.SetActive(false);
				scene.Feature.ReleaseUnusedLookupSlices();
				var inactive = scene.RenderLightContribution(() => occupied = scene.Feature.PointLightRenderPass.OccupiedProfileSlices);
				Assert.AreEqual(0, occupied, "Inactive: no slice, though the store has the light.");
				Assert.AreEqual(0.0, Total(inactive), 1e-6, "Inactive: nothing drawn.");

				scene.Feature.SetActive(true);
				var after = scene.RenderLightContribution(() => occupied = scene.Feature.PointLightRenderPass.OccupiedProfileSlices);
				Assert.AreEqual(1, occupied, "Active again: the slice is back.");
				Assert.Greater(Total(before), 0.0);
				Assert.AreEqual(Total(before), Total(after), Total(before) * 1e-3, "The same picture as before.");
			}
			finally
			{
				scene.Feature.SetActive(wasActive);
			}
		}

		/// <summary>
		/// A profile whose slice key appears only after the frame's settle, with nothing drawn before it (here: the profile
		/// replaced between the settle and the camera by one not in the store, <see cref="LightStore.ReplaceProfile"/>): its
		/// lights are skipped for that frame (remap -1) instead of drawing another profile's slice, and drawn from the next
		/// one. Point Light Profiles turned on at the same moment instead keeps the lights drawing as they did (the
		/// Scattering slice) until the profile's slice exists: no blink.
		/// </summary>
		[Test]
		public void Render_ProfileWithoutASliceYet_IsSkippedForTheFrame()
		{
			var profile = Profile(LightProfileSource.Model, 0.8f);
			var replacement = Profile(LightProfileSource.Model, 0.3f);
			try
			{
				using var scene = new RenderScene(1, Size);
				scene.SetCamera(Vector3.zero, Vector3.forward);
				scene.UseProfileFeatures(true, true, false, true);
				scene.UsePointLightProfiles(profile);
				scene.AddPointLight(new Vector3(0.5f, -0.3f, 6f), RenderScene.DefaultTestPointLight(), 1);
				var store = scene.Feature.Store;

				var slice = 0;
				int SliceOf(LightProfile of) => scene.Feature.PointLightRenderPass.SliceOfProfile(store.ProfileSlotOf(of));

				var unprofiled = scene.RenderLightContribution();
				scene.OnNextCamera(() => scene.Feature.UsePointLightProfiles = true);
				var toggled = scene.RenderLightContribution(() => slice = SliceOf(profile));
				Assert.GreaterOrEqual(slice, 0, "The Scattering slice it drew with.");
				Assert.AreEqual(Total(unprofiled), Total(toggled), Total(unprofiled) * 1e-4, "Drawn as before until the slice exists.");

				var drawn = scene.RenderLightContribution(() => slice = SliceOf(profile));
				Assert.GreaterOrEqual(slice, 0);
				Assert.Greater(Total(drawn), 0.0, "Drawn with its profile from the next frame.");
				Assert.Greater(math.abs(Total(drawn) - Total(unprofiled)), Total(unprofiled) * 1e-3, "Its own profile.");

				// The lights' profile replaced by one never drawn: no class to keep, skipped for the frame.
				var replacedSlice = 0;
				var frames = scene.RenderFrames(2, (frame, _) =>
				{
					if (frame == 0)
						scene.OnNextCamera(() => Assert.IsTrue(store.ReplaceProfile(profile, replacement)));
				}, frame =>
				{
					if (frame == 0)
						replacedSlice = SliceOf(replacement);
				});
				Assert.AreEqual(-1, replacedSlice, "No slice for the new profile yet, none drawn before: the sentinel.");
				Assert.AreEqual(0.0, Total(frames[0]), 1e-6, "The light is skipped for the frame.");
				Assert.Greater(Total(frames[1]), 0.0, "Drawn from the next frame.");
			}
			finally
			{
				Object.DestroyImmediate(profile);
				Object.DestroyImmediate(replacement);
			}
		}

		/// <summary>
		/// The table's rows changed between the settle and a camera: point lights and the spot lights' inner cone keep
		/// drawing from the previous table (the same picture) until a settle has given the new one their slices, then switch.
		/// </summary>
		[Test]
		public void Render_TableChangedBetweenCameras_BothLightTypesDrawThePreviousTableUntilTheSettle()
		{
			using var scene = new RenderScene(1, Size);
			scene.SetCamera(Vector3.zero, Vector3.forward);
			scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.6f, DistanceFalloff.RangeScaled, LampGlare.None);
			scene.UsePointLightLookupTable(PointLightChordTable.Rows, LookupTableBaking.PreferGpuCompute);
			scene.AddPointLight(new Vector3(0.5f, -0.3f, 6f));
			scene.AddLight(new Vector3(-1.5f, 0f, 7f), Quaternion.LookRotation(new Vector3(0.6f, 0f, 1f)));

			Texture pointTable = null, spotTable = null;
			void ReadTables()
			{
				pointTable = scene.Feature.PointLightRenderPass.ChordTable;
				spotTable = scene.Feature.SpotLightRenderPass.InnerTable;
			}

			var before = scene.RenderLightContribution(ReadTables);
			Assert.IsNotNull(pointTable);
			Assert.AreSame(pointTable, spotTable, "Both light types read the shared table.");
			var previous = pointTable;

			scene.OnNextCamera(() => scene.UsePointLightLookupTable(64, LookupTableBaking.PreferGpuCompute));
			var during = scene.RenderLightContribution(ReadTables);
			Assert.AreSame(previous, pointTable, "Point lights: the previous table until the settle.");
			Assert.AreSame(previous, spotTable, "Spot lights: the previous table until the settle.");
			Assert.AreEqual(Total(before), Total(during), Total(before) * 1e-4, "The same picture meanwhile.");

			var after = scene.RenderLightContribution(ReadTables);
			Assert.AreNotSame(previous, pointTable, "Switched after the settle.");
			Assert.AreEqual(64, pointTable.height, "The new table's rows.");
			Assert.AreSame(pointTable, spotTable);
			Assert.AreEqual(Total(before), Total(after), Total(before) * 0.02, "A coarser table, about the same picture.");
		}

		/// <summary>
		/// A Scattering change between the settle and a camera, point lights: while the new key has no slice, they draw the
		/// slice they last drew with if only the anisotropy changed (the same picture as before), and are skipped for the
		/// frame if the falloff changed (the shader's keywords already follow it); the next frame draws the new settings.
		/// </summary>
		[Test]
		public void Render_ScatteringChangedBetweenCameras_PointLightsDrawThePreviousSliceOnlyForAnAnisotropyChange()
		{
			using var scene = new RenderScene(1, Size);
			scene.SetCamera(Vector3.zero, Vector3.forward);
			scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.5f, DistanceFalloff.RangeScaled, LampGlare.None);
			scene.AddPointLight(new Vector3(0.8f, -0.4f, 6f));

			var before = scene.RenderLightContribution();
			scene.OnNextCamera(() => scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.7f, DistanceFalloff.RangeScaled, LampGlare.None));
			var during = scene.RenderLightContribution();
			var after = scene.RenderLightContribution();
			Assert.Greater(Total(before), 0.0);
			Assert.AreEqual(Total(before), Total(during), Total(before) * 1e-4, "The previous slice meanwhile.");
			Assert.Greater(math.abs(Total(after) - Total(before)), Total(before) * 1e-3, "Then the new anisotropy.");

			scene.OnNextCamera(() => scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.7f, DistanceFalloff.Unity, LampGlare.None));
			Assert.AreEqual(0.0, Total(scene.RenderLightContribution()), 1e-6, "A falloff change: skipped for the frame.");
			Assert.Greater(Total(scene.RenderLightContribution()), 0.0, "Then drawn.");
		}

		/// <summary>
		/// The same for spot lights: an anisotropy change keeps the previous slice for the inner cone (drawn, the penumbra
		/// already with the new phase), a falloff change skips the frame.
		/// </summary>
		[Test]
		public void Render_ScatteringChangedBetweenCameras_SpotLightsLikePointLights()
		{
			using var scene = new RenderScene(1, Size);
			scene.SetCamera(Vector3.zero, Vector3.forward);
			scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.5f, DistanceFalloff.RangeScaled, LampGlare.None);
			scene.AddLight(new Vector3(-1.5f, 0f, 7f), Quaternion.LookRotation(new Vector3(0.6f, 0f, 1f)));

			Texture table = null;
			var before = scene.RenderLightContribution();
			scene.OnNextCamera(() => scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.7f, DistanceFalloff.RangeScaled, LampGlare.None));
			var during = scene.RenderLightContribution(() => table = scene.Feature.SpotLightRenderPass.InnerTable);
			Assert.IsNotNull(table, "The previous slice meanwhile.");
			Assert.Greater(Total(during), Total(before) * 0.5);

			scene.OnNextCamera(() => scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.7f, DistanceFalloff.Unity, LampGlare.None));
			Assert.AreEqual(0.0, Total(scene.RenderLightContribution()), 1e-6, "A falloff change: skipped for the frame.");
			Assert.Greater(Total(scene.RenderLightContribution()), 0.0, "Then drawn.");
		}

		/// <summary>
		/// The rows changed and changed back between the settle and a camera: no pending table is left, the lights keep their
		/// table without a switch.
		/// </summary>
		[Test]
		public void Render_TableChangedAndRevertedBetweenCameras_KeepsTheTable()
		{
			using var scene = new RenderScene(1, Size);
			scene.SetCamera(Vector3.zero, Vector3.forward);
			scene.UsePointLightLookupTable(PointLightChordTable.Rows, LookupTableBaking.PreferGpuCompute);
			scene.AddPointLight(new Vector3(0.5f, -0.3f, 6f));
			scene.AddLight(new Vector3(-1.5f, 0f, 7f), Quaternion.LookRotation(new Vector3(0.6f, 0f, 1f)));

			Texture point = null, spot = null;
			var before = scene.RenderLightContribution(() =>
			{
				point = scene.Feature.PointLightRenderPass.ChordTable;
				spot = scene.Feature.SpotLightRenderPass.InnerTable;
			});
			var table = point;
			Assert.AreSame(table, spot);

			scene.OnNextCamera(() =>
			{
				scene.UsePointLightLookupTable(64, LookupTableBaking.PreferGpuCompute);
				scene.UsePointLightLookupTable(PointLightChordTable.Rows, LookupTableBaking.PreferGpuCompute);
			});
			scene.RenderLightContribution();
			var after = scene.RenderLightContribution(() =>
			{
				point = scene.Feature.PointLightRenderPass.ChordTable;
				spot = scene.Feature.SpotLightRenderPass.InnerTable;
			});
			Assert.AreSame(table, point, "Point lights kept their table.");
			Assert.AreSame(table, spot, "Spot lights kept their table.");
			Assert.AreEqual(Total(before), Total(after), Total(before) * 1e-4);
		}

		/// <summary>
		/// Spot and point lights sharing one slice of one table, baked on the GPU by whichever pass reaches it first (both
		/// passes' imports on RenderGraph, both OnCameraSetup bakes on the Compatibility path): drawn together they add up
		/// to what each draws alone (each is checked against the brute force elsewhere).
		/// </summary>
		[TestCase(LookupTableBaking.PreferGpuCompute)]
		[TestCase(LookupTableBaking.GpuRaster)]
		public void Render_SpotAndPointSharingOneGpuBake_AddUp(LookupTableBaking baking)
		{
			var spotPosition = new Vector3(-1.5f, 0f, 7f);
			var spotRotation = Quaternion.LookRotation(new Vector3(0.6f, 0f, 1f));
			var pointPosition = new Vector3(0.8f, -0.4f, 6f);

			LightContribution Render(bool spot, bool point, out Texture pointTable, out Texture spotTable)
			{
				using var scene = new RenderScene(1, Size);
				scene.SetCamera(Vector3.zero, Vector3.forward);
				scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.5f, DistanceFalloff.RangeScaled, LampGlare.None);
				scene.UsePointLightLookupTable(PointLightChordTable.Rows, baking);
				if (spot)
					scene.AddLight(spotPosition, spotRotation);

				if (point)
					scene.AddPointLight(pointPosition);

				Texture readPoint = null, readSpot = null;
				var glow = scene.RenderLightContribution(() =>
				{
					readPoint = scene.Feature.PointLightRenderPass.ChordTable;
					readSpot = scene.Feature.SpotLightRenderPass.InnerTable;
				});
				pointTable = readPoint;
				spotTable = readSpot;
				return glow;
			}

			// Together first: a fresh slice (each scene drops unused ones), baked once for both passes.
			var both = Render(true, true, out var sharedPoint, out var sharedSpot);
			Assert.IsNotNull(sharedPoint);
			Assert.AreSame(sharedPoint, sharedSpot, "One table for both light types.");
			Assert.IsInstanceOf<RenderTexture>(sharedPoint, "Baked on the GPU.");

			var spotAlone = Render(true, false, out _, out _);
			var pointAlone = Render(false, true, out _, out _);
			Assert.Greater(Total(spotAlone), 0.0);
			Assert.Greater(Total(pointAlone), 0.0);
			Assert.AreEqual(Total(spotAlone) + Total(pointAlone), Total(both), Total(both) * 1e-3);
		}

		/// <summary>
		/// A render texture table that lost its content (device reset, memory pressure) is recreated and rebaked before the
		/// next camera draws: the same picture for both light types.
		/// </summary>
		[TestCase(LookupTableBaking.PreferGpuCompute)]
		[TestCase(LookupTableBaking.GpuRaster)]
		public void Render_TableThatLostItsContent_IsRebaked(LookupTableBaking baking)
		{
			using var scene = new RenderScene(1, Size);
			scene.SetCamera(Vector3.zero, Vector3.forward);
			scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.5f, DistanceFalloff.RangeScaled, LampGlare.None);
			scene.UsePointLightLookupTable(PointLightChordTable.Rows, baking);
			scene.AddPointLight(new Vector3(0.8f, -0.4f, 6f));
			scene.AddLight(new Vector3(-1.5f, 0f, 7f), Quaternion.LookRotation(new Vector3(0.6f, 0f, 1f)));

			Texture table = null;
			var before = scene.RenderLightContribution(() => table = scene.Feature.PointLightRenderPass.ChordTable);
			Assert.IsInstanceOf<RenderTexture>(table);

			((RenderTexture)table).Release();
			var after = scene.RenderLightContribution();
			Assert.Greater(Total(before), 0.0);
			Assert.AreEqual(Total(before), Total(after), Total(before) * 1e-4, "Rebaked: the same picture.");
		}

		/// <summary>
		/// Least Memory: when the slices of the first profiles go, the last one is packed down to slice 0 (copied on the
		/// GPU, not rebaked) and its light draws exactly as before.
		/// </summary>
		[Test]
		public void Render_LightProfiles_PackingDown_KeepsTheMovedSlice()
		{
			var profiles = new[]
			{
				Profile(LightProfileSource.Model, 0.2f), Profile(LightProfileSource.Model, 0.5f), Profile(LightProfileSource.Model, 0.8f)
			};
			try
			{
				using var scene = new RenderScene(1, Size);
				scene.SetCamera(Vector3.zero, Vector3.forward);
				scene.UseScattering(ScatteringPhase.Isotropic, 0f, DistanceFalloff.RangeScaled, LampGlare.None);
				scene.UsePointLightLookupTable(PointLightChordTable.Rows, LookupTableBaking.PreferGpuCompute);
				scene.UsePointLightProfiles(profiles);
				scene.UseLightProfileSlots(1000f, LookupTableStrategy.LeastMemory);

				var data = RenderScene.DefaultTestPointLight();
				scene.AddPointLight(new Vector3(0.5f, -0.3f, 6f), data, 3);

				// Profiles 1 and 2 on lights behind the camera: slices 0 and 1, profile 3 on slice 2.
				var behind = new LightHandle[2];
				for (var i = 0; i < 2; i++)
				{
					behind[i] = scene.Feature.Store.AddPointLight(new float3(0f, 0f, -20f), data);
					Assert.IsTrue(scene.Feature.Store.SetProfile(behind[i], profiles[i]));
				}

				var slice = -1;
				int SliceOfTheThird() => scene.Feature.PointLightRenderPass.SliceOfProfile(scene.Feature.Store.ProfileSlotOf(profiles[2]));
				var before = scene.RenderLightContribution(() => slice = SliceOfTheThird());
				Assert.AreEqual(2, slice, "Profile 3 on the third slice.");

				foreach (var handle in behind)
					Assert.IsTrue(scene.Feature.Store.Remove(handle));

				scene.Feature.ReleaseUnusedLookupSlices();
				var capacity = 0;
				var after = scene.RenderLightContribution(() =>
				{
					slice = SliceOfTheThird();
					capacity = scene.Feature.PointLightRenderPass.ProfileSliceCapacity;
				});
				Assert.AreEqual(1, capacity, "Least Memory: one slice left.");
				Assert.AreEqual(0, slice, "Packed down to slice 0.");
				Assert.Greater(Total(before), 0.0);
				Assert.AreEqual(Total(before), Total(after), Total(before) * 1e-4, "The moved slice draws as before.");
			}
			finally
			{
				foreach (var profile in profiles)
					Object.DestroyImmediate(profile);
			}
		}

		/// <summary>
		/// The registry's per-frame path allocates nothing managed once warm: the settle (every consumer's requests, the
		/// tables' counts and updates) and both passes' table refresh for a camera.
		/// </summary>
		[Test]
		public void LookupPerFrame_AllocatesNoManagedMemory()
		{
			using var scene = new RenderScene(1, Size);
			scene.SetCamera(Vector3.zero, Vector3.forward);
			scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.5f, DistanceFalloff.RangeScaled, LampGlare.None);
			scene.AddPointLight(new Vector3(0.8f, -0.4f, 6f));
			scene.AddLight(new Vector3(-1.5f, 0f, 7f), Quaternion.LookRotation(new Vector3(0.6f, 0f, 1f)));
			scene.RenderLightContribution();
			scene.RenderLightContribution();

			var point = scene.Feature.PointLightRenderPass;
			var spot = scene.Feature.SpotLightRenderPass;
			void PerFrame()
			{
				LookupTableRegistry.Settle();
				point.RefreshLookupBindingsForTests();
				spot.RefreshInnerTableBindingForTests();
			}

			PerFrame();
			Assert.That(PerFrame, UnityEngine.TestTools.Constraints.ConstraintExtensions.AllocatingGCMemory(Is.Not));
		}

		// A slice no light uses stays for the release delay, and goes at once on an explicit release.
		[Test]
		public void Render_LightProfiles_UnusedSlices_StayUntilReleased()
		{
			var profile = Profile(LightProfileSource.Model, 0.5f);
			try
			{
				using var scene = new RenderScene(1, Size);
				scene.SetCamera(Vector3.zero, Vector3.forward);
				scene.UsePointLightProfiles(profile);
				scene.UseLightProfileSlots(1000f, LookupTableStrategy.LeastMemory);
				scene.AddPointLight(new Vector3(0f, 0f, 7f), RenderScene.DefaultTestPointLight());

				var light = scene.Feature.Store.AddPointLight(new float3(0f, 0f, -20f), RenderScene.DefaultTestPointLight());
				Assert.IsTrue(scene.Feature.Store.SetProfile(light, profile));
				var occupied = 0;
				scene.RenderLightContribution(() => occupied = scene.Feature.PointLightRenderPass.OccupiedProfileSlices);
				Assert.AreEqual(2, occupied, "The Scattering settings and the profile.");

				scene.Feature.Store.Remove(light);
				scene.RenderLightContribution();
				scene.RenderLightContribution(() => occupied = scene.Feature.PointLightRenderPass.OccupiedProfileSlices);
				Assert.AreEqual(2, occupied, "Within the release delay the slice stays.");

				scene.Feature.ReleaseUnusedLookupSlices();
				scene.RenderLightContribution(() => occupied = scene.Feature.PointLightRenderPass.OccupiedProfileSlices);
				Assert.AreEqual(1, occupied, "Released on request.");
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		// Point Light Profiles off: a profiled light draws like an unprofiled one (the feature's model, isotropic here), through
		// the table or in closed form.
		[TestCase(false)]
		[TestCase(true)]
		public void Render_ProfilesOff_ProfiledLightDrawsTheScatteringSettings(bool closedForm)
		{
			var profile = Profile(LightProfileSource.Model, 0.8f);
			try
			{
				CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.01f, profiles: new[] { profile },
					lightProfile: 1, expectedAnisotropy: 0.0, closedForm: closedForm, profilesEnabled: false);
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		// A Curve profile whose curve is the range-scaled window draws what the model draws.
		[TestCase(LookupTableBaking.PreferGpuCompute)]
		[TestCase(LookupTableBaking.GpuRaster)]
		[TestCase(LookupTableBaking.Cpu)]
		public void Render_LookupTable_CurveProfile_MatchesBruteForce(LookupTableBaking baking)
		{
			var profile = Profile(LightProfileSource.Curve, 0.6f);
			try
			{
				CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.03f, lookupBaking: baking,
					profiles: new[] { profile }, lightProfile: 1, expectedAnisotropy: 0.6, totalTolerance: 0.03f);
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		// A Raw Table profile holding a baked table (here a CPU bake of g 0.6 at another size: resampled) draws that table.
		[TestCase(LookupTableBaking.PreferGpuCompute)]
		[TestCase(LookupTableBaking.GpuRaster)]
		[TestCase(LookupTableBaking.Cpu)]
		public void Render_LookupTable_RawTableProfile_MatchesBruteForce(LookupTableBaking baking)
		{
			var raw = PointLightChordTable.Create(ChordTableReference.Model(0.6f, columns: RenderScene.LookupAccuracy), 256);
			var profile = Profile(LightProfileSource.RawTable, 0f, raw);
			try
			{
				CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.03f, lookupBaking: baking,
					profiles: new[] { profile }, lightProfile: 1, expectedAnisotropy: 0.6, totalTolerance: 0.03f);
			}
			finally
			{
				Object.DestroyImmediate(profile);
				Object.DestroyImmediate(raw);
			}
		}

		// The CPU bake reads a raw table straight from its pixel data (a Burst job, no managed pixel array) in every float
		// layout it supports: one, two (the table's own RG16F, above) or four channels, 32 or 16-bit.
		[TestCase(UnityEngine.Experimental.Rendering.GraphicsFormat.R32_SFloat)]
		[TestCase(UnityEngine.Experimental.Rendering.GraphicsFormat.R16_SFloat)]
		[TestCase(UnityEngine.Experimental.Rendering.GraphicsFormat.R32G32B32A32_SFloat)]
		public void Render_LookupTable_RawTableFormats_CpuBake_MatchBruteForce(UnityEngine.Experimental.Rendering.GraphicsFormat format)
		{
			var source = PointLightChordTable.Create(ChordTableReference.Model(0.6f, columns: RenderScene.LookupAccuracy), 128);
			var raw = RawTableIn(source, format);
			var profile = Profile(LightProfileSource.RawTable, 0f, raw);
			try
			{
				CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.03f, lookupBaking: LookupTableBaking.Cpu,
					profiles: new[] { profile }, lightProfile: 1, expectedAnisotropy: 0.6, totalTolerance: 0.03f);
			}
			finally
			{
				Object.DestroyImmediate(profile);
				Object.DestroyImmediate(raw);
				Object.DestroyImmediate(source);
			}
		}

		// A raw table the CPU can't read (a packed 3-byte format here) is reported once, and the slice bakes the profile's
		// model instead (isotropic here).
		[Test]
		public void Render_LookupTable_RawTableUnsupportedFormat_CpuBake_FallsBackToTheModel()
		{
			var raw = new Texture2D(16, 8, TextureFormat.RGB24, false, true);
			var profile = Profile(LightProfileSource.RawTable, 0f, raw);
			try
			{
				LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("can't be read on the CPU"));
				CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.01f, lookupBaking: LookupTableBaking.Cpu,
					profiles: new[] { profile }, lightProfile: 1, expectedAnisotropy: 0.0, totalTolerance: 0.01f);
			}
			finally
			{
				Object.DestroyImmediate(profile);
				Object.DestroyImmediate(raw);
			}
		}

		// Editing a profile rebakes its slice by the next frame: the picture follows the new anisotropy.
		[TestCase(LookupTableBaking.PreferGpuCompute)]
		[TestCase(LookupTableBaking.GpuRaster)]
		[TestCase(LookupTableBaking.Cpu)]
		public void Render_LookupTable_EditedProfile_Rebakes(LookupTableBaking baking)
		{
			var profile = Profile(LightProfileSource.Model, 0.3f);
			try
			{
				using var scene = new RenderScene(1, Size);
				scene.SetCamera(Vector3.zero, Vector3.forward);
				scene.UsePointLightLookupTable(PointLightChordTable.Rows, baking);
				scene.UsePointLightProfiles(profile);
				scene.AddPointLight(new Vector3(0.5f, -0.3f, 1.5f), RenderScene.DefaultTestPointLight(), 1);

				var before = Total(scene.RenderLightContribution());
				profile.Anisotropy = 0.9f;
				var after = Total(scene.RenderLightContribution());
				profile.Anisotropy = 0.3f;
				var back = Total(scene.RenderLightContribution());

				Assert.Greater(math.abs(after - before), before * 0.05, "g 0.9 changes the picture.");
				Assert.AreEqual(before, back, before * 1e-4, "Back to g 0.3: the same picture.");
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		// Profiles through constant buffers (OpenGL ES 3): the profile index travels in the 3-row records.
		[Test]
		public void Render_LookupTable_ConstantBuffers_LightProfile_MatchesBruteForce()
		{
			var profile = Profile(LightProfileSource.Model, 0.8f);
			try
			{
				CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.03f, bufferType: GpuBufferType.Constant,
					profiles: new[] { profile }, lightProfile: 1, expectedAnisotropy: 0.8, totalTolerance: 0.03f);
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		// Clip pieces are two fetches each, with Henyey-Greenstein: one class per integration path (loops over two and three
		// pieces, the general walk).
		[TestCase("KeepLowerPart")]
		[TestCase("KeepMinusCutOut")]
		[TestCase("TwoRoomsApart")]
		[TestCase("TwoCutOuts")]
		[TestCase("RoomTwoPillars")]
		[TestCase("FourPiecesExact", 5)]
		public void Render_LookupTable_ClipBoxes_MatchBruteForce(string setup, int pieceLimit = FulumaSpotLightRenderPass.MinClipBoxPieces)
		{
			var clipped = false;
			CompareWithBruteForce(new Vector3(0f, 0.3f, 6f), tolerance: 0.04f, range: 3f, clipBoxSetup: setup, anisotropy: 0.6f,
				clipBoxPieceLimit: pieceLimit, totalTolerance: 0.03f,
				afterLitRender: pass => clipped = pass.LastRecordedClipBoxes);
			Assert.IsTrue(clipped, "The clip box variants should have drawn the light.");
		}

		[Test]
		public void Render_LookupTable_ConstantBuffers_MatchBruteForce()
		{
			CompareWithBruteForce(new Vector3(0.5f, -0.3f, 1.5f), tolerance: 0.03f, anisotropy: 0.6f, bufferType: GpuBufferType.Constant,
				totalTolerance: 0.03f);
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

		// More lights than one 16 KB window holds (341 records of 3 rows), static and dynamic, at every LOD: the draws split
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
				// A plain comparison per pixel; the assertion (and its message) only on a mismatch.
				if (math.abs(constant.Pixel(x, y).g - expected) > 1e-3f + 0.002f * expected)
					Assert.AreEqual(expected, constant.Pixel(x, y).g, 1e-3f + 0.002f * expected, $"Pixel ({x}, {y})");
			}
		}

		// ---------- Clip boxes ----------

		// The spot light tests' box setups around (0, 0, 6), on a point light there: each clip class's variant (and the
		// general walk) against the brute force over the same region. Every piece is two table fetches.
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
			Assert.AreEqual(400 - PointLightRecords.ClipBoxLimit(1024), skipped);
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

		[Test]
		public void Render_DynamicLights_MatchStaticLights()
		{
			using var scene = new RenderScene(size: Size);
			scene.AddPointLight(new Vector3(0.5f, 0f, 6f));
			scene.AddPointLight(new Vector3(-0.3f, 0.2f, 1f));
			var staticGlow = scene.RenderLightContribution();

			scene.UseDynamicLights(true);
			var dynamicGlow = scene.RenderLightContribution();

			// A plain comparison per pixel; the assertion (and its message) only on a mismatch.
			for (var y = 0; y < Size; y++)
			for (var x = 0; x < Size; x++)
			{
				if (math.abs(dynamicGlow.Pixel(x, y).g - staticGlow.Pixel(x, y).g) > 1e-3f)
					Assert.AreEqual(staticGlow.Pixel(x, y).g, dynamicGlow.Pixel(x, y).g, 1e-3f, $"Pixel ({x}, {y})");
			}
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
				// A plain comparison per pixel; the assertion (and its message) only on a mismatch.
				if (math.abs(both.Pixel(x, y).g - expected) > 1e-3f + relative * expected)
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

		/// <summary>
		/// The feature's point light descriptor decides the pass's LODs: four LODs of both mesh kinds (one more than the
		/// built-in set, so the descriptor visibly wins over the fallback) give four submeshes with each LOD's own
		/// triangle count. Their authored quality only matters to the closed form (here every LOD draws through the table).
		/// <para>Guards a point pass that ignores the feature's descriptor or builds its submeshes in another order than
		/// the culler's LOD indices (the spot pass has this test; the point pass had none).</para>
		/// </summary>
		[Test]
		public void Feature_DrawsWithEveryLodOfItsDescriptor()
		{
			var descriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
			descriptor.SetLods(new[]
			{
				PointLightProxyDescriptor.Octahedron(0.3f, 3),
				PointLightProxyDescriptor.Banded(0.1f, LightQuality.Fast, 8, 6, 4),
				PointLightProxyDescriptor.Octahedron(0.03f, 1, LightQuality.Fast),
				PointLightProxyDescriptor.Octahedron(0f, 0)
			});

			try
			{
				using var scene = new RenderScene(size: Size);
				scene.UsePointLightLods(true);
				scene.UsePointLightDescriptor(descriptor);
				scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.3f, DistanceFalloff.RangeScaled, LampGlare.None);
				var pass = scene.Feature.PointLightRenderPass;

				Assert.AreEqual(4, pass.LodCount);
				Assert.AreEqual(4, pass.ProxyMesh.subMeshCount);
				// An octahedron of resolution r has 8 (r + 1)^2 triangles.
				Assert.AreEqual(8 * 16, pass.ProxyMesh.GetIndexCount(0) / 3, "LOD 0: octahedron 3.");
				Assert.AreEqual(8 * 4, pass.ProxyMesh.GetIndexCount(2) / 3, "LOD 2: octahedron 1.");
				Assert.AreEqual(8, pass.ProxyMesh.GetIndexCount(3) / 3, "LOD 3: octahedron 0.");
				Assert.Greater(pass.ProxyMesh.GetIndexCount(1) / 3, 8u, "LOD 1: the banded sphere.");
				Assert.Less(pass.ProxyMesh.GetIndexCount(1) / 3, 8u * 16u, "LOD 1: the banded sphere.");

				// One light per LOD (range 1: screen size = 2 / (distance x 2 tan 30 deg)).
				var data = RenderScene.DefaultTestPointLight();
				data.Range = 1f;
				scene.AddPointLight(new Vector3(0f, 0f, 3f), data); // 0.58
				scene.AddPointLight(new Vector3(1f, 0f, 10f), data); // 0.17
				scene.AddPointLight(new Vector3(-2f, 1f, 30f), data); // 0.058
				scene.AddPointLight(new Vector3(3f, -2f, 90f), data); // 0.019

				var perLod = new int[4];
				var glow = scene.RenderLightContribution(() =>
				{
					var culler = scene.Feature.PointLightRenderPass.Culler;
					for (var lod = 0; lod < 4; lod++)
						perLod[lod] = culler.OutsideDraw(LightTransformMode.Static, lod).length;
				});

				CollectionAssert.AreEqual(new[] { 1, 1, 1, 1 }, perLod, "One light drawn with each LOD.");
				Assert.AreEqual(0, glow.BadPixelCount);
				Assert.Greater(Total(glow), 0.0);
			}
			finally
			{
				Object.DestroyImmediate(descriptor);
			}
		}

		/// <summary>
		/// Clip boxes that follow transforms reach the shader through the per-frame ring instead of the static box buffer
		/// (or, with constant buffers, through the same per-camera table from other source data). A point light clipped by
		/// following boxes must draw exactly like the same light clipped by the same boxes placed statically.
		/// <para>Guards the point pass binding the wrong box buffer when a store switches to the ring (the spot pass has
		/// this test; the point materials bind the shared box section on their own).</para>
		/// </summary>
		[TestCase("KeepMinusCutOut")]
		[TestCase("RoomTwoPillars")]
		public void Render_DynamicClipBoxes_MatchStaticOnes(string setup)
		{
			var boxes = FulumaSpotLightRenderPassTests.ClipBoxSetup(setup);

			LightContribution Render(bool dynamic)
			{
				using var scene = new RenderScene(size: Size);
				scene.SetCamera(Vector3.zero, Vector3.forward);
				scene.UseClipBoxes(true);

				var references = new ClipBoxReference[boxes.Length];
				for (var i = 0; i < boxes.Length; i++)
				{
					var handle = dynamic
						? scene.AddDynamicClipBox(boxes[i].placement, boxes[i].box)
						: scene.AddClipBox(boxes[i].placement, boxes[i].box);
					references[i] = new ClipBoxReference(handle, boxes[i].role);
				}

				var data = RenderScene.DefaultTestPointLight();
				data.Range = 3f;
				scene.AddPointLight(new Vector3(0f, 0.3f, 6f), data, references);

				var glow = scene.RenderLightContribution(() =>
				{
					var pass = scene.Feature.PointLightRenderPass;
					Assert.IsTrue(pass.LastRecordedClipBoxes, "The clip box variants should have drawn the light.");
					// Only a structured-buffer mirror has box buffers; the constant path builds a table per camera.
					if (pass.Mirror.ConstantBuffers == false)
						Assert.AreEqual(dynamic, pass.Mirror.ClipBoxes.FromRing);
				});
				Assert.AreEqual(0, glow.BadPixelCount);
				return glow;
			}

			var placed = Render(false);
			var following = Render(true);
			var unclipped = 0.0;
			{
				using var scene = new RenderScene(size: Size);
				scene.SetCamera(Vector3.zero, Vector3.forward);
				var data = RenderScene.DefaultTestPointLight();
				data.Range = 3f;
				scene.AddPointLight(new Vector3(0f, 0.3f, 6f), data);
				unclipped = Total(scene.RenderLightContribution());
			}

			var worst = 0f;
			for (var y = 0; y < Size; y++)
			for (var x = 0; x < Size; x++)
				worst = math.max(worst, math.abs(placed.Pixel(x, y).g - following.Pixel(x, y).g));

			TestContext.WriteLine($"POINT DYNAMIC BOXES max {placed.MaxLuminance:F3}, worst difference {worst:F6}, " +
			                      $"total {Total(placed):F2} of {unclipped:F2} unclipped");
			Assert.Greater(placed.MaxLuminance, 0.05f, "The clipped light still glows.");
			Assert.Less(Total(placed), 0.95 * unclipped, "The boxes should remove part of the glow.");
			// The same matrices packed by two code paths (placement vs Transform): the spot test's limit.
			Assert.Less(worst, 0.002f * math.max(1f, placed.MaxLuminance), "Following boxes clip like placed ones.");
		}

		/// <summary>
		/// With more pieces along a ray than the Clip Box Piece Limit, the last pieces are merged, gaps included: the
		/// four-piece setup is exact with a limit of 5 (checked against the brute force elsewhere) and brighter with 3.
		/// The limit reaches the point shader through its own material constant.
		/// <para>Guards a point pass that ignores the limit (always 3, or always the maximum): with 3 forced the exact
		/// case would fail, with the maximum forced this one does.</para>
		/// </summary>
		[Test]
		public void Render_PieceLimit_MergesTheExtraPieces()
		{
			var boxes = FulumaSpotLightRenderPassTests.ClipBoxSetup("FourPiecesExact");

			double TotalWith(int limit)
			{
				using var scene = new RenderScene(size: Size);
				scene.SetCamera(Vector3.zero, Vector3.forward);
				scene.UseClipBoxes(true, limit);
				var references = boxes.Select(b => new ClipBoxReference(scene.AddClipBox(b.placement, b.box), b.role)).ToArray();
				var data = RenderScene.DefaultTestPointLight();
				data.Range = 3f;
				scene.AddPointLight(new Vector3(0f, 0.3f, 6f), data, references);
				var glow = scene.RenderLightContribution();
				Assert.AreEqual(0, glow.BadPixelCount);
				return Total(glow);
			}

			var exact = TotalWith(5);
			var merged = TotalWith(3);
			TestContext.WriteLine($"POINT PIECES total glow: limit 5 {exact:F2}, limit 3 {merged:F2}");
			Assert.Greater(merged, exact * 1.02, "Merging pieces should fill gaps.");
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

		private int CountMaterials() => Resources.FindObjectsOfTypeAll<Material>().Count(m => m.shader == _shader);
	}
}

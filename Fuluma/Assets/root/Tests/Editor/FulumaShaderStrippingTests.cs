using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Editor.Build;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Saesentsessis.Rendering.Capabilities;
using Saesentsessis.Shaders.Stripping;
using UnityEditor;
using UnityEngine;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Fuluma's keyword schemas against its shaders, and the variants each render feature keeps.
	/// </summary>
	public class FulumaShaderStrippingTests
	{
		private const string BenchmarkVariable = "FULUMA_BENCHMARK";

		private static IEnumerable<ShaderKeywordSchema> Schemas()
		{
			yield return FulumaShaderKeywords.SpotLight;
			yield return FulumaShaderKeywords.PointLight;
			yield return FulumaShaderKeywords.LightBuffer;
		}

		// A keyword added to a shader but not to its schema would be invisible to stripping (variants differing only in it
		// share a fate); one in the schema but not the shader makes stripping keep everything. Both directions must match.
		[TestCaseSource(nameof(Schemas))]
		public void Schema_MatchesTheShadersKeywords(ShaderKeywordSchema schema)
		{
			var shader = Shader.Find(schema.ShaderName);
			Assert.IsNotNull(shader, schema.ShaderName);

			var schemaKeywords = new HashSet<string>();
			foreach (var group in schema.Groups)
			foreach (var value in group.Values)
			{
				if (value.Keyword != null)
					schemaKeywords.Add(value.Keyword);
			}

			// Local keywords only: the space also lists global ones Unity adds (XR's STEREO_* keywords).
			var shaderKeywords = new HashSet<string>();
			foreach (var keyword in shader.keywordSpace.keywords)
			{
				if (keyword.isOverridable == false)
					shaderKeywords.Add(keyword.name);
			}

			CollectionAssert.AreEquivalent(shaderKeywords, schemaKeywords);
		}

		/// <summary>
		/// No local keyword of Fuluma's shaders shares a name with one of URP's (<c>ShaderKeywordStrings</c>): URP's build
		/// stripper finds keywords by those names in every shader and strips their variants by URP's own rules. It removed
		/// Fuluma's depth input attachment variants when they used URP's <c>_DEPTH_AS_INPUT_ATTACHMENT</c> names, and
		/// players silently drew with the depth-texture variant (the glow ignored the scene). Only the Editor compiled them.
		/// </summary>
		[TestCaseSource(nameof(Schemas))]
		public void Keywords_DontShareUrpsNames(ShaderKeywordSchema schema)
		{
			var urpKeywords = new HashSet<string>();
			foreach (var field in typeof(UnityEngine.Rendering.Universal.ShaderKeywordStrings).GetFields(
				         System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
			{
				if (field.IsLiteral && field.FieldType == typeof(string))
					urpKeywords.Add((string)field.GetRawConstantValue());
			}

			Assert.Greater(urpKeywords.Count, 50, "URP's keyword list was found.");
#if UNITY_6000_6_OR_NEWER
			// URP has the depth input attachment keywords from Unity 6000.6 (as the API that binds the attachment).
			Assert.IsTrue(urpKeywords.Contains("_DEPTH_AS_INPUT_ATTACHMENT"), "The list holds the keyword that collided.");
#endif

			var shader = Shader.Find(schema.ShaderName);
			Assert.IsNotNull(shader, schema.ShaderName);
			var collisions = new List<string>();
			foreach (var keyword in shader.keywordSpace.keywords)
			{
				if (keyword.isOverridable == false && urpKeywords.Contains(keyword.name))
					collisions.Add(keyword.name);
			}

			CollectionAssert.IsEmpty(collisions, "Local keywords with URP's names.");
		}

		// Custom mode keeping everything counts every variant of every pass: the near fade group only exists in the inside
		// pass (960 + 480 per GPU buffer type and quality for the spot light shader, not 2 x 960; 3 types, 2 qualities), the
		// checkerboard only in
		// the downsample pass and the
		// camera depth texture in the downsample and depth-aware composite passes (2 x 2 + 1 + 2, in each of the light
		// buffer's two SubShaders: gathers and loads). The point light shader: 5 depth sources x 6 clip classes x 2 phases
		// x 2 falloffs x 2 glares x 3 GPU buffer types x 2 qualities, times 2 in the inside pass (near fade): 2880 + 1440; times 2 for the lookup table.
		// Keeping one value per group keeps exactly one variant per pass.
		[TestCase("spotLight", 8640, 2)]
		[TestCase("pointLight", 8640, 2)]
		[TestCase("lightBuffer", 14, 6)]
		public void Preview_CountsEveryPassWithItsOwnGroups(string schemaId, long variants, long oneValueEach)
		{
			var schema = schemaId switch
			{
				"spotLight" => FulumaShaderKeywords.SpotLight,
				"pointLight" => FulumaShaderKeywords.PointLight,
				_ => FulumaShaderKeywords.LightBuffer
			};
			var source = new FulumaShaderStrippingSource();
			var settings = new ShaderStrippingSettings { Mode = StrippingMode.Custom };

			var all = StrippingPreview.Create(source, settings, StrippingMode.Custom, schema, EditorUserBuildSettings.activeBuildTarget);
			Assert.IsNull(all.Error);
			Assert.IsNull(all.KeepEverythingReason);
			Assert.AreEqual(variants, all.Counts.Variants);
			Assert.AreEqual(variants, all.Counts.Kept);

			for (var g = 0; g < schema.Groups.Count; g++)
			for (var v = 1; v < schema.Groups[g].Count; v++)
				settings.SetDenied(schema, g, v, true);

			var one = StrippingPreview.Create(source, settings, StrippingMode.Custom, schema, EditorUserBuildSettings.activeBuildTarget);
			Assert.AreEqual(oneValueEach, one.Counts.Kept);
		}

		/// <summary>
		/// Fast is kept only when a LOD the feature draws uses it; Accurate always (the built-in LODs an invalid descriptor
		/// falls back to).
		/// </summary>
		[Test]
		public void Feature_KeepsTheQualitiesItsLodsUse()
		{
			var feature = ScriptableObject.CreateInstance<FulumaRenderFeature>();
			var descriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			try
			{
				var schema = FulumaShaderKeywords.SpotLight;
				var group = schema.IndexOf(FulumaShaderKeywords.SpotLightQuality);
				ulong Qualities() => schema.GetValues(FulumaShaderStrippingSource.SpotLightPattern(feature, null), group);

				descriptor.SetLods(new[]
				{
					new SpotLightProxyDescriptor(0.2f, LightQuality.Accurate, 8, 4),
					new SpotLightProxyDescriptor(0f, LightQuality.Fast, 4)
				});
				feature.SpotLightDescriptor = descriptor;
				Assert.AreEqual(0b11UL, Qualities(), "LOD 1 is Fast.");

				feature.UseSpotLightLods = false;
				Assert.AreEqual(0b01UL, Qualities(), "Without LODs only LOD 0 draws.");

				descriptor.SetLods(new[] { new SpotLightProxyDescriptor(0f, LightQuality.Fast, 8, 4) });
				Assert.AreEqual(0b11UL, Qualities(), "Accurate stays for the built-in fallback.");

				feature.SpotLightDescriptor = null;
				Assert.AreEqual(0b01UL, Qualities());
			}
			finally
			{
				Object.DestroyImmediate(feature);
				Object.DestroyImmediate(descriptor);
			}
		}

		[Test]
		public void Feature_KeepsThePointQualitiesItsLodsUse()
		{
			var feature = ScriptableObject.CreateInstance<FulumaRenderFeature>();
			var descriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
			try
			{
				var schema = FulumaShaderKeywords.PointLight;
				var group = schema.IndexOf(FulumaShaderKeywords.PointLightQuality);
				ulong Qualities() => schema.GetValues(FulumaShaderStrippingSource.PointLightPattern(feature, null), group);

				descriptor.SetLods(new[]
				{
					PointLightProxyDescriptor.Octahedron(0.2f, 2),
					PointLightProxyDescriptor.Octahedron(0f, 1, LightQuality.Fast)
				});
				feature.PointLightDescriptor = descriptor;
				feature.ScatteringPhase = ScatteringPhase.Isotropic;
				Assert.AreEqual(0b01UL, Qualities(), "Isotropic: Fast LODs draw with the Accurate variant.");

				feature.ScatteringPhase = ScatteringPhase.HenyeyGreenstein;
				Assert.AreEqual(0b11UL, Qualities(), "LOD 1 is Fast.");

				feature.UsePointLightLods = false;
				Assert.AreEqual(0b01UL, Qualities(), "Without LODs only LOD 0 draws.");

				feature.PointLightDescriptor = null;
				Assert.AreEqual(0b01UL, Qualities(), "The built-in LODs are all Accurate.");
			}
			finally
			{
				Object.DestroyImmediate(feature);
				Object.DestroyImmediate(descriptor);
			}
		}

		[Test]
		public void Feature_KeepsThePointVariantsItCanDrawWith()
		{
			var feature = ScriptableObject.CreateInstance<FulumaRenderFeature>();
			try
			{
				var schema = FulumaShaderKeywords.PointLight;
				var pattern = FulumaShaderStrippingSource.PointLightPattern(feature, null);

				var expectedDepth = (1UL << FulumaShaderKeywords.DepthTexture) | (1UL << FulumaShaderKeywords.DepthLowResolution);
#if UNITY_6000_6_OR_NEWER
				expectedDepth |= (1UL << FulumaShaderKeywords.DepthInputAttachment) | (1UL << FulumaShaderKeywords.DepthInputAttachmentMsaa);
#endif
				Assert.AreEqual(expectedDepth, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.DepthSource)));
				Assert.AreEqual(0b10UL, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.NearPlaneFade)));
				Assert.AreEqual(FulumaShaderKeywords.ClipClass.AllValues, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.ClipClass)));
				Assert.AreEqual(0b01UL, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.ScatteringPhase)));
				Assert.AreEqual(0b01UL, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.DistanceFalloff)));
				Assert.AreEqual(0b01UL, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.LampGlare)));

				feature.UseSceneDepth = false;
				feature.UseNearPlaneFade = false;
				feature.UseClipBoxes = false;
				feature.ScatteringPhase = ScatteringPhase.HenyeyGreenstein;
				feature.DistanceFalloff = DistanceFalloff.Unity;
				feature.LampGlare = LampGlare.Point;
				pattern = FulumaShaderStrippingSource.PointLightPattern(feature, null);

				Assert.AreEqual(1UL << FulumaShaderKeywords.DepthNone, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.DepthSource)));
				Assert.AreEqual(0b01UL, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.NearPlaneFade)));
				Assert.AreEqual(0b01UL, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.ClipClass)));
				Assert.AreEqual(0b10UL, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.ScatteringPhase)));
				Assert.AreEqual(0b10UL, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.DistanceFalloff)));
				Assert.AreEqual(0b10UL, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.LampGlare)));
			}
			finally
			{
				Object.DestroyImmediate(feature);
			}
		}

		[Test]
		public void Feature_KeepsTheVariantsItCanDrawWith()
		{
			var feature = ScriptableObject.CreateInstance<FulumaRenderFeature>();
			try
			{
				var schema = FulumaShaderKeywords.SpotLight;
				var pattern = FulumaShaderStrippingSource.SpotLightPattern(feature, null);

				var expectedDepth = (1UL << FulumaShaderKeywords.DepthTexture) | (1UL << FulumaShaderKeywords.DepthLowResolution);
#if UNITY_6000_6_OR_NEWER
				expectedDepth |= (1UL << FulumaShaderKeywords.DepthInputAttachment) | (1UL << FulumaShaderKeywords.DepthInputAttachmentMsaa);
#endif
				Assert.AreEqual(expectedDepth, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.DepthSource)),
					"Scene depth: both depth paths, so the light buffer scale can change at runtime.");
				Assert.AreEqual(0b10UL, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.NearPlaneFade)));
				Assert.AreEqual(FulumaShaderKeywords.ClipClass.AllValues, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.ClipClass)));
				Assert.AreEqual(0b01UL, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.WideConePrecision)));
				Assert.AreEqual(0b01UL, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.ScatteringPhase)));
				Assert.AreEqual(0b01UL, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.DistanceFalloff)));
				Assert.AreEqual(0b01UL, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.LampGlare)));
				Assert.AreEqual(0b01UL, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.SpotLightQuality)),
					"The built-in LODs are all Accurate.");

				var lightBuffer = FulumaShaderKeywords.LightBuffer;
				Assert.AreEqual(0b10UL, lightBuffer.GetValues(FulumaShaderStrippingSource.LightBufferPattern(feature), 0), "Depth aware.");
				var lightBufferDepth = lightBuffer.IndexOf(FulumaShaderKeywords.LightBufferDepth);
				Assert.AreEqual(FulumaSpotLightRenderPass.CompatibilityModeActive ? 0b11UL : 0b01UL,
					lightBuffer.GetValues(FulumaShaderStrippingSource.LightBufferPattern(feature), lightBufferDepth),
					"URP's depth texture only on the Compatibility path.");

				feature.UseSceneDepth = false;
				feature.UseClipBoxes = false;
				feature.ScatteringPhase = ScatteringPhase.HenyeyGreenstein;
				feature.DistanceFalloff = DistanceFalloff.Unity;
				feature.LampGlare = LampGlare.Point;
				pattern = FulumaShaderStrippingSource.SpotLightPattern(feature, null);

				Assert.AreEqual(1UL << FulumaShaderKeywords.DepthNone, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.DepthSource)));
				Assert.AreEqual(0b01UL, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.ClipClass)));
				Assert.AreEqual(0b10UL, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.ScatteringPhase)));
				Assert.AreEqual(0b10UL, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.DistanceFalloff)));
				Assert.AreEqual(0b10UL, schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.LampGlare)));
				Assert.AreEqual(0b01UL, lightBuffer.GetValues(FulumaShaderStrippingSource.LightBufferPattern(feature), 0),
					"Without scene depth the buffer composites bilinearly.");
				Assert.AreEqual(0b01UL, lightBuffer.GetValues(FulumaShaderStrippingSource.LightBufferPattern(feature), lightBufferDepth),
					"Without scene depth nothing reads URP's depth texture.");
			}
			finally
			{
				Object.DestroyImmediate(feature);
			}
		}

		// ---------- The Automatic pattern against what the passes draw with ----------

		/// <summary>
		/// One way of configuring the feature for <see cref="AutomaticPattern_KeepsEveryVariantThePassesDrawWith"/>.
		/// Defaults: scene depth, full resolution, no MSAA, clip boxes, near fade, isotropic and range-scaled, the
		/// renderer's GPU buffer type.
		/// </summary>
		private sealed class DrawSetup
		{
			public string Name;
			public int Msaa = 1;
			public bool SceneDepth = true;
			public float Scale = 1f;
			public LightBufferLights Lights = LightBufferLights.All;
			public LightBufferUpsample Upsample = LightBufferUpsample.DepthAware;
			public LightBufferTiming Timing = LightBufferTiming.AfterOpaques;
			public bool ClipBoxes = true;
			public bool ForceGeneralClipVariant;
			public bool NearFade = true;
			public bool WideCones;
			public ScatteringPhase Phase = ScatteringPhase.Isotropic;
			public DistanceFalloff Falloff = DistanceFalloff.RangeScaled;
			public LampGlare Glare = LampGlare.None;
			public bool FastLods;
			public GpuBufferType? BufferType;
			public bool SmallConstantWindow;
		}

		private static DrawSetup[] DrawSetups() => new[]
		{
			new DrawSetup { Name = "defaults" },
			new DrawSetup { Name = "MSAA 4", Msaa = 4 },
			new DrawSetup { Name = "no scene depth", SceneDepth = false },
			new DrawSetup { Name = "buffer 0.5, depth aware", Scale = 0.5f },
			new DrawSetup { Name = "buffer 0.5, large only, bilinear", Scale = 0.5f, Lights = LightBufferLights.LargeOnly, Upsample = LightBufferUpsample.Bilinear },
			new DrawSetup { Name = "buffer 0.25, before opaques", Scale = 0.25f, Timing = LightBufferTiming.BeforeOpaques },
			new DrawSetup { Name = "buffer 0.5, large only, before opaques", Scale = 0.5f, Lights = LightBufferLights.LargeOnly, Timing = LightBufferTiming.BeforeOpaques },
			new DrawSetup { Name = "buffer 0.5, auto timing", Scale = 0.5f, Timing = LightBufferTiming.Auto },
			new DrawSetup { Name = "buffer 0.5, MSAA 4", Scale = 0.5f, Msaa = 4 },
			new DrawSetup { Name = "buffer 0.5, large only, MSAA 4", Scale = 0.5f, Lights = LightBufferLights.LargeOnly, Msaa = 4 },
			new DrawSetup { Name = "buffer 0.5, no scene depth", Scale = 0.5f, SceneDepth = false },
			new DrawSetup { Name = "clip boxes off", ClipBoxes = false },
			new DrawSetup { Name = "general clip variant forced", ForceGeneralClipVariant = true },
			new DrawSetup { Name = "near fade off", NearFade = false },
			new DrawSetup { Name = "wide cones", WideCones = true },
			new DrawSetup { Name = "Henyey-Greenstein, Fast LODs", Phase = ScatteringPhase.HenyeyGreenstein, FastLods = true },
			new DrawSetup { Name = "isotropic, Fast LODs", FastLods = true },
			new DrawSetup { Name = "Unity falloff, point lamp", Falloff = DistanceFalloff.Unity, Glare = LampGlare.Point },
			new DrawSetup { Name = "prefer structured", BufferType = GpuBufferType.PreferStructured },
			new DrawSetup { Name = "constant buffers", BufferType = GpuBufferType.Constant },
			new DrawSetup { Name = "constant buffers, 16 KB windows, large only", BufferType = GpuBufferType.Constant, SmallConstantWindow = true, Scale = 0.5f, Lights = LightBufferLights.LargeOnly },
			new DrawSetup { Name = "constant buffers, MSAA 4, everything on", BufferType = GpuBufferType.Constant, Msaa = 4, WideCones = true, Phase = ScatteringPhase.HenyeyGreenstein, Falloff = DistanceFalloff.Unity, Glare = LampGlare.Point, FastLods = true, Scale = 0.5f },
			new DrawSetup { Name = "structured, everything on, no near fade", BufferType = GpuBufferType.PreferStructured, WideCones = true, Phase = ScatteringPhase.HenyeyGreenstein, Falloff = DistanceFalloff.Unity, Glare = LampGlare.Point, FastLods = true, Scale = 0.5f, Lights = LightBufferLights.LargeOnly, NearFade = false }
		};

		/// <summary>
		/// In Automatic mode a player build keeps only the variants <see cref="FulumaShaderStrippingSource"/> derives from
		/// each feature's settings. The tests above compare those patterns with expectations written by hand; this one
		/// compares them with what the passes do: for a list of feature setups (scene depth, light buffer scale, lights,
		/// upsample and timing, MSAA, clip boxes of every class, near fade, wide cones, the light model, Fast LODs, the GPU
		/// buffer types) a scene with spot and point lights of every clip class, static and dynamic, near and far, is
		/// rendered with newly created passes, and every material that then exists with one of Fuluma's shaders must have,
		/// in every keyword group, a value its pattern keeps.
		/// <para>Guards a keyword or code path added to a pass without the pattern following: the Editor has every variant,
		/// so nothing shows until a player draws with a stripped variant (no glow, or the wrong one), and only on the
		/// setups that reach that path.</para>
		/// <para>Runs only with <c>FULUMA_BENCHMARK</c> set, like the benchmarks: it draws with several hundred shader
		/// variants, which Unity compiles on first use. With a cold shader cache (a new checkout, CI, a scratch project)
		/// that took 77 s on 2026-12-01 (6000.7.0b4, RTX 3060, D3D12), against 1.4 s once the variants are cached.</para>
		/// </summary>
		[Test]
		public void AutomaticPattern_KeepsEveryVariantThePassesDrawWith()
		{
			if (string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable(BenchmarkVariable)))
				Assert.Ignore($"Set {BenchmarkVariable}=1 to run this test (it compiles several hundred shader variants on a cold cache).");

			GpuRequirement.IgnoreUnlessFakeLightsDraw();

			var constantBuffers = GpuBufferTypes.Resolve(GpuBufferType.Constant, GpuCapabilities.Current) == GpuBufferStorage.Constant;
			var seenKeywords = new HashSet<string>();
			var checkedMaterials = 0;
			var setups = 0;

			foreach (var setup in DrawSetups())
			{
				if (setup.BufferType == GpuBufferType.Constant && constantBuffers == false)
				{
					TestContext.WriteLine($"Skipped '{setup.Name}': this device has no constant buffer path.");
					continue;
				}

				checkedMaterials += DrawAndCheck(setup, seenKeywords);
				setups++;
			}

			TestContext.WriteLine($"VARIANTS DRAWN {setups} setups, {checkedMaterials} materials checked; keywords seen: " +
			                      string.Join(", ", seenKeywords));

			// The setups reach what they are meant to reach.
			var expected = new List<string>
			{
				"_DEPTH_LOW_RES", "_DEPTH_NONE", "_FULUMA_NEAR_FADE", "_FULUMA_WIDE_CONES", "_FULUMA_PHASE_HG", "_FULUMA_FALLOFF_UNITY",
				"_FULUMA_POINT_LAMP", "_FULUMA_ONE_SAMPLE", "_FULUMA_CLIP_BOX_SINGLE", "_FULUMA_CLIP_BOX_PAIR", "_FULUMA_CLIP_BOX_UNION",
				"_FULUMA_CLIP_BOX_EXCLUDE", "_FULUMA_CLIP_BOXES", "_FULUMA_CHECKERBOARD"
			};
			if (constantBuffers)
				expected.Add("_FULUMA_CONSTANT_BUFFERS");

			foreach (var keyword in expected)
				CollectionAssert.Contains(seenKeywords, keyword, "No setup drew with this keyword: the test no longer covers it.");
		}

		/// <summary>
		/// Renders the test scene with <paramref name="setup"/> through newly created passes (static lights, then dynamic
		/// ones) and checks every Fuluma material against the feature's Automatic patterns.
		/// </summary>
		/// <returns>The number of materials checked.</returns>
		private static int DrawAndCheck(DrawSetup setup, HashSet<string> seenKeywords)
		{
			var spotDescriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			spotDescriptor.SetLods(new[]
			{
				new SpotLightProxyDescriptor(0.2f, LightQuality.Accurate, 16, 12, 9, 7, 4),
				new SpotLightProxyDescriptor(0f, LightQuality.Fast, 10, 7, 4)
			});
			var pointDescriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
			pointDescriptor.SetLods(new[]
			{
				PointLightProxyDescriptor.Octahedron(0.2f, 3),
				PointLightProxyDescriptor.Octahedron(0f, 1, LightQuality.Fast)
			});

			var scene = new RenderScene(setup.Msaa, 64);
			var feature = scene.Feature;
			var checkedMaterials = new HashSet<Material>();

			try
			{
				if (setup.FastLods)
				{
					scene.UseProxyDescriptor(spotDescriptor);
					scene.UsePointLightDescriptor(pointDescriptor);
				}

				if (setup.BufferType.HasValue)
					scene.UseGpuBufferType(setup.BufferType.Value, setup.SmallConstantWindow);

				scene.UseSceneDepth(setup.SceneDepth);
				scene.UseLightBufferScale(setup.Scale);
				scene.UseLightBufferLights(setup.Lights);
				scene.UseLightBufferUpsample(setup.Upsample);
				scene.UseLightBufferTiming(setup.Timing);
				scene.UseClipBoxes(setup.ClipBoxes);
				scene.UseNearPlaneFade(setup.NearFade, 0.5f);
				scene.UseWideConePrecision(setup.WideCones);
				scene.UseScattering(setup.Phase, 0.6f, setup.Falloff, setup.Glare);
				feature.ForceGeneralClipVariant = setup.ForceGeneralClipVariant;
				AddLightsOfEveryKind(scene);

				// New passes: only this setup's materials exist afterwards.
				feature.Create();

				void Check()
				{
					var spot = FulumaShaderStrippingSource.SpotLightPattern(feature, null);
					var point = FulumaShaderStrippingSource.PointLightPattern(feature, null);
					var lightBuffer = FulumaShaderStrippingSource.LightBufferPattern(feature);

					foreach (var material in Resources.FindObjectsOfTypeAll<Material>())
					{
						var shader = material.shader;
						if (shader == null || checkedMaterials.Contains(material))
							continue;

						if (shader.name == FulumaShaderKeywords.SpotLightShaderName)
							AssertKept(material, FulumaShaderKeywords.SpotLight, spot, setup.Name, seenKeywords);
						else if (shader.name == FulumaShaderKeywords.PointLightShaderName)
							AssertKept(material, FulumaShaderKeywords.PointLight, point, setup.Name, seenKeywords);
						else if (shader.name == FulumaShaderKeywords.LightBufferShaderName)
							AssertKept(material, FulumaShaderKeywords.LightBuffer, lightBuffer, setup.Name, seenKeywords);
						else
							continue;

						checkedMaterials.Add(material);
					}
				}

				// Twice each: the light buffer's passes follow the camera's previous culling.
				scene.RenderLightContribution();
				var picture = scene.RenderLightContribution(Check);
				Assert.Greater(PictureComparison.TotalGlow(picture), 1.0, $"'{setup.Name}': the scene should glow.");

				scene.UseDynamicLights(true);
				scene.RenderLightContribution();
				scene.RenderLightContribution(Check);

				Assert.GreaterOrEqual(checkedMaterials.Count, 2, $"'{setup.Name}': the spot and point passes should have materials.");
				return checkedMaterials.Count;
			}
			finally
			{
				scene.Dispose();
				Object.DestroyImmediate(spotDescriptor);
				Object.DestroyImmediate(pointDescriptor);
			}
		}

		/// <summary>
		/// In every group of the schema, the value the material has (the keyword it has enabled, else the group's value
		/// without a keyword) is one the pattern keeps.
		/// </summary>
		private static void AssertKept(Material material, ShaderKeywordSchema schema, VariantBits pattern, string setup,
			HashSet<string> seenKeywords)
		{
			for (var g = 0; g < schema.Groups.Count; g++)
			{
				var group = schema.Groups[g];
				var value = -1;

				for (var v = 0; v < group.Count; v++)
				{
					var keyword = group.Values[v].Keyword;
					if (keyword == null || material.IsKeywordEnabled(keyword) == false)
						continue;

					Assert.AreEqual(-1, value, $"'{setup}': {schema.DisplayName} material has two keywords of '{group.DisplayName}'.");
					value = v;
					seenKeywords.Add(keyword);
				}

				if (value < 0)
					value = group.NoneIndex;

				Assert.GreaterOrEqual(value, 0, $"'{setup}': {schema.DisplayName} material has no keyword of '{group.DisplayName}', which has no keyword-less value.");

				var kept = schema.GetValues(pattern, g);
				Assert.IsTrue((kept & (1UL << value)) != 0UL,
					$"'{setup}': a {schema.DisplayName} material draws with '{group.DisplayName}' = '{group.Values[value].DisplayName}', " +
					$"which the Automatic pattern strips (kept values: 0b{System.Convert.ToString((long)kept, 2)}; material keywords: " +
					$"{string.Join(" ", material.shaderKeywords)}).");
			}
		}

		/// <summary>
		/// Spot and point lights of every clip class in front of the camera, one of each around the camera (inside pass)
		/// and one of each far away (small on screen: the second LOD, and full resolution with LargeOnly).
		/// </summary>
		private static void AddLightsOfEveryKind(RenderScene scene)
		{
			var room = scene.AddClipBox(Matrix4x4.Translate(new Vector3(0f, 0f, 7f)), new ClipBoxData { Size = new Vector3(14f, 10f, 10f) });
			var hall = scene.AddClipBox(Matrix4x4.Translate(new Vector3(0f, 0f, 14f)), new ClipBoxData { Size = new Vector3(14f, 10f, 6f) });
			var hole = scene.AddClipBox(Matrix4x4.Translate(new Vector3(0f, 3f, 7f)), new ClipBoxData { Size = new Vector3(14f, 1f, 10f) });
			var pillar = scene.AddClipBox(Matrix4x4.Translate(new Vector3(0f, -3f, 7f)), new ClipBoxData { Size = new Vector3(14f, 1f, 10f) });

			// One set of references per clip class: none, one box, keep minus subtract, two keeps, two subtracts, general.
			var classes = new[]
			{
				new ClipBoxReference[0],
				new[] { ClipBoxReference.Keep(room) },
				new[] { ClipBoxReference.Keep(room), ClipBoxReference.Subtract(hole) },
				new[] { ClipBoxReference.Keep(room), ClipBoxReference.Keep(hall) },
				new[] { ClipBoxReference.Subtract(hole), ClipBoxReference.Subtract(pillar) },
				new[] { ClipBoxReference.Keep(room), ClipBoxReference.Subtract(hole), ClipBoxReference.Subtract(pillar) }
			};

			for (var i = 0; i < classes.Length; i++)
			{
				var x = -5f + 2f * i;
				scene.AddLight(new Vector3(x, -1.5f, 6f), Quaternion.LookRotation(Vector3.up), RenderScene.DefaultTestLight(), classes[i]);
				scene.AddPointLight(new Vector3(x, 1.5f, 7f), RenderScene.DefaultTestPointLight(), classes[i]);
			}

			var around = RenderScene.DefaultTestLight();
			around.Range = 5f;
			scene.AddLight(new Vector3(0.3f, -0.2f, -0.6f), Quaternion.LookRotation(new Vector3(0.1f, 0.1f, 1f)), around);
			scene.AddPointLight(new Vector3(0.5f, 0.3f, 1f), RenderScene.DefaultTestPointLight());

			var far = RenderScene.DefaultTestLight();
			far.Range = 3f;
			far.Intensity *= 20f;
			scene.AddLight(new Vector3(2f, 2f, 30f), Quaternion.LookRotation(new Vector3(-0.3f, -1f, 0.2f)), far);

			var farPoint = RenderScene.DefaultTestPointLight();
			farPoint.Range = 2f;
			farPoint.Intensity = 20f;
			scene.AddPointLight(new Vector3(-4f, -2f, 28f), farPoint);
		}
	}
}

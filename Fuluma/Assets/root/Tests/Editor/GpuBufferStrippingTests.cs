using System;
using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Editor.Build;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Saesentsessis.Rendering.Capabilities;
using Saesentsessis.Shaders.Stripping;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Per-platform stripping of the GPU buffer type variants: what each setting can reach on each graphics API
	/// (<see cref="GpuBufferTypes.Reachable(GpuBufferType, GraphicsDeviceType, bool)"/>), the patterns the stripping
	/// source keeps per compiler platform, and the build check for Custom selections.
	/// </summary>
	public class GpuBufferStrippingTests
	{
		// ---------- Helpers ----------

		private const GpuBufferVariants Structured = GpuBufferVariants.Structured;
		private const GpuBufferVariants Constant = GpuBufferVariants.Constant;
		private const GpuBufferVariants Large = GpuBufferVariants.LargeConstant;
		private const GpuBufferVariants All = GpuBufferVariants.All;

		/// <summary>
		/// A context for <paramref name="target"/>'s compiler platform of <paramref name="apis"/>[0], with those APIs.
		/// </summary>
		private static StrippingContext Context(BuildTarget target, params GraphicsDeviceType[] apis)
		{
			Assert.IsTrue(GraphicsApiPlatforms.TryGetCompilerPlatform(apis[0], out var platform), apis[0].ToString());
			return new StrippingContext(target, Array.Empty<RenderPipelineAsset>(), false).ForPlatform(platform, apis);
		}

		private static GpuBufferVariants KeptBy(VariantBits pattern)
		{
			var schema = FulumaShaderKeywords.SpotLight;
			return FulumaShaderStrippingSource.VariantsOf(schema.GetValues(pattern, schema.IndexOf(FulumaShaderKeywords.GpuBufferType)));
		}

		/// <summary>
		/// An in-memory URP asset whose renderer holds one Fuluma feature with <paramref name="type"/>.
		/// </summary>
		private sealed class FeatureAsset : IDisposable
		{
			public FeatureAsset(GpuBufferType type)
			{
				Feature = ScriptableObject.CreateInstance<FulumaRenderFeature>();
				Feature.name = "Test Feature";
				Feature.GpuBufferType = type;
				Renderer = ScriptableObject.CreateInstance<UniversalRendererData>();
				Renderer.rendererFeatures.Add(Feature);
				Asset = UniversalRenderPipelineAsset.Create(Renderer);
			}

			public FulumaRenderFeature Feature { get; }
			public UniversalRendererData Renderer { get; }
			public UniversalRenderPipelineAsset Asset { get; }
			public IReadOnlyList<RenderPipelineAsset> Assets => new RenderPipelineAsset[] { Asset };

			public void Dispose()
			{
				Object.DestroyImmediate(Asset);
				Object.DestroyImmediate(Renderer);
				Object.DestroyImmediate(Feature);
			}
		}

		private static ShaderStrippingSettings CustomDenying(params int[] bufferTypeValues)
		{
			var settings = new ShaderStrippingSettings { Mode = StrippingMode.Custom };
			var schema = FulumaShaderKeywords.SpotLight;
			var group = schema.IndexOf(FulumaShaderKeywords.GpuBufferType);
			foreach (var value in bufferTypeValues)
				settings.DefaultSelection.Deny(schema, group, value);

			return settings;
		}

		// ---------- Tests ----------

		// The "Auto keeps" column of ShaderWorks' PerPlatformStripping.md, section 4, and what Prefer Structured and Constant
		// keep on the same table.
		[TestCase(GraphicsDeviceType.OpenGLES3, false, GpuBufferType.Auto, (int)(All))]
		[TestCase(GraphicsDeviceType.OpenGLES3, true, GpuBufferType.Auto, (int)(Constant | Large))]
		[TestCase(GraphicsDeviceType.OpenGLCore, false, GpuBufferType.Auto, (int)(Constant | Large))]
		[TestCase(GraphicsDeviceType.Vulkan, false, GpuBufferType.Auto, (int)(All))]
		[TestCase(GraphicsDeviceType.Direct3D11, false, GpuBufferType.Auto, (int)(Structured | Large))]
		[TestCase(GraphicsDeviceType.Direct3D12, false, GpuBufferType.Auto, (int)(Structured))]
		[TestCase(GraphicsDeviceType.Metal, false, GpuBufferType.Auto, (int)(Structured))]
		[TestCase(GraphicsDeviceType.Switch, false, GpuBufferType.Auto, (int)(All))]
		[TestCase(GraphicsDeviceType.Null, false, GpuBufferType.Auto, (int)(All))]
		[TestCase(GraphicsDeviceType.OpenGLES3, false, GpuBufferType.PreferStructured, (int)(All))]
		[TestCase(GraphicsDeviceType.OpenGLES3, true, GpuBufferType.PreferStructured, (int)(Constant | Large))]
		[TestCase(GraphicsDeviceType.OpenGLCore, false, GpuBufferType.PreferStructured, (int)(All))]
		[TestCase(GraphicsDeviceType.Direct3D11, false, GpuBufferType.PreferStructured, (int)(Structured | Large))]
		[TestCase(GraphicsDeviceType.Direct3D12, false, GpuBufferType.PreferStructured, (int)(Structured))]
		[TestCase(GraphicsDeviceType.Metal, false, GpuBufferType.PreferStructured, (int)(Structured))]
		[TestCase(GraphicsDeviceType.OpenGLES3, false, GpuBufferType.Constant, (int)(Constant | Large))]
		[TestCase(GraphicsDeviceType.Vulkan, false, GpuBufferType.Constant, (int)(Constant | Large))]
		[TestCase(GraphicsDeviceType.Direct3D11, false, GpuBufferType.Constant, (int)(Large))]
		[TestCase(GraphicsDeviceType.Direct3D12, false, GpuBufferType.Constant, (int)(Large))]
		[TestCase(GraphicsDeviceType.Metal, false, GpuBufferType.Constant, (int)(Constant | Large))]
		public void Reachable_FollowsTheApisGuarantees(GraphicsDeviceType api, bool webGL, GpuBufferType type, int expected)
		{
			// The variants as an int: the flags type is internal, and a public test can't take it.
			Assert.AreEqual((GpuBufferVariants)expected, GpuBufferTypes.Reachable(type, api, webGL));
		}

#if UNITY_2023_1_OR_NEWER
		[Test]
		public void Reachable_OnWebGpu_NeverNeedsTheSmallWindow()
		{
			Assert.AreEqual(Structured | Large, GpuBufferTypes.Reachable(GpuBufferType.Auto, GraphicsDeviceType.WebGPU, false));
			Assert.AreEqual(Large, GpuBufferTypes.Reachable(GpuBufferType.Constant, GraphicsDeviceType.WebGPU, false));
		}
#endif

		// The table must never exclude what this machine's GPU resolves to: the variant the pass would draw with here is
		// among those its API keeps.
		[TestCase(GpuBufferType.Auto)]
		[TestCase(GpuBufferType.PreferStructured)]
		[TestCase(GpuBufferType.Constant)]
		public void Reachable_IncludesWhatThisDevicePicks(GpuBufferType type)
		{
			GpuRequirement.IgnoreWithoutGraphicsDevice();
			var device = GpuCapabilities.Current;
			var picked = GpuBufferTypes.Resolve(type, device) switch
			{
				GpuBufferStorage.Structured => Structured,
				GpuBufferStorage.Constant => GpuBufferTypes.SupportsLargeConstantWindow(device) ? Large : Constant,
				_ => GpuBufferVariants.None
			};

			var reachable = GpuBufferTypes.Reachable(type, device.DeviceType, Application.platform == RuntimePlatform.WebGLPlayer);
			Assert.AreEqual(picked, picked & reachable, $"{device.DeviceType}: picks {picked}, keeps {reachable}.");
		}

		[Test]
		public void Source_KeepsEachPlatformsReachableVariants()
		{
			var feature = ScriptableObject.CreateInstance<FulumaRenderFeature>();
			try
			{
				Assert.AreEqual(All, KeptBy(FulumaShaderStrippingSource.SpotLightPattern(feature, null)),
					"No platform: every variant.");
				var wholeTarget = new StrippingContext(BuildTarget.StandaloneWindows64, Array.Empty<RenderPipelineAsset>(), false);
				Assert.AreEqual(All, KeptBy(FulumaShaderStrippingSource.SpotLightPattern(feature, wholeTarget)),
					"The whole build target: every variant.");

				var windows = BuildTarget.StandaloneWindows64;
				Assert.AreEqual(Structured | Large,
					KeptBy(FulumaShaderStrippingSource.SpotLightPattern(feature, Context(windows, GraphicsDeviceType.Direct3D11))));
				Assert.AreEqual(Structured,
					KeptBy(FulumaShaderStrippingSource.SpotLightPattern(feature, Context(windows, GraphicsDeviceType.Direct3D12))));
				Assert.AreEqual(Structured | Large, KeptBy(FulumaShaderStrippingSource.SpotLightPattern(feature,
					Context(windows, GraphicsDeviceType.Direct3D12, GraphicsDeviceType.Direct3D11))), "APIs sharing a platform: the union.");
				Assert.AreEqual(All,
					KeptBy(FulumaShaderStrippingSource.SpotLightPattern(feature, Context(BuildTarget.Android, GraphicsDeviceType.OpenGLES3))));
				Assert.AreEqual(Constant | Large,
					KeptBy(FulumaShaderStrippingSource.SpotLightPattern(feature, Context(BuildTarget.WebGL, GraphicsDeviceType.OpenGLES3))),
					"WebGL 2 has no storage buffers.");

				feature.GpuBufferType = GpuBufferType.Constant;
				Assert.AreEqual(Large,
					KeptBy(FulumaShaderStrippingSource.SpotLightPattern(feature, Context(windows, GraphicsDeviceType.Direct3D12))));
				Assert.AreEqual(Constant | Large, KeptBy(FulumaShaderStrippingSource.SpotLightPattern(feature, null)));
			}
			finally
			{
				Object.DestroyImmediate(feature);
			}
		}

		[Test]
		public void Source_CollectsEachFeatureOnceAndSkipsInactiveOnes()
		{
			using var asset = new FeatureAsset(GpuBufferType.Auto);
			var features = new List<UsedFeature>();
			FulumaShaderStrippingSource.CollectFeatures(
				new StrippingContext(BuildTarget.StandaloneWindows64, new RenderPipelineAsset[] { asset.Asset, asset.Asset }, false),
				features);
			Assert.AreEqual(1, features.Count);
			Assert.AreSame(asset.Feature, features[0].Feature);
			StringAssert.EndsWith("> Test Feature", features[0].Name);

			asset.Feature.SetActive(false);
			features.Clear();
			FulumaShaderStrippingSource.CollectFeatures(new StrippingContext(BuildTarget.StandaloneWindows64, asset.Assets, false), features);
			Assert.AreEqual(0, features.Count, "Inactive.");

			FulumaShaderStrippingSource.CollectFeatures(new StrippingContext(BuildTarget.StandaloneWindows64, asset.Assets, true), features);
			Assert.AreEqual(1, features.Count, "Inactive, counted.");
		}

		[Test]
		public void BuildCheck_WarnsWhenACustomSelectionStripsAReachableVariant()
		{
			using var asset = new FeatureAsset(GpuBufferType.Auto);
			var warnings = new List<string>();
			var windows = BuildTarget.StandaloneWindows64;
			var d3d12 = new[] { GraphicsDeviceType.Direct3D12 };

			FulumaBufferTypeBuildCheck.Check(windows, d3d12, CustomDenying(), asset.Assets, warnings);
			Assert.IsEmpty(warnings, "Everything kept.");

			FulumaBufferTypeBuildCheck.Check(windows, d3d12, CustomDenying(FulumaShaderKeywords.ConstantBuffers,
				FulumaShaderKeywords.LargeConstantBuffers), asset.Assets, warnings);
			Assert.IsEmpty(warnings, "Auto never picks constant buffers on Direct3D 12.");

			FulumaBufferTypeBuildCheck.Check(windows, d3d12, CustomDenying(FulumaShaderKeywords.StructuredBuffers), asset.Assets,
				warnings);
			Assert.AreEqual(1, warnings.Count);
			StringAssert.Contains("structured buffer spot light variants for Standalone on Direct3D12", warnings[0]);
			StringAssert.Contains("> Test Feature", warnings[0]);

			warnings.Clear();
			var automatic = CustomDenying(FulumaShaderKeywords.StructuredBuffers);
			automatic.Mode = StrippingMode.Automatic;
			FulumaBufferTypeBuildCheck.Check(windows, d3d12, automatic, asset.Assets, warnings);
			Assert.IsEmpty(warnings, "Automatic keeps what the features reach.");

			FulumaBufferTypeBuildCheck.Check(BuildTarget.WebGL, new[] { GraphicsDeviceType.OpenGLES3 },
				CustomDenying(FulumaShaderKeywords.StructuredBuffers), asset.Assets, warnings);
			Assert.IsEmpty(warnings, "WebGL 2 never picks structured buffers.");

			FulumaBufferTypeBuildCheck.Check(BuildTarget.Android, new[] { GraphicsDeviceType.Vulkan, GraphicsDeviceType.OpenGLES3 },
				CustomDenying(FulumaShaderKeywords.ConstantBuffers), asset.Assets, warnings);
			Assert.AreEqual(2, warnings.Count, "Both Android APIs may need the 16 KB window.");
			StringAssert.Contains("16 KB constant buffer spot light variants for Android on Vulkan", warnings[0]);
			StringAssert.Contains("on OpenGLES3", warnings[1]);
		}

		[Test]
		public void BuildCheck_ReadsThePerApiOverride()
		{
			using var asset = new FeatureAsset(GpuBufferType.Auto);
			var settings = CustomDenying();
			var schema = FulumaShaderKeywords.SpotLight;
			settings.AddOverride("Android", nameof(GraphicsDeviceType.Vulkan))
				.Deny(schema, schema.IndexOf(FulumaShaderKeywords.GpuBufferType), FulumaShaderKeywords.StructuredBuffers);

			var warnings = new List<string>();
			FulumaBufferTypeBuildCheck.Check(BuildTarget.Android, new[] { GraphicsDeviceType.Vulkan, GraphicsDeviceType.OpenGLES3 },
				settings, asset.Assets, warnings);
			Assert.AreEqual(1, warnings.Count, string.Join("\n", warnings));
			StringAssert.Contains("structured buffer spot light variants for Android on Vulkan", warnings[0]);
		}

		/// <summary>
		/// The point light shader has the same GPU buffer type variants as the spot light shader, kept per compiler
		/// platform by the same table. For every platform row the spot test checks, the point pattern must keep exactly
		/// the buffer types the spot pattern keeps, and the build check must warn about a Custom selection that strips a
		/// reachable point variant, naming the point light shader, while a spot-only selection warns only about spot
		/// variants.
		/// <para>Guards point lights drawing nothing in players of one platform (a point pattern built without the
		/// platform, or the check looking only at the spot schema: both shaders were added at different times).</para>
		/// </summary>
		[Test]
		public void PointLightVariants_FollowTheSamePlatformTable_AndTheBuildCheckCoversThem()
		{
			using var asset = new FeatureAsset(GpuBufferType.Auto);
			var feature = asset.Feature;
			var windows = BuildTarget.StandaloneWindows64;
			var contexts = new[]
			{
				null,
				new StrippingContext(windows, Array.Empty<RenderPipelineAsset>(), false),
				Context(windows, GraphicsDeviceType.Direct3D11),
				Context(windows, GraphicsDeviceType.Direct3D12),
				Context(windows, GraphicsDeviceType.Direct3D12, GraphicsDeviceType.Direct3D11),
				Context(BuildTarget.Android, GraphicsDeviceType.OpenGLES3),
				Context(BuildTarget.Android, GraphicsDeviceType.Vulkan),
				Context(BuildTarget.WebGL, GraphicsDeviceType.OpenGLES3)
			};

			var pointSchema = FulumaShaderKeywords.PointLight;
			var pointGroup = pointSchema.IndexOf(FulumaShaderKeywords.GpuBufferType);
			foreach (var type in new[] { GpuBufferType.Auto, GpuBufferType.PreferStructured, GpuBufferType.Constant })
			{
				feature.GpuBufferType = type;
				for (var i = 0; i < contexts.Length; i++)
				{
					var spot = KeptBy(FulumaShaderStrippingSource.SpotLightPattern(feature, contexts[i]));
					var point = FulumaShaderStrippingSource.VariantsOf(
						pointSchema.GetValues(FulumaShaderStrippingSource.PointLightPattern(feature, contexts[i]), pointGroup));
					Assert.AreEqual(spot, point, $"{type}, context {i}: the point shader keeps the spot shader's buffer types.");
					Assert.AreNotEqual(GpuBufferVariants.None, point, $"{type}, context {i}: something is kept.");
				}
			}

			feature.GpuBufferType = GpuBufferType.Auto;
			var d3d12 = new[] { GraphicsDeviceType.Direct3D12 };
			var warnings = new List<string>();

			// Denied in the point schema only.
			var pointOnly = new ShaderStrippingSettings { Mode = StrippingMode.Custom };
			pointOnly.DefaultSelection.Deny(pointSchema, pointGroup, FulumaShaderKeywords.StructuredBuffers);
			FulumaBufferTypeBuildCheck.Check(windows, d3d12, pointOnly, asset.Assets, warnings);
			Assert.AreEqual(1, warnings.Count, string.Join("\n", warnings));
			StringAssert.Contains("structured buffer point light variants for Standalone on Direct3D12", warnings[0]);

			// Denied in the spot schema only: no word about point lights.
			warnings.Clear();
			FulumaBufferTypeBuildCheck.Check(windows, d3d12, CustomDenying(FulumaShaderKeywords.StructuredBuffers), asset.Assets, warnings);
			Assert.AreEqual(1, warnings.Count, string.Join("\n", warnings));
			StringAssert.Contains("spot light variants", warnings[0]);

			// Denied in both: one warning each.
			warnings.Clear();
			var both = CustomDenying(FulumaShaderKeywords.StructuredBuffers);
			both.DefaultSelection.Deny(pointSchema, pointGroup, FulumaShaderKeywords.StructuredBuffers);
			FulumaBufferTypeBuildCheck.Check(windows, d3d12, both, asset.Assets, warnings);
			Assert.AreEqual(2, warnings.Count, string.Join("\n", warnings));
			StringAssert.Contains("spot light variants", warnings[0]);
			StringAssert.Contains("point light variants", warnings[1]);
		}

		/// <summary>
		/// A project often has several renderers (quality levels, a 2D and a 3D one), each with its own Fuluma feature and
		/// settings. Automatic stripping must keep what every one of them draws with: one pattern per distinct feature
		/// setup, every feature named once, for each of the three shaders.
		/// <para>Guards a build that keeps only the first (or last) feature's variants: the other quality levels would
		/// draw nothing in the player.</para>
		/// </summary>
		[Test]
		public void Source_WithSeveralFeatures_KeepsEachOnesPattern()
		{
			using var first = new FeatureAsset(GpuBufferType.Auto);
			using var second = new FeatureAsset(GpuBufferType.Constant);
			using var twin = new FeatureAsset(GpuBufferType.Auto);
			second.Feature.name = "Second Feature";
			twin.Feature.name = "Twin Feature";
			second.Feature.ScatteringPhase = ScatteringPhase.HenyeyGreenstein;
			second.Feature.UseNearPlaneFade = first.Feature.UseNearPlaneFade == false;
			second.Feature.LightBufferUpsample = LightBufferUpsample.Bilinear;
			second.Feature.LightBufferScale = 0.5f;

			var context = new StrippingContext(BuildTarget.StandaloneWindows64,
				new RenderPipelineAsset[] { first.Asset, second.Asset, twin.Asset }, false)
				.ForPlatform(ShaderCompilerPlatformOf(GraphicsDeviceType.Direct3D11), new[] { GraphicsDeviceType.Direct3D11 });
			var source = new FulumaShaderStrippingSource();

			foreach (var schema in source.Schemas)
			{
				var patterns = new List<VariantBits>();
				var names = new List<string>();
				source.CollectAutomaticPatterns(context, schema, patterns, names);

				var expectedFirst = schema == FulumaShaderKeywords.SpotLight ? FulumaShaderStrippingSource.SpotLightPattern(first.Feature, context)
					: schema == FulumaShaderKeywords.PointLight ? FulumaShaderStrippingSource.PointLightPattern(first.Feature, context)
					: FulumaShaderStrippingSource.LightBufferPattern(first.Feature);
				var expectedSecond = schema == FulumaShaderKeywords.SpotLight ? FulumaShaderStrippingSource.SpotLightPattern(second.Feature, context)
					: schema == FulumaShaderKeywords.PointLight ? FulumaShaderStrippingSource.PointLightPattern(second.Feature, context)
					: FulumaShaderStrippingSource.LightBufferPattern(second.Feature);

				Assert.AreNotEqual(expectedFirst, expectedSecond, $"{schema.DisplayName}: the two setups should need different variants.");
				Assert.AreEqual(2, patterns.Count, $"{schema.DisplayName}: one pattern per distinct setup (the twin shares the first's).");
				CollectionAssert.Contains(patterns, expectedFirst, $"{schema.DisplayName}: the first feature's variants.");
				CollectionAssert.Contains(patterns, expectedSecond, $"{schema.DisplayName}: the second feature's variants.");
				Assert.AreEqual(3, names.Count, $"{schema.DisplayName}: every feature is named once: {string.Join(", ", names)}");
			}
		}

		private static ShaderCompilerPlatform ShaderCompilerPlatformOf(GraphicsDeviceType api)
		{
			Assert.IsTrue(GraphicsApiPlatforms.TryGetCompilerPlatform(api, out var platform), api.ToString());
			return platform;
		}

		/// <summary>
		/// The build check has nothing to say when no pipeline asset holds a Fuluma feature, when every feature is
		/// inactive (unless inactive sources are counted), when the build has no graphics API it knows, or outside Custom
		/// mode: no warnings and no exception in any of those builds.
		/// <para>Guards a build that fails or warns in a project that merely has the package installed.</para>
		/// </summary>
		[Test]
		public void BuildCheck_WithoutFeaturesOrCustomMode_SaysNothing()
		{
			var warnings = new List<string>();
			var windows = BuildTarget.StandaloneWindows64;
			var d3d12 = new[] { GraphicsDeviceType.Direct3D12 };
			var denying = CustomDenying(FulumaShaderKeywords.StructuredBuffers);

			FulumaBufferTypeBuildCheck.Check(windows, d3d12, denying, Array.Empty<RenderPipelineAsset>(), warnings);
			Assert.IsEmpty(warnings, "No pipeline assets.");

			var plainRenderer = ScriptableObject.CreateInstance<UniversalRendererData>();
			var plainAsset = UniversalRenderPipelineAsset.Create(plainRenderer);
			try
			{
				FulumaBufferTypeBuildCheck.Check(windows, d3d12, denying, new RenderPipelineAsset[] { plainAsset, null }, warnings);
				Assert.IsEmpty(warnings, "A pipeline without the feature, and a missing one.");
			}
			finally
			{
				Object.DestroyImmediate(plainAsset);
				Object.DestroyImmediate(plainRenderer);
			}

			using var asset = new FeatureAsset(GpuBufferType.Auto);
			FulumaBufferTypeBuildCheck.Check(windows, Array.Empty<GraphicsDeviceType>(), denying, asset.Assets, warnings);
			Assert.IsEmpty(warnings, "No graphics APIs.");

			foreach (var mode in (StrippingMode[])Enum.GetValues(typeof(StrippingMode)))
			{
				if (mode == StrippingMode.Custom)
					continue;

				var settings = CustomDenying(FulumaShaderKeywords.StructuredBuffers);
				settings.Mode = mode;
				FulumaBufferTypeBuildCheck.Check(windows, d3d12, settings, asset.Assets, warnings);
				Assert.IsEmpty(warnings, $"{mode} mode.");
			}

			asset.Feature.SetActive(false);
			FulumaBufferTypeBuildCheck.Check(windows, d3d12, denying, asset.Assets, warnings);
			Assert.IsEmpty(warnings, "An inactive feature isn't built for.");

			denying.CountInactiveSources = true;
			FulumaBufferTypeBuildCheck.Check(windows, d3d12, denying, asset.Assets, warnings);
			Assert.AreEqual(1, warnings.Count, "Counted when the settings count inactive sources.");
		}

		[Test]
		public void BuildCheck_NamesEveryMissingVariant()
		{
			Assert.AreEqual("structured buffer and 16 KB constant buffer and 64 KB constant buffer",
				FulumaBufferTypeBuildCheck.NamesOf(All));
			Assert.AreEqual("64 KB constant buffer", FulumaBufferTypeBuildCheck.NamesOf(Large));
		}
	}
}

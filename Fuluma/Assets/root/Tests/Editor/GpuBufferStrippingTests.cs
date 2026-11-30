using System;
using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Editor.Build;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Saesentsessis.Rendering.Capabilities;
using Saesentsessis.Shaders.Stripping;
using UnityEditor;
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

		[Test]
		public void BuildCheck_NamesEveryMissingVariant()
		{
			Assert.AreEqual("structured buffer and 16 KB constant buffer and 64 KB constant buffer",
				FulumaBufferTypeBuildCheck.NamesOf(All));
			Assert.AreEqual("64 KB constant buffer", FulumaBufferTypeBuildCheck.NamesOf(Large));
		}
	}
}

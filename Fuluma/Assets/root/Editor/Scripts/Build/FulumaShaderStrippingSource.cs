using System.Collections.Generic;
using Saesentsessis.Fuluma.Editor.Core;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Shaders.Stripping;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Editor.Build
{
#if UNITY_6000_5_OR_NEWER
	// Immutable: the schema list.
	[NoAutoStaticsCleanup]
#endif
	/// <summary>
	/// Fuluma's shaders for variant stripping: in Automatic mode, each <see cref="FulumaRenderFeature"/> on a renderer of the
	/// build's URP assets keeps the variants it can draw with.
	/// </summary>
	/// <remarks>
	/// A feature keeps both depth paths (full resolution and the downsampled light buffer) whenever it reads scene depth,
	/// so changing its Light Buffer Scale from a script works in builds. Everything else follows its settings as they are
	/// at build time; settings that scripts change at runtime need Custom mode or a shader variant collection.
	/// </remarks>
	internal sealed class FulumaShaderStrippingSource : IShaderStrippingSource
	{
		private static readonly ShaderKeywordSchema[] SchemaList =
		{
			FulumaShaderKeywords.SpotLight, FulumaShaderKeywords.PointLight, FulumaShaderKeywords.LightBuffer
		};

		/// <summary>
		/// The spot light variants <paramref name="feature"/> can draw with on <paramref name="context"/>'s platform (every
		/// platform when it has none).
		/// </summary>
		internal static VariantBits SpotLightPattern(FulumaRenderFeature feature, StrippingContext context)
		{
			var schema = FulumaShaderKeywords.SpotLight;
			var pattern = schema.AllValues;

			pattern = schema.WithValues(pattern, FulumaShaderKeywords.DepthSource, DepthSources(feature));
			if (feature.UseClipBoxes == false)
				pattern = schema.WithValue(pattern, FulumaShaderKeywords.ClipClass, 0);

			pattern = schema.WithValue(pattern, FulumaShaderKeywords.WideConePrecision, feature.UseWideConePrecision ? 1 : 0);
			pattern = schema.WithValue(pattern, FulumaShaderKeywords.ScatteringPhase,
				feature.ScatteringPhase == ScatteringPhase.HenyeyGreenstein ? 1 : 0);
			pattern = schema.WithValue(pattern, FulumaShaderKeywords.DistanceFalloff, feature.DistanceFalloff == DistanceFalloff.Unity ? 1 : 0);
			pattern = schema.WithValue(pattern, FulumaShaderKeywords.LampGlare, feature.LampGlare == LampGlare.Point ? 1 : 0);
			pattern = schema.WithValues(pattern, FulumaShaderKeywords.GpuBufferType,
				KeywordValues(ReachableVariants(feature, context)));
			pattern = schema.WithValues(pattern, FulumaShaderKeywords.SpotLightQuality, Qualities(feature));
			pattern = schema.WithValue(pattern, FulumaShaderKeywords.SpotLightLookupTable, feature.UseSpotLightLookupTable ? 1 : 0);

			// The profiled variants only when one of the feature's spot light profiles is set, the two-color ones only when one
			// is set to a two-color gradient (a profile set or colored only at runtime needs Custom stripping).
			pattern = schema.WithValues(pattern, FulumaShaderKeywords.SpotLightProfile, SpotProfileValues(feature));

			return pattern;
		}

		/// <summary>
		/// The point light variants <paramref name="feature"/> can draw with on <paramref name="context"/>'s platform (every
		/// platform when it has none).
		/// </summary>
		internal static VariantBits PointLightPattern(FulumaRenderFeature feature, StrippingContext context)
		{
			var schema = FulumaShaderKeywords.PointLight;
			var pattern = schema.AllValues;

			pattern = schema.WithValues(pattern, FulumaShaderKeywords.DepthSource, DepthSources(feature));
			if (feature.UseClipBoxes == false)
				pattern = schema.WithValue(pattern, FulumaShaderKeywords.ClipClass, 0);

			// The chord table holds the phase and the window; the falloff and lamp keywords pick the scale and the padding.
			pattern = schema.WithValue(pattern, FulumaShaderKeywords.DistanceFalloff, feature.DistanceFalloff == DistanceFalloff.Unity ? 1 : 0);
			pattern = schema.WithValue(pattern, FulumaShaderKeywords.LampGlare, feature.LampGlare == LampGlare.Point ? 1 : 0);
			pattern = schema.WithValues(pattern, FulumaShaderKeywords.GpuBufferType,
				KeywordValues(ReachableVariants(feature, context)));

			// The colored variants only when one of the feature's profiles is set to a two-color gradient (a profile colored
			// only at runtime needs Custom stripping).
			if (UsesTwoColorGradient(feature) == false)
				pattern = schema.WithValue(pattern, FulumaShaderKeywords.PointLightProfileColor, 0);

			// One column layout per feature (a runtime change of the setting needs Custom stripping).
			pattern = schema.WithValue(pattern, FulumaShaderKeywords.PointLightLookupAccuracy,
				(int)feature.LookupTableAccuracy);

			return pattern;
		}

		/// <summary>
		/// The <see cref="FulumaShaderKeywords.SpotLightProfile"/> values <paramref name="feature"/> can draw with: unprofiled
		/// always, profiled when some spot light profile is set, two-color when one is set to a two-color gradient.
		/// </summary>
		internal static ulong SpotProfileValues(FulumaRenderFeature feature)
		{
			var values = 1UL << FulumaShaderKeywords.SpotProfileNone;
			foreach (var profile in feature.SpotLightProfiles)
			{
				if (profile == null)
					continue;

				values |= profile.ColorMode == LightProfileColorMode.TwoColorGradient
					? 1UL << FulumaShaderKeywords.SpotProfileTwoColor
					: 1UL << FulumaShaderKeywords.SpotProfileMonochrome;
			}

			return values;
		}

		/// <summary>
		/// Whether one of <paramref name="feature"/>'s point light profiles is set to a two-color gradient.
		/// </summary>
		internal static bool UsesTwoColorGradient(FulumaRenderFeature feature)
		{
			foreach (var profile in feature.PointLightProfiles)
			{
				if (profile != null && profile.ColorMode == LightProfileColorMode.TwoColorGradient)
					return true;
			}

			return false;
		}

		/// <summary>
		/// The <see cref="FulumaShaderKeywords.SpotLightQuality"/> values <paramref name="feature"/> can draw with: Accurate
		/// always (the built-in LODs, which an invalid descriptor falls back to at runtime, are all Accurate), and Fast when
		/// one of the LODs it draws uses it: its descriptor's first <see cref="SpotLightProxyArrayDescriptor.MaxLodCount"/>,
		/// only LOD 0 without LODs.
		/// </summary>
		internal static ulong Qualities(FulumaRenderFeature feature)
		{
			var descriptor = feature.SpotLightDescriptor;
			if (descriptor == null || descriptor.LodCount == 0)
				return 1UL << FulumaShaderKeywords.QualityAccurate;

			var lods = descriptor.Lods;
			var count = feature.UseSpotLightLods ? System.Math.Min(lods.Length, SpotLightProxyArrayDescriptor.MaxLodCount) : 1;
			var values = 1UL << FulumaShaderKeywords.QualityAccurate;
			for (var i = 0; i < count; i++)
			{
				if (lods[i] != null && lods[i].Quality == LightQuality.Fast)
					values |= 1UL << FulumaShaderKeywords.QualityFast;
			}

			return values;
		}

		/// <summary>
		/// The GPU buffer type variants <paramref name="feature"/>'s setting can pick on some device of
		/// <paramref name="context"/>'s graphics APIs
		/// (<see cref="GpuBufferTypes.Reachable(GpuBufferType, GraphicsDeviceType, bool)"/>; their union where APIs share
		/// a compiler platform). Without APIs (the whole build target, or a platform the build's APIs don't map to): what
		/// it can pick on any device.
		/// </summary>
		internal static GpuBufferVariants ReachableVariants(FulumaRenderFeature feature, StrippingContext context)
		{
			var requested = feature.GpuBufferType;
			var apis = context?.GraphicsApis;
			if (apis == null || apis.Count == 0)
				return GpuBufferTypes.Reachable(requested, GraphicsDeviceType.Null, GpuBufferApiSupport.Unknown);

			var webGL = context.Target == BuildTarget.WebGL;
			var reachable = GpuBufferVariants.None;
			foreach (var api in apis)
				reachable |= GpuBufferTypes.Reachable(requested, api, webGL);

			// No variant at all can't happen with today's table (every API may have constant buffers); keep everything
			// rather than strip the shader if a later entry says otherwise (fail open).
			return reachable == GpuBufferVariants.None
				? GpuBufferTypes.Reachable(requested, GraphicsDeviceType.Null, GpuBufferApiSupport.Unknown)
				: reachable;
		}

		/// <summary>
		/// The <see cref="FulumaShaderKeywords.GpuBufferType"/> values of <paramref name="variants"/>.
		/// </summary>
		internal static ulong KeywordValues(GpuBufferVariants variants)
		{
			var values = 0UL;
			if ((variants & GpuBufferVariants.Structured) != 0)
				values |= 1UL << FulumaShaderKeywords.StructuredBuffers;

			if ((variants & GpuBufferVariants.Constant) != 0)
				values |= 1UL << FulumaShaderKeywords.ConstantBuffers;

			if ((variants & GpuBufferVariants.LargeConstant) != 0)
				values |= 1UL << FulumaShaderKeywords.LargeConstantBuffers;

			return values;
		}

		/// <summary>
		/// The variants of the <see cref="FulumaShaderKeywords.GpuBufferType"/> values in <paramref name="values"/>.
		/// </summary>
		internal static GpuBufferVariants VariantsOf(ulong values)
		{
			var variants = GpuBufferVariants.None;
			if ((values & (1UL << FulumaShaderKeywords.StructuredBuffers)) != 0)
				variants |= GpuBufferVariants.Structured;

			if ((values & (1UL << FulumaShaderKeywords.ConstantBuffers)) != 0)
				variants |= GpuBufferVariants.Constant;

			if ((values & (1UL << FulumaShaderKeywords.LargeConstantBuffers)) != 0)
				variants |= GpuBufferVariants.LargeConstant;

			return variants;
		}

		/// <summary>
		/// Every <see cref="FulumaRenderFeature"/> on a renderer of <paramref name="context"/>'s URP assets (inactive ones
		/// only if the context counts them), each once, in asset order.
		/// </summary>
		internal static void CollectFeatures(StrippingContext context, List<UsedFeature> features)
		{
			foreach (var asset in context.PipelineAssets)
			{
				if (asset is not UniversalRenderPipelineAsset universal)
					continue;

				foreach (var renderer in UrpRendererDataList.Of(universal))
				{
					if (renderer == null)
						continue;

					foreach (var feature in renderer.rendererFeatures)
					{
						if (feature is not FulumaRenderFeature fuluma || (fuluma.isActive == false && context.CountInactiveSources == false))
							continue;

						if (Contains(features, fuluma) == false)
							features.Add(new UsedFeature(fuluma, $"{AssetDatabase.GetAssetPath(renderer)} > {fuluma.name}"));
					}
				}
			}
		}

		/// <summary>
		/// The light buffer variant <paramref name="feature"/> composites with (kept even at full resolution, for a scale
		/// lowered at runtime). Without scene depth the buffer is always composited bilinearly.
		/// </summary>
		internal static VariantBits LightBufferPattern(FulumaRenderFeature feature)
		{
			var schema = FulumaShaderKeywords.LightBuffer;
			var depthAware = feature.UseSceneDepth && feature.LightBufferUpsample == LightBufferUpsample.DepthAware;
			var pattern = schema.WithValue(schema.AllValues, FulumaShaderKeywords.Upsample, depthAware ? 1 : 0);

			// Only the Compatibility path samples URP's depth texture (with MSAA, or without an intermediate depth), and
			// only with scene depth. Whether it runs is the project's Compatibility Mode setting when the build starts.
			if (feature.UseSceneDepth == false || FulumaSpotLightRenderPass.CompatibilityModeActive == false)
				pattern = schema.WithValue(pattern, FulumaShaderKeywords.LightBufferDepth, 0);

			return pattern;
		}

		/// <summary>
		/// Without scene depth: none. With it: the depth texture and the downsampled depth, plus both input attachment
		/// variants where Unity supports them (6000.6+; whether a device does is only known at runtime, and the MSAA one
		/// depends on the camera's target, which builds can't see).
		/// </summary>
		private static ulong DepthSources(FulumaRenderFeature feature)
		{
			if (feature.UseSceneDepth == false)
				return 1UL << FulumaShaderKeywords.DepthNone;

			var sources = (1UL << FulumaShaderKeywords.DepthTexture) | (1UL << FulumaShaderKeywords.DepthLowResolution);
#if UNITY_6000_6_OR_NEWER
			sources |= (1UL << FulumaShaderKeywords.DepthInputAttachment) | (1UL << FulumaShaderKeywords.DepthInputAttachmentMsaa);
#endif
			return sources;
		}

		private static bool Contains(List<UsedFeature> features, FulumaRenderFeature feature)
		{
			foreach (var used in features)
			{
				if (used.Feature == feature)
					return true;
			}

			return false;
		}

		public string Id => "com.saesentsessis.fuluma";

		public string DisplayName => "Fuluma";

		public IReadOnlyList<ShaderKeywordSchema> Schemas => SchemaList;

		public ShaderStrippingSettings Settings => FulumaProjectSettings.instance.Stripping;

		public void CollectAutomaticPatterns(StrippingContext context, ShaderKeywordSchema schema, List<VariantBits> patterns,
			List<string> sourceNames)
		{
			var spotLight = schema == FulumaShaderKeywords.SpotLight;
			var pointLight = schema == FulumaShaderKeywords.PointLight;
			if (spotLight == false && pointLight == false && schema != FulumaShaderKeywords.LightBuffer)
				return;

			var features = new List<UsedFeature>();
			CollectFeatures(context, features);
			foreach (var used in features)
			{
				var pattern = spotLight ? SpotLightPattern(used.Feature, context)
					: pointLight ? PointLightPattern(used.Feature, context)
					: LightBufferPattern(used.Feature);
				if (patterns.Contains(pattern) == false)
					patterns.Add(pattern);

				if (sourceNames.Contains(used.Name) == false)
					sourceNames.Add(used.Name);
			}
		}
	}
}

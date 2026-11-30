using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Editor.Build;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Rendering.URP;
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

		// Custom mode keeping everything counts every variant of every pass: the near fade group only exists in the inside
		// pass (960 + 480 per GPU buffer type and quality for the spot light shader, not 2 x 960; 3 types, 2 qualities), the
		// checkerboard only in
		// the downsample pass and the
		// camera depth texture in the downsample and depth-aware composite passes (2 x 2 + 1 + 2, in each of the light
		// buffer's two SubShaders: gathers and loads). The point light shader: 5 depth sources x 6 clip classes x 2 phases
		// x 2 falloffs x 2 glares x 3 GPU buffer types x 2 qualities, times 2 in the inside pass (near fade): 2880 + 1440.
		// Keeping one value per group keeps exactly one variant per pass.
		[TestCase("spotLight", 8640, 2)]
		[TestCase("pointLight", 4320, 2)]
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
	}
}

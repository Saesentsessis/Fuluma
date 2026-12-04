using System.Collections.Generic;
using System.Text;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Utils;
using Saesentsessis.Shaders.Stripping;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace Saesentsessis.Fuluma.Editor.Build
{
	/// <summary>
	/// Warns before a player build when the shader variant stripping settings remove variants that a feature of the build
	/// draws with: in Custom mode, a GPU buffer type some device can pick (per graphics API, ShaderWorks'
	/// <c>docs/dev/PerPlatformStripping.md</c>, section 6) or any other value the feature's settings pin (a lookup table
	/// switch, a profile kind, a quality, the phase, a depth source...); in both modes, an excluded combination that covers
	/// variants the feature draws with (per code path for point lights). In Automatic mode it also notes a feature whose
	/// light profile fidelity features keep profiled variants while the project has no light profile asset.
	/// </summary>
	/// <remarks>
	/// Unity can't tell at runtime that a variant was stripped: the material draws with the nearest variant left (another
	/// path's code, reading data that isn't bound: wrong or no glow), or with the error shader under strict variant
	/// matching. A feature's needs are what Automatic mode keeps for it (<see cref="FulumaShaderStrippingSource"/>), so
	/// Automatic selections need no check beyond the exclusions.
	/// </remarks>
	internal sealed class FulumaStrippingBuildCheck : IPreprocessBuildWithReport
	{
		internal const string StrippedVariantsMessage =
			"Custom shader variant stripping removes the {0} {4} variants for {1} on {2}, but {3} can draw with them " +
			"on some {2} devices; such a device would draw with another variant (wrong or no glow). Keep them in Project " +
			"Settings > Fuluma (Shader Variant Stripping), or use Automatic.";

		internal const string StrippedValuesMessage =
			"Custom shader variant stripping removes {0} ({1}) from the {2} shader for {3} ({4}), but {5} draws with it; " +
			"its lights would draw with another variant (wrong or no glow, or the error shader with strict variant " +
			"matching). Keep it in Project Settings > Fuluma (Shader Variant Stripping), or use Automatic.";

		internal const string StrippedShaderMessage =
			"Custom shader variant stripping removes every {0} variant for {1} ({2}), but {3} draws {0}s; they would not " +
			"draw. Keep them in Project Settings > Fuluma (Shader Variant Stripping), or use Automatic.";

		internal const string UnusedProfileVariantsMessage =
			"{0} has light profile fidelity features on ({1}) and the project has no Light Profile asset: Automatic shader " +
			"variant stripping still keeps their profiled variants for profiles created at runtime (about 24 KB resident per " +
			"spot light variant and 14 KB per point light variant, and their compile time). Untick them in the render feature " +
			"(Fidelity Features) if no light uses a profile.";

		internal const string ExcludedCombinationMessage =
			"The excluded combination {0} strips {1} variants that {2} draws with ({3}); those lights would draw with " +
			"another variant (wrong or no glow). Remove the exclusion in Project Settings > Fuluma (Shader Variant " +
			"Stripping), or change the feature.";

		/// <summary>
		/// Every warning for a build of <paramref name="target"/> with <paramref name="graphicsApis"/>: in Custom mode one
		/// per graphics API and feature whose reachable GPU buffer type variants the selection for that API's compiler
		/// platform strips, and one per compiler platform, feature, shader and keyword group whose values the feature
		/// draws with are stripped (or one per shader when the selection strips the whole shader); in both modes one per
		/// excluded combination, feature and shader that covers variants the feature draws with.
		/// </summary>
		internal static void Check(BuildTarget target, IReadOnlyList<GraphicsDeviceType> graphicsApis,
			ShaderStrippingSettings settings, IReadOnlyList<RenderPipelineAsset> pipelineAssets, List<string> warnings)
		{
			var buildContext = new StrippingContext(target, pipelineAssets, settings.CountInactiveSources);
			var features = new List<UsedFeature>();
			FulumaShaderStrippingSource.CollectFeatures(buildContext, features);
			if (features.Count == 0)
				return;

			var webGL = target == BuildTarget.WebGL;
			var platforms = new List<ShaderCompilerPlatform>();
			var platformApis = new List<GraphicsDeviceType>();
			var pointPatterns = new List<VariantBits>();
			foreach (var api in graphicsApis)
			{
				// Unmapped APIs: the stripper keeps every variant for them.
				if (GraphicsApiPlatforms.TryGetCompilerPlatform(api, out var platform) == false)
					continue;

				// The stripping keeps one pattern per compiler platform: the union of its APIs' selections.
				ApisOf(graphicsApis, platform, platformApis);
				var context = buildContext.ForPlatform(platform, platformApis.ToArray());
				if (settings.Mode == StrippingMode.Custom)
				{
					CheckBufferTypes(FulumaShaderKeywords.SpotLight, "spot light", settings, context, api, webGL, features, warnings);
					CheckBufferTypes(FulumaShaderKeywords.PointLight, "point light", settings, context, api, webGL, features, warnings);
				}

				// The other groups don't depend on the API: once per compiler platform.
				if (platforms.Contains(platform))
					continue;

				platforms.Add(platform);
				foreach (var used in features)
				{
					CheckFeature(FulumaShaderKeywords.SpotLight, "spot light",
						FulumaShaderStrippingSource.SpotLightPattern(used.Feature, context), null, settings, context, used, warnings);

					// The values per group from both point paths together; the exclusions per path (their union group by group
					// holds combinations neither path draws with).
					pointPatterns.Clear();
					FulumaShaderStrippingSource.PointLightPatterns(used.Feature, context, pointPatterns);
					CheckFeature(FulumaShaderKeywords.PointLight, "point light",
						FulumaShaderStrippingSource.PointLightPattern(used.Feature, context), pointPatterns, settings, context, used,
						warnings);
					CheckFeature(FulumaShaderKeywords.LightBuffer, "light buffer",
						FulumaShaderStrippingSource.LightBufferPattern(used.Feature), null, settings, context, used, warnings);
				}
			}
		}

		/// <summary>
		/// One note per feature of a build with Automatic stripping that has light profile fidelity features on while
		/// <paramref name="projectHasProfiles"/> is false (no <c>LightProfile</c> asset in the project): their profiled
		/// variants are kept for runtime-created profiles only.
		/// </summary>
		internal static void CheckProfileVariants(StrippingMode mode, IReadOnlyList<UsedFeature> features, bool projectHasProfiles,
			List<string> notes)
		{
			if (mode != StrippingMode.Automatic || projectHasProfiles)
				return;

			foreach (var used in features)
			{
				var feature = used.Feature;
				var bits = new StringBuilder();
				AppendBit(bits, feature.UseSpotLightProfiles, "Spot Light Profiles");
				AppendBit(bits, feature.UseSpotLightProfiles && feature.UseSpotLightProfileColors, "Spot Light Profile Colors");
				AppendBit(bits, feature.UsePointLightProfiles, "Point Light Profiles");
				AppendBit(bits, feature.UsePointLightProfiles && feature.UsePointLightProfileColors, "Point Light Profile Colors");
				if (bits.Length > 0)
					notes.Add(string.Format(UnusedProfileVariantsMessage, used.Name, bits));
			}

			static void AppendBit(StringBuilder bits, bool on, string name)
			{
				if (on == false)
					return;

				if (bits.Length > 0)
					bits.Append(", ");

				bits.Append(name);
			}
		}

		/// <summary>
		/// The variants' names as the stripping settings show them, joined with "and".
		/// </summary>
		internal static string NamesOf(GpuBufferVariants variants)
		{
			var names = new StringBuilder();
			Append(names, variants, GpuBufferVariants.Structured, "structured buffer");
			Append(names, variants, GpuBufferVariants.Constant, "16 KB constant buffer");
			Append(names, variants, GpuBufferVariants.LargeConstant, "64 KB constant buffer");
			return names.ToString();
		}

		/// <summary>
		/// One warning per feature whose reachable GPU buffer type variants of <paramref name="schema"/>'s shader the Custom
		/// selection for <paramref name="context"/> strips.
		/// </summary>
		private static void CheckBufferTypes(ShaderKeywordSchema schema, string lightName, ShaderStrippingSettings settings,
			StrippingContext context, GraphicsDeviceType api, bool webGL, List<UsedFeature> features, List<string> warnings)
		{
			var group = schema.IndexOf(FulumaShaderKeywords.GpuBufferType);
			var kept = FulumaShaderStrippingSource.VariantsOf(schema.GetValues(settings.GetCustomPattern(schema, context), group));

			foreach (var used in features)
			{
				var missing = GpuBufferTypes.Reachable(used.Feature.GpuBufferType, api, webGL) & ~kept;
				if (missing != GpuBufferVariants.None)
				{
					warnings.Add(string.Format(StrippedVariantsMessage, NamesOf(missing), context.TargetName, api, used.Name,
						lightName));
				}
			}
		}

		/// <summary>
		/// The warnings for one feature and shader: the Custom selection's stripped values (every group but the GPU buffer
		/// type, which <see cref="CheckBufferTypes"/> checks per API), against <paramref name="needed"/>, the variants the
		/// feature draws with; then the excluded combinations, against each of <paramref name="paths"/> (the patterns of the
		/// feature's separate code paths whose union is <paramref name="needed"/>; null: <paramref name="needed"/> alone).
		/// </summary>
		private static void CheckFeature(ShaderKeywordSchema schema, string lightName, VariantBits needed,
			List<VariantBits> paths, ShaderStrippingSettings settings, StrippingContext context, UsedFeature used,
			List<string> warnings)
		{
			var platformName = context.CompilerPlatform.ToString();
			if (settings.Mode == StrippingMode.Custom)
			{
				var kept = settings.GetCustomPattern(schema, context);
				if (StripsEveryVariant(schema, kept))
				{
					warnings.Add(string.Format(StrippedShaderMessage, lightName, context.TargetName, platformName, used.Name));
					return;
				}

				var bufferGroup = schema.IndexOf(FulumaShaderKeywords.GpuBufferType);
				for (var g = 0; g < schema.Groups.Count; g++)
				{
					if (g == bufferGroup)
						continue;

					var missing = schema.GetValues(needed, g) & ~schema.GetValues(kept, g);
					if (missing != 0)
					{
						warnings.Add(string.Format(StrippedValuesMessage, ValueNames(schema, g, missing),
							schema.Groups[g].DisplayName, lightName, context.TargetName, platformName, used.Name));
					}
				}

				// Exclusions only matter for the variants the selection keeps.
				needed &= kept;
				if (paths != null)
				{
					for (var i = 0; i < paths.Count; i++)
						paths[i] &= kept;
				}
			}

			CheckExclusions(schema, lightName, needed, paths, settings, context, used, warnings);
		}

		/// <summary>
		/// One warning per excluded combination of <paramref name="schema"/> that strips some variants a path of the feature
		/// draws with (each of <paramref name="paths"/>, or <paramref name="needed"/> without them): every group the
		/// combination constrains has its value among that path's.
		/// </summary>
		private static void CheckExclusions(ShaderKeywordSchema schema, string lightName, in VariantBits needed,
			List<VariantBits> paths, ShaderStrippingSettings settings, StrippingContext context, UsedFeature used,
			List<string> warnings)
		{
			var constrained = new List<int>();
			foreach (var exclusion in settings.Exclusions)
			{
				if (exclusion == null || schema.Matches(exclusion.SchemaId) == false
				    || exclusion.TryGetPattern(schema, out var excluded, constrained) == false || constrained.Count == 0)
					continue;

				var covers = false;
				if (paths == null)
				{
					covers = Covers(schema, needed, excluded, constrained);
				}
				else
				{
					foreach (var path in paths)
						covers |= Covers(schema, path, excluded, constrained);
				}

				if (covers)
				{
					warnings.Add(string.Format(ExcludedCombinationMessage, CombinationName(schema, excluded, constrained),
						lightName, used.Name, $"{context.TargetName}, {context.CompilerPlatform}"));
				}
			}
		}

		/// <summary>
		/// Whether every group <paramref name="constrained"/> names has a value of <paramref name="excluded"/> among
		/// <paramref name="pattern"/>'s.
		/// </summary>
		private static bool Covers(ShaderKeywordSchema schema, in VariantBits pattern, in VariantBits excluded, List<int> constrained)
		{
			foreach (var g in constrained)
			{
				if ((schema.GetValues(pattern, g) & schema.GetValues(excluded, g)) == 0)
					return false;
			}

			return true;
		}

		/// <summary>
		/// Whether <paramref name="kept"/> keeps no value of some group: no variant of the shader survives.
		/// </summary>
		private static bool StripsEveryVariant(ShaderKeywordSchema schema, in VariantBits kept)
		{
			for (var g = 0; g < schema.Groups.Count; g++)
			{
				if (schema.GetValues(kept, g) == 0)
					return true;
			}

			return false;
		}

		/// <summary>
		/// The display names of <paramref name="values"/> (a bit per value) of group <paramref name="groupIndex"/>, joined
		/// with "and".
		/// </summary>
		private static string ValueNames(ShaderKeywordSchema schema, int groupIndex, ulong values)
		{
			var group = schema.Groups[groupIndex];
			var names = new StringBuilder();
			for (var v = 0; v < group.Count; v++)
			{
				if ((values & (1UL << v)) == 0)
					continue;

				if (names.Length > 0)
					names.Append(" and ");

				names.Append(group.Values[v].DisplayName);
			}

			return names.ToString();
		}

		/// <summary>
		/// "Group = value, Group = value" for the groups an excluded combination constrains.
		/// </summary>
		private static string CombinationName(ShaderKeywordSchema schema, in VariantBits excluded, List<int> constrained)
		{
			var name = new StringBuilder();
			foreach (var g in constrained)
			{
				if (name.Length > 0)
					name.Append(", ");

				name.Append(schema.Groups[g].DisplayName).Append(" = ").Append(ValueNames(schema, g, schema.GetValues(excluded, g)));
			}

			return name.ToString();
		}

		private static void Append(StringBuilder names, GpuBufferVariants variants, GpuBufferVariants variant, string name)
		{
			if ((variants & variant) == 0)
				return;

			if (names.Length > 0)
				names.Append(" and ");

			names.Append(name);
		}

		private static void ApisOf(IReadOnlyList<GraphicsDeviceType> graphicsApis, ShaderCompilerPlatform platform,
			List<GraphicsDeviceType> apis)
		{
			apis.Clear();
			foreach (var api in graphicsApis)
			{
				if (GraphicsApiPlatforms.TryGetCompilerPlatform(api, out var apiPlatform) && apiPlatform == platform
				                                                                          && apis.Contains(api) == false)
					apis.Add(api);
			}
		}

		public int callbackOrder => 0;

		public void OnPreprocessBuild(BuildReport report)
		{
			var target = report.summary.platform;
			var warnings = new List<string>();
			Check(target, PlayerSettings.GetGraphicsAPIs(target), FulumaProjectSettings.instance.Stripping,
				StrippingContext.GetPipelineAssets(target), warnings);

			foreach (var warning in warnings)
				Debug.LogWarning(StringUtils.PrependFulumaPrefix(warning));

			var settings = FulumaProjectSettings.instance.Stripping;
			if (settings.Mode != StrippingMode.Automatic)
				return;

			var features = new List<UsedFeature>();
			FulumaShaderStrippingSource.CollectFeatures(
				new StrippingContext(target, StrippingContext.GetPipelineAssets(target), settings.CountInactiveSources), features);
			var notes = new List<string>();
			CheckProfileVariants(settings.Mode, features, AssetDatabase.FindAssets("t:" + nameof(LightProfile)).Length > 0, notes);
			foreach (var note in notes)
				Debug.Log(StringUtils.PrependFulumaPrefix(note));
		}
	}
}

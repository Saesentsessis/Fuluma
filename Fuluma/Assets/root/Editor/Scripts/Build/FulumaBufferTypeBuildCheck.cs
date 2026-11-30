using System.Collections.Generic;
using System.Text;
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
	/// Warns before a player build when Custom variant stripping removes a GPU buffer type variant that a feature can draw
	/// with on one of the build's graphics APIs (ShaderWorks' <c>docs/dev/PerPlatformStripping.md</c>, section 6).
	/// </summary>
	/// <remarks>
	/// Unity can't tell at runtime that a variant was stripped: a device that resolves to one draws with the nearest
	/// variant left, another buffer type's code reading unbound data (wrong or no glow, no error). Automatic mode keeps
	/// what <see cref="GpuBufferTypes.Reachable(GpuBufferType, GraphicsDeviceType, bool)"/> says, so only Custom selections
	/// are checked.
	/// </remarks>
	internal sealed class FulumaBufferTypeBuildCheck : IPreprocessBuildWithReport
	{
		internal const string StrippedVariantsMessage =
			"Custom shader variant stripping removes the {0} {4} variants for {1} on {2}, but {3} can draw with them " +
			"on some {2} devices; such a device would draw with another variant (wrong or no glow). Keep them in Project " +
			"Settings > Fuluma (Shader Variant Stripping), or use Automatic.";

		/// <summary>
		/// One warning per graphics API of <paramref name="graphicsApis"/> and feature whose reachable GPU buffer type
		/// variants <paramref name="settings"/>' Custom selection for that API's compiler platform strips; nothing outside
		/// Custom mode.
		/// </summary>
		internal static void Check(BuildTarget target, IReadOnlyList<GraphicsDeviceType> graphicsApis,
			ShaderStrippingSettings settings, IReadOnlyList<RenderPipelineAsset> pipelineAssets, List<string> warnings)
		{
			if (settings.Mode != StrippingMode.Custom)
				return;

			var buildContext = new StrippingContext(target, pipelineAssets, settings.CountInactiveSources);
			var features = new List<UsedFeature>();
			FulumaShaderStrippingSource.CollectFeatures(buildContext, features);
			if (features.Count == 0)
				return;

			var webGL = target == BuildTarget.WebGL;
			var platformApis = new List<GraphicsDeviceType>();
			foreach (var api in graphicsApis)
			{
				// Unmapped APIs: the stripper keeps every variant for them.
				if (GraphicsApiPlatforms.TryGetCompilerPlatform(api, out var platform) == false)
					continue;

				// The stripping keeps one pattern per compiler platform: the union of its APIs' selections.
				ApisOf(graphicsApis, platform, platformApis);
				var context = buildContext.ForPlatform(platform, platformApis.ToArray());
				CheckSchema(FulumaShaderKeywords.SpotLight, "spot light", settings, context, api, webGL, features, warnings);
				CheckSchema(FulumaShaderKeywords.PointLight, "point light", settings, context, api, webGL, features, warnings);
			}
		}

		/// <summary>
		/// One warning per feature whose reachable GPU buffer type variants of <paramref name="schema"/>'s shader the Custom
		/// selection for <paramref name="context"/> strips.
		/// </summary>
		private static void CheckSchema(ShaderKeywordSchema schema, string lightName, ShaderStrippingSettings settings,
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
		}
	}
}

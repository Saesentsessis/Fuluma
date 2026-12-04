using System.Collections.Generic;
using Saesentsessis.Fuluma.Editor.Core;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Utils;
using Saesentsessis.Shaders.Stripping;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace Saesentsessis.Fuluma.Editor.Build
{
	/// <summary>
	/// Before a player build, fills the empty shader fields of every Fuluma render feature the build's render pipeline
	/// assets carry (enabled or not) with the default shaders, as <c>Create</c> does in the Editor. A batch-mode or CI
	/// build may never render, so <c>Create</c> never ran: a renderer saved by an older version kept the fields it didn't
	/// have empty, and its player missed those shaders (a 0.3.x renderer: no point lights, lookup tables baked on the CPU).
	/// Only empty fields are filled; an assigned shader is never replaced.
	/// </summary>
	internal sealed class FulumaDefaultShadersBuildStep : IPreprocessBuildWithReport
	{
		/// <summary>
		/// Before <see cref="FulumaStrippingBuildCheck"/> (0), so its checks see the filled fields.
		/// </summary>
		public int callbackOrder => -10;

		public void OnPreprocessBuild(BuildReport report)
		{
			var filled = new List<FulumaRenderFeature>();
			foreach (var asset in StrippingContext.GetPipelineAssets(report.summary.platform))
			{
				if (asset is not UniversalRenderPipelineAsset universal)
					continue;

				foreach (var renderer in UrpRendererDataList.Of(universal))
				{
					if (renderer == null)
						continue;

					foreach (var feature in renderer.rendererFeatures)
					{
						if (feature is FulumaRenderFeature fuluma && filled.Contains(fuluma) == false && fuluma.FillEmptyShadersForBuild())
						{
							filled.Add(fuluma);
							Debug.Log(StringUtils.PrependFulumaPrefix(
								$"Filled the empty shader fields of {AssetDatabase.GetAssetPath(renderer)} > {fuluma.name} with the default shaders for the build (saved by an older version). Save the renderer asset to keep them."));
						}
					}
				}
			}
		}
	}
}

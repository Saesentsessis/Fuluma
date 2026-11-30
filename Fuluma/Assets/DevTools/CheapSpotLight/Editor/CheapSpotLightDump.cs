using System;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;

namespace Saesentsessis.Fuluma.Editor.Tools
{
	/// <summary>
	/// Compiles every prototype of the cheap spot light shader (Hidden/Fuluma/Dev/SpotLightCheap) for D3D, Vulkan and
	/// GLES, for disassembly and dxbc_cost.py (docs/dev/CheapSpotLight.md). Dev project only.
	/// </summary>
	/// <remarks>
	/// Batch mode: <c>Unity.exe -batchmode -quit -projectPath &lt;project&gt; -executeMethod
	/// Saesentsessis.Fuluma.Editor.Tools.CheapSpotLightDump.DumpFromCommandLine -fulumaShaderDumpDir &lt;dir&gt;</c>
	/// </remarks>
	public static class CheapSpotLightDump
	{
		private const string ShaderName = "Hidden/Fuluma/Dev/SpotLightCheap";
		private const string DirectoryArgument = "-fulumaShaderDumpDir";

		private static readonly string[] Prototypes =
		{
			null, "FULUMA_CHEAP_ONE_SAMPLE", "FULUMA_CHEAP_ONE_SAMPLE_ENDS", "FULUMA_CHEAP_PROXY_ENDS", "FULUMA_CHEAP_ONE_SEGMENT",
			"FULUMA_CHEAP_LEAN", "FULUMA_CHEAP_MIXED", "FULUMA_CHEAP_FLOOR"
		};

		private static readonly string[][] ExtraKeywords =
		{
			Array.Empty<string>(),
			new[] { "_DEPTH_LOW_RES" },
			new[] { "_FULUMA_NEAR_FADE" }
		};

		private static readonly (ShaderCompilerPlatform platform, BuildTarget target, string extension)[] Targets =
		{
			(ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64, "dxbc"),
			(ShaderCompilerPlatform.Vulkan, BuildTarget.Android, "vulkan"),
			(ShaderCompilerPlatform.GLES3x, BuildTarget.Android, "gles3")
		};

		[MenuItem("Tools/Fuluma/Dev/Dump Cheap Spot Light Prototypes")]
		private static void DumpFromMenu() => EditorUtility.RevealInFinder(Dump("Temp/FulumaCheapShaderDump"));

		public static void DumpFromCommandLine()
		{
			var args = Environment.GetCommandLineArgs();
			var index = Array.IndexOf(args, DirectoryArgument);
			Dump(index >= 0 && index + 1 < args.Length ? args[index + 1] : "Temp/FulumaCheapShaderDump");
		}

		public static string Dump(string directory)
		{
			directory = Path.GetFullPath(directory);
			Directory.CreateDirectory(directory);

			var shader = Shader.Find(ShaderName);
			if (shader == null)
				throw new InvalidOperationException($"Shader '{ShaderName}' not found.");

			var subshader = ShaderUtil.GetShaderData(shader).GetSubshader(0);
			var report = new StringBuilder();

			for (var passIndex = 0; passIndex < subshader.PassCount; passIndex++)
			{
				var pass = subshader.GetPass(passIndex);
				foreach (var (platform, target, extension) in Targets)
				foreach (var prototype in Prototypes)
				foreach (var extra in ExtraKeywords)
				foreach (var stage in new[] { ShaderType.Vertex, ShaderType.Fragment })
				{
					var keywords = (prototype == null ? extra : extra.Append(prototype)).ToArray();
					var variant = keywords.Length == 0 ? "default" : string.Join("+", keywords).Trim('_');
					var fileName = $"{passIndex}{pass.Name}_{platform}_{variant}_{stage}.{extension}";

					try
					{
						var info = pass.CompileVariant(stage, keywords, platform, target, forExternalTool: true);
						var bytes = info.ShaderData ?? Array.Empty<byte>();
						var messages = info.Messages?.Select(m => $"{m.severity}: {m.message} ({Path.GetFileName(m.file)}:{m.line})")
							.ToArray() ?? Array.Empty<string>();
						report.AppendLine($"{fileName}: {(info.Success ? $"{bytes.Length} bytes" : "FAILED")}"
						                  + (messages.Length > 0 ? " | " + string.Join(" | ", messages) : ""));
						if (info.Success && bytes.Length > 0)
							File.WriteAllBytes(Path.Combine(directory, fileName), bytes);
					}
					catch (Exception e)
					{
						report.AppendLine($"{fileName}: {e.GetType().Name}: {e.Message}");
					}
				}
			}

			File.WriteAllText(Path.Combine(directory, "report.txt"), report.ToString());
			Debug.Log($"[Fuluma] Cheap prototype dump written to {directory}");
			return directory;
		}
	}
}

using System;
using System.Diagnostics;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace Saesentsessis.Fuluma.Editor.Tools
{
	/// <summary>
	/// Times the Vulkan compilation of single Fuluma shader variants (the whole program, first compile), one keyword change
	/// at a time against a base variant, to find what makes a variant expensive to compile. Cache hits make it meaningless:
	/// run it after adding a throwaway define to a shared include (every variant then gets a new cache key), then remove it. Development tool, not part of the package.
	/// Command line: <c>Unity.exe -batchmode -quit -projectPath &lt;project&gt; -executeMethod
	/// Saesentsessis.Fuluma.Editor.Tools.ShaderCompileTimer.TimeFromCommandLine</c>; results in the log, lines starting with
	/// "[CompileTime]".
	/// </summary>
	public static class ShaderCompileTimer
	{
		private const string Buffers = "_FULUMA_STRUCTURED_BUFFERS";

		private static readonly string[] ClipClasses =
		{
			"_FULUMA_CLIP_BOX_SINGLE", "_FULUMA_CLIP_BOX_PAIR", "_FULUMA_CLIP_BOX_UNION", "_FULUMA_CLIP_BOX_EXCLUDE",
			"_FULUMA_CLIP_BOXES"
		};

		private static readonly string[] Common =
		{
			"_FULUMA_CONSTANT_BUFFERS", "_FULUMA_CONSTANT_BUFFERS_LARGE", "_FULUMA_DEPTH_INPUT_ATTACHMENT", "_DEPTH_LOW_RES",
			"_DEPTH_NONE", "_FULUMA_NEAR_FADE", "_FULUMA_FALLOFF_UNITY", "_FULUMA_POINT_LAMP"
		};

		private static readonly string[] PointOnly = { "_FULUMA_2COLOR_GRADIENT_PROFILE", "_FULUMA_ACCURATE_CHORD_COLUMNS" };

		private static readonly string[] SpotOnly = { "_FULUMA_PHASE_HG", "_FULUMA_ONE_SAMPLE", "_FULUMA_SPOT_INNER_TABLE", "_FULUMA_WIDE_CONES" };

		public static void TimeFromCommandLine()
		{
			try
			{
				Time("Hidden/Fuluma/Analytical/PointLight", PointOnly);
				Time("Hidden/Fuluma/Analytical/SpotLight", SpotOnly);
				EditorApplication.Exit(0);
			}
			catch (Exception exception)
			{
				Debug.LogException(exception);
				EditorApplication.Exit(1);
			}
		}

		/// <summary>
		/// The spot variants <c>FulumaProfilingBuild.BuildAndroidFastTablePlayer</c> builds (24: depth texture or input
		/// attachment x isotropic or Henyey-Greenstein x Accurate or Fast x table on or off, minus Accurate without the
		/// table; the inside pass with the near fade), compiled one at a time: the Editor's side of a build comparison.
		/// </summary>
		public static void TimeTrimmedFromCommandLine()
		{
			try
			{
				var shader = Shader.Find("Hidden/Fuluma/Analytical/SpotLight");
				var subshader = ShaderUtil.GetShaderData(shader).GetSubshader(0);
				double total = 0;
				var count = 0;
				for (var passIndex = 0; passIndex < subshader.PassCount; passIndex++)
				{
					var pass = subshader.GetPass(passIndex);
					foreach (var depth in new[] { null, "_FULUMA_DEPTH_INPUT_ATTACHMENT" })
					foreach (var phase in new[] { null, "_FULUMA_PHASE_HG" })
					foreach (var fast in new[] { false, true })
					foreach (var table in new[] { false, true })
					{
						if (fast == false && table == false)
							continue;

						var keywords = new System.Collections.Generic.List<string> { Buffers };
						if (depth != null) keywords.Add(depth);
						if (phase != null) keywords.Add(phase);
						if (fast) keywords.Add("_FULUMA_ONE_SAMPLE");
						if (table) keywords.Add("_FULUMA_SPOT_INNER_TABLE");
						if (passIndex == 0) keywords.Add("_FULUMA_NEAR_FADE");
						total += Compile(pass, ShaderType.Vertex, keywords.ToArray(), out _, out _);
						count++;
					}
				}

				Debug.Log($"[CompileTime] trimmed spot set: {count} variants, {total:F2} s, {total / count * 1000:F0} ms per variant (one at a time)");
				EditorApplication.Exit(0);
			}
			catch (Exception exception)
			{
				Debug.LogException(exception);
				EditorApplication.Exit(1);
			}
		}

		/// <summary>
		/// Spot combinations, compiled one at a time (first compile): GPU buffer type x clip class (none, one box, general) x
		/// fragment extras (none, or every fragment feature at once: Henyey-Greenstein, Unity falloff, point lamp, wide cones,
		/// the inner cone table, MSAA depth, and the near fade in the inside pass), both passes. Whether costs multiply.
		/// </summary>
		public static void TimeCombinationsFromCommandLine()
		{
			try
			{
				var subshader = ShaderUtil.GetShaderData(Shader.Find("Hidden/Fuluma/Analytical/SpotLight")).GetSubshader(0);
				for (var passIndex = 0; passIndex < subshader.PassCount; passIndex++)
				{
					var pass = subshader.GetPass(passIndex);
					foreach (var buffer in new[] { Buffers, "_FULUMA_CONSTANT_BUFFERS", "_FULUMA_CONSTANT_BUFFERS_LARGE" })
					foreach (var clip in new[] { null, "_FULUMA_CLIP_BOX_SINGLE", "_FULUMA_CLIP_BOXES" })
					foreach (var extras in new[] { false, true })
					{
						var keywords = new System.Collections.Generic.List<string> { buffer };
						if (clip != null) keywords.Add(clip);
						if (extras)
						{
							keywords.AddRange(new[] { "_FULUMA_PHASE_HG", "_FULUMA_FALLOFF_UNITY", "_FULUMA_POINT_LAMP", "_FULUMA_WIDE_CONES",
								"_FULUMA_SPOT_INNER_TABLE", "_FULUMA_DEPTH_INPUT_ATTACHMENT_MSAA" });
							if (passIndex == 0) keywords.Add("_FULUMA_NEAR_FADE");
						}

						var seconds = Compile(pass, ShaderType.Vertex, keywords.ToArray(), out var bytes, out var success);
						Debug.Log($"[CompileTime] combo {pass.Name} {buffer.Trim('_')} {clip?.Trim('_') ?? "no clip"} {(extras ? "all extras" : "no extras")}: " +
						          $"{seconds * 1000:F0} ms, {bytes / 1024f:F1} KB{(success ? "" : " FAILED")}");
					}
				}

				EditorApplication.Exit(0);
			}
			catch (Exception exception)
			{
				Debug.LogException(exception);
				EditorApplication.Exit(1);
			}
		}

		/// <summary>
		/// The spot outside pass's general clip box variant in each GPU buffer type, compiled (first compile, vertex and
		/// fragment) for D3D11 (FXC alone), OpenGL ES 3 and Vulkan: which compiler stage slows down with the 64 KB arrays.
		/// </summary>
		public static void TimePlatformsFromCommandLine()
		{
			try
			{
				var pass = ShaderUtil.GetShaderData(Shader.Find("Hidden/Fuluma/Analytical/SpotLight")).GetSubshader(0).GetPass(1);
				var targets = new[]
				{
					(ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64),
					(ShaderCompilerPlatform.GLES3x, BuildTarget.Android),
					(ShaderCompilerPlatform.Vulkan, BuildTarget.Android)
				};
				foreach (var (platform, target) in targets)
				foreach (var buffer in new[] { Buffers, "_FULUMA_CONSTANT_BUFFERS", "_FULUMA_CONSTANT_BUFFERS_LARGE" })
				{
					var keywords = new[] { buffer, "_FULUMA_CLIP_BOXES" };
					var watch = Stopwatch.StartNew();
					var vertex = pass.CompileVariant(ShaderType.Vertex, keywords, platform, target);
					var vertexSeconds = watch.Elapsed.TotalSeconds;
					watch.Restart();
					var fragment = pass.CompileVariant(ShaderType.Fragment, keywords, platform, target);
					var fragmentSeconds = watch.Elapsed.TotalSeconds;
					Debug.Log($"[CompileTime] platform {platform} {buffer.Trim('_')} general clip: vertex {vertexSeconds * 1000:F0} ms, " +
					          $"fragment {fragmentSeconds * 1000:F0} ms{(vertex.Success && fragment.Success ? "" : " FAILED")}");
				}

				EditorApplication.Exit(0);
			}
			catch (Exception exception)
			{
				Debug.LogException(exception);
				EditorApplication.Exit(1);
			}
		}

		/// <summary>
		/// FXC alone (D3D11) on the spot outside pass's vertex stage, first compile: the 64 KB layout without clip boxes, with
		/// one box and general; general with 16 KB constant buffers and structured buffers. Writes the 64 KB general vertex
		/// DXBC to <c>-fulumaShaderDumpDir &lt;dir&gt;</c> (optional) to compare instruction counts between shader changes.
		/// </summary>
		public static void TimeClipVertexFromCommandLine()
		{
			try
			{
				var arguments = Environment.GetCommandLineArgs();
				var index = Array.IndexOf(arguments, "-fulumaShaderDumpDir");
				var directory = index >= 0 && index + 1 < arguments.Length ? arguments[index + 1] : null;
				var pass = ShaderUtil.GetShaderData(Shader.Find("Hidden/Fuluma/Analytical/SpotLight")).GetSubshader(0).GetPass(1);
				var cases = new[]
				{
					("64 KB no clip", new[] { "_FULUMA_CONSTANT_BUFFERS_LARGE" }),
					("64 KB one box", new[] { "_FULUMA_CONSTANT_BUFFERS_LARGE", "_FULUMA_CLIP_BOX_SINGLE" }),
					("64 KB general", new[] { "_FULUMA_CONSTANT_BUFFERS_LARGE", "_FULUMA_CLIP_BOXES" }),
					("16 KB general", new[] { "_FULUMA_CONSTANT_BUFFERS", "_FULUMA_CLIP_BOXES" }),
					("structured general", new[] { Buffers, "_FULUMA_CLIP_BOXES" })
				};
				foreach (var (label, keywords) in cases)
				{
					var watch = Stopwatch.StartNew();
					var info = pass.CompileVariant(ShaderType.Vertex, keywords, ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64,
						forExternalTool: true);
					Debug.Log($"[CompileTime] fxc vertex {label}: {watch.Elapsed.TotalMilliseconds:F0} ms{(info.Success ? "" : " FAILED " + string.Join(" | ", System.Linq.Enumerable.Select(info.Messages, m => m.message)))}");
					if (directory != null && info.Success)
					{
						System.IO.Directory.CreateDirectory(directory);
						System.IO.File.WriteAllBytes(System.IO.Path.Combine(directory, label.Replace(' ', '_') + ".dxbc"), info.ShaderData);
					}
				}

				EditorApplication.Exit(0);
			}
			catch (Exception exception)
			{
				Debug.LogException(exception);
				EditorApplication.Exit(1);
			}
		}

		/// <summary>
		/// Writes each light shader's base variant and every clip class variant in every GPU buffer type, for D3D11
		/// (DXBC), Vulkan (SPIR-V) and OpenGL ES 3 (GLSL), as plain bytecode or source for external tools, into
		/// <c>-fulumaShaderDumpDir &lt;dir&gt;</c>: <c>{Shader}_{pass}_{buffer type}{_clip}.{stage}.{dxbc|spv|glsl}</c>.
		/// </summary>
		public static void DumpBufferTypesFromCommandLine()
		{
			try
			{
				var arguments = Environment.GetCommandLineArgs();
				var index = Array.IndexOf(arguments, "-fulumaShaderDumpDir");
				var directory = index >= 0 && index + 1 < arguments.Length
					? arguments[index + 1]
					: throw new ArgumentException("-fulumaShaderDumpDir <dir> is required.");
				System.IO.Directory.CreateDirectory(directory);
				var targets = new[]
				{
					(ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64, "dxbc"),
					(ShaderCompilerPlatform.Vulkan, BuildTarget.Android, "spv"),
					(ShaderCompilerPlatform.GLES3x, BuildTarget.Android, "glsl")
				};

				foreach (var shaderName in new[] { "Hidden/Fuluma/Analytical/SpotLight", "Hidden/Fuluma/Analytical/PointLight" })
				{
					var subshader = ShaderUtil.GetShaderData(Shader.Find(shaderName)).GetSubshader(0);
					var shortName = shaderName.Substring(shaderName.LastIndexOf('/') + 1);
					for (var passIndex = 0; passIndex < subshader.PassCount; passIndex++)
					{
						var pass = subshader.GetPass(passIndex);
						foreach (var buffer in new[] { Buffers, "_FULUMA_CONSTANT_BUFFERS", "_FULUMA_CONSTANT_BUFFERS_LARGE" })
						foreach (var clip in new[] { null, "_FULUMA_CLIP_BOX_SINGLE", "_FULUMA_CLIP_BOX_PAIR", "_FULUMA_CLIP_BOX_UNION",
							         "_FULUMA_CLIP_BOX_EXCLUDE", "_FULUMA_CLIP_BOXES" })
						foreach (var (platform, target, extension) in targets)
						foreach (var stage in new[] { ShaderType.Vertex, ShaderType.Fragment })
						{
							var keywords = clip != null ? new[] { buffer, clip } : new[] { buffer };
							var info = pass.CompileVariant(stage, keywords, platform, target, forExternalTool: true);
							var name = $"{shortName}_{passIndex}_{buffer.Trim('_')}{(clip != null ? "_" + clip.Substring("_FULUMA_".Length) : "")}.{stage}.{extension}";
							if (info.Success && info.ShaderData is { Length: > 0 })
								System.IO.File.WriteAllBytes(System.IO.Path.Combine(directory, name), info.ShaderData);
							else if (info.Success == false)
								Debug.LogError($"[CompileTime] {name} failed: {string.Join(" | ", System.Linq.Enumerable.Select(info.Messages, m => m.message))}");
						}
					}
				}

				Debug.Log($"[CompileTime] buffer type dump written to {directory}");
				EditorApplication.Exit(0);
			}
			catch (Exception exception)
			{
				Debug.LogException(exception);
				EditorApplication.Exit(1);
			}
		}

		private static void Time(string shaderName, string[] own)
		{
			var shader = Shader.Find(shaderName) ?? throw new InvalidOperationException($"No shader {shaderName}.");
			var subshader = ShaderUtil.GetShaderData(shader).GetSubshader(0);
			for (var passIndex = 0; passIndex < subshader.PassCount; passIndex++)
			{
				var pass = subshader.GetPass(passIndex);
				Report(shaderName, pass, "base", new[] { Buffers });

				foreach (var keyword in Common)
				{
					// A buffer type replaces the structured one; everything else adds to it.
					Report(shaderName, pass, keyword, keyword.StartsWith("_FULUMA_CONSTANT_BUFFERS", StringComparison.Ordinal)
						? new[] { keyword }
						: new[] { Buffers, keyword });
				}

				foreach (var keyword in own)
					Report(shaderName, pass, keyword, new[] { Buffers, keyword });

				foreach (var keyword in ClipClasses)
					Report(shaderName, pass, keyword, new[] { Buffers, keyword });

				// The heaviest likely combination: general clip boxes through constant buffers.
				Report(shaderName, pass, "_FULUMA_CLIP_BOXES + _FULUMA_CONSTANT_BUFFERS",
					new[] { "_FULUMA_CONSTANT_BUFFERS", "_FULUMA_CLIP_BOXES" });
			}
		}

		private static void Report(string shaderName, ShaderData.Pass pass, string label, string[] keywords)
		{
			// Vulkan compiles the whole program (every stage) in the vertex call; the fragment call returns nothing. Only a
			// first compile counts: a repeat (or a variant a build compiled) comes from the shader cache, so the caller
			// changes the shared include first (a throwaway define) to give every variant a new cache key.
			var seconds = Compile(pass, ShaderType.Vertex, keywords, out var bytes, out var success);
			var again = Compile(pass, ShaderType.Vertex, keywords, out _, out _);
			Debug.Log($"[CompileTime] {shaderName.Substring(shaderName.LastIndexOf('/') + 1)} {pass.Name} {label}: " +
			          $"{seconds * 1000:F0} ms, {bytes / 1024f:F1} KB{(success ? "" : " FAILED")} (cached repeat {again * 1000:F0} ms)");
		}

		private static double Compile(ShaderData.Pass pass, ShaderType stage, string[] keywords, out int bytes, out bool success)
		{
			var watch = Stopwatch.StartNew();
			var info = pass.CompileVariant(stage, keywords, ShaderCompilerPlatform.Vulkan, BuildTarget.Android);
			watch.Stop();
			bytes = info.ShaderData?.Length ?? 0;
			success = info.Success;
			return watch.Elapsed.TotalSeconds;
		}
	}
}

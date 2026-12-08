using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// The light shaders' material values against their Properties blocks.
	/// </summary>
	public class ShaderPropertyDeclarationTests
	{
		private static readonly string[] LightShaders = { "Hidden/Fuluma/Analytical/SpotLight", "Hidden/Fuluma/Analytical/PointLight" };

		private static readonly Regex MaterialBlock = new(@"CBUFFER_START\(UnityPerMaterial\)(.*?)CBUFFER_END", RegexOptions.Singleline);
		private static readonly Regex MaterialConstant = new(@"^\s*(?:float|half|int|uint)\d?\s+(\w+)\s*;", RegexOptions.Multiline);
		private static readonly Regex TextureMacro = new(@"TEXTURE2D(?:_ARRAY)?\((\w+)\)");
		private static readonly Regex TextureObject = new(@"^\s*Texture2D(?:Array)?(?:<\w+>)?\s+(\w+)\s*;", RegexOptions.Multiline);

		/// <summary>
		/// The constants of the UnityPerMaterial constant buffer and the textures a light shader's input file
		/// (<c>*Input.hlsl</c> next to the shader) declares: the values the passes set on their materials.
		/// </summary>
		private static HashSet<string> MaterialValuesOf(Shader shader)
		{
			var assetPath = AssetDatabase.GetAssetPath(shader);
			var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(assetPath);
			var fullPath = package != null
				? Path.Combine(package.resolvedPath, assetPath.Substring(package.assetPath.Length + 1))
				: Path.GetFullPath(assetPath);

			var values = new HashSet<string>();
			foreach (var file in Directory.GetFiles(Path.GetDirectoryName(fullPath)!, "*Input.hlsl"))
			{
				var source = File.ReadAllText(file);
				foreach (Match block in MaterialBlock.Matches(source))
				foreach (Match constant in MaterialConstant.Matches(block.Groups[1].Value))
					values.Add(constant.Groups[1].Value);

				foreach (Match texture in TextureMacro.Matches(source))
					values.Add(texture.Groups[1].Value);

				foreach (Match texture in TextureObject.Matches(source))
					values.Add(texture.Groups[1].Value);
			}

			return values;
		}

		// The passes set these values on their materials once, when a setting changes, not for every camera. An asset
		// imported while the game runs resets every value of those materials that their shader doesn't declare in its
		// Properties block (Unity 6000.3): in 0.4.1 the point shader didn't declare its light model, colored table and
		// profile colors, and every point light drew black until the passes were rebuilt.
		[TestCaseSource(nameof(LightShaders))]
		public void MaterialValues_AreDeclaredInTheProperties(string shaderName)
		{
			var shader = Shader.Find(shaderName);
			Assert.IsNotNull(shader, shaderName);

			var values = MaterialValuesOf(shader);
			Assert.Greater(values.Count, 5, "The input file's material values were found.");

			var undeclared = values.Where(name => shader.FindPropertyIndex(name) < 0).OrderBy(name => name).ToArray();
			Assert.IsEmpty(undeclared, $"Read by {shaderName} but missing from its Properties block: {string.Join(", ", undeclared)}");
		}
	}
}

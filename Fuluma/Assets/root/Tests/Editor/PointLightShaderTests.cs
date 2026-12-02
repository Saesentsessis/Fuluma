using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// The point light shader (<c>Hidden/Fuluma/Analytical/PointLight</c>) before any render pass draws it: every variant
	/// compiles, and one light drawn straight into a float target through a command buffer matches a brute-force integral of
	/// the model (isotropic exactly, Henyey-Greenstein within its quadrature's error).
	/// </summary>
	public class PointLightShaderTests
	{
		private const string ShaderName = "Hidden/Fuluma/Analytical/PointLight";
		private const int Size = 64;
		private const float FieldOfView = 60f;
		private const float Near = 0.1f;
		private const float Far = 100f;

		[Test]
		public void Shader_CompilesEveryDepthSourceAndLightModel()
		{
			GpuRequirement.IgnoreWithoutGraphicsDevice();

			var shader = Shader.Find(ShaderName);
			Assert.IsNotNull(shader, $"{ShaderName} not found.");

			var material = new Material(shader);
			try
			{
				var depthSources = new[] { null, "_FULUMA_DEPTH_INPUT_ATTACHMENT", "_FULUMA_DEPTH_INPUT_ATTACHMENT_MSAA", "_DEPTH_LOW_RES", "_DEPTH_NONE" };
				var keywordSets = depthSources.Select(d => d == null ? Array.Empty<string>() : new[] { d }).ToList();

				// Every GPU buffer type, with and without the light model's keywords.
				foreach (var bufferType in new[] { "_FULUMA_STRUCTURED_BUFFERS", "_FULUMA_CONSTANT_BUFFERS", "_FULUMA_CONSTANT_BUFFERS_LARGE" })
				{
					keywordSets.Add(new[] { bufferType });
					keywordSets.Add(new[] { bufferType, "_FULUMA_NEAR_FADE", "_FULUMA_PHASE_HG", "_FULUMA_FALLOFF_UNITY", "_FULUMA_ONE_SAMPLE" });
					keywordSets.Add(new[] { bufferType, "_FULUMA_NEAR_FADE", "_FULUMA_PHASE_HG", "_FULUMA_LUT" });
				}

				// The chord lookup table, with every clip class (and without Henyey-Greenstein it is ignored).
				foreach (var clip in new[] { null, "_FULUMA_CLIP_BOX_SINGLE", "_FULUMA_CLIP_BOX_PAIR", "_FULUMA_CLIP_BOX_UNION", "_FULUMA_CLIP_BOX_EXCLUDE", "_FULUMA_CLIP_BOXES" })
				foreach (var unityFalloff in new[] { false, true })
				foreach (var pointLamp in new[] { false, true })
				{
					var keywords = new List<string> { "_FULUMA_PHASE_HG", "_FULUMA_LUT" };
					if (clip != null) keywords.Add(clip);
					if (unityFalloff) keywords.Add("_FULUMA_FALLOFF_UNITY");
					if (pointLamp) keywords.Add("_FULUMA_POINT_LAMP");
					keywordSets.Add(keywords.ToArray());
				}
				keywordSets.Add(new[] { "_FULUMA_LUT" });

				// Every light model and quality, with the default depth source and with the near fade.
				foreach (var hg in new[] { false, true })
				foreach (var unityFalloff in new[] { false, true })
				foreach (var pointLamp in new[] { false, true })
				foreach (var fast in new[] { false, true })
				{
					var keywords = new List<string> { "_FULUMA_NEAR_FADE" };
					if (hg) keywords.Add("_FULUMA_PHASE_HG");
					if (unityFalloff) keywords.Add("_FULUMA_FALLOFF_UNITY");
					if (pointLamp) keywords.Add("_FULUMA_POINT_LAMP");
					if (fast) keywords.Add("_FULUMA_ONE_SAMPLE");
					keywordSets.Add(keywords.ToArray());
				}

				foreach (var keywords in keywordSets)
				{
					material.shaderKeywords = keywords;
					for (var pass = 0; pass < material.passCount; pass++)
						ShaderUtil.CompilePass(material, pass, forceSync: true);
				}

				var errors = ShaderUtil.GetShaderMessages(shader)
					.Where(m => m.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error)
					.Select(m => $"{m.file}({m.line}): {m.message} {m.messageDetails}")
					.ToArray();

				Assert.IsEmpty(errors, string.Join("\n", errors));
				Assert.IsFalse(ShaderUtil.ShaderHasError(shader));
			}
			finally
			{
				Object.DestroyImmediate(material);
			}
		}

		/// <summary>
		/// The depth input attachment variants compile on every graphics API and read Fuluma's own input attachment (see
		/// <see cref="FulumaSpotLightRenderPassTests.Shader_DepthInputAttachmentVariants_CompileOnEveryApi"/>).
		/// </summary>
		[Test]
		public void Shader_DepthInputAttachmentVariants_CompileOnEveryApi()
		{
			GpuRequirement.IgnoreWithoutGraphicsDevice();

			var shader = Shader.Find(ShaderName);
			Assert.IsNotNull(shader, $"{ShaderName} not found.");
			FulumaSpotLightRenderPassTests.AssertDepthInputAttachmentVariantsCompile(shader);
		}

		/// <summary>
		/// A light of range 1 on the camera axis, seen from <paramref name="distance"/> (inside the light below 1), against
		/// the model integrated by brute force along every pixel's ray.
		/// </summary>
		[TestCase(3f, false, false, false, 0.003f, TestName = "Render_Isotropic_MatchesBruteForce(outside)")]
		[TestCase(0.5f, false, false, false, 0.003f, TestName = "Render_Isotropic_MatchesBruteForce(inside)")]
		[TestCase(3f, false, true, false, 0.003f, TestName = "Render_UnityFalloff_MatchesBruteForce")]
		[TestCase(3f, false, false, true, 0.003f, TestName = "Render_PointLamp_MatchesBruteForce")]
		[TestCase(3f, true, false, false, 0.04f, TestName = "Render_HenyeyGreenstein_MatchesBruteForce(outside)")]
		[TestCase(0.5f, true, false, false, 0.04f, TestName = "Render_HenyeyGreenstein_MatchesBruteForce(inside)")]
		public void Render_MatchesBruteForce(float distance, bool hg, bool unityFalloff, bool pointLamp, float tolerance)
		{
			GpuRequirement.IgnoreWithoutGraphicsDevice();

			var keywords = new List<string> { "_DEPTH_NONE" };
			if (hg) keywords.Add("_FULUMA_PHASE_HG");
			CompareWithBruteForce(distance, keywords, hg ? 0.3f : 0f, unityFalloff, pointLamp, null, tolerance);
		}

		/// <summary>
		/// The chord lookup table (Henyey-Greenstein with its table, g = 0 included) against the brute force: the isotropic
		/// cases within 0.3-0.5%, high anisotropy within what a 128 x 256 R16F table gives.
		/// </summary>
		[TestCase(3f, 0f, false, false, 0.005f, TestName = "Render_LookupTable_MatchesBruteForce(g 0, outside)")]
		[TestCase(0.5f, 0f, false, false, 0.005f, TestName = "Render_LookupTable_MatchesBruteForce(g 0, inside)")]
		[TestCase(3f, 0.3f, false, false, 0.01f, TestName = "Render_LookupTable_MatchesBruteForce(g 0.3, outside)")]
		[TestCase(0.5f, 0.3f, false, false, 0.01f, TestName = "Render_LookupTable_MatchesBruteForce(g 0.3, inside)")]
		[TestCase(3f, 0.6f, false, false, 0.02f, TestName = "Render_LookupTable_MatchesBruteForce(g 0.6, outside)")]
		[TestCase(0.5f, 0.6f, false, false, 0.02f, TestName = "Render_LookupTable_MatchesBruteForce(g 0.6, inside)")]
		[TestCase(3f, 0.8f, false, false, 0.04f, TestName = "Render_LookupTable_MatchesBruteForce(g 0.8, outside)")]
		[TestCase(0.5f, 0.8f, false, false, 0.04f, TestName = "Render_LookupTable_MatchesBruteForce(g 0.8, inside)")]
		[TestCase(3f, 0.9f, false, false, 0.08f, TestName = "Render_LookupTable_MatchesBruteForce(g 0.9, outside)")]
		[TestCase(3f, 0.6f, true, false, 0.02f, TestName = "Render_LookupTable_MatchesBruteForce(unity falloff)")]
		[TestCase(3f, 0.6f, false, true, 0.02f, TestName = "Render_LookupTable_MatchesBruteForce(point lamp)")]
		public void Render_LookupTable_MatchesBruteForce(float distance, float anisotropy, bool unityFalloff, bool pointLamp, float tolerance)
		{
			GpuRequirement.IgnoreWithoutGraphicsDevice();

			var table = PointLightChordTable.Create(ChordTableReference.Model(anisotropy, unityFalloff, pointLamp));
			try
			{
				CompareWithBruteForce(distance, new List<string> { "_DEPTH_NONE", "_FULUMA_PHASE_HG", "_FULUMA_LUT" }, anisotropy,
					unityFalloff, pointLamp, table, tolerance);
			}
			finally
			{
				Object.DestroyImmediate(table);
			}
		}

		/// <summary>
		/// The table against the 5-node quadrature at the same anisotropy: the table is the more accurate from g 0.8 (where
		/// the quadrature is ~20% off), and not worse than the quadrature's own error before that. The numbers go to the
		/// test log (docs/dev/LookupTextures.md).
		/// </summary>
		[TestCase(0.3f)]
		[TestCase(0.6f)]
		[TestCase(0.8f)]
		[TestCase(0.9f)]
		public void Render_LookupTable_VersusQuadrature(float anisotropy)
		{
			GpuRequirement.IgnoreWithoutGraphicsDevice();

			var table = PointLightChordTable.Create(ChordTableReference.Model(anisotropy));
			try
			{
				var quadrature = CompareWithBruteForce(0.5f, new List<string> { "_DEPTH_NONE", "_FULUMA_PHASE_HG" }, anisotropy, false, false,
					null, float.MaxValue);
				var lookup = CompareWithBruteForce(0.5f, new List<string> { "_DEPTH_NONE", "_FULUMA_PHASE_HG", "_FULUMA_LUT" }, anisotropy, false,
					false, table, float.MaxValue);
				TestContext.WriteLine($"g {anisotropy}, inside: quadrature worst {quadrature.worst:P2} mean {quadrature.mean:P2}; "
				                      + $"lookup worst {lookup.worst:P2} mean {lookup.mean:P2}");

				var outsideQuadrature = CompareWithBruteForce(3f, new List<string> { "_DEPTH_NONE", "_FULUMA_PHASE_HG" }, anisotropy, false, false,
					null, float.MaxValue);
				var outsideLookup = CompareWithBruteForce(3f, new List<string> { "_DEPTH_NONE", "_FULUMA_PHASE_HG", "_FULUMA_LUT" }, anisotropy,
					false, false, table, float.MaxValue);
				TestContext.WriteLine($"g {anisotropy}, outside: quadrature worst {outsideQuadrature.worst:P2} mean {outsideQuadrature.mean:P2}; "
				                      + $"lookup worst {outsideLookup.worst:P2} mean {outsideLookup.mean:P2}");

				if (anisotropy >= 0.8f)
				{
					Assert.Less(lookup.worst, quadrature.worst, "inside");
					Assert.Less(outsideLookup.worst, outsideQuadrature.worst, "outside");
				}
			}
			finally
			{
				Object.DestroyImmediate(table);
			}
		}

		/// <summary>
		/// One light of range 1 on the camera axis, seen from <paramref name="distance"/>, rendered with <paramref name="keywords"/>
		/// and compared with the brute force: the worst relative error where the glow is at least 1% of the brightest pixel's
		/// (fainter pixels within 1% of that brightest value), and the mean one.
		/// </summary>
		private static (double worst, double mean) CompareWithBruteForce(float distance, List<string> keywords, float anisotropy,
			bool unityFalloff, bool pointLamp, Texture table, float tolerance)
		{
			keywords = new List<string>(keywords);
			if (unityFalloff) keywords.Add("_FULUMA_FALLOFF_UNITY");
			if (pointLamp) keywords.Add("_FULUMA_POINT_LAMP");

			var pixels = Render(distance, keywords.ToArray(), anisotropy, table);
			var tan = math.tan(math.radians(FieldOfView * 0.5f));
			var hg = keywords.Contains("_FULUMA_PHASE_HG");

			// The pixel center's ray (the image is radially symmetric, so a flipped target reads the same), every pixel in one
			// batch (BruteForceGlow's Burst jobs).
			var origins = new double3[Size * Size];
			var directions = new double3[Size * Size];
			for (var y = 0; y < Size; y++)
			for (var x = 0; x < Size; x++)
			{
				var ndc = new float2((x + 0.5f) / Size * 2f - 1f, (y + 0.5f) / Size * 2f - 1f);
				origins[y * Size + x] = new double3(0.0, 0.0, -distance);
				directions[y * Size + x] = math.normalize(new double3(ndc.x * tan, ndc.y * tan, 1.0));
			}

			var expectedValues = BruteForceGlow.PointRelative(origins, directions, 1.0, hg ? anisotropy : 0.0, unityFalloff, pointLamp);

			// As in the model study: relative errors only where the glow is at least 1% of the brightest pixel's (at the
			// silhouette it falls to 0); fainter pixels within 1% of that brightest value.
			var brightest = expectedValues.Max();
			var compared = 0;
			var worst = 0.0;
			var sum = 0.0;
			var worstPixel = "";

			for (var y = 0; y < Size; y++)
			for (var x = 0; x < Size; x++)
			{
				var expected = expectedValues[y * Size + x];
				var actual = (double)pixels[y * Size + x].r;

				if (expected < 0.01 * brightest)
				{
					// A plain comparison per pixel; the message is formatted only on a failure.
					if (math.abs(actual - expected) >= 0.01 * brightest)
						Assert.Fail($"Pixel ({x}, {y}): {actual:G5} vs {expected:G5}, more than 1% of the brightest pixel apart.");

					continue;
				}

				compared++;
				var error = math.abs(actual / expected - 1.0);
				sum += error;
				if (error > worst)
				{
					worst = error;
					worstPixel = $"({x}, {y}): {actual:G5} vs {expected:G5}";
				}
			}

			TestContext.WriteLine($"{compared} pixels compared, worst relative error {worst:P3} (mean {sum / math.max(compared, 1):P3}) at {worstPixel}");
			Assert.Greater(compared, 50, "The light should cover many pixels.");
			Assert.Less(worst, tolerance, $"Worst pixel {worstPixel}");
			return (worst, sum / compared);
		}

		/// <summary>
		/// Draws one light (origin, range 1, white, intensity 1) with the inside pass (back faces, no depth test: correct from
		/// anywhere) into a float target, seen from (0, 0, -distance) along +z.
		/// </summary>
		private static Color[] Render(float distance, string[] keywords, float anisotropy, Texture table = null)
		{
			var shader = Shader.Find(ShaderName);
			Assert.IsNotNull(shader);

			var lods = PointLightProxyMeshBuilder.CreateLods((PointLightProxyArrayDescriptor)null);
			var material = new Material(shader) { shaderKeywords = keywords };
			material.SetFloat("_Intensity", 1f);
			// The shader samples a table array: one slice holding the given table.
			Texture2DArray tableArray = null;
			if (table is Texture2D table2D)
			{
				tableArray = PointLightChordTable.CreateTextureArray(table2D.height, 1);
				tableArray.SetPixelData(table2D.GetPixelData<Unity.Mathematics.half2>(0), 0, 0);
				tableArray.Apply(false, false);
				material.SetTexture("_FulumaPointChordTable", tableArray);
				material.SetVector("_FulumaPointChordScale", PointLightChordTable.ShaderScale(table2D.height));
				material.SetFloat("_FulumaPointChordSlices", 1f);

			}
			material.SetVector("_FulumaPhase", new Vector4(1f - anisotropy * anisotropy, 1f + anisotropy * anisotropy, 2f * anisotropy, 0f));

			var transforms = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, PackedPointTransformData.Size);
			var lights = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, PackedPointLightData.Size);
			var visible = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, sizeof(uint));
			var target = new RenderTexture(Size, Size, 0, RenderTextureFormat.ARGBFloat) { name = "Fuluma Point Light Test" };
			var readback = new Texture2D(Size, Size, TextureFormat.RGBAFloat, false);

			try
			{
				transforms.SetData(new[] { new PackedPointTransformData { Position = float3.zero, Range = 1f } });
				lights.SetData(new[] { new PointLightData { Color = new Color32(255, 255, 255, 255), Intensity = 1f, Range = 1f }.Pack() });
				visible.SetData(new[] { 0u });

				var properties = new MaterialPropertyBlock();
				properties.SetBuffer("_FulumaPointTransforms", transforms);
				properties.SetBuffer("_FulumaPointLights", lights);
				properties.SetBuffer("_FulumaVisiblePointLights", visible);
				properties.SetInteger("_FulumaVisibleOffset", 0);

				var cameraPosition = new Vector3(0f, 0f, -distance);
				var view = Matrix4x4.TRS(cameraPosition, Quaternion.identity, Vector3.one).inverse;
				view.SetRow(2, -view.GetRow(2)); // Unity's view space looks down -z
				var projection = Matrix4x4.Perspective(FieldOfView, 1f, Near, Far);

				using var commands = new CommandBuffer { name = "Fuluma Point Light Test" };
				commands.SetRenderTarget(target);
				commands.ClearRenderTarget(false, true, Color.clear);
				commands.SetViewProjectionMatrices(view, projection);
				commands.SetGlobalVector("_WorldSpaceCameraPos", cameraPosition);
				commands.SetGlobalVector("_ProjectionParams", new Vector4(1f, Near, Far, 1f / Far));
				commands.SetGlobalVector("unity_OrthoParams", Vector4.zero);
				commands.DrawMeshInstancedProcedural(lods.Mesh, 0, material, 0, 1, properties);
				Graphics.ExecuteCommandBuffer(commands);

				var previous = RenderTexture.active;
				RenderTexture.active = target;
				readback.ReadPixels(new Rect(0, 0, Size, Size), 0, 0);
				readback.Apply();
				RenderTexture.active = previous;

				return readback.GetPixels();
			}
			finally
			{
				transforms.Release();
				lights.Release();
				visible.Release();
				target.Release();
				Object.DestroyImmediate(target);
				Object.DestroyImmediate(readback);
				Object.DestroyImmediate(tableArray);
				Object.DestroyImmediate(material);
				Object.DestroyImmediate(lods.Mesh);
			}
		}
	}
}

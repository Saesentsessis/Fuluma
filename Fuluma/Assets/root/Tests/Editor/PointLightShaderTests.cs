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
	/// compiles, and one light drawn straight into a float target through a command buffer, with a chord table baked for its
	/// model, matches a brute-force integral of the model.
	/// </summary>
	public class PointLightShaderTests
	{
		private const string ShaderName = "Hidden/Fuluma/Analytical/PointLight";
		private const int Size = 64;
		private const float FieldOfView = 60f;
		private const float Near = 0.1f;
		private const float Far = 100f;

		/// <summary>
		/// One light of range 1 on the camera axis, seen from <paramref name="distance"/>, rendered with <paramref name="keywords"/>
		/// and the light model's material values
		/// and compared with the brute force: the worst relative error where the glow is at least 1% of the brightest pixel's
		/// (fainter pixels within 1% of that brightest value), and the mean one.
		/// </summary>
		private static (double worst, double mean) CompareWithBruteForce(float distance, List<string> keywords, float anisotropy,
			bool unityFalloff, bool pointLamp, Texture2D table, float tolerance)
		{
			var pixels = Render(distance, keywords.ToArray(), PointLightChordTable.ShaderModel(unityFalloff, pointLamp), table);
			var tan = math.tan(math.radians(FieldOfView * 0.5f));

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

			var expectedValues = BruteForceGlow.PointRelative(origins, directions, 1.0, anisotropy, unityFalloff, pointLamp);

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
		/// anywhere) into a float target, seen from (0, 0, -distance) along +z, through <paramref name="table"/> (one slice).
		/// </summary>
		private static Color[] Render(float distance, string[] keywords, Vector4 model, Texture2D table)
		{
			var shader = Shader.Find(ShaderName);
			Assert.IsNotNull(shader);

			var lods = PointLightProxyMeshBuilder.CreateLods((PointLightProxyArrayDescriptor)null);
			var material = new Material(shader) { shaderKeywords = keywords };
			material.SetFloat("_Intensity", 1f);
			material.SetVector("_FulumaPointLightModel", model);
			// The shader samples a table array: one slice holding the given table.
			var tableArray = PointLightChordTable.CreateTextureArray(table.height, 1);
			tableArray.SetPixelData(table.GetPixelData<Unity.Mathematics.half2>(0), 0, 0);
			tableArray.Apply(false, false);
			material.SetTexture("_FulumaPointChordTable", tableArray);
			material.SetVector("_FulumaPointChordScale", PointLightChordTable.ShaderScale(table.height));
			// One profile, slice 0: the remap the pass would upload.
			var remap = new Texture2D(1, 1, UnityEngine.Experimental.Rendering.GraphicsFormat.R16_SFloat,
				UnityEngine.Experimental.Rendering.TextureCreationFlags.None) { filterMode = FilterMode.Point };
			remap.SetPixelData(new[] { new Unity.Mathematics.half(0) }, 0);
			remap.Apply(false, false);
			material.SetTexture("_FulumaPointProfileSlices", remap);
			material.SetFloat("_FulumaPointProfileCount", 1f);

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
				Object.DestroyImmediate(remap);
				Object.DestroyImmediate(material);
				Object.DestroyImmediate(lods.Mesh);
			}
		}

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

				// Every GPU buffer type.
				foreach (var bufferType in new[] { "_FULUMA_STRUCTURED_BUFFERS", "_FULUMA_CONSTANT_BUFFERS", "_FULUMA_CONSTANT_BUFFERS_LARGE" })
					keywordSets.Add(new[] { bufferType });

				// Every clip class (the light model is material values).
				foreach (var clip in new[] { "_FULUMA_CLIP_BOX_SINGLE", "_FULUMA_CLIP_BOX_PAIR", "_FULUMA_CLIP_BOX_UNION", "_FULUMA_CLIP_BOX_EXCLUDE", "_FULUMA_CLIP_BOXES" })
					keywordSets.Add(new[] { clip });

				// The closed form (Point Light Lookup Table off): isotropic, Henyey-Greenstein Accurate and Fast, every clip
				// class and buffer type.
				const string closedForm = "_FULUMA_POINT_CLOSED_FORM";
				keywordSets.Add(new[] { closedForm });
				keywordSets.Add(new[] { closedForm, "_FULUMA_PHASE_HG" });
				keywordSets.Add(new[] { closedForm, "_FULUMA_PHASE_HG", "_FULUMA_ONE_SAMPLE" });
				foreach (var clip in new[] { "_FULUMA_CLIP_BOX_SINGLE", "_FULUMA_CLIP_BOX_PAIR", "_FULUMA_CLIP_BOX_UNION", "_FULUMA_CLIP_BOX_EXCLUDE", "_FULUMA_CLIP_BOXES" })
				{
					keywordSets.Add(new[] { closedForm, clip });
					keywordSets.Add(new[] { closedForm, "_FULUMA_PHASE_HG", "_FULUMA_ONE_SAMPLE", clip });
				}

				foreach (var bufferType in new[] { "_FULUMA_CONSTANT_BUFFERS", "_FULUMA_CONSTANT_BUFFERS_LARGE" })
					keywordSets.Add(new[] { closedForm, "_FULUMA_PHASE_HG", bufferType, "_FULUMA_CLIP_BOXES" });

				// Combinations the pass never draws with (stripping drops them) still compile: the closed form with the
				// table's keywords, the table with the closed form's.
				keywordSets.Add(new[] { closedForm, "_FULUMA_2COLOR_GRADIENT_PROFILE", "_FULUMA_ACCURATE_CHORD_COLUMNS", "_FULUMA_CLIP_BOX_PAIR" });
				keywordSets.Add(new[] { "_FULUMA_PHASE_HG", "_FULUMA_ONE_SAMPLE", "_FULUMA_2COLOR_GRADIENT_PROFILE" });
				keywordSets.Add(new[] { "_FULUMA_ONE_SAMPLE", closedForm });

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
		/// A light of range 1 on the camera axis, seen from <paramref name="distance"/> (inside the light below 1), drawn
		/// through a chord table baked for its model, against the model integrated by brute force along every pixel's ray:
		/// the isotropic cases within 0.3-0.5%, high anisotropy within what a 128 x 256 two-channel half table gives.
		/// </summary>
		[TestCase(3f, 0f, false, false, 0.005f, TestName = "Render_LookupTable_MatchesBruteForce(g 0, outside)")]
		[TestCase(0.5f, 0f, false, false, 0.005f, TestName = "Render_LookupTable_MatchesBruteForce(g 0, inside)")]
		[TestCase(3f, 0f, true, false, 0.005f, TestName = "Render_LookupTable_MatchesBruteForce(g 0, unity falloff)")]
		[TestCase(3f, 0f, false, true, 0.005f, TestName = "Render_LookupTable_MatchesBruteForce(g 0, point lamp)")]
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
			// Draws and compares the glow: like every render test, not on Mesa's llvmpipe (CI's GPU-less Linux runners).
			GpuRequirement.IgnoreUnlessFakeLightsDraw();

			var table = PointLightChordTable.Create(ChordTableReference.Model(anisotropy, unityFalloff, pointLamp));
			try
			{
				CompareWithBruteForce(distance, new List<string> { "_DEPTH_NONE" }, anisotropy, unityFalloff, pointLamp, table, tolerance);
			}
			finally
			{
				Object.DestroyImmediate(table);
			}
		}
	}
}

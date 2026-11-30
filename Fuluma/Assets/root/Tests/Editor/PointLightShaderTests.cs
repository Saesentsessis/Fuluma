using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Saesentsessis.Fuluma.Data;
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
				var depthSources = new[] { null, "_DEPTH_AS_INPUT_ATTACHMENT", "_DEPTH_AS_INPUT_ATTACHMENT_MSAA", "_DEPTH_LOW_RES", "_DEPTH_NONE" };
				var keywordSets = depthSources.Select(d => d == null ? Array.Empty<string>() : new[] { d }).ToList();

				// Every GPU buffer type, with and without the light model's keywords.
				foreach (var bufferType in new[] { "_FULUMA_STRUCTURED_BUFFERS", "_FULUMA_CONSTANT_BUFFERS", "_FULUMA_CONSTANT_BUFFERS_LARGE" })
				{
					keywordSets.Add(new[] { bufferType });
					keywordSets.Add(new[] { bufferType, "_FULUMA_NEAR_FADE", "_FULUMA_PHASE_HG", "_FULUMA_FALLOFF_UNITY", "_FULUMA_ONE_SAMPLE" });
				}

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

			const float anisotropy = 0.3f;
			var keywords = new List<string> { "_DEPTH_NONE" };
			if (hg) keywords.Add("_FULUMA_PHASE_HG");
			if (unityFalloff) keywords.Add("_FULUMA_FALLOFF_UNITY");
			if (pointLamp) keywords.Add("_FULUMA_POINT_LAMP");

			var pixels = Render(distance, keywords.ToArray(), anisotropy);
			var tan = math.tan(math.radians(FieldOfView * 0.5f));

			// The pixel center's ray (the image is radially symmetric, so a flipped target reads the same).
			var expectedValues = new double[Size * Size];
			for (var y = 0; y < Size; y++)
			for (var x = 0; x < Size; x++)
			{
				var ndc = new float2((x + 0.5f) / Size * 2f - 1f, (y + 0.5f) / Size * 2f - 1f);
				var direction = math.normalize(new double3(ndc.x * tan, ndc.y * tan, 1.0));
				expectedValues[y * Size + x] = BruteForce(new double3(0.0, 0.0, -distance), direction, hg ? anisotropy : 0.0,
					unityFalloff, pointLamp);
			}

			// As in the model study: relative errors only where the glow is at least 1% of the brightest pixel's (at the
			// silhouette it falls to 0); fainter pixels within 1% of that brightest value.
			var brightest = expectedValues.Max();
			var compared = 0;
			var worst = 0.0;
			var worstPixel = "";

			for (var y = 0; y < Size; y++)
			for (var x = 0; x < Size; x++)
			{
				var expected = expectedValues[y * Size + x];
				var actual = (double)pixels[y * Size + x].r;

				if (expected < 0.01 * brightest)
				{
					Assert.Less(math.abs(actual - expected), 0.01 * brightest, $"Pixel ({x}, {y}): {actual:G5} vs {expected:G5}");
					continue;
				}

				compared++;
				var error = math.abs(actual / expected - 1.0);
				if (error > worst)
				{
					worst = error;
					worstPixel = $"({x}, {y}): {actual:G5} vs {expected:G5}";
				}
			}

			TestContext.WriteLine($"{compared} pixels compared, worst relative error {worst:P3} at {worstPixel}");
			Assert.Greater(compared, 100, "The light should cover many pixels.");
			Assert.Less(worst, tolerance, $"Worst pixel {worstPixel}");
		}

		/// <summary>
		/// The glow along a ray by brute force (midpoint rule in s, 20000 steps over the chord): the shader's model with the
		/// light at the origin, range 1, white, intensity 1.
		/// </summary>
		private static double BruteForce(double3 origin, double3 direction, double g, bool unityFalloff, bool pointLamp)
		{
			var tClosest = -math.dot(origin, direction);
			var closest = origin + direction * tClosest;
			var h2 = math.dot(closest, closest);
			if (h2 >= 1.0)
				return 0.0;

			var half = math.sqrt(1.0 - h2);
			var near = math.max(tClosest - half, 0.0);
			var far = tClosest + half;
			if (far <= near)
				return 0.0;

			// The lamp size pads h (FULUMA_SOURCE_RADIUS), or keeps it above FULUMA_POINT_LAMP_MIN_H for a point lamp.
			var paddedH2 = pointLamp ? math.max(h2, 1e-8) : h2 + 0.02 * 0.02;

			const int steps = 20000;
			var ds = (far - near) / steps;
			var sum = 0.0;
			for (var i = 0; i < steps; i++)
			{
				var s = near + (i + 0.5) * ds - tClosest;
				var d2 = h2 + s * s;
				var window = unityFalloff ? math.saturate(1.0 - d2 * d2) : math.saturate(1.0 - d2);
				var phase = 1.0;
				if (g > 0.0)
				{
					var cos = -s / math.sqrt(math.max(d2, 1e-24));
					phase = (1.0 - g * g) / math.pow(1.0 + g * g - 2.0 * g * cos, 1.5);
				}

				sum += window * window * phase / (paddedH2 + s * s) * ds;
			}

			return unityFalloff ? sum : sum / (4.0 * math.PI_DBL);
		}

		/// <summary>
		/// Draws one light (origin, range 1, white, intensity 1) with the inside pass (back faces, no depth test: correct from
		/// anywhere) into a float target, seen from (0, 0, -distance) along +z.
		/// </summary>
		private static Color[] Render(float distance, string[] keywords, float anisotropy)
		{
			var shader = Shader.Find(ShaderName);
			Assert.IsNotNull(shader);

			var lods = PointLightProxyMeshBuilder.CreateLods((PointLightProxyArrayDescriptor)null);
			var material = new Material(shader) { shaderKeywords = keywords };
			material.SetFloat("_Intensity", 1f);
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
				Object.DestroyImmediate(material);
				Object.DestroyImmediate(lods.Mesh);
			}
		}
	}
}

using System.Linq;
using NUnit.Framework;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Saesentsessis.Rendering.Capabilities;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// The GPU bakes of the chord table (compute shader, and the full-screen triangle fallback) against the CPU bake. Costs:
	/// <see cref="PointLightChordTableBenchmarks"/>.
	/// </summary>
	public class PointLightChordTableGpuBakeTests
	{

		private ComputeShader _compute;
		private Material _material;

		[SetUp]
		public void SetUp()
		{
			GpuRequirement.IgnoreWithoutGraphicsDevice();
			(_compute, _material) = LoadBakeShaders();
		}

		[TearDown]
		public void TearDown()
		{
			if (_material != null)
				Object.DestroyImmediate(_material);
		}

		/// <summary>
		/// The two GPU bake shaders, found as the feature finds them; the material is the caller's to destroy.
		/// </summary>
		internal static (ComputeShader compute, Material raster) LoadBakeShaders()
		{
			var guids = AssetDatabase.FindAssets(PointLightChordTableGpuBaker.ComputeShaderName + " t:ComputeShader");
			Assert.IsNotEmpty(guids, PointLightChordTableGpuBaker.ComputeShaderName);
			var compute = AssetDatabase.LoadAssetAtPath<ComputeShader>(AssetDatabase.GUIDToAssetPath(guids[0]));

			var shader = Shader.Find(PointLightChordTableGpuBaker.ShaderName);
			Assert.IsNotNull(shader, PointLightChordTableGpuBaker.ShaderName);
			return (compute, new Material(shader) { hideFlags = HideFlags.HideAndDontSave });
		}

		/// <summary>
		/// The triangle path's intermediate: one float segment integral per texel of the table.
		/// </summary>
		internal static RenderTexture CreateSegments(RenderTexture table)
		{
			var segments = new RenderTexture(table.width, table.height, 0, GraphicsFormat.R32_SFloat) { hideFlags = HideFlags.HideAndDontSave };
			segments.Create();
			return segments;
		}

		private static float[] ReadBack(RenderTexture texture)
		{
			var request = AsyncGPUReadback.Request(texture, 0);
			request.WaitForCompletion();
			Assert.IsFalse(request.hasError);
			if (texture.graphicsFormat == GraphicsFormat.R16_SFloat)
				return request.GetData<half>().ToArray().Select(v => (float)v).ToArray();

			return request.GetData<float>().ToArray();
		}

		private RenderTexture BakeWithCompute(int rows, float g, bool unity, bool lamp)
		{
			var target = PointLightChordTableGpuBaker.CreateTable(rows, randomWrite: true);
			using var commands = new CommandBuffer();
			PointLightChordTableGpuBaker.BakeCompute(commands, _compute, target, ChordTableReference.Model(g, unity, lamp));
			Graphics.ExecuteCommandBuffer(commands);
			return target;
		}

		private RenderTexture BakeWithTriangle(int rows, float g, bool unity, bool lamp)
		{
			var target = PointLightChordTableGpuBaker.CreateTable(rows, randomWrite: false);
			var segments = CreateSegments(target);
			using var commands = new CommandBuffer();
			PointLightChordTableGpuBaker.BakeTriangle(commands, _material, new MaterialPropertyBlock(), segments, target, ChordTableReference.Model(g, unity, lamp));
			Graphics.ExecuteCommandBuffer(commands);
			Object.DestroyImmediate(segments);
			return target;
		}

		/// <summary>
		/// Largest difference to the CPU table, in percent of the table's largest value (rows near h = range have totals of
		/// 1e-6, in half's denormals: relative to their own total the comparison means nothing).
		/// </summary>
		private static double MaxDifferencePercent(float[] gpu, int rows, float g, bool unity, bool lamp)
		{
			var columns = PointLightChordTable.ColumnsFor(rows);
			var cpu = PointLightChordTable.BakeData(rows, columns, ChordTableReference.Model(g, unity, lamp), Allocator.TempJob);
			try
			{
				var peak = 0.0;
				for (var row = 0; row < rows; row++)
					peak = math.max(peak, (double)(float)cpu[row * columns + columns - 1]);

				var worst = 0.0;
				for (var row = 0; row < rows; row++)
				for (var column = 0; column < columns; column++)
					worst = math.max(worst, math.abs(gpu[row * columns + column] - (double)(float)cpu[row * columns + column]) / peak);

				return worst * 100.0;
			}
			finally
			{
				cpu.Dispose();
			}
		}

		[TestCase(128, 0.6f, false, false)]
		[TestCase(128, 0.9f, false, false)]
		[TestCase(128, 0.6f, true, true)]
		[TestCase(64, 0.8f, false, false)]
		[TestCase(50, 0.8f, false, false)]
		[TestCase(8, 0.3f, false, false)]
		[TestCase(512, 0.8f, false, false)]
		public void Compute_MatchesTheCpuBake(int rows, float g, bool unity, bool lamp)
		{
			if (GpuCapabilities.Current.SupportsComputeShaders == false || PointLightChordTableGpuBaker.KernelSupported(_compute) == false)
				Assert.Ignore("No compute shaders.");

			var target = BakeWithCompute(rows, g, unity, lamp);
			try
			{
				var difference = MaxDifferencePercent(ReadBack(target), rows, g, unity, lamp);
				TestContext.WriteLine($"compute {rows} x {2 * rows} g {g} unity {unity} lamp {lamp}: max difference {difference:F4}% of the table peak");
				Assert.Less(difference, 0.2);
			}
			finally
			{
				Object.DestroyImmediate(target);
			}
		}

		[TestCase(128, 0.6f, false, false)]
		[TestCase(128, 0.9f, false, false)]
		[TestCase(128, 0.6f, true, true)]
		[TestCase(64, 0.8f, false, false)]
		[TestCase(50, 0.8f, false, false)]
		[TestCase(512, 0.8f, false, false)]
		public void Triangle_MatchesTheCpuBake(int rows, float g, bool unity, bool lamp)
		{
			var target = BakeWithTriangle(rows, g, unity, lamp);
			try
			{
				var difference = MaxDifferencePercent(ReadBack(target), rows, g, unity, lamp);
				TestContext.WriteLine($"triangle {rows} x {2 * rows} g {g} unity {unity} lamp {lamp}: max difference {difference:F4}% of the table peak");
				Assert.Less(difference, 0.2);
			}
			finally
			{
				Object.DestroyImmediate(target);
			}
		}
	}
}

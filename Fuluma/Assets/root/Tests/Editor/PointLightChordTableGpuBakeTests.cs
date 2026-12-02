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
		private Texture2D _curves;

		[SetUp]
		public void SetUp()
		{
			GpuRequirement.IgnoreWithoutGraphicsDevice();
			(_compute, _material) = LoadBakeShaders();
			_curves = CreateCurves(1);
		}

		[TearDown]
		public void TearDown()
		{
			if (_material != null)
				Object.DestroyImmediate(_material);

			if (_curves != null)
				Object.DestroyImmediate(_curves);
		}

		/// <summary>
		/// A radial profile texture as the holder makes it (<see cref="LightProfile.CurveSamples"/> wide, one row per slice),
		/// every row the range-scaled window; the caller destroys it.
		/// </summary>
		internal static Texture2D CreateCurves(int slices)
		{
			var curves = new Texture2D(LightProfile.CurveSamples, slices, TextureFormat.RFloat, false, true) { hideFlags = HideFlags.HideAndDontSave };
			var pixels = curves.GetPixelData<float>(0);
			for (var i = 0; i < pixels.Length; i++)
			{
				var x = (float)(i % LightProfile.CurveSamples) / (LightProfile.CurveSamples - 1);
				pixels[i] = (1f - x * x) * (1f - x * x);
			}

			curves.Apply(false, false);
			return curves;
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

		/// <summary>
		/// One slice of a table array (or a plain texture: slice 0): a table's two channels per texel, interleaved (R from
		/// -90 degrees, G from +90).
		/// </summary>
		internal static float[] ReadBack(Texture texture, int slice = 0)
		{
			var request = AsyncGPUReadback.Request(texture, 0, 0, texture.width, 0, texture.height, slice, 1);
			request.WaitForCompletion();
			Assert.IsFalse(request.hasError);
			if (texture.graphicsFormat == GraphicsFormat.R16G16_SFloat)
				return request.GetData<half2>().ToArray().SelectMany(v => new[] { (float)v.x, (float)v.y }).ToArray();

			return request.GetData<float>().ToArray();
		}

		private RenderTexture BakeWithCompute(int rows, float g, bool unity, bool lamp)
		{
			var target = PointLightChordTableGpuBaker.CreateTable(rows, 1, randomWrite: true);
			using var commands = new CommandBuffer();
			PointLightChordTableGpuBaker.BakeCompute(commands, _compute, target, 0, ChordTableReference.Model(g, unity, lamp), _curves, false);
			Graphics.ExecuteCommandBuffer(commands);
			return target;
		}

		private RenderTexture BakeWithTriangle(int rows, float g, bool unity, bool lamp)
		{
			var target = PointLightChordTableGpuBaker.CreateTable(rows, 1, randomWrite: false);
			var segments = CreateSegments(target);
			using var commands = new CommandBuffer();
			PointLightChordTableGpuBaker.BakeTriangle(commands, _material, new MaterialPropertyBlock(), segments, target, 0,
				ChordTableReference.Model(g, unity, lamp), _curves, false);
			Graphics.ExecuteCommandBuffer(commands);
			Object.DestroyImmediate(segments);
			return target;
		}

		/// <summary>
		/// Largest difference to the CPU table, both channels, in percent of the table's largest value (rows near h = range
		/// have totals of 1e-6, in half's denormals: relative to their own total the comparison means nothing).
		/// </summary>
		private static double MaxDifferencePercent(float[] gpu, int rows, float g, bool unity, bool lamp)
		{
			var columns = PointLightChordTable.ColumnsFor(rows);
			var cpu = PointLightChordTable.BakeData(rows, columns, ChordTableReference.Model(g, unity, lamp), Allocator.TempJob);
			try
			{
				var peak = 0.0;
				for (var row = 0; row < rows; row++)
					peak = math.max(peak, (double)(float)cpu[row * columns + columns - 1].x);

				var worst = 0.0;
				for (var texel = 0; texel < rows * columns; texel++)
				{
					var expected = (float2)cpu[texel];
					worst = math.max(worst, math.abs(gpu[2 * texel] - (double)expected.x) / peak);
					worst = math.max(worst, math.abs(gpu[2 * texel + 1] - (double)expected.y) / peak);
				}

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

		/// <summary>
		/// The CPU bake as the pass uses it (<see cref="PointLightChordTableHolder"/>): where the device copies texture arrays
		/// on the GPU the table keeps no CPU copy (each slice goes through a staging array), and every slice holds exactly
		/// what the jobs baked, in its own slice. Guards the copy landing in the wrong slice, or the CPU copy coming back.
		/// </summary>
		[Test]
		public void CpuBake_UploadsEverySliceExactly_WithoutACpuCopyWhereTheGpuCopies()
		{
			const int rows = 64;
			var slices = new[]
			{
				new PointLightChordSlice(ChordTableReference.Model(0.3f), null),
				new PointLightChordSlice(ChordTableReference.Model(0.8f, true), null),
				new PointLightChordSlice(ChordTableReference.Model(0f, false, true), null)
			};

			using var holder = new PointLightChordTableHolder(null, null);
			holder.Update(rows, slices, LookupTableBaking.CPU);
			holder.BeforeCamera();

			var table = (Texture2DArray)holder.Table;
			TestContext.WriteLine($"copy texture support {SystemInfo.copyTextureSupport}, table readable {table.isReadable}");
			Assert.AreEqual(LookupTableBaking.CPU, holder.Baking);
			Assert.AreEqual(PointLightChordTableHolder.CopiesSlicesOnGpu == false, table.isReadable, "A CPU copy only without GPU copies.");

			var columns = PointLightChordTable.ColumnsFor(rows);
			for (var slice = 0; slice < slices.Length; slice++)
			{
				var gpu = ReadBack(table, slice);
				var cpu = PointLightChordTable.BakeData(rows, columns, slices[slice].Model, Allocator.TempJob);
				try
				{
					for (var texel = 0; texel < rows * columns; texel++)
					{
						var expected = (float2)cpu[texel];
						// A plain comparison per texel; the message is formatted only on a failure.
						if (gpu[2 * texel] != expected.x || gpu[2 * texel + 1] != expected.y)
							Assert.Fail($"Slice {slice}, texel {texel}: ({gpu[2 * texel]}, {gpu[2 * texel + 1]}) vs ({expected.x}, {expected.y}).");
					}
				}
				finally
				{
					cpu.Dispose();
				}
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

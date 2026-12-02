#if UNITY_6000_0_OR_NEWER
#define FULUMA_RENDER_GRAPH
#endif

using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
#if FULUMA_RENDER_GRAPH
using UnityEngine.Rendering.RenderGraphModule;
#endif
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// Records the GPU bakes of the point light chord table (<see cref="PointLightChordTable"/>) into the frame's command
	/// buffers, straight into the render texture the light shader samples: a compute shader (one thread group per row, a
	/// prefix sum over the columns), or two draws of a full-screen triangle (column segments into a float target, then
	/// their row sums) for devices without compute. <see cref="PointLightChordTableHolder"/> picks the path; the point
	/// light pass records it before its draws (render graph passes, or the Compatibility path's camera setup). Costs in
	/// docs/dev/LookupTextures.md.
	/// </summary>
#if UNITY_6000_5_OR_NEWER
	// Immutable: shader property IDs and names.
	[NoAutoStaticsCleanup]
#endif
	internal static class PointLightChordTableGpuBaker
	{
		/// <summary>
		/// The full-screen triangle bake shader.
		/// </summary>
		public const string ShaderName = "Hidden/Fuluma/PointChordTableBake";

		/// <summary>
		/// The compute bake shader's asset name (compute shaders have no shader name to find them by).
		/// </summary>
		public const string ComputeShaderName = "FulumaPointChordTableBake";

		/// <summary>
		/// Columns the compute kernel handles (256 threads, 4 columns each: FULUMA_BAKE_MAX_PER_THREAD).
		/// </summary>
		public const int MaxComputeColumns = 1024;

		/// <summary>
		/// Format of the raster path's intermediate (one segment integral per texel; float so the row sums keep their
		/// precision).
		/// </summary>
		public const GraphicsFormat SegmentsFormat = GraphicsFormat.R32_SFloat;

		private const string KernelName = "Bake";
		private const int SegmentsPass = 0;
		private const int CumulativePass = 1;

		private static readonly int ModelId = Shader.PropertyToID("_FulumaBakeModel");
		private static readonly int SizeId = Shader.PropertyToID("_FulumaBakeSize");
		private static readonly int OutputId = Shader.PropertyToID("_FulumaBakeOutput");
		private static readonly int SegmentsId = Shader.PropertyToID("_FulumaBakeSegments");

		/// <summary>
		/// Whether <paramref name="shader"/>'s kernel runs on this device's API: it exists only on the APIs its
		/// <c>only_renderers</c> line lists (see FulumaPointChordTableBake.compute). Whether the device runs compute at all
		/// is <c>GpuCapabilities.SupportsComputeShaders</c>.
		/// </summary>
		public static bool KernelSupported(ComputeShader shader)
			=> shader != null && shader.HasKernel(KernelName) && shader.IsSupported(shader.FindKernel(KernelName));

		/// <summary>
		/// A created table-sized render texture (R16F, bilinear, clamped) the bakes write. <paramref name="randomWrite"/> for
		/// the compute path; without it the texture is a render target for the triangle path.
		/// </summary>
		public static RenderTexture CreateTable(int rows, bool randomWrite)
		{
			rows = PointLightChordTable.ClampRows(rows);
			var descriptor = new RenderTextureDescriptor(PointLightChordTable.ColumnsFor(rows), rows, GraphicsFormat.R16_SFloat, 0, 1)
			{
				enableRandomWrite = randomWrite,
				sRGB = false
			};

			var texture = new RenderTexture(descriptor)
			{
				name = "Fuluma Point Light Chord Table (GPU)",
				hideFlags = HideFlags.HideAndDontSave,
				filterMode = FilterMode.Bilinear,
				wrapMode = TextureWrapMode.Clamp
			};

			texture.Create();
			return texture;
		}

		/// <summary>
		/// Records the compute bake of <paramref name="table"/> (<see cref="CreateTable"/> with random write) into a plain
		/// command buffer (Compatibility path, tests).
		/// </summary>
		public static void BakeCompute(CommandBuffer commands, ComputeShader shader, RenderTexture table, in PointLightChordModel model)
		{
			var kernel = shader.FindKernel(KernelName);
			commands.SetComputeVectorParam(shader, ModelId, ModelVector(model));
			commands.SetComputeVectorParam(shader, SizeId, SizeVector(table.height));
			commands.SetComputeTextureParam(shader, kernel, OutputId, table);
			commands.DispatchCompute(shader, kernel, table.height, 1, 1);
		}

		/// <summary>
		/// Records both draws of the triangle path into a plain command buffer (Compatibility path, tests):
		/// <paramref name="segments"/> (<see cref="SegmentsFormat"/>, the table's size), then <paramref name="table"/>
		/// (<see cref="CreateTable"/>). Leaves <paramref name="table"/> bound as the render target.
		/// </summary>
		public static void BakeTriangle(CommandBuffer commands, Material material, MaterialPropertyBlock properties,
			RenderTargetIdentifier segments, RenderTexture table, in PointLightChordModel model)
		{
			SetDrawProperties(properties, table.height, model);

			commands.SetRenderTarget(segments);
			commands.DrawProcedural(Matrix4x4.identity, material, SegmentsPass, MeshTopology.Triangles, 3, 1, properties);

			commands.SetGlobalTexture(SegmentsId, segments);
			commands.SetRenderTarget(table);
			commands.DrawProcedural(Matrix4x4.identity, material, CumulativePass, MeshTopology.Triangles, 3, 1, properties);
		}

#if FULUMA_RENDER_GRAPH
		/// <summary>
		/// The compute bake inside a render graph compute pass that declared <paramref name="table"/> written.
		/// </summary>
		public static void BakeCompute(ComputeCommandBuffer commands, ComputeShader shader, TextureHandle table, int rows,
			in PointLightChordModel model)
		{
			var kernel = shader.FindKernel(KernelName);
			commands.SetComputeVectorParam(shader, ModelId, ModelVector(model));
			commands.SetComputeVectorParam(shader, SizeId, SizeVector(rows));
			commands.SetComputeTextureParam(shader, kernel, OutputId, table);
			commands.DispatchCompute(shader, kernel, rows, 1, 1);
		}

		/// <summary>
		/// The triangle path's first draw, inside a render graph raster pass whose attachment is the segments target.
		/// </summary>
		public static void DrawSegments(RasterCommandBuffer commands, Material material, MaterialPropertyBlock properties, int rows,
			in PointLightChordModel model)
		{
			SetDrawProperties(properties, rows, model);
			commands.DrawProcedural(Matrix4x4.identity, material, SegmentsPass, MeshTopology.Triangles, 3, 1, properties);
		}

		/// <summary>
		/// The triangle path's second draw, inside a render graph raster pass whose attachment is the table and that reads
		/// <paramref name="segments"/>.
		/// </summary>
		public static void DrawCumulative(RasterCommandBuffer commands, Material material, MaterialPropertyBlock properties,
			Texture segments, int rows, in PointLightChordModel model)
		{
			SetDrawProperties(properties, rows, model);
			properties.SetTexture(SegmentsId, segments);
			commands.DrawProcedural(Matrix4x4.identity, material, CumulativePass, MeshTopology.Triangles, 3, 1, properties);
		}
#endif

		private static void SetDrawProperties(MaterialPropertyBlock properties, int rows, in PointLightChordModel model)
		{
			properties.SetVector(ModelId, ModelVector(model));
			properties.SetVector(SizeId, SizeVector(rows));
		}

		private static Vector4 ModelVector(in PointLightChordModel model)
			=> new(model.Anisotropy, model.UnityFalloff ? 1f : 0f, model.PointLamp ? 1f : 0f, 0f);

		private static Vector4 SizeVector(int rows) => new(rows, PointLightChordTable.ColumnsFor(rows), 0f, 0f);
	}
}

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
	/// buffers, one slice of the table array at a time, straight into the render texture the light shader samples: a
	/// compute shader (one thread group per row, a prefix sum over the columns), or two draws of a full-screen triangle
	/// (column segments into a float target, then their row sums) for devices without compute; a Raw Table profile's texture
	/// is resampled into its slice by a third draw. <see cref="PointLightChordTableHolder"/> picks the path; the point light
	/// pass records it before its draws (render graph passes, or the Compatibility path's camera setup). Costs in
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
		private const int ResamplePass = 2;

		private static readonly int ModelId = Shader.PropertyToID("_FulumaBakeModel");
		private static readonly int SizeId = Shader.PropertyToID("_FulumaBakeSize");
		private static readonly int OutputId = Shader.PropertyToID("_FulumaBakeOutput");
		private static readonly int SegmentsId = Shader.PropertyToID("_FulumaBakeSegments");
		private static readonly int CurvesId = Shader.PropertyToID("_FulumaBakeCurves");
		private static readonly int RawId = Shader.PropertyToID("_FulumaBakeRaw");

		/// <summary>
		/// Whether <paramref name="shader"/>'s kernel runs on this device's API: it exists only on the APIs its
		/// <c>only_renderers</c> line lists (see FulumaPointChordTableBake.compute). Whether the device runs compute at all
		/// is <c>GpuCapabilities.SupportsComputeShaders</c>.
		/// </summary>
		public static bool KernelSupported(ComputeShader shader)
			=> shader != null && shader.HasKernel(KernelName) && shader.IsSupported(shader.FindKernel(KernelName));

		/// <summary>
		/// A created table array (RG16F, bilinear, clamped; <paramref name="slices"/> slices of the table's size) the bakes
		/// write. <paramref name="randomWrite"/> for the compute path; the triangle path renders into it.
		/// </summary>
		public static RenderTexture CreateTable(int rows, int slices, bool randomWrite)
		{
			rows = PointLightChordTable.ClampRows(rows);
			var descriptor = new RenderTextureDescriptor(PointLightChordTable.ColumnsFor(rows), rows, GraphicsFormat.R16G16_SFloat, 0, 1)
			{
				dimension = TextureDimension.Tex2DArray,
				volumeDepth = Mathf.Max(1, slices),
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
		/// Records the compute bake of slice <paramref name="slice"/> of <paramref name="table"/> (from
		/// <see cref="CreateTable"/> with random write) into a plain command buffer (Compatibility path, tests).
		/// <paramref name="curves"/>: the holder's radial profiles (<see cref="PointLightChordTableHolder.Curves"/>).
		/// </summary>
		public static void BakeCompute(CommandBuffer commands, ComputeShader shader, RenderTexture table, int slice,
			in PointLightChordModel model, Texture curves, bool useCurve)
		{
			var kernel = shader.FindKernel(KernelName);
			commands.SetComputeVectorParam(shader, ModelId, ModelVector(model, useCurve));
			commands.SetComputeVectorParam(shader, SizeId, SizeVector(table.height, slice, model.Columns));
			commands.SetComputeTextureParam(shader, kernel, OutputId, table);
			commands.SetComputeTextureParam(shader, kernel, CurvesId, curves);
			commands.DispatchCompute(shader, kernel, table.height, 1, 1);
		}

		/// <summary>
		/// Records both draws of the triangle path into a plain command buffer (Compatibility path, tests):
		/// <paramref name="segments"/> (<see cref="SegmentsFormat"/>, the table's size), then slice <paramref name="slice"/>
		/// of <paramref name="table"/>. Leaves the slice bound as the render target.
		/// </summary>
		public static void BakeTriangle(CommandBuffer commands, Material material, MaterialPropertyBlock properties,
			RenderTargetIdentifier segments, RenderTexture table, int slice, in PointLightChordModel model, Texture curves,
			bool useCurve)
		{
			SetDrawProperties(properties, table.height, slice, model, curves, useCurve);

			commands.SetRenderTarget(segments);
			commands.DrawProcedural(Matrix4x4.identity, material, SegmentsPass, MeshTopology.Triangles, 3, 1, properties);

			commands.SetGlobalTexture(SegmentsId, segments);
			commands.SetRenderTarget(table, 0, CubemapFace.Unknown, slice);
			commands.DrawProcedural(Matrix4x4.identity, material, CumulativePass, MeshTopology.Triangles, 3, 1, properties);
		}

		/// <summary>
		/// Records the resampling of a Raw Table profile's <paramref name="raw"/> texture into slice <paramref name="slice"/>
		/// of <paramref name="table"/> (any baking type that renders), into a plain command buffer.
		/// </summary>
		public static void Resample(CommandBuffer commands, Material material, MaterialPropertyBlock properties, RenderTexture table,
			int slice, Texture raw)
		{
			SetResampleProperties(properties, table.height, slice, raw);
			commands.SetRenderTarget(table, 0, CubemapFace.Unknown, slice);
			commands.DrawProcedural(Matrix4x4.identity, material, ResamplePass, MeshTopology.Triangles, 3, 1, properties);
		}

#if FULUMA_RENDER_GRAPH
		/// <summary>
		/// The compute bake of one slice inside a render graph compute pass that declared <paramref name="table"/> written
		/// and <paramref name="curves"/> read.
		/// </summary>
		public static void BakeCompute(ComputeCommandBuffer commands, ComputeShader shader, TextureHandle table, TextureHandle curves,
			int rows, int slice, in PointLightChordModel model, bool useCurve)
		{
			var kernel = shader.FindKernel(KernelName);
			commands.SetComputeVectorParam(shader, ModelId, ModelVector(model, useCurve));
			commands.SetComputeVectorParam(shader, SizeId, SizeVector(rows, slice, model.Columns));
			commands.SetComputeTextureParam(shader, kernel, OutputId, table);
			commands.SetComputeTextureParam(shader, kernel, CurvesId, curves);
			commands.DispatchCompute(shader, kernel, rows, 1, 1);
		}

		/// <summary>
		/// The triangle path's first draw, inside a render graph raster pass whose attachment is the segments target.
		/// </summary>
		public static void DrawSegments(RasterCommandBuffer commands, Material material, MaterialPropertyBlock properties, int rows,
			int slice, in PointLightChordModel model, Texture curves, bool useCurve)
		{
			SetDrawProperties(properties, rows, slice, model, curves, useCurve);
			commands.DrawProcedural(Matrix4x4.identity, material, SegmentsPass, MeshTopology.Triangles, 3, 1, properties);
		}

		/// <summary>
		/// The triangle path's second draw, inside a render graph raster pass whose attachment is the table's slice and that
		/// reads <paramref name="segments"/>.
		/// </summary>
		public static void DrawCumulative(RasterCommandBuffer commands, Material material, MaterialPropertyBlock properties,
			Texture segments, int rows, int slice, in PointLightChordModel model, Texture curves, bool useCurve)
		{
			SetDrawProperties(properties, rows, slice, model, curves, useCurve);
			properties.SetTexture(SegmentsId, segments);
			commands.DrawProcedural(Matrix4x4.identity, material, CumulativePass, MeshTopology.Triangles, 3, 1, properties);
		}

		/// <summary>
		/// A Raw Table profile's resampling, inside a render graph raster pass whose attachment is the table's slice.
		/// </summary>
		public static void DrawResample(RasterCommandBuffer commands, Material material, MaterialPropertyBlock properties, int rows,
			int slice, Texture raw)
		{
			SetResampleProperties(properties, rows, slice, raw);
			commands.DrawProcedural(Matrix4x4.identity, material, ResamplePass, MeshTopology.Triangles, 3, 1, properties);
		}
#endif

		private static void SetDrawProperties(MaterialPropertyBlock properties, int rows, int slice, in PointLightChordModel model,
			Texture curves, bool useCurve)
		{
			properties.SetVector(ModelId, ModelVector(model, useCurve));
			properties.SetVector(SizeId, SizeVector(rows, slice, model.Columns));
			properties.SetTexture(CurvesId, curves);
		}

		private static void SetResampleProperties(MaterialPropertyBlock properties, int rows, int slice, Texture raw)
		{
			properties.SetVector(SizeId, SizeVector(rows, slice, PointLightLookupAccuracy.SqrtChordColumns));
			properties.SetTexture(RawId, raw);
		}

		private static Vector4 ModelVector(in PointLightChordModel model, bool useCurve)
			=> new(model.Anisotropy, model.UnityFalloff ? 1f : 0f, model.PointLamp ? 1f : 0f, useCurve ? 1f : 0f);

		/// <summary>
		/// Rows, columns, the slice, and the column layout (<see cref="PointLightChordModel.Columns"/> as its value).
		/// </summary>
		private static Vector4 SizeVector(int rows, int slice, PointLightLookupAccuracy columns)
			=> new(rows, PointLightChordTable.ColumnsFor(rows), slice, (float)columns);
	}
}

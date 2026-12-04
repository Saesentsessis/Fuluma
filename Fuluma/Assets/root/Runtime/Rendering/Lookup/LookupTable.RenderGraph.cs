#if UNITY_6000_0_OR_NEWER
#define FULUMA_RENDER_GRAPH
#endif

#if FULUMA_RENDER_GRAPH
using Saesentsessis.Fuluma.Profiling;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// The table's RenderGraph path (Unity 6): imported into a camera's graph, with its pending GPU bakes recorded first
	/// (<see cref="LookupTableRegistry.Import"/>, once per table and camera).
	/// </summary>
	internal sealed partial class LookupTable
	{
		/// <summary>
		/// A Raw Table slice: the profile's texture resampled into the slice by one raster pass.
		/// </summary>
		private static void RecordResample(RenderGraph renderGraph, PointLightChordTableHolder lookup, TextureHandle table, int slice)
		{
			using var builder = renderGraph.AddRasterRenderPass(FulumaProfiling.PointLookupTableName, out LookupRasterPassData data,
				FulumaProfiling.PointLookupTableSampler);
			builder.SetRenderAttachment(table, 0, AccessFlags.WriteAll, 0, slice);
			builder.AllowPassCulling(false);
			data.Holder = lookup;
			data.Slice = slice;
			data.Segments = TextureHandle.nullHandle;
			builder.SetRenderFunc(static (LookupRasterPassData pData, RasterGraphContext context) =>
			{
				var holder = pData.Holder;
				PointLightChordTableGpuBaker.DrawResample(context.cmd, holder.RasterMaterial, holder.Properties, holder.Rows, pData.Slice,
					holder.Slice(pData.Slice).RawTexture, holder.Slice(pData.Slice).RawGradientTexture);
				holder.MarkGpuBaked(pData.Slice);
			});
		}

		/// <summary>
		/// Imports the GPU-baked table array into this camera's graph and, when slices need a bake, records them first:
		/// one compute pass dispatching every pending slice, or per pending slice two raster passes (segments into a
		/// transient float target, then the slice); a Raw Table slice is one raster pass resampling the user's texture
		/// (every GPU baking type). Each slice's pending flag is cleared by the pass that runs its bake (cameras record and
		/// execute one after another).
		/// </summary>
		/// <returns>The table imported into the graph, or a null handle (no table, or a CPU bake).</returns>
		internal TextureHandle RecordImport(RenderGraph renderGraph)
		{
			var lookup = _holder;
			if (lookup == null || lookup.Table == null || lookup.Baking == LookupTableBaking.Cpu)
				return TextureHandle.nullHandle;

			var table = renderGraph.ImportTexture(lookup.Handle);
			if (lookup.GpuBakePending == false)
				return table;

			var curves = renderGraph.ImportTexture(lookup.CurvesHandle);
			var compute = lookup.Baking == LookupTableBaking.PreferGpuCompute;
			var integrated = false;
			for (var slice = 0; slice < lookup.SliceCount; slice++)
			{
				if (lookup.IsGpuBakePending(slice) == false)
					continue;

				if (lookup.Slice(slice).Source == LightProfileSource.RawTable)
					RecordResample(renderGraph, lookup, table, slice);
				else
					integrated = true;
			}

			if (integrated == false)
				return table;

			if (compute)
			{
				using var builder = renderGraph.AddComputePass(FulumaProfiling.PointLookupTableName, out LookupComputePassData data,
					FulumaProfiling.PointLookupTableSampler);
				builder.UseTexture(table, AccessFlags.Write);
				builder.UseTexture(curves);
				builder.AllowPassCulling(false);
				data.Holder = lookup;
				data.Table = table;
				data.Curves = curves;
				builder.SetRenderFunc(static (LookupComputePassData pData, ComputeGraphContext context) =>
				{
					var holder = pData.Holder;
					for (var slice = 0; slice < holder.SliceCount; slice++)
					{
						var description = holder.Slice(slice);
						if (holder.IsGpuBakePending(slice) == false || description.Source == LightProfileSource.RawTable)
							continue;

						PointLightChordTableGpuBaker.BakeCompute(context.cmd, holder.Compute, pData.Table, pData.Curves, holder.Rows, slice,
							description.Model, description.Source == LightProfileSource.Curve, holder.Colored);
						holder.MarkGpuBaked(slice);
					}
				});
				return table;
			}

			var segments = renderGraph.CreateTexture(new TextureDesc(lookup.Table.width, lookup.Table.height)
			{
				colorFormat = PointLightChordTableGpuBaker.SegmentsFormatFor(lookup.Colored),
				filterMode = FilterMode.Point,
				clearBuffer = false,
				name = "Fuluma Point Light Chord Segments"
			});

			for (var slice = 0; slice < lookup.SliceCount; slice++)
			{
				if (lookup.IsGpuBakePending(slice) == false || lookup.Slice(slice).Source == LightProfileSource.RawTable)
					continue;

				using (var builder = renderGraph.AddRasterRenderPass(FulumaProfiling.PointLookupSegmentsName, out LookupRasterPassData data,
					       FulumaProfiling.PointLookupSegmentsSampler))
				{
					builder.SetRenderAttachment(segments, 0, AccessFlags.WriteAll);
					builder.AllowPassCulling(false);
					data.Holder = lookup;
					data.Slice = slice;
					data.Segments = TextureHandle.nullHandle;
					builder.SetRenderFunc(static (LookupRasterPassData pData, RasterGraphContext context) =>
					{
						var holder = pData.Holder;
						var description = holder.Slice(pData.Slice);
						PointLightChordTableGpuBaker.DrawSegments(context.cmd, holder.RasterMaterial, holder.Properties, holder.Rows, pData.Slice,
							description.Model, holder.Curves, description.Source == LightProfileSource.Curve);
					});
				}

				using (var builder = renderGraph.AddRasterRenderPass(FulumaProfiling.PointLookupTableName, out LookupRasterPassData data,
					       FulumaProfiling.PointLookupTableSampler))
				{
					builder.UseTexture(segments);
					builder.SetRenderAttachment(table, 0, AccessFlags.WriteAll, 0, slice);
					builder.AllowPassCulling(false);
					data.Holder = lookup;
					data.Slice = slice;
					data.Segments = segments;
					builder.SetRenderFunc(static (LookupRasterPassData pData, RasterGraphContext context) =>
					{
						var holder = pData.Holder;
						var description = holder.Slice(pData.Slice);
						RTHandle segmentsHandle = pData.Segments;
						PointLightChordTableGpuBaker.DrawCumulative(context.cmd, holder.RasterMaterial, holder.Properties, segmentsHandle,
							holder.Rows, pData.Slice, description.Model, holder.Curves, description.Source == LightProfileSource.Curve);
						holder.MarkGpuBaked(pData.Slice);
					});
				}
			}
			return table;
		}

		/// <summary>
		/// The chord table's compute bake (RenderGraph pools pass data: every field is set when a pass is recorded).
		/// </summary>
		private class LookupComputePassData
		{
			public PointLightChordTableHolder Holder;
			public TextureHandle Table;
			public TextureHandle Curves;
		}

		/// <summary>
		/// One of the chord table's two raster bake passes.
		/// </summary>
		private class LookupRasterPassData
		{
			public PointLightChordTableHolder Holder;

			/// <summary>
			/// The slice the pass bakes.
			/// </summary>
			public int Slice;

			/// <summary>
			/// The second pass only: the segments the first one drew.
			/// </summary>
			public TextureHandle Segments;
		}
	}
}
#endif

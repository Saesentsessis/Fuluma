#if UNITY_6000_0_OR_NEWER
#define FULUMA_RENDER_GRAPH
#endif

#if FULUMA_RENDER_GRAPH
using Saesentsessis.Fuluma.Profiling;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// The pass's RenderGraph path (Unity 6): records the full-resolution light draws, and the light buffer's draws when
	/// its pass asks (<see cref="ILightBufferClient"/>).
	/// </summary>
	internal partial class FulumaPointLightRenderPass
	{
		/// <summary>
		/// The chord table imported into the camera's graph while the draws read it (lookup table with a GPU bake), else
		/// null: the draws declare it read, so the graph orders them after its bake and inserts the barrier a compute write
		/// needs.
		/// </summary>
		private TextureHandle _lookupTexture;

		/// <summary>
		/// The gradient table array (two-color gradient profiles), imported like <see cref="_lookupTexture"/>.
		/// </summary>
		private TextureHandle _gradientTexture;

		private static void ExecutePass(RasterPassData data, RasterGraphContext context)
		{
			// Textures resolve only while the graph executes.
			Texture lowResDepth = null;
			if (data.LowResDepth.IsValid())
			{
				RTHandle handle = data.LowResDepth;
				lowResDepth = handle;
			}

			ExecuteDraws(new RasterDrawCommands(context.cmd), data, lowResDepth);
		}

		/// <summary>
		/// Records this camera's full-resolution draws: every light without a light buffer (or when the camera doesn't use
		/// it), the small outside ones next to a Large Only buffer, none when every light goes through the buffer.
		/// </summary>
		public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
		{
			if (TryPrepareCamera(renderGraph, frameData) == false)
				return;

			DrawSet drawSet;
			if (_lightBufferPass == null || _lightBufferPass.UsesLightBuffer(renderGraph, frameData) == false)
				drawSet = DrawSet.All;
			else if (SplitsLargeLights)
				drawSet = DrawSet.Small;
			else
				return;

			// A full-resolution fallback next to a buffer that couldn't be drawn (All mode) may need URP's depth texture,
			// which this pass didn't request then.
			var resources = frameData.Get<UniversalResourceData>();
			if (_useSceneDepth && _depthAsInputAttachment == false && HasNeededDepthTexture(true, resources.cameraDepthTexture.IsValid()) == false)
				return;

			RecordFullResolutionPass(renderGraph, resources, frameData.Get<UniversalCameraData>().camera, drawSet);
		}

		/// <summary>
		/// Once per camera, by whichever pass records it first (this one, or the light buffer's): consumes the culling
		/// started for it (or starts it), sets the depth keywords and binds the mirror's buffers.
		/// </summary>
		/// <returns>False when nothing is drawn for this camera.</returns>
		public bool TryPrepareCamera(RenderGraph renderGraph, ContextContainer frameData)
		{
			var context = frameData.GetOrCreate<FulumaCameraContext>();
			if (context.IsCurrent(_preparedContext, _preparedGeneration))
				return _preparedResult;

			_preparedContext = context;
			_preparedGeneration = context.Generation;
			_preparedResult = TryPrepareCamera(renderGraph, frameData.Get<UniversalResourceData>(),
				frameData.Get<UniversalCameraData>());
			return _preparedResult;
		}

		public bool HadLightBufferLights(Camera camera) => LightBufferLightsLastFrame(camera);

		/// <summary>
		/// The lights the light buffer takes (with Large Only the large and camera-inside ones, else all) into its
		/// <paramref name="targets"/>, outside pass depth-tested against its low-resolution depth.
		/// </summary>
		public void RecordLowResolutionDraw(RenderGraph renderGraph, ContextContainer frameData,
			in DownsampledLightBuffer.Targets targets)
		{
			if (TryPrepareCamera(renderGraph, frameData) == false)
				return;

			var drawName = SplitsLargeLights ? FulumaProfiling.PointDrawLowResolutionName : FulumaProfiling.PointDrawName;
			var drawSampler = SplitsLargeLights ? FulumaProfiling.PointDrawLowResolutionSampler : FulumaProfiling.PointDrawSampler;
			using var builder = renderGraph.AddRasterRenderPass(drawName, out RasterPassData data, drawSampler);
			builder.SetRenderAttachment(targets.Light, 0);
			if (_useSceneDepth)
			{
				builder.SetRenderAttachmentDepth(targets.Depth, AccessFlags.Read);
				builder.UseTexture(targets.RawDepth);
			}

			builder.AllowGlobalStateModification(false);
			if (_lookupTexture.IsValid())
				builder.UseTexture(_lookupTexture);

			if (_gradientTexture.IsValid())
				builder.UseTexture(_gradientTexture);

			FillPassData(data, lowResolution: true, frameData.Get<UniversalCameraData>().camera,
				SplitsLargeLights ? DrawSet.Large : DrawSet.All);
			data.LowResDepth = targets.RawDepth;
			builder.SetRenderFunc(static (RasterPassData pData, RasterGraphContext context) => ExecutePass(pData, context));
		}

		private bool TryPrepareCamera(RenderGraph renderGraph, UniversalResourceData resources, UniversalCameraData cameraData)
		{
			_lookupTexture = TextureHandle.nullHandle;
			_gradientTexture = TextureHandle.nullHandle;
			if (TryBeginPreparingCamera(out var culledCamera) == false)
				return false;

			if (resources.activeColorTexture.IsValid() == false || resources.activeDepthTexture.IsValid() == false)
				return false;

			// Without scene depth the pass may draw straight onto an imported camera target, whose descriptor RenderGraph
			// can't give; the count then doesn't matter.
			var msaaSamples = _useSceneDepth
				? math.max(1, (int)renderGraph.GetTextureDesc(resources.activeDepthTexture).msaaSamples)
				: math.max(1, cameraData.cameraTargetDescriptor.msaaSamples);

			if (HasNeededDepthTexture(false, resources.cameraDepthTexture.IsValid()) == false)
				return false;

			FinishPreparingCamera(msaaSamples, cameraData.camera, culledCamera, cameraData.GetViewMatrix(),
				cameraData.GetProjectionMatrix(), cameraData.worldSpaceCameraPos);
			_lookupTexture = RecordLookupBake(renderGraph, _chordTable);
			_gradientTexture = RecordLookupBake(renderGraph, _gradientTable);
			return true;
		}

		/// <summary>
		/// Imports the GPU-baked chord table array into this camera's graph and, when slices need a bake, records them first:
		/// one compute pass dispatching every pending slice, or per pending slice two raster passes (segments into a
		/// transient float target, then the slice); a Raw Table slice is one raster pass resampling the user's texture
		/// (every GPU baking type). Recorded before any draw of the camera; each slice's pending flag is cleared by the pass
		/// that runs its bake (cameras record and execute one after another).
		/// </summary>
		/// <returns>The holder's table imported into the graph, or a null handle (no table, or a CPU bake).</returns>
		private TextureHandle RecordLookupBake(RenderGraph renderGraph, PointLightChordTableHolder lookup)
		{
			if (lookup == null || lookup.Table == null || lookup.Baking == LookupTableBaking.CPU)
				return TextureHandle.nullHandle;

			var table = renderGraph.ImportTexture(lookup.Handle);
			if (lookup.GpuBakePending == false)
				return table;

			var curves = renderGraph.ImportTexture(lookup.CurvesHandle);
			var compute = lookup.Baking == LookupTableBaking.PreferGPUCompute;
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
							description.Model, description.Source == LightProfileSource.Curve);
						holder.MarkGpuBaked(slice);
					}
				});
				return table;
			}

			var segments = renderGraph.CreateTexture(new TextureDesc(lookup.Table.width, lookup.Table.height)
			{
				colorFormat = PointLightChordTableGpuBaker.SegmentsFormat,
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
		/// A Raw Table slice: the profile's texture resampled into the slice by one raster pass.
		/// </summary>
		private void RecordResample(RenderGraph renderGraph, PointLightChordTableHolder lookup, TextureHandle table, int slice)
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
					holder.Slice(pData.Slice).RawTexture);
				holder.MarkGpuBaked(pData.Slice);
			});
		}

		private void RecordFullResolutionPass(RenderGraph renderGraph, UniversalResourceData resources, Camera camera,
			DrawSet drawSet)
		{
			using var builder = renderGraph.AddRasterRenderPass(FulumaProfiling.PointDrawName, out RasterPassData data,
				FulumaProfiling.PointDrawSampler);

			builder.SetRenderAttachment(resources.activeColorTexture, 0);
			BindSceneDepth(builder, resources);
			builder.AllowGlobalStateModification(false);
			if (_lookupTexture.IsValid())
				builder.UseTexture(_lookupTexture);

			if (_gradientTexture.IsValid())
				builder.UseTexture(_gradientTexture);

			FillPassData(data, lowResolution: false, camera, drawSet);
			data.LowResDepth = TextureHandle.nullHandle;
			builder.SetRenderFunc(static (RasterPassData pData, RasterGraphContext context) => ExecutePass(pData, context));
		}

		/// <summary>
		/// The outside pass (1) depth-tests its front faces against the scene, so the GPU rejects occluded pixels before
		/// the fragment program runs. That needs the scene depth bound read-only as the depth attachment.
		/// </summary>
		private void BindSceneDepth(IRasterRenderGraphBuilder builder, UniversalResourceData resources)
		{
			if (_useSceneDepth == false)
				return;

#if UNITY_6000_6_OR_NEWER
			if (_depthAsInputAttachment)
			{
				// RenderGraph binds a depth input attachment as the read-only depth attachment too, and rejects an explicit
				// SetRenderAttachmentDepth of the same texture.
				builder.SetExtendedFeatureFlags(ExtendedFeatureFlags.DepthAttachmentAsInputAttachment);
				builder.SetInputAttachment(resources.activeDepthTexture, 0);
				return;
			}
#endif

			// The fragment program reads the _CameraDepthTexture copy; the attachment itself is only depth-tested.
			builder.SetRenderAttachmentDepth(resources.activeDepthTexture, AccessFlags.Read);
			builder.UseTexture(resources.cameraDepthTexture);
		}

		private readonly struct RasterDrawCommands : IDrawCommands
		{
			private readonly RasterCommandBuffer _cmd;

			public RasterDrawCommands(RasterCommandBuffer cmd) => _cmd = cmd;

			public void DrawMeshInstancedProcedural(Mesh mesh, int submesh, Material material, int shaderPass, int count,
				MaterialPropertyBlock properties)
				=> _cmd.DrawMeshInstancedProcedural(mesh, submesh, material, shaderPass, count, properties);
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

		/// <summary>
		/// RenderGraph pools pass data: every field is set when a pass is recorded.
		/// </summary>
		private class RasterPassData : DrawPassData
		{
			/// <summary>
			/// Downsampled buffer only: the low-resolution depth the shader reads.
			/// </summary>
			public TextureHandle LowResDepth;
		}
	}
}
#endif

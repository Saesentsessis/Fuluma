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
			_preparedResult = TryPrepareCamera(renderGraph, frameData, frameData.Get<UniversalResourceData>(),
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

		private bool TryPrepareCamera(RenderGraph renderGraph, ContextContainer frameData, UniversalResourceData resources,
			UniversalCameraData cameraData)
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
			// Once per table and camera, whichever consumer asks first (the spot pass may have).
			_lookupTexture = LookupTableRegistry.Import(renderGraph, frameData, _chordTable);
			_gradientTexture = LookupTableRegistry.Import(renderGraph, frameData, _gradientTable);
			return true;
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

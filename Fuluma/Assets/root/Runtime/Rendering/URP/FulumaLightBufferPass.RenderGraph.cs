#if UNITY_6000_0_OR_NEWER
#define FULUMA_RENDER_GRAPH
#endif

#if FULUMA_RENDER_GRAPH
using Unity.Mathematics;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// The light buffer's RenderGraph path (Unity 6): records the depth downsample, the light passes' low-resolution
	/// draws and the composite into URP's render graph.
	/// </summary>
	/// <remarks>
	/// Culling ends after the graph is recorded, so whether a camera gets the buffer follows the light passes' last
	/// culling (<see cref="ILightBufferClient.HadLightBufferLights"/>); the camera's <see cref="FulumaCameraContext"/> keeps
	/// the decision, which the light passes read to leave the buffer's lights out of their full-resolution draws.
	/// </remarks>
	internal sealed partial class FulumaLightBufferPass
	{
		/// <summary>
		/// Full-resolution depth the downsample and depth-aware composite read: the camera's depth attachment itself when
		/// it is single-sampled (URP then needn't copy it into <c>_CameraDepthTexture</c>, a whole-screen pass plus a depth
		/// store and reload on tile-based GPUs), else URP's resolved copy.
		/// </summary>
		private static TextureHandle LightBufferDepthSource(UniversalResourceData resources, int msaaSamples)
			=> msaaSamples <= 1 ? resources.activeDepthTexture : resources.cameraDepthTexture;

		/// <summary>
		/// Records the buffer's passes for this camera: downsample, the light passes' draws and the composite; only the
		/// composite when <see cref="BeforeOpaquesPass"/> drew the buffer; nothing when no light goes through it.
		/// </summary>
		public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
		{
			var context = frameData.GetOrCreate<FulumaCameraContext>().LightBufferOf(this);
			var resources = frameData.Get<UniversalResourceData>();

			LastRecordedLowResolutionPasses = false;
			LastRecordedLightBufferBeforeOpaques = context.DrawnEarly;

			if (context.DrawnEarly)
			{
				// It reads the prepass depth texture, so the camera's depth stays attached (read-only) and the composite
				// merges into URP's opaque native render pass. The depth-aware composite samples the downsampled depth's
				// source; the camera's depth attachment stays attached unless that is it (primed depth).
				var keepDepthAttached = context.EarlyDepthIsAttachment == false || Upsample == LightBufferUpsample.Bilinear;
				_buffer.RecordComposite(renderGraph, context.EarlyTargets, resources.activeColorTexture, context.EarlyDepth,
					keepDepthAttached ? resources.activeDepthTexture : TextureHandle.nullHandle);
				LastRecordedLowResolutionPasses = true;
				return;
			}

			if (UsesLightBuffer(renderGraph, frameData) == false)
				return;

			var cameraData = frameData.Get<UniversalCameraData>();
			TryGetMsaaSamples(renderGraph, resources, cameraData, out var msaaSamples);

			var sceneDepth = _useSceneDepth ? LightBufferDepthSource(resources, msaaSamples) : TextureHandle.nullHandle;
			var targets = RecordLowResolutionDraws(renderGraph, frameData, resources, cameraData, sceneDepth);

			// The bilinear composite keeps the camera's depth attached (read-only, unused) so it merges into the following
			// passes; the depth-aware one samples it as a texture, so it can't.
			var keepAttached = Upsample == LightBufferUpsample.Bilinear && msaaSamples <= 1;
			_buffer.RecordComposite(renderGraph, targets, resources.activeColorTexture, sceneDepth,
				keepAttached ? resources.activeDepthTexture : TextureHandle.nullHandle);
			LastRecordedLowResolutionPasses = true;
		}

		/// <summary>
		/// Whether this camera draws lights through the buffer, decided once per camera by whichever pass asks first: when
		/// the early pass drew it, or when the light passes have lights for it and its scene depth is there.
		/// </summary>
		internal bool UsesLightBuffer(RenderGraph renderGraph, ContextContainer frameData)
		{
			var context = frameData.GetOrCreate<FulumaCameraContext>().LightBufferOf(this);
			if (context.DrawnEarly)
				return true;

			if (context.LightBufferUseKnown)
				return context.UsesLightBuffer;

			context.LightBufferUseKnown = true;

			var resources = frameData.Get<UniversalResourceData>();
			var cameraData = frameData.Get<UniversalCameraData>();
			context.UsesLightBuffer = TryGetMsaaSamples(renderGraph, resources, cameraData, out var msaaSamples)
			                          && HasNeededDepthTexture(msaaSamples, resources.cameraDepthTexture.IsValid())
			                          && (_useSceneDepth == false || LightBufferDepthSource(resources, msaaSamples).IsValid())
			                          && WantsLightBuffer(renderGraph, frameData, msaaSamples);
			return context.UsesLightBuffer;
		}

		/// <summary>
		/// <see cref="URP.LightBufferTiming"/> before the opaques: records the downsample and the light passes' draws from
		/// URP's depth prepass, right after the prepasses (called by <see cref="FulumaLightBufferEarlyPass"/>). This pass
		/// then only composites it. Without a prepass (Auto, and URP renders none) nothing is recorded here and this pass
		/// does everything after the opaques.
		/// </summary>
		internal void RecordBeforeOpaques(RenderGraph renderGraph, ContextContainer frameData)
		{
			var context = frameData.GetOrCreate<FulumaCameraContext>().LightBufferOf(this);
			var resources = frameData.Get<UniversalResourceData>();
			var cameraData = frameData.Get<UniversalCameraData>();

			if (TryGetMsaaSamples(renderGraph, resources, cameraData, out var msaaSamples) == false)
				return;

			if (TryGetPrepassDepth(resources, cameraData, out var prepassDepth, out var isAttachment) == false)
				return;

			if (WantsLightBuffer(renderGraph, frameData, msaaSamples) == false)
				return;

			context.EarlyTargets = RecordLowResolutionDraws(renderGraph, frameData, resources, cameraData, prepassDepth);
			context.EarlyDepth = prepassDepth;
			context.EarlyDepthIsAttachment = isAttachment;
			context.DrawnEarly = true;
		}

		/// <summary>
		/// Whether the light passes have lights for the buffer, once per camera: some pass had them in its last culling,
		/// or, with <see cref="LightBufferLights.All"/>, the full-resolution draws (which then take every light) would
		/// need a depth copy they don't otherwise get. So a light appearing in a camera is drawn at full resolution for one
		/// frame, never lost. Prepares every light pass for the camera.
		/// </summary>
		private bool WantsLightBuffer(RenderGraph renderGraph, ContextContainer frameData, int msaaSamples)
		{
			var context = frameData.GetOrCreate<FulumaCameraContext>().LightBufferOf(this);
			if (context.LightBufferWishKnown)
				return context.WantsLightBuffer;

			context.LightBufferWishKnown = true;

			var camera = frameData.Get<UniversalCameraData>().camera;
			var drawing = false;
			var hadLights = false;
			foreach (var client in _clients)
			{
				if (client.TryPrepareCamera(renderGraph, frameData) == false)
					continue;

				drawing = true;
				hadLights |= client.HadLightBufferLights(camera);
			}

			// With All, the light passes read no scene depth at full resolution unless URP's depth copy is there anyway
			// (no scene depth, or MSAA).
			var fullResolutionHasDepth = _useSceneDepth == false || NeedsCameraDepthTexture(msaaSamples, intermediateDepth: false);
			context.WantsLightBuffer = drawing && (hadLights || (SplitsLargeLights == false && fullResolutionHasDepth == false));
			return context.WantsLightBuffer;
		}

		/// <summary>
		/// The camera's MSAA sample count, or false when it has no color or depth target to draw with.
		/// </summary>
		private bool TryGetMsaaSamples(RenderGraph renderGraph, UniversalResourceData resources, UniversalCameraData cameraData,
			out int msaaSamples)
		{
			msaaSamples = 1;
			if (resources.activeColorTexture.IsValid() == false || resources.activeDepthTexture.IsValid() == false)
				return false;

			// Without scene depth the buffer may be composited onto an imported camera target, whose descriptor RenderGraph
			// can't give; the count then only decides whether the composite keeps the depth attached.
			msaaSamples = _useSceneDepth
				? math.max(1, (int)renderGraph.GetTextureDesc(resources.activeDepthTexture).msaaSamples)
				: math.max(1, cameraData.cameraTargetDescriptor.msaaSamples);
			return true;
		}

		/// <summary>
		/// Where URP's depth prepass put this camera's depth, if it renders one: with Auto, a prepass the renderer's settings
		/// cause anyway (<see cref="UrpDepthPrepass"/>; the depth attachment with depth priming, else
		/// <c>_CameraDepthTexture</c>), or, with <see cref="URP.LightBufferTiming.BeforeOpaques"/>, the one the early pass
		/// requested (in <c>_CameraDepthTexture</c>, which URP fills right after the prepass even with depth priming).
		/// </summary>
		private bool TryGetPrepassDepth(UniversalResourceData resources, UniversalCameraData cameraData, out TextureHandle depth,
			out bool isAttachment)
		{
			// Before Opaques asks URP for the depth texture itself (the early pass's input), so URP may then also need to
			// copy depth, which depth priming depends on.
			var forced = _timing == LightBufferTiming.BeforeOpaques;
			var passNeedsDepthTexture = forced || (RequestedInputs() & ScriptableRenderPassInput.Depth) != 0;
			if (UrpDepthPrepass.Renders(RendererData, UrpDepthPrepass.CameraState.From(cameraData), passNeedsDepthTexture,
				    out isAttachment))
			{
				depth = isAttachment ? resources.activeDepthTexture : resources.cameraDepthTexture;
				if (depth.IsValid())
					return true;
			}

			isAttachment = false;
			depth = forced ? resources.cameraDepthTexture : TextureHandle.nullHandle;
			return depth.IsValid();
		}

		/// <summary>
		/// Low-resolution depth from <paramref name="sceneDepth"/> (none when the lights don't use scene depth), then every
		/// light pass's draws into the buffer.
		/// </summary>
		private DownsampledLightBuffer.Targets RecordLowResolutionDraws(RenderGraph renderGraph, ContextContainer frameData,
			UniversalResourceData resources, UniversalCameraData cameraData, TextureHandle sceneDepth)
		{
			// The buffer is sized from the texture it is composited onto. URP's camera color has an explicit size; a color
			// target sized by scale (another feature's) reports none, so the camera's target size stands in.
			var cameraColor = renderGraph.GetTextureDesc(resources.activeColorTexture);
			int width, height;
			if (cameraColor.sizeMode == TextureSizeMode.Explicit)
			{
				width = cameraColor.width;
				height = cameraColor.height;
			}
			else
			{
				width = cameraData.cameraTargetDescriptor.width;
				height = cameraData.cameraTargetDescriptor.height;
			}

			var targets = _useSceneDepth
				? _buffer.RecordDownsample(renderGraph, sceneDepth, cameraColor, width, height)
				: _buffer.CreateLightTarget(renderGraph, cameraColor, width, height);

			foreach (var client in _clients)
				client.RecordLowResolutionDraw(renderGraph, frameData, targets);

			return targets;
		}
	}
}
#endif

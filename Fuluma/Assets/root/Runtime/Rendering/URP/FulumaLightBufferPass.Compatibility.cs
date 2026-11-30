#if !UNITY_6000_3_OR_NEWER || (URP_COMPATIBILITY_MODE && !UNITY_6000_4_OR_NEWER)
#define FULUMA_COMPATIBILITY_PATH
#endif

#if FULUMA_COMPATIBILITY_PATH
using Saesentsessis.Fuluma.Utils;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

// URP 17 (Unity 6.0-6.3) marks the Compatibility Mode members obsolete; URP 14 (2022.3) has no other path.
#pragma warning disable 618, 672

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// The light buffer's Compatibility path: URP 14 (Unity 2022.3), and URP 17 with Compatibility Mode on (Unity 6.0-6.2,
	/// and 6.3 with Unity's <c>URP_COMPATIBILITY_MODE</c> define). URP calls <see cref="Execute"/> instead of recording a
	/// render graph, after the light passes' own <c>Execute</c>.
	/// </summary>
	/// <remarks>
	/// Unlike a render graph recording, <c>Execute</c> fills its command buffer right before it runs, so it waits for the
	/// camera's culling first and draws the buffer (downsample, clear, composite: whole-screen work) only when lights go
	/// through it. The buffer reads the camera's depth attachment where it can be sampled, else URP's depth texture
	/// (<see cref="DownsampledLightBuffer"/>). It is drawn with the camera's own projection; for a camera rendering
	/// straight to the backbuffer (unflipped) the composite samples it upside down (<see cref="CompositeLightBuffer"/>).
	/// </remarks>
	internal sealed partial class FulumaLightBufferPass
	{
		private const string UnexpectedBackbufferDepthMessage =
			"A camera rendered without the intermediate depth texture the light buffer expected (Compatibility Mode); from now on URP's depth texture is requested for every camera. Please report the camera's settings.";

		/// <summary>
		/// URP 14 skips binding targets it believes are bound, so after switching to the light buffer's targets the passes
		/// after this one would otherwise draw into them.
		/// </summary>
		private static void BindCameraTargets(CommandBuffer cmd, ref CameraData cameraData)
		{
			var renderer = cameraData.renderer;
			CoreUtils.SetRenderTarget(cmd, renderer.cameraColorTargetHandle, renderer.cameraDepthTargetHandle);
		}

		/// <summary>
		/// The camera whose buffer the early pass drew this frame; consumed by the next <see cref="Execute"/>.
		/// </summary>
		private Camera _earlyCamera;

		/// <summary>
		/// Draws the buffer for this camera and composites it; only the composite when the early pass drew it.
		/// </summary>
		public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
		{
			ref var cameraData = ref renderingData.cameraData;
			var camera = cameraData.camera;

			var early = _earlyCamera == camera;
			_earlyCamera = null;

			LastRecordedLowResolutionPasses = false;
			LastRecordedLightBufferBeforeOpaques = early;

			// The early pass only draws the buffer when there are lights for it, so it always needs its composite.
			if (early == false && (AnyLightBufferLights(ref cameraData) == false || CanSampleSceneDepth(ref cameraData) == false))
				return;

			var cmd = CommandBufferPool.Get();
			if (early == false)
				DrawLowResolution(cmd, ref cameraData, cameraData.renderer.cameraDepthTargetHandle);

			CompositeLightBuffer(cmd, ref cameraData);
			LastRecordedLowResolutionPasses = true;
			context.ExecuteCommandBuffer(cmd);
			CommandBufferPool.Release(cmd);
		}

		/// <summary>
		/// <see cref="URP.LightBufferTiming"/> before the opaques: draws the downsample and the light passes' draws from URP's
		/// depth prepass, right after the prepasses (called by <see cref="FulumaLightBufferEarlyPass"/>). This pass then
		/// composites it. Without a prepass whose depth can be read now, nothing is drawn here and this pass does everything
		/// after the opaques.
		/// </summary>
		internal void ExecuteBeforeOpaques(ScriptableRenderContext context, ref RenderingData renderingData)
		{
			ref var cameraData = ref renderingData.cameraData;
			_earlyCamera = null;

			if (TryGetPrepassDepth(ref cameraData, out var prepassDepth, out _) == false)
				return;

			// Only with lights for the buffer; otherwise the light passes draw whatever is visible.
			if (AnyLightBufferLights(ref cameraData) == false)
				return;

			var cmd = CommandBufferPool.Get();
			DrawLowResolution(cmd, ref cameraData, prepassDepth);
			BindCameraTargets(cmd, ref cameraData);
			context.ExecuteCommandBuffer(cmd);
			CommandBufferPool.Release(cmd);

			_earlyCamera = cameraData.camera;
		}

		/// <summary>
		/// Whether some light pass found lights for the buffer in this camera's culling (waiting for it).
		/// </summary>
		private bool AnyLightBufferLights(ref CameraData cameraData)
		{
			var any = false;
			foreach (var client in _clients)
				any |= client.HasLightBufferLights(ref cameraData);

			return any;
		}

		/// <summary>
		/// Where URP's depth prepass put this camera's depth when this runs (<see cref="UrpDepthPrepass.FindCompatibilityDepth"/>):
		/// the camera's depth attachment with depth priming (<paramref name="depth"/>), else <c>_CameraDepthTexture</c>
		/// (<paramref name="depth"/> null: the buffer's shader reads it). With
		/// <see cref="URP.LightBufferTiming.BeforeOpaques"/> the early pass's own request makes the prepass.
		/// </summary>
		private bool TryGetPrepassDepth(ref CameraData cameraData, out RTHandle depth, out bool isAttachment)
		{
			var forced = _timing == LightBufferTiming.BeforeOpaques;
			var passNeedsDepthTexture = forced || (RequestedInputs() & ScriptableRenderPassInput.Depth) != 0;
			var found = UrpDepthPrepass.FindCompatibilityDepth(RendererData, UrpDepthPrepass.CameraState.From(cameraData),
				passNeedsDepthTexture);

			if (found == UrpDepthPrepass.CompatibilityDepth.None && forced)
				found = UrpDepthPrepass.CompatibilityDepth.Texture;

			isAttachment = found == UrpDepthPrepass.CompatibilityDepth.Attachment;
			depth = isAttachment ? cameraData.renderer.cameraDepthTargetHandle : null;
			return found is UrpDepthPrepass.CompatibilityDepth.Texture or UrpDepthPrepass.CompatibilityDepth.Attachment;
		}

		/// <summary>
		/// Whether URP certainly renders this camera into an intermediate depth texture, which the buffer samples itself
		/// (single-sampled) instead of URP's depth copy. In URP's Compatibility Mode setup (URP 14 and 17) a base camera with
		/// an intermediate color target always gets an intermediate depth too; only conditions that force the intermediate
		/// color are trusted: this pass's <c>requiresIntermediateTexture</c> (URP 17), or on URP 14 HDR or the opaque
		/// texture. Scene view cameras (their filtering mode can draw straight to the view) and cameras with a target texture
		/// are left to URP's depth copy.
		/// </summary>
		private static bool RendersIntoIntermediateDepth(ref CameraData cameraData)
		{
			if (cameraData.renderType != CameraRenderType.Base || cameraData.isSceneViewCamera || cameraData.targetTexture != null)
				return false;

#if UNITY_6000_0_OR_NEWER
			return true;
#else
			return cameraData.isHdrEnabled || cameraData.requiresOpaqueTexture;
#endif
		}

		/// <summary>
		/// Whether the buffer can read this camera's scene depth: always when it doesn't use any or URP makes its depth
		/// texture for this camera, else only from a depth attachment it can sample. When
		/// <see cref="ConfigureDepthSource(ref CameraData)"/> wrongly expected one, every later camera asks URP for the depth
		/// texture and this camera's buffer is skipped, once.
		/// </summary>
		private bool CanSampleSceneDepth(ref CameraData cameraData)
		{
			if (_useSceneDepth == false || _depthTextureRequested
			    || DownsampledLightBuffer.IsSampleable(cameraData.renderer.cameraDepthTargetHandle))
				return true;

			_alwaysRequestDepthTexture = true;
			Debug.LogWarning(StringUtils.PrependFulumaPrefix(UnexpectedBackbufferDepthMessage));
			return false;
		}

		/// <summary>
		/// Low-resolution depth from <paramref name="sceneDepth"/> (none when the lights don't use scene depth), then every
		/// light pass's draws into the buffer.
		/// </summary>
		/// <param name="sceneDepth">The camera's depth attachment, used where it can be sampled; else (or null) URP's
		/// <c>_CameraDepthTexture</c>.</param>
		private void DrawLowResolution(CommandBuffer cmd, ref CameraData cameraData, RTHandle sceneDepth)
		{
			var descriptor = cameraData.cameraTargetDescriptor;
			_buffer.AllocateTargets(descriptor, _useSceneDepth);

			if (_useSceneDepth)
				_buffer.ExecuteDownsample(cmd, descriptor.width, descriptor.height, sceneDepth);

			_buffer.BeginLightDraw(cmd, _useSceneDepth);

			var lowResDepth = _useSceneDepth ? _buffer.LowResDepth : null;
			foreach (var client in _clients)
				client.DrawLowResolution(cmd, ref cameraData, lowResDepth);
		}

		/// <summary>
		/// The buffer onto the camera color, then the camera's targets bound again.
		/// </summary>
		private void CompositeLightBuffer(CommandBuffer cmd, ref CameraData cameraData)
		{
			var flip = SystemInfo.graphicsUVStartsAtTop && cameraData.IsCameraProjectionMatrixFlipped() == false;
			_buffer.ExecuteComposite(cmd, cameraData.renderer.cameraColorTargetHandle, flip);
			BindCameraTargets(cmd, ref cameraData);
		}
	}
}
#endif

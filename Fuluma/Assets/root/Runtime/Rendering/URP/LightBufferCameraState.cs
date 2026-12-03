#if UNITY_6000_0_OR_NEWER
#define FULUMA_RENDER_GRAPH
#endif

#if FULUMA_RENDER_GRAPH
using UnityEngine.Rendering.RenderGraphModule;

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// One feature's light buffer decisions and early targets for the camera being rendered
	/// (<see cref="FulumaCameraContext.LightBufferOf"/>, RenderGraph path).
	/// </summary>
	internal sealed class LightBufferCameraState
	{
		/// <summary>
		/// Whether <see cref="WantsLightBuffer"/> is known for this camera.
		/// </summary>
		public bool LightBufferWishKnown;

		/// <summary>
		/// Whether this camera's light passes have lights for the light buffer (from their last culling: culling ends after
		/// the graph is recorded), or the buffer is recorded anyway (see <c>FulumaLightBufferPass</c>).
		/// </summary>
		public bool WantsLightBuffer;

		/// <summary>
		/// Whether <see cref="UsesLightBuffer"/> is known for this camera.
		/// </summary>
		public bool LightBufferUseKnown;

		/// <summary>
		/// Whether this camera draws lights through the light buffer: the light passes then leave those lights out of their
		/// full-resolution draws.
		/// </summary>
		public bool UsesLightBuffer;

		/// <summary>
		/// Whether the light buffer was drawn before the opaques (<see cref="LightBufferTiming"/>): only its composite is
		/// left, from <see cref="EarlyTargets"/>.
		/// </summary>
		public bool DrawnEarly;

		/// <summary>
		/// The light buffer's targets the early pass drew into.
		/// </summary>
		public DownsampledLightBuffer.Targets EarlyTargets;

		/// <summary>
		/// The depth the early pass downsampled (the prepass texture, or the primed depth attachment), which the depth-aware
		/// composite reads too.
		/// </summary>
		public TextureHandle EarlyDepth;

		/// <summary>
		/// Whether <see cref="EarlyDepth"/> is the camera's (primed) depth attachment rather than the prepass depth texture.
		/// </summary>
		public bool EarlyDepthIsAttachment;

		public void Clear()
		{
			LightBufferWishKnown = false;
			WantsLightBuffer = false;
			LightBufferUseKnown = false;
			UsesLightBuffer = false;
			DrawnEarly = false;
			EarlyTargets = default;
			EarlyDepth = TextureHandle.nullHandle;
			EarlyDepthIsAttachment = false;
		}
	}
}
#endif

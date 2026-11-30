#if UNITY_6000_0_OR_NEWER
#define FULUMA_RENDER_GRAPH
#endif

#if FULUMA_RENDER_GRAPH
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
#endif

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// What Fuluma's passes share about the camera being rendered: which light passes already prepared it, and the
	/// light buffer's per-camera decisions and early targets.
	/// </summary>
	/// <remarks>
	/// RenderGraph path: an item of URP's per-camera <c>frameData</c> (<c>GetOrCreate</c>), which URP resets after each
	/// camera. Compatibility path: one instance the feature owns and resets per camera in <c>AddRenderPasses</c>
	/// (<see cref="FulumaRenderFeature"/>), which URP calls before running that camera's passes.
	/// </remarks>
	internal sealed class FulumaCameraContext
#if FULUMA_RENDER_GRAPH
		: ContextItem
#endif
	{
		/// <summary>
		/// Changes on every reset: a light pass remembers the generation it prepared (<see cref="IsCurrent"/>), since URP
		/// reuses the instance for the next camera.
		/// </summary>
		public int Generation { get; private set; }

#if FULUMA_RENDER_GRAPH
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
#endif

		/// <summary>
		/// Whether <paramref name="context"/> and <paramref name="generation"/> (remembered from <see cref="Generation"/>)
		/// are this context's current camera.
		/// </summary>
		public bool IsCurrent(FulumaCameraContext context, int generation)
			=> ReferenceEquals(context, this) && generation == Generation;

		/// <summary>
		/// Forgets the camera (a new one starts).
		/// </summary>
#if FULUMA_RENDER_GRAPH
		public override void Reset()
#else
		public void Reset()
#endif
		{
			Generation++;
#if FULUMA_RENDER_GRAPH
			LightBufferWishKnown = false;
			WantsLightBuffer = false;
			LightBufferUseKnown = false;
			UsesLightBuffer = false;
			DrawnEarly = false;
			EarlyTargets = default;
			EarlyDepth = TextureHandle.nullHandle;
			EarlyDepthIsAttachment = false;
#endif
		}
	}
}

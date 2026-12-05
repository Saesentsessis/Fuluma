#if UNITY_6000_0_OR_NEWER
#define FULUMA_RENDER_GRAPH
#endif
#if !UNITY_6000_3_OR_NEWER || (URP_COMPATIBILITY_MODE && !UNITY_6000_4_OR_NEWER)
#define FULUMA_COMPATIBILITY_PATH
#endif

using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
#if FULUMA_RENDER_GRAPH
using UnityEngine.Rendering.RenderGraphModule;
#endif

#if FULUMA_COMPATIBILITY_PATH
// URP 17 (Unity 6.0-6.3) marks the Compatibility Mode members obsolete; URP 14 (2022.3) has no other path.
#pragma warning disable 618, 672
#endif

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// A light type's pass, as the light buffer (<see cref="FulumaLightBufferPass"/>) sees it. The pass draws its lights
	/// at full resolution itself; the buffer pass asks it for the rest: whether it has lights for the buffer, and their
	/// draws into it, between the buffer's depth downsample and its composite.
	/// </summary>
	internal interface ILightBufferClient
	{
		/// <summary>
		/// The buffer's <see cref="FulumaLightBufferPass.Lights"/> changed: which lights the pass draws at full resolution,
		/// and so the scene depth those draws read, follow from the next frame.
		/// </summary>
		void OnLightBufferLightsChanged();

#if FULUMA_RENDER_GRAPH
		/// <summary>
		/// Prepares this camera for the pass's draws, once per camera whichever pass asks first (culling, keywords,
		/// buffers).
		/// </summary>
		/// <returns>False when the pass draws nothing for this camera.</returns>
		bool TryPrepareCamera(RenderGraph renderGraph, ContextContainer frameData);

		/// <summary>
		/// Whether this camera's last culling found lights for the light buffer (a camera not seen yet counts as yes).
		/// Culling ends after the graph is recorded, so the recording goes by the last frame.
		/// </summary>
		bool HadLightBufferLights(Camera camera);

		/// <summary>
		/// Records the draws of the pass's lights for the buffer into <paramref name="targets"/>.
		/// </summary>
		void RecordLowResolutionDraw(RenderGraph renderGraph, ContextContainer frameData, in LightBufferTargets targets);
#endif

#if FULUMA_COMPATIBILITY_PATH
		/// <summary>
		/// Prepares this camera (once, see <see cref="FulumaCameraContext"/>), waits for its culling and tells whether it
		/// found lights for the light buffer.
		/// </summary>
		bool HasLightBufferLights(ref CameraData cameraData);

		/// <summary>
		/// Draws the pass's lights for the buffer into the bound light buffer targets.
		/// </summary>
		/// <param name="lowResDepth">The low-resolution depth the lights read; null without scene depth.</param>
		void DrawLowResolution(CommandBuffer cmd, ref CameraData cameraData, Texture lowResDepth);
#endif
	}
}

#if UNITY_6000_0_OR_NEWER
#define FULUMA_RENDER_GRAPH
#endif
#if FULUMA_RENDER_GRAPH
using Saesentsessis.Fuluma.Profiling;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// Textures of one camera's downsampled light buffer.
	/// </summary>
	internal readonly struct LightBufferTargets
	{
		/// <summary>
		/// Cleared to black; the lights add into it.
		/// </summary>
		public readonly TextureHandle Light;

		/// <summary>
		/// Low-resolution depth buffer, for the outside pass's depth test.
		/// </summary>
		public readonly TextureHandle Depth;

		/// <summary>
		/// The same depth as linear eye depth in an R32F texture, read by the light shader and the depth-aware
		/// composite (<c>_FulumaLowResDepth</c>).
		/// </summary>
		public readonly TextureHandle RawDepth;

		/// <summary>
		/// Size of the low-resolution textures in pixels.
		/// </summary>
		public readonly Vector2Int Size;

		public LightBufferTargets(TextureHandle light, TextureHandle depth, TextureHandle rawDepth, Vector2Int size)
		{
			Light = light;
			Depth = depth;
			RawDepth = rawDepth;
			Size = size;
		}
	}
}
#endif

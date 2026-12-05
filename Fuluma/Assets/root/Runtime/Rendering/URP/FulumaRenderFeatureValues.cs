#if UNITY_EDITOR
using System.Runtime.InteropServices;
using UnityEngine.Rendering.Universal;

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// Every setting of a <see cref="FulumaRenderFeatureSettings"/> that isn't a reference, compared as memory
	/// (<see cref="FulumaRenderFeatureSettings.Same{T}"/>): 4-byte fields only, so there is no padding, and 26 of them
	/// (104 bytes, a multiple of 8), so none follows it next to the settings' references.
	/// </summary>
	[StructLayout(LayoutKind.Sequential)]
	internal struct FulumaRenderFeatureValues
	{
		/// <summary>
		/// What rebuilds the passes when it changes.
		/// </summary>
		public FulumaRenderFeatureShape Shape;

		/// <summary>
		/// The light model and lookup table, applied together.
		/// </summary>
		public FulumaRenderFeatureScattering Scattering;

		// Applied to the existing passes.
		public FidelityFeatures FidelityFeatures;
		public float LightBufferScale;
		public LightBufferUpsample LightBufferUpsample;
		public LightBufferLights LightBufferLights;
		public float LargeLightScreenSize;
		public float LightIntensity;
		public int ClipBoxPieceLimit;
		public float NearPlaneFadeDistance;
		public int MaxSpotLights;
		public int MaxPointLights;
		public LightBufferTiming LightBufferTiming;
		public RenderPassEvent RenderPassEvent;

		/// <summary>
		/// The Camera Layers mask: read per camera, so nothing to apply.
		/// </summary>
		public int CameraLayers;

		/// <summary>
		/// Buffers per ring of the store's GPU copy: used when that copy is next created, so nothing to apply.
		/// </summary>
		public int DynamicBufferCount;
	}
}
#endif

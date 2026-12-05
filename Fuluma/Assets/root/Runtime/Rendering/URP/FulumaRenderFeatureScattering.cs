#if UNITY_EDITOR
using System.Runtime.InteropServices;
using Saesentsessis.Fuluma.Rendering.Lookup;

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// A <see cref="FulumaRenderFeature"/>'s light model and lookup table settings, applied together
	/// (<c>FulumaRenderFeature.ApplyScattering</c>) when any changes. 4-byte fields only, compared as memory.
	/// </summary>
	[StructLayout(LayoutKind.Sequential)]
	internal struct FulumaRenderFeatureScattering
	{
		public ScatteringPhase ScatteringPhase;
		public float ScatteringAnisotropy;
		public DistanceFalloff DistanceFalloff;
		public LampGlare LampGlare;
		public int LookupTableRows;
		public PointLightLookupAccuracy LookupTableAccuracy;
		public LookupTableBaking LookupTableBaking;
		public float LookupTableReleaseDelay;
		public LookupTableStrategy LookupTableStrategy;
	}
}
#endif

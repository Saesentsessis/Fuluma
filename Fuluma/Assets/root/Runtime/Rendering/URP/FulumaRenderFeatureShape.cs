#if UNITY_EDITOR
using System.Runtime.InteropServices;

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// The values that shape a <see cref="FulumaRenderFeature"/>'s passes: any change rebuilds them
	/// (<see cref="FulumaRenderFeatureSettings.NeedsRebuild"/>). 4-byte fields only, compared as memory.
	/// </summary>
	[StructLayout(LayoutKind.Sequential)]
	internal struct FulumaRenderFeatureShape
	{
		/// <summary>
		/// 1 once captured; 0 in the default value (no passes built yet), which then differs from any captured shape.
		/// </summary>
		public int Captured;

		public GpuBufferType GpuBufferType;

		/// <summary>
		/// 1 while the light buffer scale is below full resolution (a light buffer pass exists), else 0.
		/// </summary>
		public int Downsampled;
	}
}
#endif

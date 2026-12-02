using System.Runtime.CompilerServices;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Data
{
	/// <summary>
	/// What CPU culling needs of a point light: its bounding sphere, which is its position and range. Each point pool keeps
	/// one sphere per light next to its packed data, index-aligned, so culling streams 16 B per light.
	/// </summary>
	/// <remarks>
	/// A light that emits nothing (zero intensity, zero alpha, a black color or a zero range) gets the radius
	/// <see cref="SpotLightCullingData.DarkRadius"/>, which every frustum plane test rejects, as dark spot lights do.
	/// </remarks>
	internal static class PointLightCulling
	{
		/// <summary>
		/// Whether <paramref name="light"/> adds any light: radiance is rgb × intensity × alpha.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool Emits(in PackedPointLightData light)
			=> (float)light.Intensity > 0f && (light.PackedColor & 0xFF000000u) != 0u && (light.PackedColor & 0x00FFFFFFu) != 0u;

		/// <summary>
		/// The light's bounding sphere: center (xyz) and radius (w), the radius <see cref="SpotLightCullingData.DarkRadius"/>
		/// when it emits nothing or has no range (no volume: it would cost an instance and draw no pixel; NaN counts too).
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static float4 Sphere(in PackedPointTransformData transform, in PackedPointLightData light)
			=> new(transform.Position, Emits(light) && transform.Range > 0f ? transform.Range : SpotLightCullingData.DarkRadius);
	}
}

using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;
using UnityEngine;

namespace Saesentsessis.Fuluma.Utils
{
	/// <summary>
	/// Color packing shared with the shaders, and color helpers.
	/// </summary>
	internal static class ColorUtils
	{
		/// <summary>
		/// <paramref name="color"/> at full HSV brightness: same hue and saturation, value 1. Equals converting to HSV,
		/// setting V to 1 and converting back, since V is the largest channel and scaling all three channels keeps hue
		/// and saturation. Black becomes white. Alpha is kept.
		/// </summary>
		public static Color WithFullBrightness(Color color)
		{
			var value = math.max(color.r, math.max(color.g, color.b));
			if (value <= 0f)
				return new Color(1f, 1f, 1f, color.a);

			var scale = 1f / value;
			return new Color(color.r * scale, color.g * scale, color.b * scale, color.a);
		}

		/// <summary>
		/// Packs a color as RGBA8 in raw <see cref="Color32"/> byte order: R in the lowest byte, A in the highest
		/// (0xAABBGGRR as a little-endian uint). HLSL decodes it with <c>(c >> 0/8/16/24) &amp; 0xFF</c>.
		/// </summary>
		public static uint ToPackedRgba(Color32 color)
		{
			return UnsafeUtility.As<Color32, uint>(ref color);
		}

		/// <summary>
		/// Inverse of <see cref="ToPackedRgba"/>.
		/// </summary>
		public static Color32 FromPackedRgba(uint packed)
		{
			return UnsafeUtility.As<uint, Color32>(ref packed);
		}
	}
}

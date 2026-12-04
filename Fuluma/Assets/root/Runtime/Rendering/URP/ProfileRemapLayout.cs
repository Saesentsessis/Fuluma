using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// How the light passes lay out their textures indexed by profile slot (the remaps, the point lights' colors): rows of
	/// <see cref="Width"/> slots, slot s at (s &amp; 255, s &gt;&gt; 8), so every slot of a store
	/// (<see cref="Core.LightStore.MaxProfiles"/>) fits in 256 rows, within the 2048 texels OpenGL ES 3.0 guarantees per
	/// side. The shaders' <c>FulumaProfileRemapTexel</c> mirrors it.
	/// </summary>
	/// <remarks>
	/// A texture of one row is only as wide as it needs to be (a power of two): slot s is then texel s too. Row-major, so a
	/// remap's texel index is the slot itself.
	/// </remarks>
	internal static class ProfileRemapLayout
	{
		/// <summary>
		/// Slots per row, and its log2.
		/// </summary>
		public const int Width = 256;
		public const int Shift = 8;

		/// <summary>
		/// Width of a texture holding <paramref name="slots"/> slots.
		/// </summary>
		public static int WidthFor(int slots) => slots <= Width ? math.ceilpow2(math.max(slots, 1)) : Width;

		/// <summary>
		/// Rows of slots a texture holding <paramref name="slots"/> slots needs.
		/// </summary>
		public static int RowsFor(int slots) => (math.max(slots, 1) + Width - 1) >> Shift;

		/// <summary>
		/// Texel index of slot <paramref name="slot"/>'s row <paramref name="row"/> (of <paramref name="rowsPerSlot"/>
		/// interleaved rows per row of slots) in a texture <paramref name="width"/> texels wide.
		/// </summary>
		public static int TexelOf(int slot, int width, int rowsPerSlot, int row)
			=> ((slot >> Shift) * rowsPerSlot + row) * width + (slot & (Width - 1));

		/// <summary>
		/// Makes <paramref name="texture"/> hold <paramref name="slots"/> slots of <paramref name="rowsPerSlot"/> rows each
		/// (recreated, point-filtered and clamped, when it is missing or too small).
		/// </summary>
		/// <returns>Whether it was recreated.</returns>
		public static bool Ensure(ref Texture2D texture, int slots, int rowsPerSlot, GraphicsFormat format, string name)
		{
			var width = WidthFor(slots);
			var height = RowsFor(slots) * rowsPerSlot;
			if (texture != null && texture.width >= width && texture.height >= height)
				return false;

			CoreUtils.Destroy(texture);
			texture = new Texture2D(width, height, format, TextureCreationFlags.None)
			{
				name = name,
				hideFlags = HideFlags.HideAndDontSave,
				filterMode = FilterMode.Point,
				wrapMode = TextureWrapMode.Clamp
			};
			return true;
		}
	}
}

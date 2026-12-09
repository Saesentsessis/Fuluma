namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// Layout of the light records and the clip box table the constant-buffer path uploads (GPU side:
	/// <c>Shaders/Analytical/SpotLight/FulumaSpotLightStorage.hlsl</c>). A row is a <c>float4</c> (16 B).
	/// </summary>
	/// <remarks>
	/// Records follow the culler's compact draw layout, slot by slot. In a slot, the lights drawn without clip boxes come
	/// first at <see cref="PlainRows"/> each (transform, light data), the rest at <see cref="ClipRows"/> each (plus the box
	/// references and 8 B of padding): the same stride the shader variant drawing them reads.
	/// </remarks>
	internal static class SpotLightRecords
	{
		/// <summary>
		/// Rows per light drawn by the plain variant: transform, light data.
		/// </summary>
		public const int PlainRows = 2;

		/// <summary>
		/// Rows per light drawn by a clip box variant: transform, light data, box references.
		/// </summary>
		public const int ClipRows = 3;

		/// <summary>
		/// Rows per clip box in the table: the world-to-box matrix's three rows.
		/// </summary>
		public const int BoxRows = 3;

		public const int RowBytes = 16;

		/// <summary>
		/// Boxes one table window holds (341 for 16 KB, 1365 for 64 KB), the empty box in table box 0 included: the shader
		/// declares this many rows' worth.
		/// </summary>
		public static int BoxCapacity(int windowRows) => windowRows / BoxRows;

		/// <summary>
		/// Distinct boxes a camera's visible lights can use (340 for 16 KB, 1364 for 64 KB): the table less its empty box.
		/// </summary>
		public static int ClipBoxLimit(int windowRows) => BoxCapacity(windowRows) - 1;

		/// <summary>
		/// Row of a slot's <paramref name="local"/>-th light, its first <paramref name="plainCount"/> lights taking
		/// <see cref="PlainRows"/> rows and the rest <see cref="ClipRows"/>.
		/// </summary>
		public static int RowInSlot(int local, int plainCount)
			=> local < plainCount ? local * PlainRows : plainCount * PlainRows + (local - plainCount) * ClipRows;
	}
}

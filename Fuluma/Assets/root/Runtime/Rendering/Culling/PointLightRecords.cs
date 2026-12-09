namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// Layout of the point light records and the clip box table the constant-buffer path uploads (GPU side:
	/// <c>Shaders/Analytical/PointLight/FulumaPointLightStorage.hlsl</c>). A row is a <c>float4</c> (16 B).
	/// </summary>
	/// <remarks>
	/// Records follow the culler's compact draw layout, one light after the other, <see cref="Rows"/> each: the transform
	/// (position, range), then the light data (color, intensity and profile) with the clip box references in its spare
	/// half (zw). Every light has the same stride, clipped or not, so a light's first row is twice its compact index.
	/// </remarks>
	internal static class PointLightRecords
	{
		/// <summary>
		/// Rows per light: transform; light data with the clip box references.
		/// </summary>
		public const int Rows = 2;

		/// <summary>
		/// A record's light data row, from its first row: color and intensity / profile in xy, the clip box references in zw.
		/// </summary>
		public const int DataRow = 1;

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
		/// The first record row of the light at <paramref name="compactIndex"/> in the draw layout.
		/// </summary>
		public static int Row(int compactIndex) => compactIndex * Rows;
	}
}

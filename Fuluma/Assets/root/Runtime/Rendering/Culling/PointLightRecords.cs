namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// Layout of the point light records and the clip box table the constant-buffer path uploads (GPU side:
	/// <c>Shaders/Analytical/PointLight/FulumaPointLightStorage.hlsl</c>). A row is a <c>float4</c> (16 B).
	/// </summary>
	/// <remarks>
	/// Records follow the culler's compact draw layout, one light after the other, <see cref="Rows"/> each: the transform
	/// (position, range), then the light data (color, halves) with the clip box references in its last 8 B. Every light
	/// has the same stride, clipped or not, so a light's first row is twice its compact index.
	/// </remarks>
	internal static class PointLightRecords
	{
		/// <summary>
		/// Rows per light: transform; light data and clip box references.
		/// </summary>
		public const int Rows = 2;

		/// <summary>
		/// Rows per clip box in the table: the world-to-box matrix's three rows.
		/// </summary>
		public const int BoxRows = 3;

		public const int RowBytes = 16;

		/// <summary>
		/// Boxes one table window holds (341 for 16 KB, 1365 for 64 KB): the shader declares this many rows' worth.
		/// </summary>
		public static int BoxCapacity(int windowRows) => windowRows / BoxRows;

		/// <summary>
		/// The first record row of the light at <paramref name="compactIndex"/> in the draw layout.
		/// </summary>
		public static int Row(int compactIndex) => compactIndex * Rows;
	}
}

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// What a lookup table holds (<see cref="LookupTableRegistry"/>). The kind decides the table's axes, format and bake;
	/// light types whose emitter is a point share <see cref="PointChord"/>. Emitters of other shapes (discs, rectangles)
	/// will add their own kinds.
	/// </summary>
	internal enum LookupTableKind : byte
	{
		/// <summary>
		/// The point emitter's chord table Q(h, phi) (<see cref="PointLightChordTable"/>): the whole chord of a point light,
		/// the inner cone of a spot light, any piece of a ray inside a hard-edged mask.
		/// </summary>
		PointChord = 0,

		/// <summary>
		/// Its Blend-weighted companion for two-color gradient profiles (<see cref="LightProfileColorMode.TwoColorGradient"/>).
		/// </summary>
		PointGradient = 1
	}
}

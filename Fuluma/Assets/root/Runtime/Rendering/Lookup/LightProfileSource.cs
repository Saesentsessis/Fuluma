namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// What a <see cref="LightProfile"/> bakes its lookup tables from.
	/// </summary>
	public enum LightProfileSource
	{
		/// <summary>
		/// The light model: Henyey-Greenstein's <see cref="LightProfile.Anisotropy"/> with the render feature's distance
		/// falloff and lamp glare.
		/// </summary>
		Model = 0,

		/// <summary>
		/// The model with an authored radial profile (<see cref="LightProfile.RadialProfile"/>) in place of the distance
		/// falloff's window.
		/// </summary>
		Curve = 1,

		/// <summary>
		/// A texture the user provides (<see cref="LightProfile.RawTable"/>): for point lights, the chord table itself, in
		/// the documented format (Documentation~/LightProfile.md). Resampled into the table's size; nothing checks that it
		/// makes sense.
		/// </summary>
		RawTable = 2
	}
}

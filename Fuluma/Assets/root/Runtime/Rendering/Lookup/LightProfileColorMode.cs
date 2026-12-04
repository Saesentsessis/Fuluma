namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// How a <see cref="LightProfile"/> colors its glow, on top of the light's own color.
	/// </summary>
	public enum LightProfileColorMode
	{
		/// <summary>
		/// The light's own color everywhere.
		/// </summary>
		None = 0,

		/// <summary>
		/// A core color mixed into an edge color by a blend curve over the distance from the lamp
		/// (<see cref="LightProfile.CoreColor"/>, <see cref="LightProfile.EdgeColor"/>, <see cref="LightProfile.ColorBlend"/>).
		/// Exact along every view ray: a second lookup table holds the blend-weighted integral.
		/// </summary>
		TwoColorGradient = 1
	}
}

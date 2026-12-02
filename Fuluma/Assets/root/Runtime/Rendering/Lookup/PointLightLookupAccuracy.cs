namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// How the point light lookup table lays out its columns (feature-wide: every slice and shader variant follow it). Each
	/// row's columns follow its own chord through the light, so no viewpoint sees rings (a camera inside a light looking
	/// away from its lamp, or a surface inside a light); the layouts differ in how they spread the columns along the chord.
	/// </summary>
	/// <remarks>
	/// Point fragment shader cost (DXBC, default variant): sqrt 84 instructions, asinh 103. The angle and log layouts
	/// measured against them are archived (Fuluma/Assets/Archive/PointLightColumnLayouts; docs/dev/LookupTextures.md,
	/// "Per-row chord columns").
	/// </remarks>
	public enum PointLightLookupAccuracy
	{
		/// <summary>
		/// Uniform in sqrt(|u| / u_edge) (u = s / H): the cheapest, the most columns toward the sphere's edge; rays passing
		/// very close to a Point lamp (Lamp Glare) get few columns at their peak. The default.
		/// </summary>
		SqrtChordColumns = 0,

		/// <summary>
		/// Uniform in asinh(4u): denser at the ray's closest point to the lamp, so rays near a Point lamp are more accurate,
		/// for an asinh per ray and per chord end, about a fifth more point light shading
		/// (<c>_FULUMA_ACCURATE_CHORD_COLUMNS</c>).
		/// </summary>
		AccurateChordColumns = 1
	}
}

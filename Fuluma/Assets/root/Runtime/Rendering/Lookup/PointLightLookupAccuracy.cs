namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// How the point light lookup table lays out its columns (feature-wide: every slice and shader variant follow it).
	/// </summary>
	/// <remarks>
	/// The chord layouts give each row's columns its own chord through the light, so a camera inside a light looking away
	/// from its lamp sees no rings; they differ in how they spread the columns along the chord and in shader cost (being
	/// compared: docs/dev/LookupTextures.md, "Per-row chord columns"). Point fragment shader cost (DXBC, default variant):
	/// angle 89 instructions, asinh 103, log 93, sqrt 84.
	/// </remarks>
	public enum PointLightLookupAccuracy
	{
		/// <summary>
		/// The columns follow the angle seen from the lamp, the same for every row. A camera inside a light looking away from
		/// its lamp, or a surface inside a light between the camera and the lamp, can show rings (the outer part of rays
		/// passing close to the lamp gets few columns); a little dearer than <see cref="SqrtChordColumns"/>.
		/// </summary>
		FastAngleColumns = 0,

		/// <summary>
		/// Each row's columns follow its own chord, uniform in asinh(4u) (u = s / H). Accurate from every viewpoint, for an
		/// asinh per ray and per chord end (<c>_FULUMA_ACCURATE_CHORD_COLUMNS</c>).
		/// </summary>
		AccurateChordColumns = 1,

		/// <summary>
		/// Each row's columns follow its own chord, uniform in log(1 + 4|u|): asinh's shape without its square root, as
		/// accurate, for a few percent more than the angle columns (<c>_FULUMA_LOG_CHORD_COLUMNS</c>).
		/// </summary>
		LogChordColumns = 2,

		/// <summary>
		/// Each row's columns follow its own chord, uniform in sqrt(|u| / u_edge): cheaper than the angle columns, the most
		/// columns toward the sphere's edge; rays passing very close to a Point lamp (Lamp Glare) get few columns at their
		/// peak (<c>_FULUMA_SQRT_CHORD_COLUMNS</c>). The default.
		/// </summary>
		SqrtChordColumns = 3
	}
}

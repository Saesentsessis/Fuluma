namespace Saesentsessis.Fuluma.Rendering.Proxy
{
	/// <summary>
	/// How accurately a proxy LOD's lights are shaded (<see cref="SpotLightProxyDescriptor.Quality"/>), shared by every
	/// light type. Each LOD draws with its own shader variant, so far lights, which needn't look perfect, can take a
	/// cheaper path than close ones. Lights the camera is inside or near always draw with LOD 0, and so with its
	/// quality.
	/// </summary>
	public enum LightQuality
	{
		/// <summary>
		/// The full model: the view ray inside the light is split into a few parts (for a spot light, at the inner cone),
		/// each integrated with three samples.
		/// </summary>
		Accurate = 0,

		/// <summary>
		/// One sample per ray (per clip box piece), with the falloff averaged in closed form: about half the pixel cost of
		/// <see cref="Accurate"/>. For a spot light, a few percent off from outside its cone and dimmer from inside it
		/// (up to ~40% where the beam is long).
		/// </summary>
		Fast = 1
	}
}

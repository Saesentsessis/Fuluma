namespace Saesentsessis.Fuluma.Rendering.Proxy
{
	/// <summary>
	/// How accurately a proxy LOD's lights are shaded (<see cref="SpotLightProxyDescriptor.Quality"/>). Each LOD draws
	/// with its own shader variant, so far lights, which needn't look perfect, can take a cheaper path than close ones.
	/// Lights the camera is inside or near always draw with LOD 0, and so with its quality.
	/// </summary>
	public enum SpotLightQuality
	{
		/// <summary>
		/// The full model: the view ray is split at the inner cone and each part is integrated with three samples.
		/// </summary>
		Accurate = 0,

		/// <summary>
		/// One sample per ray (per clip box piece), with the angular falloff averaged in closed form: about half the pixel
		/// cost of <see cref="Accurate"/>. A few percent off from outside a light's cone; seen from inside the cone,
		/// lights look dimmer (up to ~40% where the beam is long).
		/// </summary>
		Fast = 1
	}
}

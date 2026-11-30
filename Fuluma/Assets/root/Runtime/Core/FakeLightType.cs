namespace Saesentsessis.Fuluma.Core
{
	/// <summary>
	/// Kind of fake light a <see cref="LightHandle"/> refers to.
	/// </summary>
	public enum FakeLightType : byte
	{
		/// <summary>
		/// A fake spot light (<see cref="Data.SpotLightData"/>).
		/// </summary>
		Spot = 0,

		/// <summary>
		/// A fake point light (<see cref="Data.PointLightData"/>).
		/// </summary>
		Point = 1
	}
}

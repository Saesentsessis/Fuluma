namespace Saesentsessis.Fuluma.Data
{
	/// <summary>
	/// Packed light data that names a light profile (an index into the render feature's profile list of its light type, 0
	/// for the Scattering settings): what culling's class partition reads (<c>LightClassJob</c>).
	/// </summary>
	internal interface IProfiledLightData
	{
		ushort Profile { get; }
	}
}

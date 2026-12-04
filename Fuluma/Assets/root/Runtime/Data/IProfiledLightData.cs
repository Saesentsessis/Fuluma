namespace Saesentsessis.Fuluma.Data
{
	/// <summary>
	/// Packed light data that names a light profile (its slot in the store's profile table, 0 for none: the Scattering
	/// settings): what culling's class partition reads (<c>LightClassJob</c>).
	/// </summary>
	internal interface IProfiledLightData
	{
		ushort Profile { get; }
	}
}

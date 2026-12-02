namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// A column layout's walk along one row's integration nodes (<see cref="PointLightChordBake.IntegrateRow{TWalk}"/>).
	/// </summary>
	internal interface IPointLightChordColumnWalk
	{
		/// <summary>
		/// The integrand times dphi/dx at the next node: x = -1 at the first call, then one
		/// <see cref="PointLightChordBake.NodeStep"/> further per call.
		/// </summary>
		double Next(in PointLightChordIntegrand integrand);
	}
}

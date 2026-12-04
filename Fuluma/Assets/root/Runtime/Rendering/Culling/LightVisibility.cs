namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// What culling decides for one light, of any type (<see cref="SpotLightCullingJob"/>, <see cref="PointLightCullingJob"/>).
	/// </summary>
	internal enum LightVisibility : byte
	{
		/// <summary>
		/// No part of the light's volume is in the frustum: not drawn.
		/// </summary>
		Culled,

		/// <summary>
		/// The camera may touch the proxy: shader pass 0 (back faces, no depth test).
		/// </summary>
		Inside,

		/// <summary>
		/// The camera is clearly outside the proxy: shader pass 1 (front faces, depth-tested).
		/// </summary>
		Outside
	}
}

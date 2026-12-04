namespace Saesentsessis.Fuluma.Rendering.Proxy
{
	/// <summary>
	/// The sphere mesh a point light proxy LOD is made of (<see cref="PointLightProxyDescriptor.Mesh"/>).
	/// </summary>
	public enum PointLightProxyMesh
	{
		/// <summary>
		/// A subdivided octahedron moved onto the sphere: <see cref="PointLightProxyDescriptor.Resolution"/> vertices
		/// added inside each of its edges, 4n² + 2 vertices for n = resolution + 1 (6, 18, 38, 66, 102, ...). The most even
		/// sphere for its vertex count, so it hugs the light tightest from 38 vertices on.
		/// </summary>
		Octahedron = 0,

		/// <summary>
		/// Rings of vertices from the equator to the poles (<see cref="PointLightProxyDescriptor.BandResolutions"/>, one
		/// half's rings), the lower half the upper one reflected through the centre. Fills the octahedron's vertex-count
		/// gaps (for example 8, 6, 4: 30 vertices) but fits worse as rings are added.
		/// </summary>
		Banded = 1
	}
}

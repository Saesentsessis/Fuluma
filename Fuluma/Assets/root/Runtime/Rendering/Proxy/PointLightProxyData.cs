using Saesentsessis.MeshGeneration.Shapes;
using Saesentsessis.Rendering.Buffers;

namespace Saesentsessis.Fuluma.Rendering.Proxy
{
	/// <summary>
	/// One point light proxy LOD of a <see cref="PointLightProxyArrayData"/>: its mesh, switch size and quality. A banded
	/// LOD's rings are a range of the array's band resolutions.
	/// </summary>
	internal struct PointLightProxyData
	{
		public PointLightProxyMesh Mesh;

		/// <summary>
		/// <see cref="PointLightProxyMesh.Octahedron"/>: vertices added inside each octahedron edge.
		/// </summary>
		public int Resolution;

		/// <summary>
		/// <see cref="PointLightProxyMesh.Octahedron"/>: how the vertices are moved onto the sphere.
		/// </summary>
		public OctahedronSphereMapping Mapping;

		/// <summary>
		/// <see cref="PointLightProxyMesh.Banded"/>: this LOD's range of <see cref="PointLightProxyArrayData.BandResolutions"/>.
		/// </summary>
		public BufferRange Bands;

		/// <summary>
		/// Smallest screen size (bounding-sphere diameter over screen height) drawn with this LOD.
		/// </summary>
		public float ScreenSize;

		public LightQuality Quality;
	}
}

using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Proxy
{
	/// <summary>
	/// Every proxy LOD of a <see cref="SpotLightProxyArrayDescriptor"/>, built by <see cref="SpotLightProxyMeshBuilder"/>:
	/// one mesh with one submesh per LOD (finest first), each LOD's shape for the vertex shader, the screen sizes culling
	/// switches LODs at, and each LOD's shading quality.
	/// </summary>
	/// <remarks>The owner destroys <see cref="Mesh"/>.</remarks>
	internal readonly struct SpotLightProxyLods
	{
		/// <summary>
		/// The proxy mesh: one submesh per LOD.
		/// </summary>
		public readonly Mesh Mesh;

		/// <summary>
		/// Per LOD, how the vertex shader widens and inflates it around a light.
		/// </summary>
		public readonly SpotLightProxyShape[] Shapes;

		/// <summary>
		/// Smallest screen size (bounding-sphere diameter over screen height) drawn with each LOD, non-increasing.
		/// </summary>
		public readonly float[] ScreenSizes;

		/// <summary>
		/// How accurately each LOD's lights are shaded.
		/// </summary>
		public readonly SpotLightQuality[] Qualities;

		public SpotLightProxyLods(Mesh mesh, SpotLightProxyShape[] shapes, float[] screenSizes, SpotLightQuality[] qualities)
		{
			Mesh = mesh;
			Shapes = shapes;
			ScreenSizes = screenSizes;
			Qualities = qualities;
		}

		public int Count => Shapes?.Length ?? 0;
	}
}

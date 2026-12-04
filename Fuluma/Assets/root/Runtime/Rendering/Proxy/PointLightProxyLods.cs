using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Proxy
{
	/// <summary>
	/// Every point light proxy LOD, built by <see cref="PointLightProxyMeshBuilder"/>: one mesh with one submesh per LOD
	/// (finest first), already inflated to enclose the unit sphere, the screen sizes culling switches LODs at, and each
	/// LOD's shading quality.
	/// </summary>
	/// <remarks>The owner destroys <see cref="Mesh"/>.</remarks>
	internal readonly struct PointLightProxyLods
	{
		/// <summary>
		/// The proxy mesh: one submesh per LOD, each enclosing the unit sphere (the vertex shader scales it by the range).
		/// </summary>
		public readonly Mesh Mesh;

		/// <summary>
		/// The factor each LOD's vertices were scaled by so its flat faces enclose the unit sphere.
		/// </summary>
		public readonly float[] Inflations;

		/// <summary>
		/// Smallest screen size (bounding-sphere diameter over screen height) drawn with each LOD, non-increasing.
		/// </summary>
		public readonly float[] ScreenSizes;

		/// <summary>
		/// How accurately each LOD's lights are shaded.
		/// </summary>
		public readonly LightQuality[] Qualities;

		public PointLightProxyLods(Mesh mesh, float[] inflations, float[] screenSizes, LightQuality[] qualities)
		{
			Mesh = mesh;
			Inflations = inflations;
			ScreenSizes = screenSizes;
			Qualities = qualities;
		}

		public int Count => Inflations?.Length ?? 0;
	}
}

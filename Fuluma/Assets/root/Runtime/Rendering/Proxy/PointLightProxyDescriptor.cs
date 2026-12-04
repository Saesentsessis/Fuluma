using System;
using Saesentsessis.MeshGeneration.Shapes;
using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Proxy
{
	/// <summary>
	/// One point light proxy LOD: the sphere mesh it is made of and when it's used.
	/// </summary>
	[Serializable]
	public class PointLightProxyDescriptor
	{
		/// <summary>
		/// Largest <see cref="Resolution"/>: 4358 vertices, far more than a proxy needs.
		/// </summary>
		public const int MaxResolution = 32;

		/// <summary>
		/// An octahedron LOD (<see cref="OctahedronSphereMapping.CubicWarp"/>) used from <paramref name="screenSize"/> on.
		/// </summary>
		/// <param name="screenSize">See <see cref="ScreenSize"/>.</param>
		/// <param name="resolution">See <see cref="Resolution"/>.</param>
		/// <param name="quality">See <see cref="Quality"/>.</param>
		public static PointLightProxyDescriptor Octahedron(float screenSize, int resolution,
			LightQuality quality = LightQuality.Accurate)
			=> new(screenSize, quality, PointLightProxyMesh.Octahedron, resolution, OctahedronSphereMapping.CubicWarp, null);

		/// <summary>
		/// A banded LOD used from <paramref name="screenSize"/> on.
		/// </summary>
		/// <param name="screenSize">See <see cref="ScreenSize"/>.</param>
		/// <param name="quality">See <see cref="Quality"/>.</param>
		/// <param name="bandResolutions">See <see cref="BandResolutions"/>.</param>
		public static PointLightProxyDescriptor Banded(float screenSize, LightQuality quality, params int[] bandResolutions)
			=> new(screenSize, quality, PointLightProxyMesh.Banded, 0, OctahedronSphereMapping.CubicWarp, bandResolutions);

		[Tooltip("Smallest screen size (light's bounding-sphere diameter over the screen height) drawn with this LOD; smaller lights use the next one. Ignored on the last LOD.")]
		[SerializeField, Min(0f)] private float screenSize;

		[Tooltip("How accurately this LOD's point lights are shaded in closed form (the render feature's Point Light Lookup Table off, lights without a profile) with Henyey-Greenstein scattering: Accurate samples the phase 5 times per ray, Fast 3 times. Lights drawn through the lookup table, and isotropic scattering, ignore it.")]
		[SerializeField] private LightQuality quality;

		[Tooltip("Octahedron: a subdivided octahedron, the tightest sphere for its vertex count. Banded: rings of vertices, to fill the octahedron's vertex-count gaps.")]
		[SerializeField] private PointLightProxyMesh mesh;

		[Tooltip("Vertices added inside each octahedron edge: 0 is the bare octahedron (6 vertices), then 18, 38, 66, 102 vertices.")]
		[SerializeField, Range(0, MaxResolution)] private int resolution;

		[Tooltip("How the octahedron's vertices are moved onto the sphere. Cubic Warp: the most even edge lengths. Equal Area: every triangle covers the same area.")]
		[SerializeField] private OctahedronSphereMapping mapping;

		[Tooltip("Vertices per ring of one half, from the equator toward the pole. At least 3 each.")]
		[SerializeField, Range(3, 256)] private int[] bandResolutions;

		internal PointLightProxyDescriptor(float screenSize, LightQuality quality, PointLightProxyMesh mesh, int resolution,
			OctahedronSphereMapping mapping, int[] bandResolutions)
		{
			this.screenSize = screenSize;
			this.quality = quality;
			this.mesh = mesh;
			this.resolution = resolution;
			this.mapping = mapping;
			this.bandResolutions = bandResolutions ?? Array.Empty<int>();
		}

		/// <summary>
		/// Smallest screen size (bounding-sphere diameter over screen height) drawn with this LOD.
		/// </summary>
		public float ScreenSize => screenSize;

		/// <summary>
		/// How accurately this LOD's lights are shaded in closed form (unprofiled lights with the render feature's
		/// <c>UsePointLightLookupTable</c> off) with Henyey-Greenstein scattering: Accurate integrates the phase with 5
		/// samples per ray, Fast with 3. Lights drawn through the lookup table, and isotropic scattering, ignore it.
		/// </summary>
		public LightQuality Quality => quality;

		/// <summary>
		/// The sphere mesh this LOD is made of; it decides which of the fields below apply.
		/// </summary>
		public PointLightProxyMesh Mesh => mesh;

		/// <summary>
		/// <see cref="PointLightProxyMesh.Octahedron"/>: vertices added inside each octahedron edge.
		/// </summary>
		public int Resolution => resolution;

		/// <summary>
		/// <see cref="PointLightProxyMesh.Octahedron"/>: how the vertices are moved onto the sphere.
		/// </summary>
		public OctahedronSphereMapping Mapping => mapping;

		/// <summary>
		/// <see cref="PointLightProxyMesh.Banded"/>: vertices per ring of one half, from the equator toward the pole.
		/// </summary>
		public ReadOnlySpan<int> BandResolutions => bandResolutions;
	}
}

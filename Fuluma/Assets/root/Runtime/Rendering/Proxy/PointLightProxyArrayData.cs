using System;
using Saesentsessis.MeshGeneration.Shapes;
using Saesentsessis.Rendering.Buffers;
using Unity.Collections;

namespace Saesentsessis.Fuluma.Rendering.Proxy
{
	/// <summary>
	/// Every point light proxy LOD in native memory, for mesh generation: one <see cref="PointLightProxyData"/> per LOD
	/// and the band resolutions of the banded LODs, back to back.
	/// </summary>
	/// <remarks>
	/// The caller owns it and must <see cref="Dispose"/> it. Instances only live while the proxy mesh is built (no
	/// shared static instance, for the reasons given on <see cref="SpotLightProxyArrayData"/>).
	/// </remarks>
	internal struct PointLightProxyArrayData : IDisposable
	{
		/// <summary>
		/// Creates the built-in LOD set used when no <see cref="PointLightProxyArrayDescriptor"/> is assigned: octahedron
		/// resolutions 3, 2 and 1 (66, 38 and 18 vertices), every LOD <see cref="LightQuality.Accurate"/>.
		/// </summary>
		/// <param name="allocator">Allocator of the result's arrays; the caller disposes the result.</param>
		public static PointLightProxyArrayData CreateDefault(Allocator allocator)
		{
			var lods = new NativeArray<PointLightProxyData>(3, allocator);
			lods[0] = Octahedron(3, 0.25f);
			lods[1] = Octahedron(2, 0.08f);
			lods[2] = Octahedron(1, 0f);

			return new PointLightProxyArrayData(lods, new NativeArray<int>(0, allocator));

			static PointLightProxyData Octahedron(int resolution, float screenSize) => new()
			{
				Mesh = PointLightProxyMesh.Octahedron,
				Resolution = resolution,
				Mapping = OctahedronSphereMapping.CubicWarp,
				ScreenSize = screenSize,
				Quality = LightQuality.Accurate
			};
		}

		private NativeArray<PointLightProxyData> _lods;
		private NativeArray<int> _bandResolutions;

		/// <summary>
		/// Takes ownership of both arrays: <see cref="Dispose"/> frees them.
		/// </summary>
		/// <param name="lods">Every LOD, finest first.</param>
		/// <param name="bandResolutions">The banded LODs' ring resolutions, back to back.</param>
		public PointLightProxyArrayData(NativeArray<PointLightProxyData> lods, NativeArray<int> bandResolutions)
		{
			_lods = lods;
			_bandResolutions = bandResolutions;
		}

		/// <summary>
		/// Whether either array is allocated (false on <c>default</c> and after <see cref="Dispose"/>).
		/// </summary>
		public readonly bool IsCreated => _lods.IsCreated || _bandResolutions.IsCreated;

		/// <summary>
		/// Number of LODs.
		/// </summary>
		public readonly int Length => _lods.Length;

		/// <summary>
		/// LOD <paramref name="index"/> (0 = finest).
		/// </summary>
		public readonly PointLightProxyData this[int index] => _lods[index];

		internal readonly NativeArray<PointLightProxyData> Lods => _lods;

		internal readonly NativeArray<int> BandResolutions => _bandResolutions;

		/// <summary>
		/// A banded LOD's ring resolutions as a sub-array of the owned memory (valid until <see cref="Dispose"/>).
		/// </summary>
		public readonly NativeArray<int> GetBandResolutions(int index)
		{
			var bands = _lods[index].Bands;
			return _bandResolutions.GetSubArray(bands.Index, bands.Length);
		}

		/// <summary>
		/// Frees both arrays. Safe to call more than once and on <c>default</c>.
		/// </summary>
		public void Dispose()
		{
			if (_lods.IsCreated)
				_lods.Dispose();

			if (_bandResolutions.IsCreated)
				_bandResolutions.Dispose();

			this = default;
		}
	}
}

using System;
using Saesentsessis.Rendering.Buffers;
using Unity.Collections;
using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Proxy
{
	/// <summary>
	/// The proxy mesh LODs fake point lights are drawn with: per LOD the sphere mesh (an octahedron of some resolution,
	/// or rings of vertices), the screen size from which it is used and how accurately its lights are shaded. Without
	/// one, a built-in set of three octahedron LODs is used.
	/// </summary>
	[CreateAssetMenu(fileName = "New Point Light Proxy Array", menuName = "Saesentsessis/Fuluma/Point Light Proxy Array Descriptor")]
	public class PointLightProxyArrayDescriptor : ScriptableObject
	{
		/// <summary>
		/// Most LODs culling can sort lights into.
		/// </summary>
		public const int MaxLodCount = 8;

		[Tooltip("Proxy LODs, finest first, with non-increasing screen sizes. A light uses the first LOD whose screen size it reaches; the last LOD takes every smaller light. At most 8 LODs are used.")]
		[SerializeField] private PointLightProxyDescriptor[] lods =
		{
			PointLightProxyDescriptor.Octahedron(0.3f, 3),
			PointLightProxyDescriptor.Octahedron(0.15f, 2),
			PointLightProxyDescriptor.Octahedron(0.06f, 1),
			PointLightProxyDescriptor.Octahedron(0f, 0)
		};

		/// <summary>
		/// Number of LODs in the asset (culling uses at most <see cref="MaxLodCount"/>).
		/// </summary>
		public int LodCount => lods.Length;

		/// <summary>
		/// The LODs, finest first.
		/// </summary>
		public ReadOnlySpan<PointLightProxyDescriptor> Lods => lods;

		/// <summary>
		/// Copies the LODs into native memory. The caller owns the result and must dispose it.
		/// </summary>
		/// <param name="allocator">Allocator of the result's arrays.</param>
		internal PointLightProxyArrayData CreateData(Allocator allocator)
		{
			var bandCount = 0;
			foreach (var lod in lods)
			{
				if (lod != null && lod.Mesh == PointLightProxyMesh.Banded)
					bandCount += lod.BandResolutions.Length;
			}

			var data = new PointLightProxyArrayData(
				new NativeArray<PointLightProxyData>(lods.Length, allocator),
				new NativeArray<int>(bandCount, allocator, NativeArrayOptions.UninitializedMemory));

			try
			{
				CopyLods(data);
				return data;
			}
			catch
			{
				data.Dispose();
				throw;
			}
		}

		/// <summary>
		/// Replaces the LODs (tests).
		/// </summary>
		internal void SetLods(PointLightProxyDescriptor[] value) => lods = value;

		/// <summary>
		/// A hash of every LOD's values (<see cref="ProxyLodsKey"/>): a rebuilt render pass reuses its predecessor's proxy
		/// mesh only while it matches, so an edited asset is built again.
		/// </summary>
		internal int ContentHash()
		{
			var hash = new HashCode();
			hash.Add(lods.Length);
			foreach (var lod in lods)
			{
				if (lod == null)
				{
					hash.Add(-1);
					continue;
				}

				hash.Add(lod.ScreenSize);
				hash.Add(lod.Quality);
				hash.Add(lod.Mesh);
				hash.Add(lod.Resolution);
				hash.Add(lod.Mapping);
				hash.Add(lod.BandResolutions.Length);
				foreach (var resolution in lod.BandResolutions)
					hash.Add(resolution);
			}

			return hash.ToHashCode();
		}

		/// <summary>
		/// Writes each LOD and the banded LODs' rings back to back. A missing entry fails here, like a LOD without bands
		/// fails in the mesh builder: the caller falls back to the built-in LODs.
		/// </summary>
		private void CopyLods(in PointLightProxyArrayData data)
		{
			var entries = data.Lods; // views of the same memory
			var bands = data.BandResolutions;
			var offset = 0;

			for (var i = 0; i < lods.Length; i++)
			{
				var lod = lods[i] ?? throw new ArgumentException($"Point light proxy LOD {i} is missing.");
				var entry = new PointLightProxyData
				{
					Mesh = lod.Mesh,
					Resolution = lod.Resolution,
					Mapping = lod.Mapping,
					ScreenSize = lod.ScreenSize,
					Quality = lod.Quality
				};

				if (lod.Mesh == PointLightProxyMesh.Banded)
				{
					var source = lod.BandResolutions;
					for (var band = 0; band < source.Length; band++)
						bands[offset + band] = source[band];

					entry.Bands = new BufferRange(offset, source.Length);
					offset += source.Length;
				}

				entries[i] = entry;
			}
		}
	}
}

using System;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Rendering.Buffers;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Proxy
{
	/// <summary>
	/// The proxy mesh LODs fake spot lights are drawn with: per LOD the vertex rings of its cap, the screen size from
	/// which it is used and how accurately its lights are shaded. Assigned to the Fuluma renderer feature; without one, a built-in set of three LODs is used.
	/// </summary>
	[CreateAssetMenu(fileName = "New Spot Light Proxy Array", menuName = "Saesentsessis/Fuluma/Spot Light Proxy Array Descriptor")]
	public class SpotLightProxyArrayDescriptor : ScriptableObject
	{
		/// <summary>
		/// Most LODs culling can sort lights into.
		/// </summary>
		public const int MaxLodCount = 8;

		/// <summary>
		/// Finest first. Culling picks the first LOD whose screen size the light reaches; at most
		/// <see cref="MaxLodCount"/> are used.
		/// </summary>
		[Tooltip("Proxy LODs, finest first, with non-increasing screen sizes. A light uses the first LOD whose screen size it reaches; the last LOD takes every smaller light. At most 8 LODs are used.")]
		[SerializeField] private SpotLightProxyDescriptor[] lods =
		{
			new(0.3f, 16, 12, 9, 7, 4),
			new(0.15f, 12, 9, 7, 4),
			new(0.06f, 10, 7, 4),
			new(0.02f, 6, 4),
			new(0f, 3)
		};

		/// <summary>
		/// Number of LODs in the asset (culling uses at most <see cref="MaxLodCount"/>).
		/// </summary>
		public int LodCount => lods.Length;

		/// <summary>
		/// The LODs, finest first.
		/// </summary>
		public ReadOnlySpan<SpotLightProxyDescriptor> Lods => lods;

		/// <summary>
		/// Copies the LODs into native memory. The caller owns the result and must dispose it.
		/// </summary>
		/// <param name="allocator">Allocator of the result's arrays.</param>
		/// <returns>Every LOD's band resolutions, range, screen size and quality.</returns>
		internal SpotLightProxyArrayData CreateData(Allocator allocator)
		{
			var data = new SpotLightProxyArrayData(
				new NativeArray<int>(CountBands(), allocator, NativeArrayOptions.UninitializedMemory),
				new NativeArray<BufferRange>(lods.Length, allocator, NativeArrayOptions.UninitializedMemory),
				new NativeArray<float>(lods.Length, allocator, NativeArrayOptions.UninitializedMemory),
				new NativeArray<LightQuality>(lods.Length, allocator, NativeArrayOptions.UninitializedMemory));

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
		internal void SetLods(SpotLightProxyDescriptor[] value) => lods = value;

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
				hash.Add(lod.BandResolutions.Length);
				foreach (var resolution in lod.BandResolutions)
					hash.Add(resolution);
			}

			return hash.ToHashCode();
		}

		private int CountBands()
		{
			var count = 0;

			// A missing entry adds nothing here; CopyLods rejects it.
			for (var i = 0; i < lods.Length; i++)
			{
				if (lods[i] != null)
					count += lods[i].BandResolutions.Length;
			}

			return count;
		}

		/// <summary>
		/// Writes every LOD's band resolutions back to back, its range within them, its screen size and its quality. A
		/// missing entry fails here with an <see cref="ArgumentException"/>, like a LOD without bands fails in the mesh
		/// builder: the render pass then falls back to the built-in LODs (as the point light descriptor does).
		/// </summary>
		private unsafe void CopyLods(in SpotLightProxyArrayData data)
		{
			var resolutions = (int*)data.Resolutions.GetUnsafePtr();
			var lodRanges = data.LodRanges; // views of the same memory
			var screenSizes = data.ScreenSizes;
			var qualities = data.Qualities;
			var offset = 0;

			for (var i = 0; i < lods.Length; i++)
			{
				var lod = lods[i] ?? throw new ArgumentException($"Spot light proxy LOD {i} is missing.");
				var source = lod.BandResolutions;

				lodRanges[i] = new BufferRange(offset, source.Length);
				screenSizes[i] = lod.ScreenSize;
				qualities[i] = lod.Quality;

				fixed (int* sourcePtr = source)
					UnsafeUtility.MemCpy(resolutions + offset, sourcePtr, (long)source.Length * sizeof(int));

				offset += source.Length;
			}
		}
	}
}

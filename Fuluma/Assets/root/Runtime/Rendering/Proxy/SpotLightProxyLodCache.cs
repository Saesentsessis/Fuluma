#if UNITY_6000_5_OR_NEWER && !FULUMA_LEGACY_LIFECYCLE
#define FULUMA_LIFECYCLE_ATTRIBUTES
#endif

using Saesentsessis.Rendering.Buffers;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Rendering.Proxy
{
	/// <summary>
	/// Finished spot light proxy LODs by band resolutions: the vertices in proxy space, the local indices and the fitted
	/// shape. A LOD's mesh and shape depend only on its bands, and the shape fit (<see cref="SpotLightProxyLodJob"/>) is
	/// nearly all of a proxy build (276 of 301 µs for the built-in LODs, i5-11400F, 2026-12-05), so a LOD seen before is
	/// copied instead of generated and fitted again. Main thread only.
	/// </summary>
	/// <remarks>
	/// Entries are compared by their bands themselves (no hash to collide). Render passes hold the entries their proxy
	/// mesh came from (<see cref="Hold"/>, <see cref="Release"/>); <see cref="ReleaseUnused"/> frees the rest. Every
	/// distinct band set an Inspector edit produces adds one; at <see cref="MaxEntries"/> the unheld ones go first, and the
	/// cache starts over only when every entry is held.
	/// </remarks>
#if UNITY_6000_5_OR_NEWER
	// Native memory kept across play mode switches (immutable results); released on code reload, see ReleaseAll.
	[NoAutoStaticsCleanup]
#endif
	internal static partial class SpotLightProxyLodCache
	{
		/// <summary>
		/// Most band sets kept before the unheld ones are dropped.
		/// </summary>
		public const int MaxEntries = 64;

		// Per entry: its range in each pool, its shape and the render passes holding it.
		private static NativeList<BufferRange> _bandRanges;
		private static NativeList<BufferRange> _vertexRanges;
		private static NativeList<BufferRange> _indexRanges;
		private static NativeList<SpotLightProxyShape> _shapes;
		private static NativeList<int> _holds;

		// Every entry's bands, vertices and indices back to back.
		private static NativeList<int> _bands;
		private static NativeList<float3> _vertices;
		private static NativeList<ushort> _indices;

		/// <summary>
		/// Band sets held (tests).
		/// </summary>
		internal static int Count => _shapes.IsCreated ? _shapes.Length : 0;

		/// <summary>
		/// Copies the LOD built from <paramref name="bands"/> into <paramref name="vertices"/> and <paramref name="indices"/>
		/// (sized for those bands) when the cache holds it.
		/// </summary>
		/// <returns>False when the bands weren't seen yet.</returns>
		public static unsafe bool TryCopy(NativeArray<int> bands, NativeArray<float3> vertices, NativeArray<ushort> indices,
			out SpotLightProxyShape shape)
		{
			var entry = Find((int*)bands.GetUnsafeReadOnlyPtr(), bands.Length);
			if (entry < 0)
			{
				shape = default;
				return false;
			}

			var vertexRange = _vertexRanges[entry];
			var indexRange = _indexRanges[entry];
			NativeArray<float3>.Copy(_vertices.AsArray(), vertexRange.Index, vertices, 0, vertexRange.Length);
			NativeArray<ushort>.Copy(_indices.AsArray(), indexRange.Index, indices, 0, indexRange.Length);
			shape = _shapes[entry];
			return true;
		}

		/// <summary>
		/// Keeps the LOD built from <paramref name="bands"/>: its proxy-space <paramref name="vertices"/>, local
		/// <paramref name="indices"/> and fitted <paramref name="shape"/>, unheld.
		/// </summary>
		public static void Add(NativeArray<int> bands, NativeArray<float3> vertices, NativeArray<ushort> indices,
			in SpotLightProxyShape shape)
		{
			if (_shapes.IsCreated == false)
			{
				Allocate();
			}
			else if (_shapes.Length >= MaxEntries)
			{
				ReleaseUnused();
				if (_shapes.Length >= MaxEntries)
					Clear();
			}

			_bandRanges.Add(new BufferRange(_bands.Length, bands.Length));
			_vertexRanges.Add(new BufferRange(_vertices.Length, vertices.Length));
			_indexRanges.Add(new BufferRange(_indices.Length, indices.Length));
			_shapes.Add(shape);
			_holds.Add(0);
			_bands.AddRange(bands);
			_vertices.AddRange(vertices);
			_indices.AddRange(indices);
		}

		/// <summary>
		/// A render pass's proxy mesh came from these LODs (<see cref="SpotLightProxyLods.Bands"/>,
		/// <see cref="SpotLightProxyLods.BandCounts"/>): their entries stay until it <see cref="Release"/>s them.
		/// </summary>
		public static void Hold(int[] bands, int[] bandCounts) => ChangeHolds(bands, bandCounts, 1);

		/// <summary>
		/// The pass that <see cref="Hold"/>s these LODs is gone. Entries the cache no longer has are skipped.
		/// </summary>
		public static void Release(int[] bands, int[] bandCounts) => ChangeHolds(bands, bandCounts, -1);

		/// <summary>
		/// Frees every entry no render pass holds.
		/// </summary>
		public static void ReleaseUnused()
		{
			if (_shapes.IsCreated == false)
				return;

			var kept = 0;
			int bandEnd = 0, vertexEnd = 0, indexEnd = 0;
			for (var entry = 0; entry < _shapes.Length; entry++)
			{
				if (_holds[entry] <= 0)
					continue;

				// Moved down over the freed entries before it, in order: a range never overlaps one after it.
				_bandRanges[kept] = MoveDown(_bands, _bandRanges[entry], ref bandEnd);
				_vertexRanges[kept] = MoveDown(_vertices, _vertexRanges[entry], ref vertexEnd);
				_indexRanges[kept] = MoveDown(_indices, _indexRanges[entry], ref indexEnd);
				_shapes[kept] = _shapes[entry];
				_holds[kept] = _holds[entry];
				kept++;
			}

			_bandRanges.Resize(kept, NativeArrayOptions.UninitializedMemory);
			_vertexRanges.Resize(kept, NativeArrayOptions.UninitializedMemory);
			_indexRanges.Resize(kept, NativeArrayOptions.UninitializedMemory);
			_shapes.Resize(kept, NativeArrayOptions.UninitializedMemory);
			_holds.Resize(kept, NativeArrayOptions.UninitializedMemory);
			_bands.Resize(bandEnd, NativeArrayOptions.UninitializedMemory);
			_vertices.Resize(vertexEnd, NativeArrayOptions.UninitializedMemory);
			_indices.Resize(indexEnd, NativeArrayOptions.UninitializedMemory);

			// Give the memory back, not only the entries.
			_bandRanges.TrimExcess();
			_vertexRanges.TrimExcess();
			_indexRanges.TrimExcess();
			_shapes.TrimExcess();
			_holds.TrimExcess();
			_bands.TrimExcess();
			_vertices.TrimExcess();
			_indices.TrimExcess();
		}

		/// <summary>
		/// Frees the cache (code reload; tests).
		/// </summary>
		internal static void ReleaseAll()
		{
			if (_shapes.IsCreated == false)
				return;

			_bandRanges.Dispose();
			_vertexRanges.Dispose();
			_indexRanges.Dispose();
			_shapes.Dispose();
			_holds.Dispose();
			_bands.Dispose();
			_vertices.Dispose();
			_indices.Dispose();
		}

		/// <summary>
		/// How many render passes hold the entry built from <paramref name="bands"/>; -1 without one (tests).
		/// </summary>
		internal static unsafe int HoldsOf(int[] bands)
		{
			fixed (int* pointer = bands)
			{
				var entry = Find(pointer, bands.Length);
				return entry < 0 ? -1 : _holds[entry];
			}
		}

		private static void Allocate()
		{
			_bandRanges = new NativeList<BufferRange>(16, Allocator.Persistent);
			_vertexRanges = new NativeList<BufferRange>(16, Allocator.Persistent);
			_indexRanges = new NativeList<BufferRange>(16, Allocator.Persistent);
			_shapes = new NativeList<SpotLightProxyShape>(16, Allocator.Persistent);
			_holds = new NativeList<int>(16, Allocator.Persistent);
			_bands = new NativeList<int>(128, Allocator.Persistent);
			_vertices = new NativeList<float3>(1024, Allocator.Persistent);
			_indices = new NativeList<ushort>(4096, Allocator.Persistent);
		}

		private static void Clear()
		{
			_bandRanges.Clear();
			_vertexRanges.Clear();
			_indexRanges.Clear();
			_shapes.Clear();
			_holds.Clear();
			_bands.Clear();
			_vertices.Clear();
			_indices.Clear();
		}

		private static unsafe void ChangeHolds(int[] bands, int[] bandCounts, int change)
		{
			if (_shapes.IsCreated == false || bands == null || bandCounts == null)
				return;

			fixed (int* pointer = bands)
			{
				var offset = 0;
				foreach (var count in bandCounts)
				{
					var entry = Find(pointer + offset, count);
					if (entry >= 0)
						_holds[entry] = math.max(0, _holds[entry] + change);

					offset += count;
				}
			}
		}

		/// <summary>
		/// Moves <paramref name="range"/> of <paramref name="pool"/> to <paramref name="end"/> (at or before its start; the
		/// two may overlap) and returns its new range.
		/// </summary>
		private static unsafe BufferRange MoveDown<T>(NativeList<T> pool, BufferRange range, ref int end) where T : unmanaged
		{
			if (range.Index != end)
			{
				var items = (T*)pool.GetUnsafePtr();
				UnsafeUtility.MemMove(items + end, items + range.Index, (long)range.Length * sizeof(T));
			}

			var moved = new BufferRange(end, range.Length);
			end += range.Length;
			return moved;
		}

		/// <summary>
		/// The entry built from exactly the <paramref name="length"/> bands at <paramref name="bands"/>, or -1.
		/// </summary>
		private static unsafe int Find(int* bands, int length)
		{
			if (_shapes.IsCreated == false)
				return -1;

			for (var entry = 0; entry < _bandRanges.Length; entry++)
			{
				var range = _bandRanges[entry];
				if (range.Length != length)
					continue;

				var same = true;
				for (var i = 0; i < length && same; i++)
					same = _bands[range.Index + i] == bands[i];

				if (same)
					return entry;
			}

			return -1;
		}

#if !FULUMA_LIFECYCLE_ATTRIBUTES && UNITY_EDITOR
		[UnityEditor.InitializeOnLoadMethod]
		private static void SubscribeToCodeReload()
		{
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= ReleaseAll;
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += ReleaseAll;
		}
#endif

#if FULUMA_LIFECYCLE_ATTRIBUTES
		[OnCodeUnloading]
		private static void ReleaseAllOnCodeUnload() => ReleaseAll();
#endif
	}
}

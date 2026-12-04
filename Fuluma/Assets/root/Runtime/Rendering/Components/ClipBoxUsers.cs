#if UNITY_6000_5_OR_NEWER && !FULUMA_LEGACY_LIFECYCLE
#define FULUMA_LIFECYCLE_ATTRIBUTES
#endif
using System;
using Unity.Collections;
using Unity.Collections.Specialized;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Rendering.Components
{
	/// <summary>
	/// Storage shared by every <see cref="FakeLightClipBox"/>'s user list: one native <see cref="UnsafeSegmentAllocator{T}"/>
	/// whose segments the boxes rent (no allocation per box), and the IDs of the lights using boxes. An entry is
	/// <see cref="Entry"/>: the light's ID and which of its slots subscribed.
	/// </summary>
	/// <remarks>
	/// A light holds an ID (an <see cref="UnsafeSlotAllocator"/> ID, stable until released, and the light in a managed array
	/// indexed by it) only while it uses at least one box. The pool is created with the first user and freed on code
	/// unload; play-mode switches keep it (Unity disables and re-enables every component, which leaves and rejoins the
	/// lists). Removals never create it again, so components disabled during a code unload find nothing to do.
	/// </remarks>
#if UNITY_6000_5_OR_NEWER
	// Native memory shared by every box and light; freed on code unload, kept across play-mode switches.
	[NoAutoStaticsCleanup]
#endif
	internal static partial class ClipBoxUsers
	{
		private const int InitialSegmentCapacity = 64;
		private const int InitialLightCapacity = 16;

		private static UnsafeSegmentAllocator<int> _segments;
		private static UnsafeSlotAllocator _ids;
		private static FakeLightComponent[] _lights = Array.Empty<FakeLightComponent>();

		public static bool IsCreated => _segments.IsCreated;

		/// <summary>
		/// The shared segments, created on first use.
		/// </summary>
		public static ref UnsafeSegmentAllocator<int> Segments
		{
			get
			{
				EnsureCreated();
				return ref _segments;
			}
		}

		public static int Entry(int lightId, int slot) => lightId * ClipBoxSlots.Count + slot;

		public static int SlotOf(int entry) => entry % ClipBoxSlots.Count;

		public static FakeLightComponent LightOf(int entry) => _lights[entry / ClipBoxSlots.Count];

		/// <summary>
		/// A new ID for <paramref name="light"/>, O(1) (the light array doubles when the IDs outgrow it).
		/// </summary>
		public static int AddLight(FakeLightComponent light, out int version)
		{
			EnsureCreated();
			var id = _ids.Allocate(out version);
			if (id >= _lights.Length)
				Array.Resize(ref _lights, Math.Max(InitialLightCapacity, Math.Max(_ids.Capacity, id + 1)));

			_lights[id] = light;
			return id;
		}

		public static void RemoveLight(int id, int version)
		{
			if (_ids.IsCreated && _ids.Release(id, version, out _, out _))
				_lights[id] = null;
		}

		/// <summary>
		/// Returns a box's segment; nothing once the pool is freed (code unload).
		/// </summary>
		public static void Return(Segment segment)
		{
			if (_segments.IsCreated)
				_segments.Return(segment);
		}

		/// <summary>
		/// Frees the pool and the IDs (code unload: every component's segment and ID go with the domain).
		/// </summary>
		internal static void ReleaseAll()
		{
			if (_segments.IsCreated)
				_segments.Dispose();

			if (_ids.IsCreated)
				_ids.Dispose();

			Array.Clear(_lights, 0, _lights.Length);
		}

		private static void EnsureCreated()
		{
			if (_segments.IsCreated)
				return;

			_segments = new UnsafeSegmentAllocator<int>(InitialSegmentCapacity, Allocator.Persistent);
			_ids = new UnsafeSlotAllocator(InitialLightCapacity, Allocator.Persistent);
		}

#if FULUMA_LIFECYCLE_ATTRIBUTES
		[OnCodeUnloading]
		private static void ReleaseAllOnCodeUnload() => ReleaseAll();
#elif UNITY_EDITOR
		[UnityEditor.InitializeOnLoadMethod]
		private static void SubscribeToCodeReload()
		{
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= ReleaseAll;
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += ReleaseAll;
		}
#endif
	}
}

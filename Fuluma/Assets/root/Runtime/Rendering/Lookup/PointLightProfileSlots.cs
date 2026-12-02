using System;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Utils;
using Unity.Collections;
using Unity.Collections.Specialized;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// Which slice of the point light chord table array each light profile has: only profiles some light of the store
	/// uses get one (a light's <c>PointLightData.Profile</c> p is the feature's list entry p - 1; 0, an empty entry or an
	/// index past the list stand for the feature's Scattering settings, one slice for all of them). Slices are keyed by the
	/// profile's identity (<see cref="UnityObjectId"/>), so reordering the list moves no slice. A slice no light has used
	/// for the release delay is freed; the array's slice count follows the <see cref="LookupTableStrategy"/>. The remap
	/// (profile index to slice) is what the shader reads.
	/// </summary>
	/// <remarks>
	/// A slice is a stable ID of an <see cref="UnsafeSlotAllocator"/>: freed IDs are reused (the latest first), and the
	/// allocator's dense side walks only the occupied slices. Shrinking the array packs the IDs to 0..n-1 (a new
	/// allocator); the table holder copies the moved slices. Native memory, owned by the point light pass
	/// (<see cref="Dispose"/>).
	/// <para>
	/// In gradient mode (<see cref="Gradient"/>) the same bookkeeping serves the gradient table array: only profiles some
	/// light uses that draw with a two-color gradient (<see cref="LightProfile.HasTwoColorGradient"/>) get a slice, and the
	/// Scattering settings never do.
	/// </para>
	/// </remarks>
	internal struct PointLightProfileSlots : IDisposable
	{
		/// <summary>
		/// An occupied slice's state, by slice (the allocator's ID): the profile it holds (<see cref="UnityObjectId.None"/>:
		/// the Scattering settings), the allocator version of the ID, when a light last used it, and the update that last
		/// saw it in use.
		/// </summary>
		private struct Slot
		{
			public UnityObjectId Key;
			public int Version;
			public double LastUsed;
			public int SeenInUpdate;
		}

		private UnsafeSlotAllocator _ids;
		private NativeList<Slot> _slots;
		private NativeHashMap<UnityObjectId, int> _byKey;
		private NativeList<ushort> _remap;
		private AllocatorManager.AllocatorHandle _allocator;
		private int _capacity;
		private int _update;
		private bool _gradient;

		/// <param name="gradient">Slots of the gradient table array (<see cref="Gradient"/>).</param>
		public PointLightProfileSlots(AllocatorManager.AllocatorHandle allocator, bool gradient = false)
		{
			_allocator = allocator;
			_gradient = gradient;
			_ids = new UnsafeSlotAllocator(4, allocator);
			_slots = new NativeList<Slot>(4, allocator);
			_byKey = new NativeHashMap<UnityObjectId, int>(4, allocator);
			_remap = new NativeList<ushort>(16, allocator);
			_capacity = 0;
			_update = 0;
		}

		public readonly bool IsCreated => _slots.IsCreated;

		/// <summary>
		/// Slots of the gradient table array: only profiles drawn with a two-color gradient.
		/// </summary>
		public readonly bool Gradient => _gradient;

		/// <summary>
		/// Slices the array has (occupied or free): the length <see cref="Describe"/> fills.
		/// </summary>
		public readonly int Capacity => _capacity;

		/// <summary>
		/// Occupied slices.
		/// </summary>
		public readonly int Occupied => _ids.IsCreated ? _ids.Length : 0;

		/// <summary>
		/// Profile index to slice, for every profile index a light may hold; indices whose profile has no slice map to 0.
		/// </summary>
		public readonly NativeArray<ushort> Remap => _remap.AsArray();

		public void Dispose()
		{
			if (_ids.IsCreated)
				_ids.Dispose();

			if (_slots.IsCreated)
				_slots.Dispose();

			if (_byKey.IsCreated)
				_byKey.Dispose();

			if (_remap.IsCreated)
				_remap.Dispose();
		}

		/// <summary>
		/// Brings the slots up to date with the store's lights and the feature's profile list at time
		/// <paramref name="now"/> (seconds): every used profile gets a slice (a free one, else the array grows), an occupied
		/// slice unused for <paramref name="releaseDelay"/> seconds (or at once with <paramref name="releaseUnused"/>) is
		/// freed, and the slice count follows <paramref name="strategy"/>.
		/// </summary>
		/// <returns>Whether the slice layout (slice count, a slice's profile, or the remap) changed.</returns>
		public bool Update(LightStore store, LightProfile[] profiles, double now, float releaseDelay, LookupTableStrategy strategy,
			bool releaseUnused)
		{
			_update++;
			var changed = false;

			// Every used profile: its slice is seen now (allocated on first use).
			var range = store != null ? store.PointLightProfileRange : 0;
			for (var profile = 0; profile < range; profile++)
			{
				if (store.IsPointLightProfileUsed(profile) == false || (_gradient && IsGradientProfile(profiles, profile) == false))
					continue;

				var key = KeyOf(profiles, profile);
				if (_byKey.TryGetValue(key, out var slice) == false)
				{
					slice = Allocate(key);
					changed = true;
				}

				ref var state = ref _slots.ElementAt(slice);
				state.LastUsed = now;
				state.SeenInUpdate = _update;
			}

			changed |= ReleaseUnused(now, releaseDelay, releaseUnused);
			changed |= SettleCapacity(strategy, releaseUnused);
			changed |= UpdateRemap(profiles, range);
			return changed;
		}

		/// <summary>
		/// Each slice's description (<paramref name="slices"/>, <see cref="Capacity"/> long) and whether it is in use: a
		/// profile's own model (its anisotropy with the feature's falloff and lamp), or <paramref name="scattering"/> for the
		/// Scattering settings' slice. An occupied slice whose profile has left the list (kept for the release delay) is
		/// described as unused: no light can draw with it.
		/// </summary>
		public readonly void Describe(LightProfile[] profiles, in PointLightChordModel scattering, Span<PointLightChordSlice> slices,
			Span<bool> used)
		{
			for (var slice = 0; slice < _capacity; slice++)
			{
				slices[slice] = default;
				used[slice] = false;
				if (IsOccupied(slice) == false)
					continue;

				var key = _slots[slice].Key;
				if (key.IsNone)
				{
					slices[slice] = new PointLightChordSlice(scattering, null);
					used[slice] = true;
					continue;
				}

				var profile = FindProfile(profiles, key);
				if (profile == null || (_gradient && profile.HasTwoColorGradient == false))
					continue;

				slices[slice] = new PointLightChordSlice(
					new PointLightChordModel(profile.Anisotropy, scattering.Falloff, scattering.Glare, scattering.Columns), profile,
					_gradient);
				used[slice] = true;
			}
		}

		/// <summary>
		/// The slice profile index <paramref name="profile"/> has, if any (in gradient mode, only a profile drawn with its
		/// gradient has one).
		/// </summary>
		public readonly bool TryGetSlice(LightProfile[] profiles, int profile, out int slice)
		{
			slice = -1;
			if (_byKey.IsCreated == false || (_gradient && IsGradientProfile(profiles, profile) == false))
				return false;

			return _byKey.TryGetValue(KeyOf(profiles, profile), out slice);
		}

		/// <summary>
		/// Whether profile index <paramref name="profile"/> is a list entry drawn with a two-color gradient.
		/// </summary>
		internal static bool IsGradientProfile(LightProfile[] profiles, int profile)
		{
			var entry = profile - 1;
			return entry >= 0 && profiles != null && entry < profiles.Length && profiles[entry] != null &&
			       profiles[entry].HasTwoColorGradient;
		}

		/// <summary>
		/// The slice key of profile index <paramref name="profile"/>: its list entry's identity, or
		/// <see cref="UnityObjectId.None"/> for the Scattering settings.
		/// </summary>
		private static UnityObjectId KeyOf(LightProfile[] profiles, int profile)
		{
			var entry = profile - 1;
			return entry >= 0 && profiles != null && entry < profiles.Length ? UnityObjectId.Of(profiles[entry]) : UnityObjectId.None;
		}

		private static LightProfile FindProfile(LightProfile[] profiles, UnityObjectId key)
		{
			if (profiles == null)
				return null;

			foreach (var profile in profiles)
			{
				if (profile != null && UnityObjectId.Of(profile) == key)
					return profile;
			}

			return null;
		}

		private readonly bool IsOccupied(int slice) => slice < _slots.Length && _ids.IsValid(slice, _slots[slice].Version);

		/// <summary>
		/// A slice (the allocator's next free ID) for <paramref name="key"/>; <see cref="SettleCapacity"/> then sizes the
		/// array to hold it.
		/// </summary>
		private int Allocate(UnityObjectId key)
		{
			var slice = _ids.Allocate(out var version);
			if (slice >= _slots.Length)
				_slots.Resize(slice + 1, NativeArrayOptions.ClearMemory);

			_slots[slice] = new Slot { Key = key, Version = version };
			_byKey[key] = slice;
			return slice;
		}

		/// <summary>
		/// Frees every occupied slice not seen in this update for <paramref name="releaseDelay"/> seconds (all of them with
		/// <paramref name="releaseUnused"/>), walking the allocator's dense side from the end (a release swaps the last one
		/// in).
		/// </summary>
		private unsafe bool ReleaseUnused(double now, float releaseDelay, bool releaseUnused)
		{
			var changed = false;
			for (var dense = _ids.Length - 1; dense >= 0; dense--)
			{
				var slice = _ids.MetaPtr[dense].ReverseId;
				var state = _slots[slice];
				if (state.SeenInUpdate == _update || (releaseUnused == false && now - state.LastUsed < releaseDelay))
					continue;

				_ids.Release(slice, state.Version, out _, out _);
				_byKey.Remove(state.Key);
				changed = true;
			}

			return changed;
		}

		/// <summary>
		/// Sizes the array for the occupied slices: <see cref="LookupTableStrategy.LeastMemory"/> exactly, else the next power
		/// of two, shrinking only once a quarter or less is used (or on an explicit release); always enough for the highest
		/// occupied slice, unless the IDs are packed first (<see cref="Pack"/>) because the target is smaller.
		/// </summary>
		private bool SettleCapacity(LookupTableStrategy strategy, bool releaseUnused)
		{
			var occupied = Occupied;
			int target;
			if (strategy == LookupTableStrategy.LeastMemory)
			{
				target = occupied;
			}
			else
			{
				var fit = occupied == 0 ? 0 : math.ceilpow2(occupied);
				target = occupied > _capacity || releaseUnused || occupied * 4 <= _capacity ? fit : math.max(_capacity, fit);
			}

			var packed = false;
			if (HighestOccupied() + 1 > target)
			{
				Pack();
				packed = true;
			}

			if (target == _capacity)
				return packed;

			_capacity = target;
			return true;
		}

		private readonly unsafe int HighestOccupied()
		{
			var highest = -1;
			for (var dense = 0; dense < _ids.Length; dense++)
				highest = math.max(highest, _ids.MetaPtr[dense].ReverseId);

			return highest;
		}

		/// <summary>
		/// Moves the occupied slices to 0..n-1, in slice order, through a new allocator (its fresh IDs come out in order).
		/// </summary>
		private void Pack()
		{
			var kept = new NativeList<Slot>(_ids.Length, Allocator.Temp);
			for (var slice = 0; slice < _slots.Length; slice++)
			{
				if (IsOccupied(slice))
					kept.Add(_slots[slice]);
			}

			_ids.Dispose();
			_ids = new UnsafeSlotAllocator(math.max(4, kept.Length), _allocator);
			_slots.Clear();
			_byKey.Clear();
			foreach (var state in kept)
			{
				var slice = Allocate(state.Key);
				ref var moved = ref _slots.ElementAt(slice);
				moved.LastUsed = state.LastUsed;
				moved.SeenInUpdate = state.SeenInUpdate;
			}

			kept.Dispose();
		}

		/// <summary>
		/// Profile index to slice for every index up to the list's length and the store's range.
		/// </summary>
		private bool UpdateRemap(LightProfile[] profiles, int storeRange)
		{
			var length = math.max(math.max(1, storeRange), (profiles?.Length ?? 0) + 1);
			var changed = length != _remap.Length;
			_remap.Resize(length, NativeArrayOptions.ClearMemory);
			for (var profile = 0; profile < length; profile++)
			{
				var slice = _byKey.TryGetValue(KeyOf(profiles, profile), out var found) ? (ushort)found : (ushort)0;
				changed |= _remap[profile] != slice;
				_remap[profile] = slice;
			}

			return changed;
		}
	}
}

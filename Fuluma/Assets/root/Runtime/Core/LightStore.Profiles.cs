using System;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Utils;
using Unity.Collections;
using Unity.Collections.Specialized;
using Unity.Mathematics;
using UnityEngine;

namespace Saesentsessis.Fuluma.Core
{
	// Light profiles: the LightProfile each light draws with. The store keeps a table of the profiles its lights use, one
	// slot per profile (1 to MaxProfiles; 0 is none) that goes into the light's packed data, with the slot's users counted
	// per light type (the pools' profile counts): the light passes map the slots to their lookup table slices.
	public partial class LightStore
	{
		/// <summary>
		/// Light profiles the store holds: every profile some light uses, plus those no light uses any more until the next
		/// frame's upload lets them go. At most <see cref="MaxProfiles"/>.
		/// </summary>
		public int ProfileCount => _allocated ? _profileSlots.Length : 0;

		/// <summary>
		/// Most profiles the table holds (<see cref="MaxProfiles"/>; tests lower it to reach a full table).
		/// </summary>
		internal int ProfileCapacity
		{
			get => _profileCapacity;
			set => _profileCapacity = math.clamp(value, 1, MaxProfiles);
		}

		/// <summary>
		/// Light changes made by <see cref="SetProfile(in LightHandle, LightProfile)"/> after this frame's upload, applied
		/// at the next frame's (tests).
		/// </summary>
		internal int PendingProfileChanges => _allocated ? _pendingProfiles.Count : 0;

		/// <summary>
		/// Sets the light profile a light draws with: how its haze scatters and fades (a <see cref="SpotLightProfile"/> also
		/// shapes a spot light's penumbra). Null, or a destroyed profile, draws with the render feature's Scattering
		/// settings. Every light keeps its profile until it is set again or the light is removed.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Any profile goes on any light type: a <see cref="SpotLightProfile"/> on a point light draws with its
		/// <see cref="LightProfile"/> part (its angular profile is ignored).
		/// </para>
		/// <para>
		/// When it shows: a change made before the frame renders (in <c>Update</c>, <c>LateUpdate</c>, an Inspector edit)
		/// draws from that frame. Once the frame's lights have been sent to the GPU (from a camera's rendering callbacks,
		/// for example), the change is kept and applied at the next frame's upload, like a removal:
		/// <see cref="TryGetProfile"/> already reads it, the frame's cameras still draw the previous profile.
		/// </para>
		/// <para>
		/// The store keeps the profiles its lights use (up to <see cref="MaxProfiles"/> at once); one no light uses any
		/// more leaves the store at the next frame's upload (or at once, when the table is full and the frame hasn't been
		/// sent yet). A feature draws a light's profile only with its light type's Profiles fidelity feature on (and a
		/// two-color gradient only with Profile Colors).
		/// </para>
		/// </remarks>
		/// <param name="light">A light of this store, of any type.</param>
		/// <param name="profile">The profile, or null for none.</param>
		/// <returns>False, and nothing changed, if the handle is dead or the store already holds <see cref="MaxProfiles"/>
		/// other profiles (warned once per store).</returns>
		public bool SetProfile(in LightHandle light, LightProfile profile)
		{
			MarkChanged();
			if (TryGetLightIndex(light, out var denseIndex) == false || TryGetProfileSlot(profile, out var slot) == false)
				return false;

			// Culling reads the slots (its class partition); the dynamic transform syncs don't touch them.
			CompleteLightReaders();
			ApplyProfile(light, denseIndex, slot);
			return true;
		}

		/// <summary>
		/// Gives many lights one profile: <see cref="SetProfile(in LightHandle, LightProfile)"/> for each, with one table
		/// lookup and one wait for the culling jobs.
		/// </summary>
		/// <remarks>
		/// Handles that are dead or from another store are skipped. When the change shows: see
		/// <see cref="SetProfile(in LightHandle, LightProfile)"/>.
		/// </remarks>
		/// <param name="lights">Lights of this store, of any type.</param>
		/// <param name="profile">The profile, or null for none.</param>
		/// <returns>How many lights were set: 0 when the store already holds <see cref="MaxProfiles"/> other profiles.</returns>
		public int SetProfile(NativeArray<LightHandle> lights, LightProfile profile)
		{
			MarkChanged();
			if (_allocated == false || lights.Length == 0 || TryGetProfileSlot(profile, out var slot) == false)
				return 0;

			CompleteLightReaders();
			var set = 0;
			for (var i = 0; i < lights.Length; i++)
			{
				var light = lights[i];
				if (TryGetLightIndex(light, out var denseIndex) == false)
					continue;

				ApplyProfile(light, denseIndex, slot);
				set++;
			}

			// A slot taken for no light is freed with the unused ones.
			_profileSlotsMayFree |= set == 0 && slot != 0;
			return set;
		}

		/// <summary>
		/// Restyles every light of profile <paramref name="from"/> with <paramref name="to"/> (null: none), as if
		/// <see cref="SetProfile(in LightHandle, LightProfile)"/> was called for each. Cheap when <paramref name="to"/> isn't
		/// in the store yet (it takes <paramref name="from"/>'s place in the table); otherwise one pass over the lights.
		/// </summary>
		/// <remarks>When the change shows: see <see cref="SetProfile(in LightHandle, LightProfile)"/> (a profile not in the
		/// store yet shows from the next camera).</remarks>
		/// <returns>False, and nothing changed, if <paramref name="from"/> is null, destroyed or not in the store (no light
		/// of the store uses it).</returns>
		public bool ReplaceProfile(LightProfile from, LightProfile to)
		{
			MarkChanged();
			var fromId = UnityObjectId.Of(from);
			if (_allocated == false || fromId.IsNone || _profileSlotsById.TryGetValue(fromId, out var fromSlot) == false)
				return false;

			var toId = UnityObjectId.Of(to);
			if (toId.Equals(fromId))
			{
				RefreshProfileObject(fromSlot, to);
				return true;
			}

			var toSlot = 0;
			if (toId.IsNone == false && _profileSlotsById.TryGetValue(toId, out toSlot) == false)
			{
				// The slot now holds the new profile: its lights and their GPU copies stay as they are.
				_profileSlotsById.Remove(fromId);
				_profileSlotsById.Add(toId, fromSlot);
				_profileIds[fromSlot] = toId;
				_profiles[fromSlot] = to;
				_profileTableVersion++;
				return true;
			}

			MoveProfileUsers((ushort)fromSlot, (ushort)toSlot);
			return true;
		}

		/// <summary>
		/// The light profile a light draws with (<see cref="SetProfile(in LightHandle, LightProfile)"/>; a change still
		/// waiting for the next frame's upload included).
		/// </summary>
		/// <param name="light">A light of this store, of any type.</param>
		/// <param name="profile">Its profile; null for none, or when the profile was destroyed.</param>
		/// <returns>False if the handle is dead.</returns>
		public bool TryGetProfile(in LightHandle light, out LightProfile profile)
		{
			profile = null;
			if (TryGetLightIndex(light, out var denseIndex) == false)
				return false;

			int slot;
			if (_pendingProfiles.Count > 0 && _pendingProfiles.TryGetValue(light, out var pending))
				slot = pending;
			else if (light.Type == FakeLightType.Spot)
				slot = PoolOf(light.Mode).Lights[denseIndex].Profile;
			else
				slot = PointPoolOf(light.Mode).Lights[denseIndex].Profile;

			profile = ProfileOfSlot(slot);
			return true;
		}

		/// <summary>
		/// Puts <paramref name="profile"/> in slot <paramref name="slot"/> without touching the map (tests: a dead object
		/// left in a slot whose identity comes back as a new object).
		/// </summary>
		internal void SetProfileObjectForTests(int slot, LightProfile profile) => _profiles[slot] = profile;

		/// <summary>
		/// The dense index of a live light of this store, of any type; false for a dead handle or one of another store.
		/// </summary>
		private bool TryGetLightIndex(in LightHandle handle, out int denseIndex)
		{
			if (handle.Type == FakeLightType.Spot)
				return TryGetSpotLightIndex(handle, out denseIndex);

			if (handle.Type == FakeLightType.Point)
				return TryGetPointLightIndex(handle, out denseIndex);

			denseIndex = -1;
			return false;
		}

		/// <summary>
		/// Gives a live light profile slot <paramref name="slot"/>: at once, or once this frame's upload has read the store,
		/// at the next frame's (<see cref="FlushProfileChanges"/>), so the frame's culling and GPU copy keep naming the same
		/// slot. The culling readers must be complete.
		/// </summary>
		private void ApplyProfile(in LightHandle light, int denseIndex, ushort slot)
		{
			if (DefersRemovals)
			{
				_pendingProfiles[light] = slot;
				return;
			}

			if (_pendingProfiles.Count > 0)
				_pendingProfiles.Remove(light);

			var previous = light.Type == FakeLightType.Spot
				? PoolOf(light.Mode).SetProfile(denseIndex, slot)
				: PointPoolOf(light.Mode).SetProfile(denseIndex, slot);
			_profileSlotsMayFree |= previous != 0 && previous != slot;
		}

		/// <summary>
		/// The slot of <paramref name="profile"/> (0 for null or a destroyed one), taken now if the table has none for it.
		/// A full table first lets the unused slots go when that is safe (the frame's upload hasn't read the store yet).
		/// </summary>
		/// <returns>False when the table is full (warned once per store).</returns>
		private bool TryGetProfileSlot(LightProfile profile, out ushort slot)
		{
			slot = 0;
			var id = UnityObjectId.Of(profile);
			if (id.IsNone)
				return true;

			if (_profileSlotsById.TryGetValue(id, out var existing))
			{
				// The same identity may come back as a new object (an undone destroy): the slot must draw the live one.
				RefreshProfileObject(existing, profile);
				slot = (ushort)existing;
				return true;
			}

			if (_profileSlots.Length >= _profileCapacity && TryReleaseForFullTable() == false)
				return false;

			int taken = _profileSlots.Allocate(out _) + 1;
			if (taken >= _profiles.Length)
				Array.Resize(ref _profiles, math.max(taken + 1, 2 * _profiles.Length));

			if (taken >= _profileIds.Length)
				_profileIds.Resize(taken + 1, NativeArrayOptions.ClearMemory);

			_profiles[taken] = profile;
			_profileIds[taken] = id;
			_profileSlotsById.Add(id, taken);
			_profileSlotRange = math.max(_profileSlotRange, taken + 1);
			_profileTableVersion++;
			slot = (ushort)taken;
			return true;
		}

		/// <summary>
		/// Points slot <paramref name="slot"/> at <paramref name="profile"/> if it holds another object of the same identity.
		/// </summary>
		private void RefreshProfileObject(int slot, LightProfile profile)
		{
			if (ReferenceEquals(_profiles[slot], profile))
				return;

			_profiles[slot] = profile;
			_profileTableVersion++;
		}

		/// <summary>
		/// With a full table and nothing read by this frame's upload yet: applies the pending changes and frees every slot
		/// no light uses (safe before the upload: every changed light is uploaded before anything draws).
		/// </summary>
		/// <returns>Whether a slot is free now; false (warned once per store) when the table is really full.</returns>
		private bool TryReleaseForFullTable()
		{
			if (DefersRemovals == false)
			{
				FlushProfileChanges();
				_profileSlotsMayFree = true;
				ReleaseUnusedProfileSlots();
			}

			if (_profileSlots.Length < _profileCapacity)
				return true;

			if (_warnedFullProfileTable == false)
			{
				_warnedFullProfileTable = true;
				Debug.LogWarning(StringUtils.PrependFulumaPrefix(
					$"Light store '{name}' holds {_profileCapacity} light profiles, the most it can: lights given another profile keep their own (LightStore.SetProfile returned false)."),
					this);
			}

			return false;
		}

		/// <summary>
		/// Moves every light of profile slot <paramref name="from"/> to slot <paramref name="to"/> (once this frame's upload
		/// has read the store, at the next frame's), changes waiting for the next upload included.
		/// </summary>
		private void MoveProfileUsers(ushort from, ushort to)
		{
			CompleteLightReaders();
			MoveSpotProfileUsers(LightTransformMode.Static, from, to);
			MoveSpotProfileUsers(LightTransformMode.Dynamic, from, to);
			MovePointProfileUsers(LightTransformMode.Static, from, to);
			MovePointProfileUsers(LightTransformMode.Dynamic, from, to);

			if (_pendingProfiles.Count > 0)
			{
				using var pending = _pendingProfiles.GetKeyArray(Allocator.Temp);
				foreach (var light in pending)
				{
					if (_pendingProfiles[light] == from)
						_pendingProfiles[light] = to;
				}
			}

			_profileSlotsMayFree = true;
		}

		private unsafe void MoveSpotProfileUsers(LightTransformMode mode, ushort from, ushort to)
		{
			ref var pool = ref PoolOf(mode);
			for (var dense = 0; dense < pool.Length; dense++)
			{
				if (pool.Lights[dense].Profile != from)
					continue;

				var meta = pool.Allocator.MetaPtr[dense];
				var light = new LightHandle(new StableIndexHandle(meta.ReverseId, meta.Version), _epoch, FakeLightType.Spot, mode);
				if (IsPendingRemoval(light) == false)
					ApplyProfile(light, dense, to);
			}
		}

		private unsafe void MovePointProfileUsers(LightTransformMode mode, ushort from, ushort to)
		{
			ref var pool = ref PointPoolOf(mode);
			for (var dense = 0; dense < pool.Length; dense++)
			{
				if (pool.Lights[dense].Profile != from)
					continue;

				var meta = pool.Allocator.MetaPtr[dense];
				var light = new LightHandle(new StableIndexHandle(meta.ReverseId, meta.Version), _epoch, FakeLightType.Point, mode);
				if (IsPendingRemoval(light) == false)
					ApplyProfile(light, dense, to);
			}
		}

		/// <summary>
		/// Applies the profile changes made after the last frame's upload (lights removed since are skipped).
		/// </summary>
		private void FlushProfileChanges()
		{
			if (_allocated == false || _pendingProfiles.Count == 0)
				return;

			MarkChanged();
			CompleteLightReaders();
			using var pending = _pendingProfiles.GetKeyValueArrays(Allocator.Temp);
			_pendingProfiles.Clear();

			for (var i = 0; i < pending.Length; i++)
			{
				var light = pending.Keys[i];
				var slot = pending.Values[i];
				if (TryGetLightIndex(light, out var denseIndex))
					ApplyProfile(light, denseIndex, slot);
			}

			// A slot taken for a light removed since has no user.
			_profileSlotsMayFree = true;
		}

		/// <summary>
		/// Notes that removed or cleared lights may have been a slot's last users (freed at the next upload).
		/// </summary>
		private void NoteProfileUsersRemoved() => _profileSlotsMayFree |= _allocated && _profileSlots.Length > 0;

		/// <summary>
		/// Frees every slot no light of any type uses any more (at the frame's first upload, after the deferred removals and
		/// profile changes; or before it, for a full table).
		/// </summary>
		private unsafe void ReleaseUnusedProfileSlots()
		{
			if (_profileSlotsMayFree == false || _allocated == false)
				return;

			_profileSlotsMayFree = false;

			// Backwards: a release swaps the last slot into the freed place, one already checked.
			var freed = false;
			for (int dense = _profileSlots.Length - 1; dense >= 0; dense--)
			{
				var meta = _profileSlots.MetaPtr[dense];
				int slot = meta.ReverseId + 1;
				if (SpotLightProfileUsers(slot) + PointLightProfileUsers(slot) > 0)
					continue;

				_profileSlots.Release(meta.ReverseId, meta.Version, out _, out _);
				_profileSlotsById.Remove(_profileIds[slot]);
				_profileIds[slot] = UnityObjectId.None;
				_profiles[slot] = null;
				freed = true;
			}

			if (freed == false)
				return;

			MarkChanged();
			_profileTableVersion++;
			_profileSlotRange = 1;
			for (int dense = 0; dense < _profileSlots.Length; dense++)
				_profileSlotRange = math.max(_profileSlotRange, _profileSlots.MetaPtr[dense].ReverseId + 2);
		}

		private void AllocateProfiles()
		{
			_profileSlots = new UnsafeSlotAllocator(InitialProfileCapacity, StoreAllocator);
			_profileIds = new NativeList<UnityObjectId>(InitialProfileCapacity + 1, StoreAllocator);
			_profileSlotsById = new NativeHashMap<UnityObjectId, int>(InitialProfileCapacity, StoreAllocator);
			_pendingProfiles = new NativeHashMap<LightHandle, ushort>(InitialProfileCapacity, StoreAllocator);
			_profileSlotsMayFree = false;
			_profileSlotRange = 1;
			_profileTableVersion++;
		}

		private void ReleaseProfiles()
		{
			_profileSlots.Dispose();
			_profileIds.Dispose();
			_profileSlotsById.Dispose();
			_pendingProfiles.Dispose();
			Array.Clear(_profiles, 0, _profiles.Length);
			_profileSlotsMayFree = false;
			_profileSlotRange = 1;
			_profileTableVersion++;
		}
	}
}

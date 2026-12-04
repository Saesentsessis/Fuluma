#if UNITY_6000_5_OR_NEWER && !FULUMA_LEGACY_LIFECYCLE
#define FULUMA_LIFECYCLE_ATTRIBUTES
#endif
using System;
using System.Collections.Generic;
using Saesentsessis.Fuluma.Core.Pools;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Components;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Utils;
using Unity.Collections;
using Unity.Collections.Specialized;
using Unity.Jobs;
using Unity.Mathematics;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif
using UnityEngine;
using UnityEngine.Jobs;

namespace Saesentsessis.Fuluma.Core
{
	/// <summary>
	/// A collection of registered fake lights and the clip boxes that limit them.
	/// </summary>
	/// <remarks>
	/// Every light type is split into two pools by where its transform comes from:
	/// <list type="bullet">
	/// <item><b>Static</b> — transform is set from code (on add and through explicit updates).</item>
	/// <item><b>Dynamic</b> — transform is read from a <see cref="Transform"/> every frame.</item>
	/// </list>
	/// Each pool keeps transforms and light data at the same dense index. A <see cref="LightHandle"/>
	/// records its pool, so one handle is all a caller needs. Native memory (lights and clip boxes) is allocated on the
	/// first add and released with the store.
	/// <para>
	/// Play-mode switches are handled by <c>FulumaLifecycle</c>: every store is released when a mode is
	/// left, and every enabled fake light registers again once the new mode is entered.
	/// </para>
	/// <para>
	/// Files: this one holds every constant and field, the lifecycle and the methods for any light type (which route a
	/// handle to its type's private implementation);
	/// <c>SpotLights</c>, <c>PointLights</c>, <c>ClipBoxes</c> and <c>Profiles</c> the public API of each; <c>Jobs</c> the dynamic transform syncs, the
	/// buffer copies and the culling readers; <c>Rendering</c> what the GPU mirror and the culler read.
	/// </para>
	/// </remarks>
#if UNITY_6000_5_OR_NEWER
	// Stores, the default store and the epoch counter must survive play-mode switches (see FulumaLifecycle).
	[NoAutoStaticsCleanup]
#endif
	[CreateAssetMenu(fileName = "New Light Store", menuName = "Saesentsessis/Fuluma/Light Store")]
	public partial class LightStore : ScriptableObject
	{
		/// <summary>
		/// Most clip boxes one store holds (a light's reference stores a 15-bit box index).
		/// </summary>
		public const int MaxClipBoxes = ClipBoxArray.MaxBoxes;

		/// <summary>
		/// Most clip boxes one light references.
		/// </summary>
		public const int MaxClipBoxesPerLight = PackedClipBoxReferences.Count;

		/// <summary>
		/// Most distinct light profiles the lights of one store use at once (a light's packed data stores a 16-bit slot,
		/// 0 for none).
		/// </summary>
		public const int MaxProfiles = ushort.MaxValue;

		private const Allocator StoreAllocator = Allocator.Persistent;
		private const int InitialSpotLightCapacity = 64;
		private const int InitialPointLightCapacity = 64;
		private const int InitialClipBoxCapacity = 16;
		private const int InitialProfileCapacity = 8;
		private const int DynamicTransformBatchSize = 64;
		private const int DynamicClipBoxBatchSize = 32;

		// Statics below must survive play-mode switches without a domain reload, so none of them is reset.

		/// <summary>
		/// Every store that currently owns native memory.
		/// </summary>
		private static readonly HashSet<LightStore> AllocatedStores = new();

		private static LightStore _default;

		/// <summary>
		/// Source of epochs for every store. Shared so that no two stores (or two allocations of one store)
		/// ever hold the same epoch, which makes a handle from one store fail validation in any other.
		/// Must survive play-mode transitions: a reset could hand out an epoch that a stale handle still carries.
		/// </summary>
		private static uint _lastEpoch;

		/// <summary>
		/// The shared store used when none is assigned: fake light components and clip boxes register in it, and the
		/// render feature draws it, unless their override store is set. Created on first access as a
		/// <see cref="HideFlags.DontSave"/> instance.
		/// </summary>
		public static LightStore Default
		{
			get
			{
				if (_default != null)
					return _default;

				_default = CreateInstance<LightStore>();
				_default.name = "Default Light Store";
				_default.hideFlags = HideFlags.DontSave;
				return _default;
			}
		}

		/// <summary>
		/// Frees the native memory of every store. All handles die; stores allocate again on the next add.
		/// </summary>
		internal static void ReleaseAll()
		{
			foreach (var store in AllocatedStores)
				store.ReleaseNative(untrack: false);

			AllocatedStores.Clear();
		}

#if FULUMA_LIFECYCLE_ATTRIBUTES
		[OnCodeUnloading]
		private static void ReleaseAllOnCodeUnload() => ReleaseAll();
#elif UNITY_EDITOR
		// Before 6000.5: release on code reload explicitly rather than relying on every store's OnDisable during the
		// domain unload (the default store is a DontSave instance).
		[UnityEditor.InitializeOnLoadMethod]
		private static void SubscribeToCodeReload()
		{
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= ReleaseAll;
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += ReleaseAll;
		}
#endif

		private static uint NextEpoch()
		{
			// 0 is reserved for LightHandle.Null.
			if (++_lastEpoch == 0)
				_lastEpoch = 1;

			return _lastEpoch;
		}

		/// <summary>
		/// Removes every transform, keeping the array's memory.
		/// </summary>
		private static void ClearTransforms(TransformAccessArray transforms)
			=> transforms.SetTransforms(Array.Empty<Transform>());

		private static void DisposeTransforms(ref TransformAccessArray transforms)
		{
			if (transforms.isCreated)
				transforms.Dispose();

			transforms = default;
		}

		private static ulong PendingKey(in LightHandle handle)
			=> ((ulong)handle.Type << 40) | ((ulong)handle.Mode << 32) | (uint)handle.Slot.Index;

		private static int PendingPool(FakeLightType type, LightTransformMode mode)
			=> (type == FakeLightType.Point ? 2 : 0) + (mode == LightTransformMode.Dynamic ? 1 : 0);

		[NonSerialized] private uint _epoch;
		[NonSerialized] private bool _allocated;

		/// <summary>
		/// Lights removed while this frame's upload had read the store (see <see cref="Remove(in LightHandle)"/>): still in
		/// the dense arrays, dead to the API, removed by <see cref="FlushLightRemovals"/> before the next frame's upload.
		/// </summary>
		[NonSerialized] private NativeList<LightHandle> _pendingLightRemovals;

		/// <summary>
		/// <see cref="PendingKey"/> of every light in <see cref="_pendingLightRemovals"/>.
		/// </summary>
		[NonSerialized] private NativeHashSet<ulong> _pendingLightKeys;

		/// <summary>
		/// Pending removals per pool (<see cref="PendingPool"/>): static spot, dynamic spot, static point, dynamic point.
		/// </summary>
		[NonSerialized] private int4 _pendingLightCounts;

		/// <summary>
		/// <see cref="Time.frameCount"/> of the last frame that read the store (<see cref="BeginFrameUse"/>); -1 for none
		/// (or forgotten by tests).
		/// </summary>
		[NonSerialized] private int _uploadFrame = -1;

		/// <summary>
		/// <see cref="Generation"/>.
		/// </summary>
		[NonSerialized] private uint _generation;

		[NonSerialized] private SpotLightPool _staticSpotLights;
		[NonSerialized] private SpotLightPool _dynamicSpotLights;

		/// <summary>
		/// Mirrors the dense order of <see cref="_dynamicSpotLights"/>.
		/// </summary>
		[NonSerialized] private TransformAccessArray _dynamicSpotLightTransforms;

		/// <summary>
		/// Pending <see cref="PackDynamicTransformsJob"/> (and the copy of its output); it writes into the dynamic pool's
		/// transform and culling lists.
		/// </summary>
		[NonSerialized] private JobHandle _dynamicSpotLightSync;

		[NonSerialized] private PointLightPool _staticPointLights;
		[NonSerialized] private PointLightPool _dynamicPointLights;

		/// <summary>
		/// Mirrors the dense order of <see cref="_dynamicPointLights"/>.
		/// </summary>
		[NonSerialized] private TransformAccessArray _dynamicPointLightTransforms;

		/// <summary>
		/// Pending <see cref="PackDynamicPointTransformsJob"/> (and the copy of its output); it writes into the dynamic
		/// point pool's transform and culling lists.
		/// </summary>
		[NonSerialized] private JobHandle _dynamicPointLightSync;

		/// <summary>
		/// Pending jobs that read the pools of any light type (culling). Every change to a pool waits for them first.
		/// </summary>
		[NonSerialized] private JobHandle _lightReaders;

		[NonSerialized] private ClipBoxArray _clipBoxes;

		/// <summary>
		/// Mirrors the dense order of <see cref="ClipBoxArray.DynamicBoxes"/>.
		/// </summary>
		[NonSerialized] private TransformAccessArray _dynamicClipBoxTransforms;

		/// <summary>
		/// Pending <see cref="PackDynamicClipBoxesJob"/> (and the copy of the boxes); it writes into the box array.
		/// </summary>
		[NonSerialized] private JobHandle _dynamicClipBoxSync;

		/// <summary>
		/// Indices of removed boxes that lights may still reference. Dropped from the lights in one pass, as late as
		/// possible: before the references are read for the GPU, or before a new box could reuse an index
		/// (<see cref="FlushRemovedClipBoxReferences"/>).
		/// </summary>
		[NonSerialized] private NativeList<int> _removedClipBoxes;

		/// <summary>
		/// The profile table (<see cref="SetProfile"/>): slot <c>s</c> is ID <c>s - 1</c> of this allocator (slot 0 is no
		/// profile, never allocated).
		/// </summary>
		[NonSerialized] private UnsafeSlotAllocator _profileSlots;

		/// <summary>
		/// The profile of each allocated slot, by slot (null for a free one). Managed: it holds the profile objects.
		/// </summary>
		[NonSerialized] private LightProfile[] _profiles = Array.Empty<LightProfile>();

		/// <summary>
		/// The identity each allocated slot was taken for, by slot: the key to drop from <see cref="_profileSlotsById"/>
		/// once the slot is freed, even after its profile was destroyed.
		/// </summary>
		[NonSerialized] private NativeList<UnityObjectId> _profileIds;

		/// <summary>
		/// The slot of every profile in the table.
		/// </summary>
		[NonSerialized] private NativeHashMap<UnityObjectId, int> _profileSlotsById;

		/// <summary>
		/// Some slot may have lost its last light: the next upload frees the slots without users
		/// (<see cref="ReleaseUnusedProfileSlots"/>), so a slot is never reused within a frame.
		/// </summary>
		[NonSerialized] private bool _profileSlotsMayFree;

		/// <summary>
		/// Profile changes made after this frame's upload (<see cref="SetProfile(in LightHandle, LightProfile)"/>): the light
		/// and its new slot, applied at the next frame's (<see cref="FlushProfileChanges"/>). Their slots are taken already.
		/// </summary>
		[NonSerialized] private NativeHashMap<LightHandle, ushort> _pendingProfiles;

		/// <summary>
		/// <see cref="ProfileTableVersion"/>.
		/// </summary>
		[NonSerialized] private int _profileTableVersion;

		/// <summary>
		/// <see cref="ProfileCapacity"/>.
		/// </summary>
		[NonSerialized] private int _profileCapacity = MaxProfiles;

		/// <summary>
		/// Whether the full profile table was warned about (once per store).
		/// </summary>
		[NonSerialized] private bool _warnedFullProfileTable;

		/// <summary>
		/// <see cref="ProfileSlotRange"/>.
		/// </summary>
		[NonSerialized] private int _profileSlotRange = 1;

		/// <summary>
		/// Generation of the store's native memory. Replaced with a new, globally unique value whenever the memory is
		/// allocated or released; handles issued under any other epoch are dead.
		/// </summary>
		internal uint Epoch => _epoch;

		/// <summary>
		/// Whether native memory is currently allocated (lazily, on the first add).
		/// </summary>
		internal bool IsAllocated => _allocated;

		/// <summary>
		/// Changes whenever anything culling reads may have changed: every public mutator (even one that turns out to
		/// change nothing), every dynamic transform or clip box sync, every flush of deferred removals. With
		/// <see cref="Epoch"/>, what a light pass compares to reuse its last culling for an unmoved camera (it wraps; only
		/// equality matters).
		/// </summary>
		internal uint Generation => _generation;

		/// <summary>
		/// Pending light removals (tests).
		/// </summary>
		internal int PendingLightRemovals => _allocated ? _pendingLightRemovals.Length : 0;

		/// <summary>
		/// Whether this frame's GPU upload has already read the store: a removal or a profile change now would move lights
		/// under the frame's culling results (light indices and classes) and GPU copy, so it waits for the next frame.
		/// </summary>
		private bool DefersRemovals => _uploadFrame == Time.frameCount;

		private void OnDisable() => ReleaseNative(untrack: true);

		/// <summary>
		/// Whether the handle refers to a light that is still registered in this store.
		/// </summary>
		/// <param name="handle">A handle of any light type.</param>
		public bool Contains(in LightHandle handle) => TryGetLightIndex(handle, out _);

		/// <summary>
		/// Removes a light of any type. Its handle is dead at once (<see cref="Contains(in LightHandle)"/> false, setters
		/// refuse it) and the counts drop. Once this frame's lights have been sent to the GPU, the light stays drawn until
		/// the next frame, like a light added then appears from the next frame: the frame's culling results and GPU copy
		/// index the lights as they were.
		/// </summary>
		/// <returns>False if the handle was already dead.</returns>
		public bool Remove(in LightHandle handle)
		{
			MarkChanged();
			return handle.Type switch
			{
				FakeLightType.Spot => RemoveSpotLight(handle),
				FakeLightType.Point => RemovePointLight(handle),
				_ => false
			};
		}

		/// <summary>
		/// Sets the clip boxes a light uses, replacing its previous ones. An empty span removes them all.
		/// </summary>
		/// <param name="light">A light of this store.</param>
		/// <param name="boxes">Up to <see cref="MaxClipBoxesPerLight"/> boxes of this store, in any order.</param>
		/// <returns>False, and nothing changed, if the light or any box handle is dead (a box of another store counts
		/// as dead), or a box is listed twice (with either role).</returns>
		/// <exception cref="ArgumentException">More than <see cref="MaxClipBoxesPerLight"/> boxes.</exception>
		public bool SetClipBoxes(in LightHandle light, ReadOnlySpan<ClipBoxReference> boxes)
		{
			MarkChanged();
			return light.Type switch
			{
				FakeLightType.Spot => SetSpotLightClipBoxes(light, boxes),
				FakeLightType.Point => SetPointLightClipBoxes(light, boxes),
				_ => false
			};
		}

		/// <summary>
		/// Sets the clip boxes a light uses from a component's <see cref="ClipBoxSlots"/>: the box of every used slot,
		/// with its role, while that box is registered in this store. Boxes that aren't (disabled, or in another store)
		/// are skipped, and a box a slot already used counts once (the first slot's role).
		/// </summary>
		/// <param name="light">A light of this store.</param>
		/// <param name="slots">The slots to read.</param>
		/// <returns>False, and nothing changed, if the light is dead.</returns>
		public bool SetClipBoxes(in LightHandle light, in ClipBoxSlots slots)
		{
			Span<ClipBoxReference> references = stackalloc ClipBoxReference[ClipBoxSlots.Count];
			var count = 0;

			for (var i = 0; i < ClipBoxSlots.Count; i++)
			{
				var slot = slots[i];
				if (slot.Box == null || slot.Box.TryGetRegistration(out var store, out var box) == false || store != this)
					continue;

				var repeated = false;
				for (var earlier = 0; earlier < count; earlier++)
					repeated |= references[earlier].Handle.Slot.Index == box.Slot.Index;

				if (repeated == false)
					references[count++] = new ClipBoxReference(box, slot.Role);
			}

			return SetClipBoxes(light, references[..count]);
		}

		/// <summary>
		/// Copies the clip boxes a light uses into <paramref name="output"/>.
		/// </summary>
		/// <param name="light">A light of this store.</param>
		/// <param name="output">At least <see cref="MaxClipBoxesPerLight"/> long to be sure to get all of them. Boxes
		/// removed since they were set are skipped.</param>
		/// <param name="count">How many were written.</param>
		/// <returns>False if the light handle is dead.</returns>
		public bool TryGetClipBoxes(in LightHandle light, Span<ClipBoxReference> output, out int count)
		{
			if (light.Type == FakeLightType.Spot)
				return TryGetSpotLightClipBoxes(light, output, out count);

			if (light.Type == FakeLightType.Point)
				return TryGetPointLightClipBoxes(light, output, out count);

			count = 0;
			return false;
		}

		/// <summary>
		/// Removes every fake light of every type and every clip box, invalidating all previously issued
		/// <see cref="LightHandle"/>s and <see cref="ClipBoxHandle"/>s. Native memory stays allocated.
		/// </summary>
		public void Clear()
		{
			ClearSpotLights();
			ClearPointLights();
			ClearClipBoxes();
		}

		/// <summary>
		/// Called by the GPU mirror before it reads the store (every frame's upload precedes its culling): the frame's first call
		/// carries out the removals and profile changes left pending since the last frame and frees the profile slots no light
		/// uses any more; from then on removals and profile changes wait for the next frame.
		/// </summary>
		internal void BeginFrameUse()
		{
			var frame = Time.frameCount;
			if (_uploadFrame == frame)
				return;

			FlushLightRemovals();
			FlushProfileChanges();
			ReleaseUnusedProfileSlots();
			_uploadFrame = frame;
		}

		/// <summary>
		/// Forgets this frame's upload, so removals are immediate again and the next upload flushes (tests render many
		/// frames within one <see cref="Time.frameCount"/>).
		/// </summary>
		internal void ForgetUploadFrame() => _uploadFrame = -1;

		/// <summary>
		/// Removes the lights whose removal was deferred (swap-back in every list, as an immediate removal does).
		/// </summary>
		internal void FlushLightRemovals()
		{
			if (_allocated == false || _pendingLightRemovals.Length == 0)
				return;

			MarkChanged();

			// Their handles must pass the index lookups again for the immediate removal.
			_pendingLightKeys.Clear();
			_pendingLightCounts = int4.zero;

			foreach (var handle in _pendingLightRemovals)
			{
				if (handle.Type == FakeLightType.Spot)
					RemoveSpotLightNow(handle);
				else
					RemovePointLightNow(handle);
			}

			_pendingLightRemovals.Clear();
		}

		/// <summary>
		/// Advances <see cref="Generation"/>.
		/// </summary>
		private void MarkChanged() => _generation++;

		/// <summary>
		/// Marks a live light as removed without touching the dense arrays (see <see cref="Remove(in LightHandle)"/>).
		/// </summary>
		private void DeferRemoval(in LightHandle handle)
		{
			_pendingLightRemovals.Add(handle);
			_pendingLightKeys.Add(PendingKey(handle));
			_pendingLightCounts[PendingPool(handle.Type, handle.Mode)]++;
		}

		private bool IsPendingRemoval(in LightHandle handle)
			=> _pendingLightRemovals.Length != 0 && _pendingLightKeys.Contains(PendingKey(handle));

		/// <summary>
		/// Lights of one pool that are still alive (dense length minus pending removals).
		/// </summary>
		private int LiveCount(int denseLength, FakeLightType type, LightTransformMode mode)
			=> _allocated ? denseLength - _pendingLightCounts[PendingPool(type, mode)] : 0;

		/// <summary>
		/// Defers the removal of every live light of one pool (a clear while this frame's upload has read the store).
		/// </summary>
		private unsafe void DeferRemovalOfAll(in UnsafeSlotAllocator allocator, FakeLightType type, LightTransformMode mode)
		{
			if (allocator.IsCreated == false)
				return;

			for (var dense = 0; dense < allocator.Length; dense++)
			{
				var meta = allocator.MetaPtr[dense];
				var handle = new LightHandle(new StableIndexHandle(meta.ReverseId, meta.Version), _epoch, type, mode);
				if (IsPendingRemoval(handle) == false)
					DeferRemoval(handle);
			}
		}

		private ref SpotLightPool PoolOf(LightTransformMode mode)
		{
			if (mode == LightTransformMode.Static)
				return ref _staticSpotLights;

			return ref _dynamicSpotLights;
		}

		private ref PointLightPool PointPoolOf(LightTransformMode mode)
		{
			if (mode == LightTransformMode.Static)
				return ref _staticPointLights;

			return ref _dynamicPointLights;
		}

		private void EnsureAllocated()
		{
			if (_allocated)
				return;

			AllocateSpotLights();
			AllocatePointLights();
			AllocateClipBoxes();
			AllocateProfiles();
			_pendingLightRemovals = new NativeList<LightHandle>(StoreAllocator);
			_pendingLightKeys = new NativeHashSet<ulong>(16, StoreAllocator);
			_pendingLightCounts = int4.zero;

			_allocated = true;
			_epoch = NextEpoch();

			AllocatedStores.Add(this);
		}

		/// <summary>
		/// Frees all native memory. Every handle issued so far becomes dead.
		/// </summary>
		/// <param name="untrack">Remove the store from <see cref="AllocatedStores"/>. False only while <see cref="ReleaseAll"/> iterates it.</param>
		private void ReleaseNative(bool untrack)
		{
			if (_allocated == false)
				return;

			ReleaseSpotLights();
			ReleasePointLights();
			ReleaseClipBoxes();
			ReleaseProfiles();
			_pendingLightRemovals.Dispose();
			_pendingLightKeys.Dispose();
			_pendingLightCounts = int4.zero;

			_allocated = false;
			_epoch = NextEpoch();

			if (untrack)
				AllocatedStores.Remove(this);
		}
	}
}

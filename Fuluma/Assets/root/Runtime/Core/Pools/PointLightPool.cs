using System;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Rendering.Buffers;
using Unity.Collections;
using Unity.Collections.Specialized;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Core.Pools
{
	/// <summary>
	/// Dense storage for one transform mode of fake point lights.
	/// </summary>
	/// <remarks>
	/// Like <see cref="SpotLightPool"/>: every list shares the dense index (element <c>i</c> of <see cref="Transforms"/>,
	/// <see cref="Lights"/>, <see cref="CullingSpheres"/> and <see cref="ClipBoxes"/> belongs to the same light), and
	/// removal is swap-back in the allocator and every list. A point light's culling input is only its bounding sphere
	/// (<see cref="PointLightCulling.Sphere"/>), kept up to date by every change.
	/// </remarks>
	internal struct PointLightPool : IDisposable
	{
		/// <summary>
		/// Dense index of a live slot of <paramref name="allocator"/>; shared by the pool and the jobs that resolve
		/// handles on their own.
		/// </summary>
		public static unsafe bool TryGetDenseIndex(in UnsafeSlotAllocator allocator, in StableIndexHandle slot,
			out int denseIndex)
		{
			if (allocator.IsCreated == false || allocator.IsValid(slot.Index, slot.Version) == false)
			{
				denseIndex = -1;
				return false;
			}

			denseIndex = allocator.IndicesPtr[slot.Index];
			return true;
		}

		public UnsafeSlotAllocator Allocator;

		/// <summary>
		/// Position and range of each light.
		/// </summary>
		public NativeList<PackedPointTransformData> Transforms;

		/// <summary>
		/// Color and intensity of each light.
		/// </summary>
		public NativeList<PackedPointLightData> Lights;

		/// <summary>
		/// Bounding sphere of each light: center (xyz), radius (w).
		/// </summary>
		public NativeList<float4> CullingSpheres;

		/// <summary>
		/// Each light's clip box references (<see cref="PackedClipBoxReferences.Empty"/> for a light without boxes).
		/// </summary>
		public NativeList<PackedClipBoxReferences> ClipBoxes;

		/// <summary>
		/// Indices whose transform changed since the GPU mirror last consumed them.
		/// </summary>
		public DirtyRange TransformsDirty;

		/// <summary>
		/// Indices whose light data changed since the GPU mirror last consumed them.
		/// </summary>
		public DirtyRange LightsDirty;

		/// <summary>
		/// Indices whose clip box references changed since the GPU mirror last consumed them.
		/// </summary>
		public DirtyRange ClipBoxesDirty;

		/// <summary>
		/// Lights per profile slot (the store's profile table, <see cref="PackedPointLightData.Profile"/>): element
		/// <c>p</c> counts the lights of slot <c>p</c>; the list grows to the largest slot used.
		/// </summary>
		public NativeList<int> ProfileUsers;

		/// <summary>
		/// Bumped whenever a profile gains its first light or loses its last one (the set of used profiles changed).
		/// </summary>
		public int ProfileUsageVersion;

		public PointLightPool(int initialCapacity, AllocatorManager.AllocatorHandle allocator)
		{
			Allocator = new UnsafeSlotAllocator(initialCapacity, allocator);
			Transforms = new NativeList<PackedPointTransformData>(initialCapacity, allocator);
			Lights = new NativeList<PackedPointLightData>(initialCapacity, allocator);
			CullingSpheres = new NativeList<float4>(initialCapacity, allocator);
			ClipBoxes = new NativeList<PackedClipBoxReferences>(initialCapacity, allocator);
			ProfileUsers = new NativeList<int>(1, allocator);
			ProfileUsageVersion = 0;
			TransformsDirty = default;
			LightsDirty = default;
			ClipBoxesDirty = default;
		}

		public readonly bool IsCreated => Allocator.IsCreated;

		public readonly int Length => Allocator.IsCreated ? Allocator.Length : 0;

		public readonly int Capacity => Allocator.IsCreated ? Allocator.Capacity : 0;

		/// <summary>
		/// Appends a light, without clip boxes.
		/// </summary>
		/// <returns>Dense index of the new light.</returns>
		public int Add(float3 position, in PointLightData light, out StableIndexHandle slot)
		{
			PoolKernels.AddPointLight(ref this, position, light, out slot, out var denseIndex);
			return denseIndex;
		}

		public readonly bool TryGetDenseIndex(in StableIndexHandle slot, out int denseIndex)
			=> TryGetDenseIndex(Allocator, slot, out denseIndex);

		/// <summary>
		/// Removes a light by swapping the last one into its place.
		/// </summary>
		/// <param name="removedDense">Dense index that was vacated and refilled by the last light.</param>
		public bool Remove(in StableIndexHandle slot, out int removedDense)
		{
			PoolKernels.RemovePointLight(ref this, slot, out removedDense, out var removed);
			return removed != 0;
		}

		/// <summary>
		/// Moves a light; its range stays.
		/// </summary>
		public void SetPosition(int denseIndex, float3 position)
		{
			var transform = Transforms[denseIndex];
			transform.Position = position;
			Transforms[denseIndex] = transform;
			TransformsDirty.Mark(denseIndex);

			var sphere = CullingSpheres[denseIndex];
			sphere.xyz = position;
			CullingSpheres[denseIndex] = sphere;
		}

		/// <summary>
		/// Gives a light new parameters. The range lives in the transform record, so both are marked.
		/// </summary>
		public void SetLight(int denseIndex, in PointLightData light)
		{
			var transform = Transforms[denseIndex];
			PackingKernels.ReshapePointLight(light, ref transform, out var packed, out var sphere);

			// The profile slot is the store's (SetProfile), not the data's.
			packed.Profile = Lights[denseIndex].Profile;
			Transforms[denseIndex] = transform;
			Lights[denseIndex] = packed;
			CullingSpheres[denseIndex] = sphere;
			TransformsDirty.Mark(denseIndex);
			LightsDirty.Mark(denseIndex);
		}

		public void SetClipBoxes(int denseIndex, in PackedClipBoxReferences references)
		{
			ClipBoxes[denseIndex] = references;
			ClipBoxesDirty.Mark(denseIndex);
		}

		/// <summary>
		/// Takes every light's clip boxes away (all boxes of the store are gone).
		/// </summary>
		public void ClearClipBoxes()
		{
			if (ClipBoxes.Length == 0)
				return;

			for (var i = 0; i < ClipBoxes.Length; i++)
				ClipBoxes[i] = PackedClipBoxReferences.Empty;

			ClipBoxesDirty.Mark(0);
			ClipBoxesDirty.Mark(ClipBoxes.Length - 1);
		}

		/// <summary>
		/// Removes every light. Previously issued slots fail validation afterwards.
		/// </summary>
		public void Clear()
		{
			if (Allocator.IsCreated == false)
				return;

			Allocator.Clear();
			Transforms.Clear();
			Lights.Clear();
			CullingSpheres.Clear();
			ClipBoxes.Clear();
			if (ProfileUsers.Length > 0)
			{
				ProfileUsers.Clear();
				ProfileUsageVersion++;
			}

			// Nothing left to upload; the count alone tells the mirror.
			TransformsDirty.Reset();
			LightsDirty.Reset();
			ClipBoxesDirty.Reset();
		}

		/// <summary>
		/// Gives a light another profile slot (0: none), counting both slots' users.
		/// </summary>
		/// <returns>The slot it had before.</returns>
		public ushort SetProfile(int denseIndex, ushort slot)
		{
			var light = Lights[denseIndex];
			var previous = light.Profile;
			if (previous == slot)
				return previous;

			CountProfile(previous, -1);
			CountProfile(slot, 1);
			light.Profile = slot;
			Lights[denseIndex] = light;
			LightsDirty.Mark(denseIndex);
			return previous;
		}

		/// <summary>
		/// Lights of profile slot <paramref name="profile"/> in this pool.
		/// </summary>
		public readonly int UsersOf(int profile) => profile < ProfileUsers.Length ? ProfileUsers[profile] : 0;

		/// <summary>
		/// <see cref="Add"/>'s body, run by its Burst kernel (<see cref="PoolKernels.AddPointLight"/>).
		/// </summary>
		internal int AddInPlace(float3 position, in PointLightData light, out StableIndexHandle slot)
		{
			// Allocate returns the sparse ID; the new light always takes the next dense index.
			var denseIndex = Allocator.Length;
			var id = Allocator.Allocate(out var version);

			PackingKernels.PlaceNewPointLight(position, light, out var packed, out var transform, out var sphere);
			Transforms.Add(transform);
			Lights.Add(packed);
			CullingSpheres.Add(sphere);
			ClipBoxes.Add(PackedClipBoxReferences.Empty);
			CountProfile(packed.Profile, 1);

			TransformsDirty.Mark(denseIndex);
			LightsDirty.Mark(denseIndex);
			ClipBoxesDirty.Mark(denseIndex);

			slot = new StableIndexHandle(id, version);
			return denseIndex;
		}

		/// <summary>
		/// <see cref="Remove"/>'s body, run by its Burst kernel (<see cref="PoolKernels.RemovePointLight"/>).
		/// </summary>
		internal bool RemoveInPlace(in StableIndexHandle slot, out int removedDense)
		{
			removedDense = -1;

			if (Allocator.IsCreated == false || Allocator.Release(slot.Index, slot.Version, out removedDense, out _) == false)
				return false;

			CountProfile(Lights[removedDense].Profile, -1);
			Transforms.RemoveAtSwapBack(removedDense);
			Lights.RemoveAtSwapBack(removedDense);
			CullingSpheres.RemoveAtSwapBack(removedDense);
			ClipBoxes.RemoveAtSwapBack(removedDense);

			// The last light moved into the vacated slot; removing the last light itself changes only the count.
			if (removedDense < Lights.Length)
			{
				TransformsDirty.Mark(removedDense);
				LightsDirty.Mark(removedDense);
				ClipBoxesDirty.Mark(removedDense);
			}

			return true;
		}

		/// <summary>
		/// Adds <paramref name="change"/> (+1 or -1) to a profile's light count; a count reaching or leaving 0 bumps
		/// <see cref="ProfileUsageVersion"/>. Trailing unused entries are trimmed.
		/// </summary>
		private void CountProfile(int profile, int change)
		{
			if (profile >= ProfileUsers.Length)
				ProfileUsers.Resize(profile + 1, NativeArrayOptions.ClearMemory);

			var before = ProfileUsers[profile];
			ProfileUsers[profile] = before + change;
			if ((before == 0) == (before + change == 0))
				return;

			ProfileUsageVersion++;
			var length = ProfileUsers.Length;
			while (length > 0 && ProfileUsers[length - 1] == 0)
				length--;

			ProfileUsers.Resize(length, NativeArrayOptions.UninitializedMemory);
		}

		public void Dispose()
		{
			// Every list is created with the allocator.
			if (Allocator.IsCreated == false)
				return;

			Allocator.Dispose();
			Transforms.Dispose();
			Lights.Dispose();
			CullingSpheres.Dispose();
			ClipBoxes.Dispose();
			ProfileUsers.Dispose();
			this = default;
		}
	}
}

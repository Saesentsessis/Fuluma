using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Utils;
using Saesentsessis.Rendering.Buffers;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Core
{
	// What the GPU mirror, the culler and the light passes read: the pools' arrays and dirty ranges, the boxes and the
	// references, the profile table.
	public partial class LightStore
	{
		/// <summary>
		/// Whether the store has boxes that follow a <see cref="UnityEngine.Transform"/> (re-packed every frame).
		/// </summary>
		internal bool HasDynamicClipBoxes => _allocated && _clipBoxes.DynamicBoxes.Length > 0;

		/// <summary>
		/// Box indices in use, holes included: the length of <see cref="GetClipBoxes"/>.
		/// </summary>
		internal int ClipBoxIndexCount => _clipBoxes.IndexCount;

		/// <summary>
		/// Removed boxes still waiting to be dropped from the lights' references (for tests).
		/// </summary>
		internal int PendingClipBoxRemovals => _allocated ? _removedClipBoxes.Length : 0;

		/// <summary>
		/// One past the largest profile slot any spot light uses (0 without spot lights; 1 when none is profiled).
		/// </summary>
		internal int SpotLightProfileRange => _allocated
			? math.max(_staticSpotLights.ProfileUsers.Length, _dynamicSpotLights.ProfileUsers.Length)
			: 0;

		/// <summary>
		/// One past the largest profile slot any point light uses (0 without point lights; 1 when none is profiled).
		/// </summary>
		internal int PointLightProfileRange => _allocated
			? math.max(_staticPointLights.ProfileUsers.Length, _dynamicPointLights.ProfileUsers.Length)
			: 0;

		/// <summary>
		/// Whether some spot light has a profile.
		/// </summary>
		internal bool HasSpotLightProfiles => SpotLightProfileRange > 1;

		/// <summary>
		/// Whether some point light has a profile.
		/// </summary>
		internal bool HasPointLightProfiles => PointLightProfileRange > 1;

		/// <summary>
		/// One past the largest allocated profile slot (1 without any): every slot a light's data may name until the next
		/// upload.
		/// </summary>
		internal int ProfileSlotRange => _allocated ? _profileSlotRange : 1;

		/// <summary>
		/// Changes whenever a profile slot is taken or freed, or the object a slot holds changes (an undone destroy brought
		/// its identity back, <see cref="ReplaceProfile"/>), and when the store is allocated or released.
		/// </summary>
		internal int ProfileTableVersion => _profileTableVersion;

		/// <summary>
		/// <see cref="PointLightProfileUsageKey"/> for spot lights.
		/// </summary>
		internal long SpotLightProfileUsageKey => _allocated
			? ((long)_epoch << 32) | (uint)(_staticSpotLights.ProfileUsageVersion + _dynamicSpotLights.ProfileUsageVersion)
			: (long)_epoch << 32;

		/// <summary>
		/// Changes whenever the set of profile slots point lights use changes (a slot gains its first light or loses its
		/// last one, in either pool) or the store is reallocated or released.
		/// </summary>
		internal long PointLightProfileUsageKey => _allocated
			? ((long)_epoch << 32) | (uint)(_staticPointLights.ProfileUsageVersion + _dynamicPointLights.ProfileUsageVersion)
			: (long)_epoch << 32;

		/// <summary>
		/// The profile of slot <paramref name="slot"/>: null for 0, a free slot or a destroyed profile.
		/// </summary>
		internal LightProfile ProfileOfSlot(int slot)
		{
			if (slot <= 0 || slot >= _profiles.Length)
				return null;

			var profile = _profiles[slot];
			return profile != null ? profile : null;
		}

		/// <summary>
		/// The slot <paramref name="profile"/> holds in the table, or 0 when it holds none (tests).
		/// </summary>
		internal int ProfileSlotOf(LightProfile profile)
		{
			var id = UnityObjectId.Of(profile);
			return _allocated && id.IsNone == false && _profileSlotsById.TryGetValue(id, out var slot) ? slot : 0;
		}

		/// <summary>
		/// Spot lights (both pools) of profile slot <paramref name="slot"/>.
		/// </summary>
		internal int SpotLightProfileUsers(int slot)
			=> _allocated ? _staticSpotLights.UsersOf(slot) + _dynamicSpotLights.UsersOf(slot) : 0;

		/// <summary>
		/// Point lights (both pools) of profile slot <paramref name="slot"/>.
		/// </summary>
		internal int PointLightProfileUsers(int slot)
			=> _allocated ? _staticPointLights.UsersOf(slot) + _dynamicPointLights.UsersOf(slot) : 0;

		/// <summary>
		/// Whether some spot light (static or dynamic) uses profile slot <paramref name="slot"/>.
		/// </summary>
		internal bool IsSpotLightProfileUsed(int slot) => SpotLightProfileUsers(slot) > 0;

		/// <summary>
		/// Whether some point light (static or dynamic) uses profile slot <paramref name="slot"/>.
		/// </summary>
		internal bool IsPointLightProfileUsed(int slot) => PointLightProfileUsers(slot) > 0;

		/// <summary>
		/// Packed boxes by box index (holes included). Complete <see cref="CompleteClipBoxJobs"/> first.
		/// </summary>
		internal NativeArray<PackedClipBoxData> GetClipBoxes() => _allocated ? _clipBoxes.Boxes.AsArray() : default;

		/// <summary>
		/// One pool's packed transforms, by dense index. For the dynamic pool, written by the transform sync.
		/// </summary>
		internal NativeArray<PackedTransformData> GetSpotLightTransforms(LightTransformMode mode)
			=> _allocated ? PoolOf(mode).Transforms.AsArray() : default;

		/// <summary>
		/// One pool's packed light data, by dense index, index-aligned with <see cref="GetSpotLightTransforms"/>.
		/// </summary>
		internal NativeArray<PackedSpotLightData> GetSpotLights(LightTransformMode mode)
			=> _allocated ? PoolOf(mode).Lights.AsArray() : default;

		/// <summary>
		/// Hands the changed index ranges of one pool to the GPU mirror and resets them. The store has a single GPU
		/// mirror, so consuming here is safe. Dynamic transforms are re-uploaded every frame, so their range is consumed
		/// but meaningless.
		/// </summary>
		internal void ConsumeSpotLightDirtyRanges(LightTransformMode mode, out BufferRange transforms, out BufferRange lights)
		{
			ref var pool = ref PoolOf(mode);
			transforms = pool.TransformsDirty.Consume(pool.Length);
			lights = pool.LightsDirty.Consume(pool.Length);
		}

		/// <summary>
		/// Culling input of one pool: bounding spheres and unpacked lights, index-aligned with the GPU buffers. For the
		/// dynamic pool, read them only after <paramref name="dependency"/> (this frame's transform sync).
		/// Register the reading job with <see cref="AddLightReader"/>.
		/// </summary>
		internal void GetSpotLightCullingInput(LightTransformMode mode, out NativeArray<float4> spheres,
			out NativeArray<SpotLightCullingData> lights, out JobHandle dependency)
		{
			ref var pool = ref PoolOf(mode);
			spheres = _allocated ? pool.CullingSpheres.AsArray() : default;
			lights = _allocated ? pool.CullingData.AsArray() : default;
			dependency = mode == LightTransformMode.Static ? default : _dynamicSpotLightSync;
		}

		/// <summary>
		/// One pool's clip box references, index-aligned with its lights. References to removed boxes are dropped first.
		/// </summary>
		internal NativeArray<PackedClipBoxReferences> GetSpotLightClipBoxReferences(LightTransformMode mode)
		{
			FlushRemovedClipBoxReferences();
			return _allocated ? PoolOf(mode).ClipBoxes.AsArray() : default;
		}

		/// <summary>
		/// Hands one pool's changed reference range to the GPU mirror and resets it. References to removed boxes are
		/// dropped first.
		/// </summary>
		internal BufferRange ConsumeSpotLightClipBoxDirtyRange(LightTransformMode mode)
		{
			FlushRemovedClipBoxReferences();

			ref var pool = ref PoolOf(mode);
			return pool.ClipBoxesDirty.Consume(pool.Length);
		}

		/// <summary>
		/// One point pool's packed transforms (position and range), by dense index. For the dynamic pool, written by the
		/// transform sync.
		/// </summary>
		internal NativeArray<PackedPointTransformData> GetPointLightTransforms(LightTransformMode mode)
			=> _allocated ? PointPoolOf(mode).Transforms.AsArray() : default;

		/// <summary>
		/// One point pool's packed light data, by dense index, index-aligned with <see cref="GetPointLightTransforms"/>.
		/// </summary>
		internal NativeArray<PackedPointLightData> GetPointLights(LightTransformMode mode)
			=> _allocated ? PointPoolOf(mode).Lights.AsArray() : default;

		/// <summary>
		/// <see cref="ConsumeSpotLightDirtyRanges"/> for a point pool.
		/// </summary>
		internal void ConsumePointLightDirtyRanges(LightTransformMode mode, out BufferRange transforms, out BufferRange lights)
		{
			ref var pool = ref PointPoolOf(mode);
			transforms = pool.TransformsDirty.Consume(pool.Length);
			lights = pool.LightsDirty.Consume(pool.Length);
		}

		/// <summary>
		/// Culling input of one point pool: bounding spheres, index-aligned with the GPU buffers. For the dynamic pool,
		/// read them only after <paramref name="dependency"/> (this frame's transform sync). Register the reading job with
		/// <see cref="AddLightReader"/>.
		/// </summary>
		internal void GetPointLightCullingInput(LightTransformMode mode, out NativeArray<float4> spheres, out JobHandle dependency)
		{
			spheres = _allocated ? PointPoolOf(mode).CullingSpheres.AsArray() : default;
			dependency = mode == LightTransformMode.Static ? default : _dynamicPointLightSync;
		}

		/// <summary>
		/// One point pool's clip box references, index-aligned with its lights. References to removed boxes are dropped
		/// first.
		/// </summary>
		internal NativeArray<PackedClipBoxReferences> GetPointLightClipBoxReferences(LightTransformMode mode)
		{
			FlushRemovedClipBoxReferences();
			return _allocated ? PointPoolOf(mode).ClipBoxes.AsArray() : default;
		}

		/// <summary>
		/// Hands one point pool's changed reference range to the GPU mirror and resets it. References to removed boxes are
		/// dropped first.
		/// </summary>
		internal BufferRange ConsumePointLightClipBoxDirtyRange(LightTransformMode mode)
		{
			FlushRemovedClipBoxReferences();

			ref var pool = ref PointPoolOf(mode);
			return pool.ClipBoxesDirty.Consume(pool.Length);
		}

		/// <summary>
		/// Hands the changed box index range to the GPU mirror and resets it.
		/// </summary>
		internal BufferRange ConsumeClipBoxDirtyRange() => _clipBoxes.BoxesDirty.Consume(_clipBoxes.IndexCount);
	}
}

using System;
using Saesentsessis.Fuluma.Core.Pools;
using Saesentsessis.Fuluma.Data;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Jobs;

namespace Saesentsessis.Fuluma.Core
{
	// Point lights: adding, moving, changing and removing them. A point light has no direction, so it is placed by a
	// position alone; a dynamic one follows its Transform's position (rotation and scale are ignored).
	public partial class LightStore
	{
		/// <summary>
		/// Number of fake point lights registered for rendering, in both pools.
		/// </summary>
		public int PointLightCount => StaticPointLightCount + DynamicPointLightCount;

		/// <summary>
		/// Number of static fake point lights (position set from code).
		/// </summary>
		public int StaticPointLightCount => LiveCount(_staticPointLights.Length, FakeLightType.Point, LightTransformMode.Static);

		/// <summary>
		/// Number of dynamic fake point lights (position read from a <see cref="Transform"/> every frame).
		/// </summary>
		public int DynamicPointLightCount => LiveCount(_dynamicPointLights.Length, FakeLightType.Point, LightTransformMode.Dynamic);

		/// <summary>
		/// Lights the static point pool holds before it grows. 0 until the store allocates.
		/// </summary>
		internal int StaticPointLightCapacity => _staticPointLights.Capacity;

		/// <summary>
		/// Lights the dynamic point pool holds before it grows. 0 until the store allocates.
		/// </summary>
		internal int DynamicPointLightCapacity => _dynamicPointLights.Capacity;

		/// <summary>
		/// Adds a static fake point light. Its position changes only through <see cref="SetPointLightPosition"/>.
		/// </summary>
		/// <param name="position">Initial world-space position.</param>
		/// <param name="light">Raw fake point light data.</param>
		/// <returns>Handle to update/remove the added light.</returns>
		public LightHandle AddPointLight(float3 position, in PointLightData light)
		{
			MarkChanged();
			EnsureAllocated();
			CompletePointLightJobs(LightTransformMode.Static);

			_staticPointLights.Add(position, light, out var slot);
			return new LightHandle(slot, _epoch, FakeLightType.Point, LightTransformMode.Static);
		}

		/// <summary>
		/// Adds a dynamic fake point light that follows <paramref name="transform"/>'s position every frame.
		/// </summary>
		/// <remarks>Main thread only.</remarks>
		/// <param name="transform">Transform to follow. The store keeps a reference until the light is removed.</param>
		/// <param name="light">Raw fake point light data.</param>
		/// <returns>Handle to update/remove the added light.</returns>
		/// <exception cref="ArgumentNullException"><paramref name="transform"/> is null.</exception>
		public LightHandle AddPointLight(Transform transform, in PointLightData light)
		{
			MarkChanged();
			if (transform == null)
				throw new ArgumentNullException(nameof(transform));

			EnsureAllocated();
			CompletePointLightJobs(LightTransformMode.Dynamic);

			_dynamicPointLights.Add(transform.position, light, out var slot);
			_dynamicPointLightTransforms.Add(transform);
			return new LightHandle(slot, _epoch, FakeLightType.Point, LightTransformMode.Dynamic);
		}

		/// <summary>
		/// Replaces the color, intensity and range of a point light in either pool (its profile stays: see
		/// <see cref="SetProfile"/>).
		/// </summary>
		/// <returns>False if the handle is dead.</returns>
		public bool SetPointLight(in LightHandle handle, in PointLightData light)
		{
			MarkChanged();
			if (TryGetPointLightIndex(handle, out var denseIndex) == false)
				return false;

			// The dynamic sync job reads and writes the transform and culling lists too.
			CompletePointLightJobs(handle.Mode);
			PointPoolOf(handle.Mode).SetLight(denseIndex, light);
			return true;
		}

		/// <summary>
		/// Moves a static point light.
		/// </summary>
		/// <returns>False if the handle is dead or refers to a dynamic point light, whose position is owned by its
		/// <see cref="Transform"/>.</returns>
		public bool SetPointLightPosition(in LightHandle handle, float3 position)
		{
			MarkChanged();
			if (handle.Mode != LightTransformMode.Static || TryGetPointLightIndex(handle, out var denseIndex) == false)
				return false;

			CompletePointLightJobs(LightTransformMode.Static);
			_staticPointLights.SetPosition(denseIndex, position);
			return true;
		}

		/// <summary>
		/// Moves many static point lights at once: <c>handles[i]</c> to <c>positions[i]</c>. Same result as calling
		/// <see cref="SetPointLightPosition"/> for each, done by a Burst job over the worker threads and waited for here.
		/// </summary>
		/// <remarks>
		/// Handles that are dead, from another store or refer to dynamic point lights are skipped. A light listed twice
		/// gets one of its positions, in no defined order.
		/// </remarks>
		/// <returns>How many lights were moved.</returns>
		/// <exception cref="ArgumentException">The arrays differ in length.</exception>
		public int SetPointLightPositions(NativeArray<LightHandle> handles, NativeArray<float3> positions)
		{
			MarkChanged();
			if (handles.Length != positions.Length)
				throw new ArgumentException($"{handles.Length} handles but {positions.Length} positions.", nameof(positions));

			if (_allocated == false || handles.Length == 0 || _staticPointLights.Length == 0)
				return 0;

			CompletePointLightJobs(LightTransformMode.Static);

			var batchCount = (handles.Length + SetStaticPointPositionsJob.BatchSize - 1) / SetStaticPointPositionsJob.BatchSize;
			using var batchResults = new NativeArray<int3>(batchCount, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);

			new SetStaticPointPositionsJob
			{
				Handles = handles,
				Positions = positions,
				Allocator = _staticPointLights.Allocator,
				Epoch = _epoch,
				Transforms = _staticPointLights.Transforms.AsArray(),
				CullingSpheres = _staticPointLights.CullingSpheres.AsArray(),
				BatchResults = batchResults
			}.ScheduleBatch(handles.Length, SetStaticPointPositionsJob.BatchSize).Complete();

			var moved = 0;
			foreach (var batch in batchResults)
			{
				// x: lowest moved dense index, y: highest, z: moved count.
				if (batch.z == 0)
					continue;

				_staticPointLights.TransformsDirty.Mark(batch.x);
				_staticPointLights.TransformsDirty.Mark(batch.y);
				moved += batch.z;
			}

			return moved;
		}

		/// <summary>
		/// Removes every point light from both pools, invalidating their handles.
		/// </summary>
		public void ClearPointLights()
		{
			MarkChanged();
			if (_allocated == false)
				return;

			// Once this frame's upload has read the store, the lights stay in the arrays until the next frame (see Remove).
			if (DefersRemovals)
			{
				DeferRemovalOfAll(_staticPointLights.Allocator, FakeLightType.Point, LightTransformMode.Static);
				DeferRemovalOfAll(_dynamicPointLights.Allocator, FakeLightType.Point, LightTransformMode.Dynamic);
				return;
			}

			CompletePointLightJobs(LightTransformMode.Dynamic);

			_staticPointLights.Clear();
			_dynamicPointLights.Clear();
			ClearTransforms(_dynamicPointLightTransforms);
			NoteProfileUsersRemoved();
		}

		/// <summary>
		/// Removes a point light from whichever pool it lives in (see <see cref="Remove(in LightHandle)"/>).
		/// </summary>
		private bool RemovePointLight(in LightHandle handle)
		{
			if (TryGetPointLightIndex(handle, out _) == false)
				return false;

			if (DefersRemovals)
				DeferRemoval(handle);
			else
				RemovePointLightNow(handle);

			return true;
		}

		/// <summary>
		/// Removes a live point light from its pool's lists at once (swap-back).
		/// </summary>
		private void RemovePointLightNow(in LightHandle handle)
		{
			CompletePointLightJobs(handle.Mode);
			PointPoolOf(handle.Mode).Remove(handle.Slot, out var removedDense);
			NoteProfileUsersRemoved();

			if (handle.Mode == LightTransformMode.Dynamic)
				_dynamicPointLightTransforms.RemoveAtSwapBack(removedDense);
		}

		/// <summary>
		/// The dense index of a live point light of this store; false for a dead handle or one of another store or type.
		/// </summary>
		private bool TryGetPointLightIndex(in LightHandle handle, out int denseIndex)
		{
			denseIndex = -1;
			return _allocated && handle.Type == FakeLightType.Point && handle.Epoch == _epoch
			       && PointPoolOf(handle.Mode).TryGetDenseIndex(handle.Slot, out denseIndex) && IsPendingRemoval(handle) == false;
		}

		private void AllocatePointLights()
		{
			_staticPointLights = new PointLightPool(InitialPointLightCapacity, StoreAllocator);
			_dynamicPointLights = new PointLightPool(InitialPointLightCapacity, StoreAllocator);
			_dynamicPointLightTransforms = new TransformAccessArray(InitialPointLightCapacity);
		}

		private void ReleasePointLights()
		{
			CompletePointLightJobs(LightTransformMode.Dynamic);

			_staticPointLights.Dispose();
			_dynamicPointLights.Dispose();
			DisposeTransforms(ref _dynamicPointLightTransforms);
		}
	}
}

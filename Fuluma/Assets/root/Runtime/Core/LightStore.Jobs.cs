using Saesentsessis.Fuluma.Core.Pools;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Buffers;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Jobs;

namespace Saesentsessis.Fuluma.Core
{
	// Jobs: the per-frame dynamic transform syncs of lights and boxes, the copies of their results into locked GPU
	// buffers, and the culling jobs that read the pools.
	public partial class LightStore
	{
		/// <summary>
		/// Copies <paramref name="byteCount"/> bytes from <paramref name="source"/> to <paramref name="destination"/> on a
		/// worker once <paramref name="dependency"/> is done.
		/// </summary>
		private static unsafe JobHandle ScheduleCopy(void* source, void* destination, long byteCount, JobHandle dependency)
		{
			return new GraphicsBufferCopyJob
			{
				SourcePtr = source,
				DestinationPtr = destination,
				ByteCount = byteCount
			}.Schedule(dependency);
		}

		/// <summary>
		/// Schedules the per-frame copy of every dynamic spot light's <see cref="Transform"/> into the dynamic pool's
		/// transform and culling lists.
		/// </summary>
		/// <remarks>
		/// The store completes this job itself before any change to the dynamic pool. Readers must depend on the returned
		/// handle or call <see cref="CompleteSpotLightJobs"/> with <see cref="LightTransformMode.Dynamic"/>.
		/// </remarks>
		/// <param name="dependency">Job the sync waits for.</param>
		/// <returns>The sync job, or <paramref name="dependency"/> when there are no dynamic spot lights.</returns>
		internal JobHandle ScheduleDynamicSpotLightSync(JobHandle dependency = default)
		{
			MarkChanged();
			if (_dynamicSpotLights.Length == 0)
				return dependency;

			_dynamicSpotLightSync = new PackDynamicTransformsJob
			{
				Output = _dynamicSpotLights.Transforms.AsArray(),
				CullingSpheres = _dynamicSpotLights.CullingSpheres.AsArray(),
				CullingData = _dynamicSpotLights.CullingData.AsArray()
			}.ScheduleReadOnly(_dynamicSpotLightTransforms, DynamicTransformBatchSize,
				JobHandle.CombineDependencies(dependency, _dynamicSpotLightSync, _lightReaders));

			return _dynamicSpotLightSync;
		}

		/// <summary>
		/// Syncs dynamic transforms from their <see cref="Transform"/>s and copies the result to
		/// <paramref name="destination"/> (typically a locked GPU buffer), all off the main thread.
		/// </summary>
		/// <remarks>
		/// The copy reads the store's memory through a raw pointer, which the job safety system can't see. The store
		/// therefore tracks the returned job like its own sync job: any structural change to the dynamic pool, and
		/// releasing the store, waits for it first.
		/// </remarks>
		/// <param name="destination">At least <see cref="DynamicSpotLightCount"/> elements; must stay valid until the
		/// returned job completes.</param>
		internal unsafe JobHandle ScheduleDynamicSpotLightCopy(void* destination, JobHandle dependency = default)
		{
			MarkChanged();
			var count = _dynamicSpotLights.Length; // dense: lights pending removal are still synced
			if (count == 0)
				return dependency;

			// Last frame's sync and copy should already be done; completing makes taking the pointer legal.
			CompleteSpotLightJobs(LightTransformMode.Dynamic);

			var source = NativeListUnsafeUtility.GetUnsafeReadOnlyPtr(_dynamicSpotLights.Transforms);
			_dynamicSpotLightSync = ScheduleCopy(source, destination, (long)PackedTransformData.Size * count,
				ScheduleDynamicSpotLightSync(dependency));

			return _dynamicSpotLightSync;
		}

		/// <summary>
		/// Waits for the jobs that touch one spot pool: the culling jobs reading any pool, and for the dynamic pool also its
		/// transform sync (and any copy of its output).
		/// </summary>
		internal void CompleteSpotLightJobs(LightTransformMode mode)
		{
			CompleteLightReaders();

			if (mode == LightTransformMode.Static)
				return;

			_dynamicSpotLightSync.Complete();
			_dynamicSpotLightSync = default;
		}

		/// <summary>
		/// Waits for every job reading the pools of any light type (see <see cref="AddLightReader"/>).
		/// </summary>
		internal void CompleteLightReaders()
		{
			_lightReaders.Complete();
			_lightReaders = default;
		}

		/// <summary>
		/// Registers a job that reads the pools' culling lists or clip box references (any light type), so changes to the
		/// pools wait for it.
		/// </summary>
		internal void AddLightReader(JobHandle reader)
			=> _lightReaders = JobHandle.CombineDependencies(_lightReaders, reader);

		/// <summary>
		/// Schedules the per-frame copy of every dynamic point light's <see cref="Transform"/> position into the dynamic
		/// point pool's transform and culling lists.
		/// </summary>
		/// <remarks>
		/// The store completes this job itself before any change to the dynamic point pool. Readers must depend on the
		/// returned handle or call <see cref="CompletePointLightJobs"/> with <see cref="LightTransformMode.Dynamic"/>.
		/// </remarks>
		/// <param name="dependency">Job the sync waits for.</param>
		/// <returns>The sync job, or <paramref name="dependency"/> when there are no dynamic point lights.</returns>
		internal JobHandle ScheduleDynamicPointLightSync(JobHandle dependency = default)
		{
			MarkChanged();
			if (_dynamicPointLights.Length == 0)
				return dependency;

			_dynamicPointLightSync = new PackDynamicPointTransformsJob
			{
				Transforms = _dynamicPointLights.Transforms.AsArray(),
				CullingSpheres = _dynamicPointLights.CullingSpheres.AsArray()
			}.ScheduleReadOnly(_dynamicPointLightTransforms, DynamicTransformBatchSize,
				JobHandle.CombineDependencies(dependency, _dynamicPointLightSync, _lightReaders));

			return _dynamicPointLightSync;
		}

		/// <summary>
		/// Syncs dynamic point light positions from their <see cref="Transform"/>s and copies the transforms to
		/// <paramref name="destination"/> (typically a locked GPU buffer), all off the main thread. Tracked like
		/// <see cref="ScheduleDynamicSpotLightCopy"/>.
		/// </summary>
		/// <param name="destination">At least <see cref="DynamicPointLightCount"/> elements; must stay valid until the
		/// returned job completes.</param>
		internal unsafe JobHandle ScheduleDynamicPointLightCopy(void* destination, JobHandle dependency = default)
		{
			MarkChanged();
			var count = _dynamicPointLights.Length; // dense: lights pending removal are still synced
			if (count == 0)
				return dependency;

			// Last frame's sync and copy should already be done; completing makes taking the pointer legal.
			CompletePointLightJobs(LightTransformMode.Dynamic);

			var source = NativeListUnsafeUtility.GetUnsafeReadOnlyPtr(_dynamicPointLights.Transforms);
			_dynamicPointLightSync = ScheduleCopy(source, destination, (long)PackedPointTransformData.Size * count,
				ScheduleDynamicPointLightSync(dependency));

			return _dynamicPointLightSync;
		}

		/// <summary>
		/// Waits for the jobs that touch one point pool: the culling jobs reading any pool, and for the dynamic pool also
		/// its transform sync (and any copy of its output).
		/// </summary>
		internal void CompletePointLightJobs(LightTransformMode mode)
		{
			CompleteLightReaders();

			if (mode == LightTransformMode.Static)
				return;

			_dynamicPointLightSync.Complete();
			_dynamicPointLightSync = default;
		}

		/// <summary>
		/// Schedules the per-frame re-packing of every dynamic clip box from its <see cref="Transform"/>.
		/// </summary>
		/// <remarks>
		/// The store completes this job itself before any change to the boxes. Readers of the box array must depend on
		/// the returned handle or call <see cref="CompleteClipBoxJobs"/>.
		/// </remarks>
		/// <param name="dependency">Job the sync waits for.</param>
		/// <returns>The sync job, or <paramref name="dependency"/> when there are no dynamic boxes.</returns>
		internal JobHandle ScheduleDynamicClipBoxSync(JobHandle dependency = default)
		{
			MarkChanged();
			if (HasDynamicClipBoxes == false)
				return dependency;

			MarkDynamicClipBoxesDirty();

			_dynamicClipBoxSync = new PackDynamicClipBoxesJob
			{
				DynamicBoxes = _clipBoxes.DynamicBoxes.AsArray(),
				Shapes = _clipBoxes.Shapes.AsArray(),
				Boxes = _clipBoxes.Boxes.AsArray()
			}.ScheduleReadOnly(_dynamicClipBoxTransforms, DynamicClipBoxBatchSize,
				JobHandle.CombineDependencies(dependency, _dynamicClipBoxSync));

			return _dynamicClipBoxSync;
		}

		/// <summary>
		/// Re-packs the dynamic boxes and copies every box (static ones too, holes included: <see cref="ClipBoxIndexCount"/>
		/// of them) to <paramref name="destination"/>, typically a locked GPU buffer, all off the main thread. The store
		/// completes the copy itself before any box changes (<see cref="CompleteClipBoxJobs"/>).
		/// </summary>
		internal unsafe JobHandle ScheduleClipBoxCopy(void* destination, JobHandle dependency = default)
		{
			MarkChanged();
			var count = ClipBoxIndexCount;
			if (count == 0)
				return dependency;

			// Last frame's packing and copy should already be done; completing makes taking the pointer legal.
			CompleteClipBoxJobs();

			var source = NativeListUnsafeUtility.GetUnsafeReadOnlyPtr(_clipBoxes.Boxes);
			_dynamicClipBoxSync = ScheduleCopy(source, destination, (long)PackedClipBoxData.Size * count,
				ScheduleDynamicClipBoxSync(dependency));

			return _dynamicClipBoxSync;
		}

		/// <summary>
		/// Waits for the job scheduled by <see cref="ScheduleDynamicClipBoxSync"/> (and for any copy of the boxes
		/// scheduled after it).
		/// </summary>
		internal void CompleteClipBoxJobs()
		{
			_dynamicClipBoxSync.Complete();
			_dynamicClipBoxSync = default;
		}

		/// <summary>
		/// Dynamic boxes are re-packed every frame: marks the index range they span.
		/// </summary>
		private void MarkDynamicClipBoxesDirty()
		{
			var dynamicBoxes = _clipBoxes.DynamicBoxes;
			var low = int.MaxValue;
			var high = int.MinValue;

			for (var i = dynamicBoxes.Length - 1; i >= 0; i--)
			{
				low = math.min(low, dynamicBoxes[i]);
				high = math.max(high, dynamicBoxes[i]);
			}

			_clipBoxes.BoxesDirty.Mark(low);
			_clipBoxes.BoxesDirty.Mark(high);
		}
	}
}

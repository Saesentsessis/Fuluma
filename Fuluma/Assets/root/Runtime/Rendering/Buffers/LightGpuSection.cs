using System;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Rendering.Buffers;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Buffers
{
	/// <summary>
	/// The GPU copy of one light type's two pools inside a <see cref="LightGpuMirror"/>.
	/// </summary>
	/// <remarks>
	/// <list type="bullet">
	/// <item><b>Static pool</b>: one transform buffer and one light buffer, updated with <c>SetData</c> over the dirty ranges
	/// the store recorded since the last upload. Fully re-uploaded when the store's epoch changes or a buffer grows.</item>
	/// <item><b>Dynamic pool</b>: light data the same way. Transforms are re-read every frame (the store's sync job), then a
	/// copy job writes them into the next buffer of a <see cref="GraphicsBufferRing"/>, locked for the copy.</item>
	/// <item>Each pool's per-light clip box references, uploaded like the light data.</item>
	/// </list>
	/// Subclasses say which of the store's arrays and jobs belong to their light type. A constant-buffer mirror creates no
	/// buffers: its sections only keep the counts and schedule the dynamic sync.
	/// </remarks>
	/// <typeparam name="TTransform">The type's packed transform record.</typeparam>
	/// <typeparam name="TLight">The type's packed light record.</typeparam>
	internal abstract class LightGpuSection<TTransform, TLight> : IDisposable
		where TTransform : unmanaged
		where TLight : unmanaged
	{
		private static readonly int TransformSize = UnsafeUtility.SizeOf<TTransform>();
		private static readonly int LightSize = UnsafeUtility.SizeOf<TLight>();

		private readonly int _ringLength;

		private GraphicsBuffer _staticTransforms;
		private GraphicsBuffer _staticLights;
		private GraphicsBuffer _dynamicLights;
		private GraphicsBuffer _staticClipBoxReferences;
		private GraphicsBuffer _dynamicClipBoxReferences;
		private GraphicsBufferRing _dynamicTransforms;
		private int _dynamicTransformCapacity;

		private int _lastTransformFrame = -1;
		private bool _transformsLocked;

		/// <param name="capacity">Lights the buffers are created for; 0 for a constant-buffer mirror (no buffers).</param>
		/// <param name="ringLength">Buffers in the dynamic transform ring.</param>
		protected LightGpuSection(int capacity, int ringLength)
		{
			_ringLength = ringLength;
			if (capacity <= 0)
				return;

			_staticTransforms = LightGpuMirror.CreateBuffer(capacity, TransformSize);
			_staticLights = LightGpuMirror.CreateBuffer(capacity, LightSize);
			_dynamicLights = LightGpuMirror.CreateBuffer(capacity, LightSize);
			_staticClipBoxReferences = LightGpuMirror.CreateBuffer(capacity, PackedClipBoxReferences.Size);
			_dynamicClipBoxReferences = LightGpuMirror.CreateBuffer(capacity, PackedClipBoxReferences.Size);
			_dynamicTransforms = LightGpuMirror.CreateRing(capacity, TransformSize, _ringLength);
			_dynamicTransformCapacity = capacity;
		}

		public GraphicsBuffer StaticTransforms => _staticTransforms;
		public GraphicsBuffer StaticLights => _staticLights;
		public GraphicsBuffer DynamicLights => _dynamicLights;

		/// <summary>
		/// The ring buffer written this frame. Bind it after <see cref="LightGpuMirror.Upload"/>.
		/// </summary>
		public GraphicsBuffer DynamicTransforms => _dynamicTransforms.IsCreated ? _dynamicTransforms.Current : null;

		/// <summary>
		/// The static pool's per-light clip box references, index-aligned with <see cref="StaticLights"/>.
		/// </summary>
		public GraphicsBuffer StaticClipBoxReferences => _staticClipBoxReferences;

		/// <summary>
		/// The dynamic pool's per-light clip box references, index-aligned with <see cref="DynamicLights"/>.
		/// </summary>
		public GraphicsBuffer DynamicClipBoxReferences => _dynamicClipBoxReferences;

		/// <summary>
		/// Number of valid static lights in the buffers as of the last upload.
		/// </summary>
		public int StaticCount { get; private set; }

		/// <summary>
		/// Number of valid dynamic lights in the buffers as of the last upload.
		/// </summary>
		public int DynamicCount { get; private set; }

		/// <summary>
		/// The <see cref="Time.frameCount"/> the dynamic transforms were last written or synced in, -1 before that (tests'
		/// diagnostics).
		/// </summary>
		internal int LastTransformFrame => _lastTransformFrame;

		/// <summary>
		/// Brings this type's buffers up to date with <paramref name="store"/>: static data, dynamic light data and clip
		/// box references as dirty ranges, dynamic transforms once per frame through the ring (a job that runs until
		/// <see cref="CompleteUploads"/>).
		/// </summary>
		/// <param name="fullUpload">The store's epoch changed: upload everything.</param>
		public void Upload(LightStore store, bool fullUpload)
		{
			UploadStatic(store, fullUpload);
			UploadDynamicLights(store, fullUpload);
			UploadDynamicTransforms(store);
			UploadClipBoxReferences(store, LightTransformMode.Static, ref _staticClipBoxReferences, fullUpload);
			UploadClipBoxReferences(store, LightTransformMode.Dynamic, ref _dynamicClipBoxReferences, fullUpload);
		}

		/// <summary>
		/// Constant-buffer mirrors: takes the counts and, unless <paramref name="syncElsewhere"/> or already done this frame,
		/// schedules the dynamic pool's sync (the passes' record gathers read the store after the mirror's
		/// <see cref="LightGpuMirror.CompleteUploads"/>).
		/// </summary>
		/// <returns>The sync job, or default when nothing was scheduled.</returns>
		public JobHandle SyncForConstantBuffers(LightStore store, bool syncElsewhere)
		{
			StaticCount = GetCount(store, LightTransformMode.Static);
			DynamicCount = GetCount(store, LightTransformMode.Dynamic);

			var frame = Time.frameCount;
			if (syncElsewhere || DynamicCount == 0 || frame == _lastTransformFrame)
				return default;

			_lastTransformFrame = frame;
			return ScheduleDynamicSync(store);
		}

		/// <summary>
		/// Waits for the dynamic transform copy and unlocks its ring buffer. Must run before the GPU reads it.
		/// </summary>
		/// <returns>Whether there was a copy to wait for.</returns>
		public bool CompleteUploads()
		{
			if (_transformsLocked == false)
				return false;

			_dynamicTransforms.CompleteAll();
			_transformsLocked = false;
			return true;
		}

		/// <summary>
		/// Draws nothing until the next upload (the store was released or destroyed).
		/// </summary>
		public void ResetCounts()
		{
			StaticCount = 0;
			DynamicCount = 0;
		}

		/// <summary>
		/// Lets the next upload write the ring again in the current frame (tests).
		/// </summary>
		public void ForgetFrameGuard()
		{
			CompleteUploads();
			_lastTransformFrame = -1;
		}

		public void Dispose()
		{
			CompleteUploads();

			_dynamicTransforms.Dispose();
			_dynamicTransformCapacity = 0;
			LightGpuMirror.ReleaseBuffer(ref _staticTransforms);
			LightGpuMirror.ReleaseBuffer(ref _staticLights);
			LightGpuMirror.ReleaseBuffer(ref _dynamicLights);
			LightGpuMirror.ReleaseBuffer(ref _staticClipBoxReferences);
			LightGpuMirror.ReleaseBuffer(ref _dynamicClipBoxReferences);
			ResetCounts();
		}

		/// <summary>
		/// Number of lights in one of the store's pools of this type.
		/// </summary>
		protected abstract int GetCount(LightStore store, LightTransformMode mode);

		protected abstract NativeArray<TTransform> GetTransforms(LightStore store, LightTransformMode mode);

		protected abstract NativeArray<TLight> GetLights(LightStore store, LightTransformMode mode);

		/// <summary>
		/// Hands a pool's changed transform and light ranges over (the mirror is the store's only consumer of them).
		/// </summary>
		protected abstract void ConsumeDirtyRanges(LightStore store, LightTransformMode mode, out BufferRange transforms,
			out BufferRange lights);

		protected abstract NativeArray<PackedClipBoxReferences> GetClipBoxReferences(LightStore store, LightTransformMode mode);

		protected abstract BufferRange ConsumeClipBoxDirtyRange(LightStore store, LightTransformMode mode);

		/// <summary>
		/// Syncs the dynamic pool's transforms and copies them to <paramref name="destination"/> on a worker.
		/// </summary>
		protected abstract unsafe JobHandle ScheduleDynamicCopy(LightStore store, void* destination);

		/// <summary>
		/// Syncs the dynamic pool's transforms (constant-buffer mirrors, which copy nothing).
		/// </summary>
		protected abstract JobHandle ScheduleDynamicSync(LightStore store);

		private void UploadStatic(LightStore store, bool fullUpload)
		{
			var count = GetCount(store, LightTransformMode.Static);
			ConsumeDirtyRanges(store, LightTransformMode.Static, out var transformRange, out var lightRange);

			var fullTransforms = LightGpuMirror.EnsureCapacity(ref _staticTransforms, count, TransformSize) || fullUpload;
			var fullLights = LightGpuMirror.EnsureCapacity(ref _staticLights, count, LightSize) || fullUpload;

			if (fullTransforms)
				transformRange = new BufferRange(0, count);

			if (fullLights)
				lightRange = new BufferRange(0, count);

			if (transformRange.IsEmpty == false)
				_staticTransforms.SetData(GetTransforms(store, LightTransformMode.Static), transformRange.Index, transformRange.Index, transformRange.Length);

			if (lightRange.IsEmpty == false)
				_staticLights.SetData(GetLights(store, LightTransformMode.Static), lightRange.Index, lightRange.Index, lightRange.Length);

			StaticCount = count;
		}

		private void UploadDynamicLights(LightStore store, bool fullUpload)
		{
			var count = GetCount(store, LightTransformMode.Dynamic);

			// Dynamic transforms are rewritten every frame: their range is consumed but meaningless.
			ConsumeDirtyRanges(store, LightTransformMode.Dynamic, out _, out var lightRange);

			if (LightGpuMirror.EnsureCapacity(ref _dynamicLights, count, LightSize) || fullUpload)
				lightRange = new BufferRange(0, count);

			if (lightRange.IsEmpty == false)
				_dynamicLights.SetData(GetLights(store, LightTransformMode.Dynamic), lightRange.Index, lightRange.Index, lightRange.Length);
		}

		private unsafe void UploadDynamicTransforms(LightStore store)
		{
			var count = GetCount(store, LightTransformMode.Dynamic);

			// Several render contexts can run in one frame (Scene view, Game view, previews). Writing the ring more than once
			// per frame would let it wrap onto a buffer the GPU may still read.
			if (count == 0 || Time.frameCount == _lastTransformFrame)
			{
				DynamicCount = count == 0 ? 0 : DynamicCount;
				return;
			}

			if (count > _dynamicTransformCapacity)
			{
				CompleteUploads();
				_dynamicTransforms.Dispose();
				_dynamicTransformCapacity = LightGpuMirror.Grow(count, _dynamicTransformCapacity);
				_dynamicTransforms = LightGpuMirror.CreateRing(_dynamicTransformCapacity, TransformSize, _ringLength);
			}

			var destination = _dynamicTransforms.BeginWriteNext<TTransform>(count);
			var copy = ScheduleDynamicCopy(store, destination.GetUnsafePtr());
			_dynamicTransforms.EndWrite(copy);
			JobHandle.ScheduleBatchedJobs();

			_transformsLocked = true;
			_lastTransformFrame = Time.frameCount;
			DynamicCount = count;
		}

		/// <summary>
		/// One pool's references, as many as the pool has lights. Reading them from the store first drops references to
		/// removed boxes (deferred until now).
		/// </summary>
		private void UploadClipBoxReferences(LightStore store, LightTransformMode mode, ref GraphicsBuffer buffer, bool fullUpload)
		{
			var references = GetClipBoxReferences(store, mode);
			var range = ConsumeClipBoxDirtyRange(store, mode);
			var count = references.Length;

			if (LightGpuMirror.EnsureCapacity(ref buffer, count, PackedClipBoxReferences.Size) || fullUpload)
				range = new BufferRange(0, count);

			if (range.IsEmpty == false)
				buffer.SetData(references, range.Index, range.Index, range.Length);
		}
	}
}

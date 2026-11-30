using System;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Rendering.Buffers;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Buffers
{
	/// <summary>
	/// The store's clip boxes in a <see cref="LightGpuMirror"/> (<see cref="LightGpuMirror.ClipBoxes"/>), shared by every
	/// light type: one box array, which each light type's per-light references index into (those live in the light
	/// sections). The buffers exist for the mirror's whole life, whether or not any pass draws with clip boxes.
	/// </summary>
	internal sealed class ClipBoxGpuSection : IDisposable
	{
		/// <summary>
		/// Fewest boxes the box buffers are created for; the capacity is then rounded up to a power of two.
		/// </summary>
		internal const int MinimumCapacity = 16;

		/// <summary>
		/// GPU memory per box of capacity outside the ring: the box buffer used while the store has static boxes only.
		/// </summary>
		internal const int GpuBytesPerClipBox = PackedClipBoxData.Size;

		/// <summary>
		/// GPU memory per box of capacity in each buffer of the ring used while the store has dynamic boxes.
		/// </summary>
		internal const int GpuBytesPerClipBoxPerRingBuffer = PackedClipBoxData.Size;

		private readonly int _ringLength;

		/// <summary>
		/// Boxes by box index while the store has static boxes only, updated over the dirty range.
		/// </summary>
		private GraphicsBuffer _boxes;

		/// <summary>
		/// While the store has dynamic boxes: every box, rewritten each frame through a locked buffer by a job (re-pack the
		/// dynamic boxes, copy them all), never on the main thread.
		/// </summary>
		private GraphicsBufferRing _ring;
		private int _ringCapacity;
		private int _lastFrame = -1;
		private bool _fromRing;
		private bool _locked;

		/// <param name="capacity">Boxes the buffers are created for; 0 for a constant-buffer mirror (no buffers).</param>
		/// <param name="ringLength">Buffers in the ring used while the store has dynamic boxes.</param>
		public ClipBoxGpuSection(int capacity, int ringLength)
		{
			_ringLength = ringLength;
			if (capacity <= 0)
				return;

			_ringCapacity = LightGpuMirror.Grow(math.max(capacity, MinimumCapacity), 0);
			_boxes = LightGpuMirror.CreateBuffer(_ringCapacity, PackedClipBoxData.Size);
			_ring = LightGpuMirror.CreateRing(_ringCapacity, PackedClipBoxData.Size, _ringLength);
		}

		/// <summary>
		/// Whether the store has boxes as of the last upload, so draws need the clip box variants and bindings.
		/// </summary>
		public bool Active { get; private set; }

		/// <summary>
		/// Boxes by box index (<see cref="PackedClipBoxData"/>).
		/// </summary>
		public GraphicsBuffer Buffer => _fromRing ? _ring.Current : _boxes;

		/// <summary>
		/// Whether the boxes come from the per-frame ring (the store has dynamic boxes), for tests.
		/// </summary>
		internal bool FromRing => _fromRing;

		/// <summary>
		/// Brings the box buffer up to date: changed ranges while the boxes are static, the ring once per frame while any is
		/// dynamic.
		/// </summary>
		public void Upload(LightStore store, bool fullUpload)
		{
			if (store.HasDynamicClipBoxes)
				UploadThroughRing(store);
			else
				UploadStatic(store, fullUpload);

			Active = store.ClipBoxCount > 0;
		}

		/// <summary>
		/// Constant-buffer mirrors: whether boxes exist, and the dynamic boxes' sync once per frame unless
		/// <paramref name="syncElsewhere"/>.
		/// </summary>
		/// <returns>The sync job, or default when nothing was scheduled.</returns>
		public JobHandle SyncForConstantBuffers(LightStore store, bool syncElsewhere)
		{
			Active = store.ClipBoxCount > 0;

			var frame = Time.frameCount;
			if (syncElsewhere || store.HasDynamicClipBoxes == false || frame == _lastFrame)
				return default;

			_lastFrame = frame;
			return store.ScheduleDynamicClipBoxSync();
		}

		/// <summary>
		/// Waits for the box copy and unlocks its ring buffer. Must run before the GPU reads it.
		/// </summary>
		/// <returns>Whether there was a copy to wait for.</returns>
		public bool CompleteUploads()
		{
			if (_locked == false)
				return false;

			_ring.CompleteAll();
			_locked = false;
			return true;
		}

		/// <summary>
		/// No boxes until the next upload (the store was released or destroyed).
		/// </summary>
		public void Reset() => Active = false;

		/// <summary>
		/// Lets the next upload write the ring again in the current frame (tests).
		/// </summary>
		public void ForgetFrameGuard()
		{
			CompleteUploads();
			_lastFrame = -1;
		}

		public void Dispose()
		{
			Active = false;
			CompleteUploads();
			_ring.Dispose();
			_ringCapacity = 0;
			_lastFrame = -1;
			_fromRing = false;
			LightGpuMirror.ReleaseBuffer(ref _boxes);
		}

		private void UploadStatic(LightStore store, bool fullUpload)
		{
			// Static boxes only: changed ranges with SetData. Coming back from the ring, everything.
			var full = fullUpload || _fromRing;
			_fromRing = false;

			var count = store.ClipBoxIndexCount;
			var range = store.ConsumeClipBoxDirtyRange();

			if (LightGpuMirror.EnsureCapacity(ref _boxes, count, PackedClipBoxData.Size) || full)
				range = new BufferRange(0, count);

			if (range.IsEmpty == false)
				_boxes.SetData(store.GetClipBoxes(), range.Index, range.Index, range.Length);
		}

		/// <summary>
		/// Dynamic boxes follow their transforms, so every frame a job re-packs them and copies every box into the next ring
		/// buffer, locked until <see cref="CompleteUploads"/> (the first light pass, or the end of the frame). At most once
		/// per frame: several render contexts in one frame share it (writing again could wrap onto a buffer the GPU still
		/// reads).
		/// </summary>
		private unsafe void UploadThroughRing(LightStore store)
		{
			// The ring rewrites every box each frame: changed ranges don't matter.
			store.ConsumeClipBoxDirtyRange();
			_fromRing = true;

			if (Time.frameCount == _lastFrame)
				return;

			var count = store.ClipBoxIndexCount;
			if (count > _ringCapacity)
			{
				CompleteUploads();
				_ring.Dispose();
				_ringCapacity = LightGpuMirror.Grow(count, _ringCapacity);
				_ring = LightGpuMirror.CreateRing(_ringCapacity, PackedClipBoxData.Size, _ringLength);
			}

			var destination = _ring.BeginWriteNext<PackedClipBoxData>(count);
			_ring.EndWrite(store.ScheduleClipBoxCopy(destination.GetUnsafePtr()));

			_locked = true;
			_lastFrame = Time.frameCount;
		}
	}
}

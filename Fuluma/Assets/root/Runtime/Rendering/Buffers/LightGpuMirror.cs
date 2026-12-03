#if UNITY_6000_5_OR_NEWER && !FULUMA_LEGACY_LIFECYCLE
#define FULUMA_LIFECYCLE_ATTRIBUTES
#endif
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Profiling;
using Saesentsessis.Rendering.Buffers;
using Unity.Jobs;
using Unity.Mathematics;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif
using UnityEngine;
using UnityEngine.Rendering;

namespace Saesentsessis.Fuluma.Rendering.Buffers
{
	/// <summary>
	/// GPU copy of one <see cref="LightStore"/>: its spot lights (<see cref="SpotLights"/>), point lights
	/// (<see cref="PointLights"/>) and clip boxes (<see cref="ClipBoxes"/>), shared by every pass that draws that store.
	/// </summary>
	/// <remarks>
	/// Each light section keeps its type's two pools on the GPU (<see cref="LightGpuSection{TTransform,TLight}"/>); the
	/// clip box section holds the one box array every light type's references index into.
	/// <para>
	/// Mirrors are created on the first <see cref="Acquire"/> and destroyed on the last <see cref="Release"/>. While any
	/// exists, every mirror uploads at <c>RenderPipelineManager.beginContextRendering</c> and unlocks its ring buffers at
	/// <c>endContextRendering</c> (or earlier, from a pass, via <see cref="CompleteUploads"/>). Being the store's only GPU
	/// consumer is what lets it consume the store's dirty ranges.
	/// </para>
	/// <para>
	/// Statics: the mirror registry survives play-mode switches on purpose (the passes that own the mirrors live in
	/// renderer assets and keep them; a store's epoch change makes the next upload a full one). A code reload frees every
	/// mirror's GPU buffers first (<c>[OnCodeUnloading]</c> on 6000.5+, <c>AssemblyReloadEvents.beforeAssemblyReload</c>
	/// before), so none is left to the finalizer; a pass releasing its mirror afterwards does nothing.
	/// </para>
	/// </remarks>
#if UNITY_6000_5_OR_NEWER
	// Mirrors are owned by passes that outlive play-mode switches; released explicitly on code reload.
	[NoAutoStaticsCleanup]
#endif
	// Partial: lifecycle-attribute methods need it (UAC0031).
	internal sealed partial class LightGpuMirror : IDisposable
	{
		/// <summary>
		/// Fewest buffers a ring of per-frame data (dynamic transforms, dynamic clip boxes) rotates through: one buffer,
		/// rewritten every frame, which the GPU may still be reading from the frame before.
		/// </summary>
		internal const int MinimumRingLength = 1;

		/// <summary>
		/// Most buffers a ring rotates through: three cover the usual one to two frames the GPU runs behind the CPU (see
		/// <see cref="GraphicsBufferRing"/>).
		/// </summary>
		internal const int MaximumRingLength = 3;

		/// <summary>
		/// Ring length when none is given.
		/// </summary>
		internal const int DefaultRingLength = MaximumRingLength;

		/// <summary>
		/// Fewest lights of each type the buffers are created for; the capacity is then rounded up to a power of two.
		/// </summary>
		internal const int MinimumCapacity = 64;

		private static readonly Dictionary<MirrorKey, LightGpuMirror> Mirrors = new();

		/// <summary>
		/// Between <c>beginContextRendering</c> and <c>endContextRendering</c>: mirrors released then are kept (and
		/// disposed at the end of the frame unless acquired again), see <see cref="Release"/>.
		/// </summary>
		private static bool _renderingFrame;

		/// <summary>
		/// Reused by <see cref="OnEndContextRendering"/> to collect mirrors left unreferenced during the frame.
		/// </summary>
		private static readonly List<LightGpuMirror> Unreferenced = new();

		internal static int MirrorCount => Mirrors.Count;

		/// <summary>
		/// Editor only, for tests: when true, holders that call <see cref="TraceHolder"/> are recorded with the stack that
		/// created them until they <see cref="UntraceHolder"/>, so a leaked holder can be named
		/// (<see cref="DescribeTracedHoldersForTests"/>).
		/// </summary>
		internal static bool TraceHoldersForTests;

		private static readonly Dictionary<object, (LightStore Store, string Stack)> TracedHolders = new();

		/// <summary>
		/// Records <paramref name="holder"/> (a pass acquiring a mirror of <paramref name="store"/>) while tracing is on.
		/// </summary>
		[System.Diagnostics.Conditional("UNITY_EDITOR")]
		internal static void TraceHolder(object holder, LightStore store)
		{
			if (TraceHoldersForTests)
				TracedHolders[holder] = (store, new System.Diagnostics.StackTrace(2, false).ToString());
		}

		/// <summary>
		/// Forgets <paramref name="holder"/> (it released its mirror).
		/// </summary>
		[System.Diagnostics.Conditional("UNITY_EDITOR")]
		internal static void UntraceHolder(object holder) => TracedHolders.Remove(holder);

		/// <summary>
		/// Every traced holder that hasn't released its mirror: its type, store and creation stack.
		/// </summary>
		internal static string DescribeTracedHoldersForTests()
		{
			var text = new System.Text.StringBuilder();
			foreach (var pair in TracedHolders)
			{
				text.AppendLine();
				text.Append("--- ").Append(pair.Key.GetType().Name).Append(" on ")
					.Append(pair.Value.Store == null ? "a destroyed store" : pair.Value.Store.name).AppendLine(":");
				text.Append(pair.Value.Stack);
			}

			return text.ToString();
		}

		/// <summary>
		/// Every live mirror: its identity, store's name, buffer kind, holder count, and per light type the static and
		/// dynamic counts it draws with and the frame its dynamic ring was last written (tests' diagnostics).
		/// </summary>
		internal static string DescribeMirrorsForTests()
		{
			var text = new System.Text.StringBuilder();
			foreach (var mirror in Mirrors.Values)
			{
				var store = mirror._store;
				text.Append($"[#{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(mirror)} ");
				text.Append($"{(store == null ? "destroyed store" : store.name)}, {(mirror._constantBuffers ? "constant" : "structured")}, ");
				text.Append($"{mirror._refCount} holder(s), ");
				text.Append($"spots {mirror.SpotLights.StaticCount}+{mirror.SpotLights.DynamicCount} ring frame {mirror.SpotLights.LastTransformFrame}, ");
				text.Append($"points {mirror.PointLights.StaticCount}+{mirror.PointLights.DynamicCount} ring frame {mirror.PointLights.LastTransformFrame}] ");
			}

			return text.ToString();
		}

		/// <summary>
		/// Returns the mirror of <paramref name="store"/>, creating it if needed. Pair with <see cref="Release"/>.
		/// </summary>
		/// <param name="initialCapacity">Spot light capacity hint, used only when the mirror is created; buffers grow as
		/// needed.</param>
		/// <param name="initialClipBoxCapacity">Clip box capacity hint, likewise.</param>
		/// <param name="ringLength">Buffers per ring of per-frame data (<see cref="MinimumRingLength"/> to
		/// <see cref="MaximumRingLength"/>), likewise used only when the mirror is created.</param>
		/// <param name="constantBuffers">For passes drawing through constant buffers: a mirror without GPU buffers, which
		/// only syncs the store's dynamic lights and boxes each frame (the passes gather what they draw from the store).
		/// One mirror per store and kind.</param>
		/// <param name="initialPointCapacity">Point light capacity hint, likewise.</param>
		public static LightGpuMirror Acquire(LightStore store, int initialCapacity, int initialClipBoxCapacity,
			int ringLength = DefaultRingLength, bool constantBuffers = false, int initialPointCapacity = MinimumCapacity)
		{
			if (store == null)
				throw new ArgumentNullException(nameof(store));

			var key = new MirrorKey(store, constantBuffers);
			if (Mirrors.TryGetValue(key, out var mirror) == false)
			{
				mirror = new LightGpuMirror(store, initialCapacity, initialPointCapacity, initialClipBoxCapacity, ringLength,
					constantBuffers);
				Mirrors.Add(key, mirror);

				if (Mirrors.Count == 1)
					Subscribe();
			}

			mirror._refCount++;
			return mirror;
		}

		/// <summary>
		/// Frees every mirror's GPU buffers and empties the registry, whoever still holds a reference (code reload only).
		/// </summary>
		internal static void ReleaseAll()
		{
			if (Mirrors.Count == 0)
				return;

			foreach (var mirror in Mirrors.Values)
			{
				mirror._refCount = 0;
				mirror.Dispose();
			}

			Mirrors.Clear();
			Unsubscribe();
			_renderingFrame = false;
		}

		/// <summary>
		/// Lets the next upload write the dynamic rings again in the current frame, for tests: the Editor test runner renders
		/// many times within one <see cref="Time.frameCount"/>, and each render waits for the GPU (readback) anyway.
		/// </summary>
		internal static void ForgetFrameGuardsForTests()
		{
			foreach (var mirror in Mirrors.Values)
			{
				if (mirror._store != null)
					mirror._store.ForgetUploadFrame();

				mirror.CompleteUploads();
				mirror.SpotLights.ForgetFrameGuard();
				mirror.PointLights.ForgetFrameGuard();
				mirror.ClipBoxes.ForgetFrameGuard();
			}
		}

		/// <returns>True if the buffer was recreated, so its whole content must be uploaded.</returns>
		internal static bool EnsureCapacity(ref GraphicsBuffer buffer, int count, int stride)
		{
			if (count <= buffer.count)
				return false;

			var capacity = Grow(count, buffer.count);
			buffer.Release();
			buffer = CreateBuffer(capacity, stride);
			return true;
		}

		internal static int Grow(int required, int current)
			=> required <= current ? current : math.ceilpow2(required);

		internal static GraphicsBuffer CreateBuffer(int capacity, int stride)
			=> new(GraphicsBuffer.Target.Structured, GraphicsBuffer.UsageFlags.None, capacity, stride);

		internal static GraphicsBufferRing CreateRing(int capacity, int stride, int ringLength)
			=> new(ringLength,
				new GraphicsBufferDescriptor(GraphicsBuffer.Target.Structured, GraphicsBuffer.UsageFlags.LockBufferForWrite, capacity, stride));

		internal static void ReleaseBuffer(ref GraphicsBuffer buffer)
		{
			buffer?.Release();
			buffer = null;
		}

		private static void Remove(LightGpuMirror mirror)
		{
			Mirrors.Remove(new MirrorKey(mirror._store, mirror._constantBuffers));
			mirror.Dispose();

			if (Mirrors.Count == 0)
			{
				Unsubscribe();

				// The lookup tables settle from this hook: without it, tables the last passes let go of would stay.
				Lookup.LookupTableRegistry.DisposeUnheld();
			}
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

		private static void Subscribe()
		{
			RenderPipelineManager.beginContextRendering += OnBeginContextRendering;
			RenderPipelineManager.endContextRendering += OnEndContextRendering;
		}

		private static void Unsubscribe()
		{
			RenderPipelineManager.beginContextRendering -= OnBeginContextRendering;
			RenderPipelineManager.endContextRendering -= OnEndContextRendering;
		}

		private static void OnBeginContextRendering(ScriptableRenderContext context, List<Camera> cameras)
		{
			// Components that copy their data from elsewhere (LinkedFakeLight) push changes now, before the upload.
			GpuUploadEvents.RaiseBeforeUpload();

			_renderingFrame = true;

			foreach (var mirror in Mirrors.Values)
				mirror.Upload();

			// The lookup tables settle once the stores are up to date (after the uploads, which apply the removals deferred
			// last frame: a removed light's profile no longer counts) and before any camera prepares (their layouts change
			// nowhere else).
			Lookup.LookupTableRegistry.Settle();
		}

		private static void OnEndContextRendering(ScriptableRenderContext context, List<Camera> cameras)
		{
			_renderingFrame = false;

			foreach (var mirror in Mirrors.Values)
			{
				mirror.CompleteUploads();
				if (mirror._refCount == 0)
					Unreferenced.Add(mirror);
			}

			foreach (var mirror in Unreferenced)
				Remove(mirror);

			Unreferenced.Clear();
		}

		private readonly LightStore _store;

		/// <summary>
		/// A mirror for constant-buffer passes: no GPU buffers (see <see cref="Acquire"/>).
		/// </summary>
		private readonly bool _constantBuffers;

		/// <summary>
		/// Constant-buffer mirrors: this frame's dynamic light and box syncs, until <see cref="CompleteUploads"/>.
		/// </summary>
		private JobHandle _syncs;
		private bool _syncsPending;

		/// <summary>
		/// Constant-buffer mirrors: the structured mirror of the same store, when one exists this frame. It syncs (and
		/// copies) the dynamic lights and boxes anyway, so this mirror waits for it instead of syncing them a second time.
		/// </summary>
		private LightGpuMirror _structuredSibling;

		private int _refCount;
		private uint _uploadedEpoch;

		private LightGpuMirror(LightStore store, int spotCapacity, int pointCapacity, int clipBoxCapacity, int ringLength,
			bool constantBuffers)
		{
			_store = store;
			_constantBuffers = constantBuffers;
			ringLength = math.clamp(ringLength, MinimumRingLength, MaximumRingLength);

			// A constant-buffer mirror creates no buffers (capacity 0).
			SpotLights = new SpotLightGpuSection(constantBuffers ? 0 : Grow(math.max(spotCapacity, MinimumCapacity), 0), ringLength);
			PointLights = new PointLightGpuSection(constantBuffers ? 0 : Grow(math.max(pointCapacity, MinimumCapacity), 0), ringLength);
			ClipBoxes = new ClipBoxGpuSection(constantBuffers ? 0 : clipBoxCapacity, ringLength);
		}

		public LightStore Store => _store;

		/// <summary>
		/// Whether this mirror serves constant-buffer passes: it has no GPU buffers (the buffer properties are null).
		/// </summary>
		public bool ConstantBuffers => _constantBuffers;

		/// <summary>
		/// The store's spot lights on the GPU.
		/// </summary>
		public SpotLightGpuSection SpotLights { get; }

		/// <summary>
		/// The store's point lights on the GPU.
		/// </summary>
		public PointLightGpuSection PointLights { get; }

		/// <summary>
		/// The store's clip boxes on the GPU (the per-light references live in the light sections).
		/// </summary>
		public ClipBoxGpuSection ClipBoxes { get; }

		/// <summary>
		/// Drops one reference; the last one frees the GPU buffers. During a frame they are freed at its end instead, unless
		/// acquired again by then: URP rebuilds a renderer in the middle of a frame (disposing the feature's pass, then
		/// creating a new one), after this frame's upload, and a fresh mirror would have drawn no lights for that frame.
		/// </summary>
		public void Release()
		{
			if (_refCount <= 0 || --_refCount > 0)
				return;

			if (_renderingFrame == false)
				Remove(this);
		}

		/// <summary>
		/// Brings the GPU buffers up to date with the store: every light section and the clip boxes (see their remarks).
		/// The dynamic transform and box copies run as jobs until <see cref="CompleteUploads"/>.
		/// </summary>
		public void Upload()
		{
			using var profilerScope = FulumaProfiling.MirrorUpload.Auto();
			var store = _store;

			// The frame's first upload carries out the removals left since the last frame; later ones wait for the next.
			if (store != null)
				store.BeginFrameUse();

			if (store == null || store.IsAllocated == false)
			{
				// Released (play-mode switch) or destroyed: draw nothing; the next allocation has a new epoch.
				SpotLights.ResetCounts();
				PointLights.ResetCounts();
				ClipBoxes.Reset();
				_uploadedEpoch = 0;
				return;
			}

			if (_constantBuffers)
			{
				SyncForConstantBuffers(store);
				return;
			}

			var fullUpload = store.Epoch != _uploadedEpoch;
			_uploadedEpoch = store.Epoch;

			SpotLights.Upload(store, fullUpload);
			PointLights.Upload(store, fullUpload);
			ClipBoxes.Upload(store, fullUpload);

			JobHandle.ScheduleBatchedJobs();
		}

		/// <summary>
		/// Waits for the dynamic transform and clip box copies and unlocks their ring buffers. Must run before the GPU
		/// reads them.
		/// </summary>
		public void CompleteUploads()
		{
			if (_structuredSibling != null)
			{
				_structuredSibling.CompleteUploads();
				_structuredSibling = null;
			}

			if (_syncsPending)
			{
				using var syncScope = FulumaProfiling.MirrorComplete.Auto();
				_syncs.Complete();
				_syncs = default;
				_syncsPending = false;
			}

			using var profilerScope = FulumaProfiling.MirrorComplete.Auto();
			SpotLights.CompleteUploads();
			PointLights.CompleteUploads();
			ClipBoxes.CompleteUploads();
		}

		public void Dispose()
		{
			CompleteUploads();

			SpotLights.Dispose();
			PointLights.Dispose();
			ClipBoxes.Dispose();
		}

		/// <summary>
		/// Constant-buffer mirrors: counts, and the dynamic lights' and boxes' syncs once per frame unless a structured
		/// mirror of the same store does them (the passes' record gathers read the store after
		/// <see cref="CompleteUploads"/>). The dirty ranges are left to a structured mirror, if any: nothing here needs
		/// them.
		/// </summary>
		private void SyncForConstantBuffers(LightStore store)
		{
			// A structured mirror of the same store (another renderer with structured buffers) syncs them this frame.
			var syncElsewhere = Mirrors.TryGetValue(new MirrorKey(store, false), out var sibling);
			if (syncElsewhere)
				_structuredSibling = sibling;

			var syncs = JobHandle.CombineDependencies(
				SpotLights.SyncForConstantBuffers(store, syncElsewhere),
				PointLights.SyncForConstantBuffers(store, syncElsewhere),
				ClipBoxes.SyncForConstantBuffers(store, syncElsewhere));

			if (syncElsewhere == false)
			{
				_syncs = JobHandle.CombineDependencies(_syncs, syncs);
				_syncsPending = true;
			}

			JobHandle.ScheduleBatchedJobs();
		}

		/// <summary>
		/// A store (by reference: Unity's == treats destroyed objects as null) and the kind of mirror.
		/// </summary>
		private readonly struct MirrorKey : IEquatable<MirrorKey>
		{
			private readonly LightStore _store;
			private readonly bool _constantBuffers;

			public MirrorKey(LightStore store, bool constantBuffers)
			{
				_store = store;
				_constantBuffers = constantBuffers;
			}

			public bool Equals(MirrorKey other)
				=> ReferenceEquals(_store, other._store) && _constantBuffers == other._constantBuffers;

			public override bool Equals(object obj) => obj is MirrorKey other && Equals(other);

			public override int GetHashCode() => RuntimeHelpers.GetHashCode(_store) * 2 + (_constantBuffers ? 1 : 0);
		}
	}
}

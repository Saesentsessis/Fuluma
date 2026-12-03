#if UNITY_6000_5_OR_NEWER && !FULUMA_LEGACY_LIFECYCLE
#define FULUMA_LIFECYCLE_ATTRIBUTES
#endif

#if UNITY_6000_0_OR_NEWER
#define FULUMA_RENDER_GRAPH
#endif

using System.Collections.Generic;
using UnityEngine;
#if FULUMA_RENDER_GRAPH
using Saesentsessis.Fuluma.Rendering.URP;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
#endif
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// Every lookup table of every Fuluma render feature (<see cref="LookupTable"/>): one per <see cref="LookupTableKey"/>,
	/// shared by all the consumers (light passes, <see cref="ILookupTableConsumer"/>) that hold it, so equal settings never
	/// bake twice and tables outlive pass rebuilds.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Three phases. Request: consumers state their slices when asked. Settle (<see cref="Settle"/>): once per rendering
	/// context, after the store-change callbacks (<see cref="Buffers.GpuUploadEvents.BeforeUpload"/>) and the stores'
	/// uploads (which apply removals deferred last frame) and before any camera: the only time slices, layouts and textures change, so no camera ever reads a table another one is about to
	/// resize. Prepare: per camera, each consumer uploads finished CPU bakes (<see cref="LookupTable.BeforeCamera"/>) and
	/// records pending GPU bakes before its draws: <see cref="Import"/> once per table and camera (RenderGraph), or
	/// <see cref="LookupTable.BakeOnGpu"/> in a camera setup (Compatibility path).
	/// </para>
	/// <para>
	/// Lazy: holding a table creates no texture; a texture exists only while some slice does. Tables nothing holds are
	/// disposed at the next settle (a pass rebuilt within a frame finds its table still there). Kept across play mode
	/// switches (their slices age out by their release delays once the stores empty); released on code reload.
	/// </para>
	/// </remarks>
#if UNITY_6000_5_OR_NEWER
	// Kept across play mode switches (released on code reload, see ReleaseAll).
	[NoAutoStaticsCleanup]
#endif
	internal static partial class LookupTableRegistry
	{
		private static readonly List<LookupTable> Tables = new();
		private static readonly List<ILookupTableConsumer> Consumers = new();
		private static readonly List<int> ConsumerIds = new();
		private static readonly LookupRequestList Requests = new();
		private static readonly List<LookupRequestList.Request> Missing = new();
		private static int _nextConsumerId;
		private static bool _releaseUnused;

#if !FULUMA_LIFECYCLE_ATTRIBUTES && UNITY_EDITOR
		[UnityEditor.InitializeOnLoadMethod]
		private static void SubscribeToCodeReload()
		{
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= ReleaseAll;
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += ReleaseAll;
		}
#endif

#if FULUMA_LIFECYCLE_ATTRIBUTES
		[OnCodeUnloading]
		private static void ReleaseAllOnCodeUnload() => ReleaseAll();
#endif

		/// <summary>
		/// Tables currently held (tests).
		/// </summary>
		internal static int TableCount => Tables.Count;

		/// <summary>
		/// Registers a consumer, asked for its slices at every settle until <see cref="Unregister"/>.
		/// </summary>
		public static void Register(ILookupTableConsumer consumer)
		{
			if (Consumers.Contains(consumer))
				return;

			Consumers.Add(consumer);
			ConsumerIds.Add(++_nextConsumerId);
		}

		/// <summary>
		/// Stops asking <paramref name="consumer"/>: its slices go once nothing else asks for them, after their delay.
		/// </summary>
		public static void Unregister(ILookupTableConsumer consumer)
		{
			var index = Consumers.IndexOf(consumer);
			if (index < 0)
				return;

			Consumers.RemoveAt(index);
			ConsumerIds.RemoveAt(index);
		}

		/// <summary>
		/// The table for <paramref name="key"/> (created, without a texture, if none exists), held until
		/// <see cref="Release"/>.
		/// </summary>
		public static LookupTable Acquire(in LookupTableKey key)
		{
			foreach (var table in Tables)
			{
				if (table.Key.Equals(key))
				{
					table.AcquireCount++;
					return table;
				}
			}

			var created = new LookupTable(key) { AcquireCount = 1 };
			Tables.Add(created);
			return created;
		}

		/// <summary>
		/// Lets go of <paramref name="table"/>; disposed at the next settle if nothing else holds it.
		/// </summary>
		public static void Release(LookupTable table)
		{
			if (table != null && table.AcquireCount > 0)
				table.AcquireCount--;
		}

		/// <summary>
		/// Frees every slice nothing asks for at the next settle, without waiting for the release delays, and shrinks the
		/// arrays as far as their strategies allow.
		/// </summary>
		public static void ReleaseUnused() => _releaseUnused = true;

		/// <summary>
		/// The settle (see the class remarks): asks every consumer for its slices, counts them, re-keys, allocates and
		/// releases slices, sizes the arrays and brings their textures and bakes up to date; disposes tables nothing holds.
		/// Called by the GPU mirrors' context hook (<see cref="Buffers.LightGpuMirror"/>) after the store-change callbacks
		/// and the uploads; tests may call it directly.
		/// </summary>
		public static void Settle()
		{
			using var profilerScope = Profiling.FulumaProfiling.LookupSettle.Auto();
			var now = Time.realtimeSinceStartupAsDouble;

			Requests.Clear();
			for (var i = 0; i < Consumers.Count; i++)
			{
				Requests.Consumer = ConsumerIds[i];
				Consumers[i].CollectLookupRequests(Requests);
			}

			foreach (var table in Tables)
				table.BeginSettle();

			for (var i = 0; i < Requests.SettingsCount; i++)
			{
				var settings = Requests.Settings(i);
				if (settings.Table != null && settings.Table.AcquireCount > 0)
					settings.Table.Configure(settings);
			}

			Missing.Clear();
			for (var i = 0; i < Requests.Count; i++)
			{
				var request = Requests[i];
				if (request.Table == null || request.Table.AcquireCount == 0)
					continue;

				if (request.Table.TryCount(request) == false)
					Missing.Add(request);
			}

			// Where the askers of the missing keys were counted last time, before any of them takes a slice (a slice is re-keyed
			// only when all its askers moved to one key).
			foreach (var request in Missing)
				request.Table.NoteMissing(request);

			// After every existing key was counted, so a re-keyed slice is one its askers left this time.
			foreach (var request in Missing)
			{
				if (request.Table.TryCount(request) == false)
					request.Table.Add(request);
			}

			for (var i = Tables.Count - 1; i >= 0; i--)
			{
				var table = Tables[i];
				if (table.AcquireCount > 0)
				{
					table.FinishSettle(now, _releaseUnused);
					continue;
				}

				table.Dispose();
				Tables.RemoveAt(i);
			}

			_releaseUnused = false;
			Requests.Clear();
			Missing.Clear();
		}

		/// <summary>
		/// Disposes every table nothing holds, outside a settle: when the last GPU mirror goes, no settle runs any more
		/// (it is the mirrors' hook), so tables released by the last passes would otherwise stay until code reload.
		/// </summary>
		internal static void DisposeUnheld()
		{
			for (var i = Tables.Count - 1; i >= 0; i--)
			{
				if (Tables[i].AcquireCount > 0)
					continue;

				Tables[i].Dispose();
				Tables.RemoveAt(i);
			}
		}

#if FULUMA_RENDER_GRAPH
		/// <summary>
		/// <paramref name="table"/> imported into this camera's graph, its CPU bakes uploaded and its pending GPU bakes
		/// recorded the first time any consumer of any feature asks for this camera (the handle is kept in the camera's
		/// <see cref="FulumaCameraContext"/>): every consumer declares the same handle read, so the graph orders its draws
		/// after the bake.
		/// </summary>
		/// <returns>The handle, or a null one (no table, no texture, or a CPU bake: nothing to order).</returns>
		public static TextureHandle Import(RenderGraph renderGraph, ContextContainer frameData, LookupTable table)
		{
			if (table == null)
				return TextureHandle.nullHandle;

			var context = frameData.GetOrCreate<FulumaCameraContext>();
			if (context.TryGetImported(table, out var handle))
				return handle;

			table.BeforeCamera();
			handle = table.RecordImport(renderGraph);
			context.SetImported(table, handle);
			return handle;
		}
#endif

		/// <summary>
		/// Frees every table (code reload), finishing their CPU bakes first. Consumers keep no table: their passes are
		/// recreated after a reload.
		/// </summary>
		internal static void ReleaseAll()
		{
			foreach (var table in Tables)
			{
				table.CompleteJobs();
				table.Dispose();
			}

			Tables.Clear();
			Consumers.Clear();
			ConsumerIds.Clear();
			Requests.Clear();
			Missing.Clear();
			_releaseUnused = false;
		}
	}
}

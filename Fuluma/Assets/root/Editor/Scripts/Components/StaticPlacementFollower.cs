using System.Collections.Generic;
using Saesentsessis.Fuluma.Rendering.Components;
using UnityEditor;
using UnityEngine;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Editor.Components
{
#if UNITY_6000_5_OR_NEWER
	// Pending edits of the current editor tick, flushed on the next one; kept across play-mode switches on purpose (they
	// are applied only outside play mode).
	[NoAutoStaticsCleanup]
#endif
	/// <summary>
	/// In the Editor outside play mode, static fake lights and clip boxes follow their Transform: moving, rotating or
	/// scaling one (Scene view tools, the Inspector, undo and redo) applies its placement to the store, as Unity's static
	/// objects can still be moved while editing. In play mode and in players, a static one moves only on
	/// <c>ApplyTransform()</c>.
	/// </summary>
	/// <remarks>
	/// Reacts to the Undo system's property modifications, which every editor tool records; a script setting a Transform
	/// without Undo isn't seen (it calls <c>ApplyTransform()</c>, as at runtime). A changed Transform applies to the fake
	/// lights and boxes on it and below it (their world placement changed too). Dynamic ones follow their Transform
	/// anyway, and <c>ApplyTransform()</c> ignores them.
	/// </remarks>
	[InitializeOnLoad]
	internal static class StaticPlacementFollower
	{
		private static readonly HashSet<Transform> ChangedTransforms = new();
		private static readonly List<FakeLightComponent> Lights = new();
		private static readonly List<FakeLightClipBox> Boxes = new();
		private static bool s_flushScheduled;
		private static bool s_applyEverything;

		static StaticPlacementFollower()
		{
			Undo.postprocessModifications += OnPropertyModifications;
			Undo.undoRedoPerformed += OnUndoRedo;
		}

		/// <summary>
		/// Applies the placements of everything changed since the last flush (normally on the next editor tick; tests call
		/// it directly).
		/// </summary>
		internal static void Flush()
		{
			s_flushScheduled = false;

			if (EditorApplication.isPlayingOrWillChangePlaymode)
			{
				ChangedTransforms.Clear();
				s_applyEverything = false;
				return;
			}

			if (s_applyEverything)
			{
				s_applyEverything = false;
				ChangedTransforms.Clear();

				foreach (var light in Object.FindObjectsByType<FakeLightComponent>(FindObjectsSortMode.None))
					light.ApplyTransform();

				foreach (var box in Object.FindObjectsByType<FakeLightClipBox>(FindObjectsSortMode.None))
					box.ApplyTransform();

				return;
			}

			foreach (var changed in ChangedTransforms)
			{
				// Destroyed since the edit.
				if (changed == null)
					continue;

				changed.GetComponentsInChildren(true, Lights);
				foreach (var light in Lights)
					light.ApplyTransform();

				changed.GetComponentsInChildren(true, Boxes);
				foreach (var box in Boxes)
					box.ApplyTransform();
			}

			ChangedTransforms.Clear();
			Lights.Clear();
			Boxes.Clear();
		}

		private static UndoPropertyModification[] OnPropertyModifications(UndoPropertyModification[] modifications)
		{
			if (EditorApplication.isPlayingOrWillChangePlaymode)
				return modifications;

			foreach (var modification in modifications)
			{
				if (modification.currentValue?.target is Transform transform)
					ChangedTransforms.Add(transform);
			}

			// The values may not be on the Transform yet: apply on the next tick.
			if (ChangedTransforms.Count > 0)
				ScheduleFlush();

			return modifications;
		}

		/// <summary>
		/// Undo and redo don't say what they changed: every static light and box re-reads its Transform.
		/// </summary>
		private static void OnUndoRedo()
		{
			if (EditorApplication.isPlayingOrWillChangePlaymode)
				return;

			s_applyEverything = true;
			ScheduleFlush();
		}

		private static void ScheduleFlush()
		{
			if (s_flushScheduled)
				return;

			s_flushScheduled = true;
			EditorApplication.delayCall += Flush;
		}
	}
}

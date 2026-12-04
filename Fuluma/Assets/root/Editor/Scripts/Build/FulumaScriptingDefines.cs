using System;
using System.Collections.Generic;
using UnityEditor;
#if UNITY_6000_0_OR_NEWER
using UnityEditor.Build;
#endif
using UnityEngine;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Editor.Build
{
#if UNITY_6000_5_OR_NEWER
	// Immutable: names and menu paths.
	[NoAutoStaticsCleanup]
#endif
	/// <summary>
	/// Toggles Fuluma's optional scripting defines from <c>Tools/Saesentsessis/Fuluma</c>, and turns the default-on ones
	/// on the first time the package loads in a project.
	/// </summary>
	/// <remarks>
	/// The scripting define symbols of the active build target are the single source of truth: the menu's checkmark
	/// reads them back, so it follows platform switches. Turning a define off stays off: the first-load step runs once
	/// per project and user (a marker in <see cref="EditorUserSettings"/>, kept in the project's <c>Library</c>). Batch
	/// mode never changes defines (a recompilation in the middle of an automated run fails it); projects built or tested
	/// in batch mode declare the defines they want in their Player settings.
	/// </remarks>
	[InitializeOnLoad]
	internal static class FulumaScriptingDefines
	{
		/// <summary>
		/// Normalizes the rotation of every <c>Placement</c> written to a light store (default on).
		/// </summary>
		public const string RotationNormalization = "ENABLE_FULUMA_ROTATION_NORMALIZATION";

		private const string RotationNormalizationMenu = "Tools/Saesentsessis/Fuluma/Normalize Rotations";
		private const string DefaultsAppliedKey = "saesentsessis.fuluma.default_defines_applied";

		static FulumaScriptingDefines()
		{
			if (Application.isBatchMode)
				return;

			EditorApplication.delayCall += ApplyDefaults;
		}

		[MenuItem(RotationNormalizationMenu, false)]
		private static void ToggleRotationNormalization()
		{
			var state = HasDefine(RotationNormalization) == false;
			SetDefines(state, RotationNormalization);
			Menu.SetChecked(RotationNormalizationMenu, state);
		}

		/// <summary>
		/// Turns the default-on defines on once per project, then shows the current state on the menu.
		/// </summary>
		private static void ApplyDefaults()
		{
			EditorApplication.delayCall -= ApplyDefaults;

			if (string.IsNullOrEmpty(EditorUserSettings.GetConfigValue(DefaultsAppliedKey)))
			{
				// Changing defines reloads the domain: never inside an import, a compilation or a player build. Retry later;
				// the marker is written only together with the change.
				if (EditorApplication.isCompiling || EditorApplication.isUpdating || BuildPipeline.isBuildingPlayer)
				{
					EditorApplication.delayCall += ApplyDefaults;
					return;
				}

				EditorUserSettings.SetConfigValue(DefaultsAppliedKey, "1");
				SetDefines(true, RotationNormalization);
			}

			Menu.SetChecked(RotationNormalizationMenu, HasDefine(RotationNormalization));
		}

		/// <summary>
		/// Whether <paramref name="define"/> is set for the active build target.
		/// </summary>
		private static bool HasDefine(string define) => Array.IndexOf(Split(GetSymbols()), define) >= 0;

		/// <summary>
		/// Adds or removes the defines in one write (each write recompiles); writes nothing when nothing changes.
		/// </summary>
		private static void SetDefines(bool state, params string[] defines)
		{
			var symbols = new List<string>(Split(GetSymbols()));
			var changed = false;

			foreach (var define in defines)
			{
				var present = symbols.Contains(define);
				if (present == state)
					continue;

				if (state)
					symbols.Add(define);
				else
					symbols.Remove(define);

				changed = true;
			}

			if (changed)
				SetSymbols(string.Join(";", symbols));
		}

		private static string[] Split(string symbols)
			=> symbols.Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);

		private static string GetSymbols()
		{
#if UNITY_6000_0_OR_NEWER
			return PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.FromBuildTargetGroup(EditorUserBuildSettings.selectedBuildTargetGroup));
#else
			return PlayerSettings.GetScriptingDefineSymbolsForGroup(EditorUserBuildSettings.selectedBuildTargetGroup);
#endif
		}

		private static void SetSymbols(string symbols)
		{
#if UNITY_6000_0_OR_NEWER
			PlayerSettings.SetScriptingDefineSymbols(NamedBuildTarget.FromBuildTargetGroup(EditorUserBuildSettings.selectedBuildTargetGroup), symbols);
#else
			PlayerSettings.SetScriptingDefineSymbolsForGroup(EditorUserBuildSettings.selectedBuildTargetGroup, symbols);
#endif
		}
	}
}

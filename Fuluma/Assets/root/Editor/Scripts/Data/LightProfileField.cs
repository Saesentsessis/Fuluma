using System;
using System.Collections.Generic;
using Saesentsessis.Fuluma.Editor.Components;
using Saesentsessis.Fuluma.Editor.Lookup;
using Saesentsessis.Fuluma.Rendering.Components;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.URP;
using UnityEditor;
using UnityEditor.Experimental.GraphView;
using UnityEngine;
using Object = UnityEngine.Object;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Editor.Data
{
#if UNITY_6000_5_OR_NEWER
	// The feature list is scratch, cleared on every use.
	[NoAutoStaticsCleanup]
#endif
	/// <summary>
	/// A light data drawer's profile rows (<see cref="PointLightDataDrawer"/>, <see cref="SpotLightDataDrawer"/>): a
	/// searchable dropdown of one of the render feature's profile lists (the feature drawing the light's store), an edit
	/// button opening what the light draws with in a Properties window, the chosen profile's table preview on the right and
	/// a line saying what it draws with.
	/// </summary>
	/// <remarks>
	/// Cheap per repaint: the feature lookup and profile names refresh at most every half second (or when the profile
	/// changes). One instance per drawer (drawers are per property type).
	/// </remarks>
	internal sealed class LightProfileField
	{
		/// <summary>
		/// Rows the field takes: the dropdown and the note under it.
		/// </summary>
		public const int RowCount = 2;

		private const double RefreshInterval = 0.5;
		private const float PreviewWidth = 64f;
		private const float PreviewHeight = 32f;
		private const float PreviewGap = 4f;
		private const float EditButtonGap = 2f;

		private static readonly GUIContent MixedProfile = new("—");
		private static readonly GUIContent PreviewTooltip = new(string.Empty,
			"The profile's lookup table: the angle along the view ray from left to right, the ray's distance from the lamp from bottom to top (square-root tone).");
		private static readonly List<FulumaRenderFeature> Features = new();

		private readonly GUIContent _label;
		private readonly Func<FulumaRenderFeature, LightProfile[]> _profilesOf;
		private readonly string _listName;

		private readonly List<LightProfileSearchWindow.Entry> _entries = new();
		private LightProfileSearchWindow _searchWindow;
		private readonly GUIContent _profileButton = new();
		private readonly GUIContent _profileNote = new();
		private readonly GUIContent _editButton = new("E");

		/// <summary>
		/// What the edit button opens: the chosen profile, or the render feature when the light draws with its Scattering
		/// settings; null disables it (mixed values, no feature).
		/// </summary>
		private Object _editTarget;
		private Texture2D _profilePreview;
		private double _refreshedAt = double.NegativeInfinity;
		private int _shownProfile = -1;

		/// <param name="listName">The feature's list, as the Inspector names it ("Point Light Profiles").</param>
		/// <param name="profilesOf">That list of a feature.</param>
		public LightProfileField(string listName, Func<FulumaRenderFeature, LightProfile[]> profilesOf)
		{
			_listName = listName;
			_profilesOf = profilesOf;
			_label = new GUIContent("Profile",
				$"The light profile: how its haze scatters and fades. 0 is the render feature's own Scattering settings, 1 and up its {listName}.");
		}

		/// <summary>
		/// The dropdown in <paramref name="row"/> and the note one <paramref name="step"/> below it, the preview spanning
		/// both on the right.
		/// </summary>
		/// <param name="data">The light data property (its component locates the feature).</param>
		/// <param name="profile">Its profile index.</param>
		public void Draw(Rect row, float step, SerializedProperty data, SerializedProperty profile)
		{
			var mixed = profile.hasMultipleDifferentValues;
			var index = mixed ? -1 : profile.intValue;
			var now = EditorApplication.timeSinceStartup;
			if (index != _shownProfile || now - _refreshedAt >= RefreshInterval)
				Refresh(data, index, now);

			var height = step + row.height;
			var preview = new Rect(row.xMax - PreviewWidth, row.y + 0.5f * (height - PreviewHeight), PreviewWidth, PreviewHeight);
			row.width -= PreviewWidth + PreviewGap;

			var field = EditorGUI.PrefixLabel(row, _label);
			var editButton = new Rect(field.xMax - row.height, field.y, row.height, row.height);
			var dropdown = new Rect(field.x, field.y, field.width - row.height - EditButtonGap, field.height);
			if (EditorGUI.DropdownButton(dropdown, mixed ? MixedProfile : _profileButton, FocusType.Keyboard))
				OpenSearchWindow(dropdown, profile);

			using (new EditorGUI.DisabledScope(mixed || _editTarget == null))
			{
				if (GUI.Button(editButton, _editButton, EditorStyles.miniButton) && _editTarget != null)
					EditorUtility.OpenPropertyEditor(_editTarget);
			}

			var note = new Rect(field.x, row.y + step, field.width, row.height);
			EditorGUI.LabelField(note, mixed ? GUIContent.none : _profileNote, EditorStyles.miniLabel);

			if (mixed == false && _profilePreview != null)
			{
				EditorGUI.DrawPreviewTexture(preview, _profilePreview, null, ScaleMode.StretchToFill);
				GUI.Label(preview, PreviewTooltip);
			}
		}

		/// <summary>
		/// The search window under the field, as wide as it; a pick writes the index through the serialized object (Undo,
		/// prefab overrides and every selected light).
		/// </summary>
		private void OpenSearchWindow(Rect field, SerializedProperty profile)
		{
			var serializedObject = profile.serializedObject;
			var path = profile.propertyPath;

			if (_searchWindow == null)
			{
				_searchWindow = ScriptableObject.CreateInstance<LightProfileSearchWindow>();
				_searchWindow.hideFlags = HideFlags.HideAndDontSave;
			}

			// A copy: Refresh refills _entries while the window is open.
			_searchWindow.Set(_entries.ToArray(), picked =>
			{
				serializedObject.Update();
				serializedObject.FindProperty(path).intValue = picked;
				serializedObject.ApplyModifiedProperties();
			});

			var position = GUIUtility.GUIToScreenPoint(new Vector2(field.center.x, field.yMax));
			SearchWindow.Open(new SearchWindowContext(position, field.width), _searchWindow);
		}

		/// <summary>
		/// Looks up the feature drawing the light's store (the first one, in quality level order) and rebuilds the entries,
		/// the button text, the note and the preview of <paramref name="index"/> (-1: mixed values).
		/// </summary>
		private void Refresh(SerializedProperty data, int index, double now)
		{
			_refreshedAt = now;
			_shownProfile = index;

			var component = data.serializedObject.targetObject as FakeLightComponent;
			StoreFeatureLookup.FindFeatures(component != null ? component.OverrideStore : null, Features);
			var feature = Features.Count > 0 ? Features[0] : null;

			var baseModel = feature != null
				? new PointLightChordModel(feature.ScatteringPhase == ScatteringPhase.HenyeyGreenstein ? feature.ScatteringAnisotropy : 0f,
					feature.DistanceFalloff, feature.LampGlare)
				: new PointLightChordModel(0f, DistanceFalloff.RangeScaled, LampGlare.None);
			var profiles = feature != null ? _profilesOf(feature) : Array.Empty<LightProfile>();

			_entries.Clear();
			_entries.Add(new LightProfileSearchWindow.Entry(0, "0  Scattering settings", LightProfilePreview.Get(new PointLightChordSlice(baseModel, null))));
			for (var i = 0; i < profiles.Length; i++)
			{
				var entry = profiles[i];
				var slice = entry != null
					? new PointLightChordSlice(new PointLightChordModel(entry.Anisotropy, baseModel.Falloff, baseModel.Glare), entry)
					: new PointLightChordSlice(baseModel, null);
				var name = entry != null ? $"{i + 1}  {entry.name}" : $"{i + 1}  (empty: Scattering settings)";
				_entries.Add(new LightProfileSearchWindow.Entry(i + 1, name, LightProfilePreview.Get(slice)));
			}

			if (index < 0)
			{
				_profilePreview = null;
				_editTarget = null;
				_editButton.tooltip = string.Empty;
				return;
			}

			// An index past the list draws with slice 0 (the shader clamps it the same way).
			var drawn = index < _entries.Count ? index : 0;
			_profileButton.text = index < _entries.Count ? _entries[index].Name : $"{index}  (past the list)";
			_profilePreview = _entries[drawn].Preview;
			_profileNote.text = Note(feature, profiles, index, drawn);
			_profileNote.tooltip = _profileNote.text;

			var drawnProfile = drawn > 0 ? profiles[drawn - 1] : null;
			_editTarget = drawnProfile != null ? drawnProfile : feature;
			_editButton.tooltip = drawnProfile != null ? $"Opens the light profile '{drawnProfile.name}' in a Properties window."
				: feature != null ? $"Opens the render feature '{feature.name}' (its Scattering settings) in a Properties window."
				: "No render feature draws this light's store.";
		}

		private string Note(FulumaRenderFeature feature, LightProfile[] profiles, int index, int drawn)
		{
			if (feature == null)
				return "No active render feature draws this light's store.";

			for (var i = 1; i < Features.Count; i++)
			{
				if (SameProfiles(_profilesOf(Features[i]), profiles) == false)
					return $"Renderers list different {_listName}; these are {feature.name}'s.";
			}

			if (drawn != index)
				return $"Past the {profiles.Length} profiles: draws with the Scattering settings.";

			if (drawn == 0 || profiles[drawn - 1] == null)
				return feature.ScatteringPhase == ScatteringPhase.HenyeyGreenstein
					? $"Scattering settings: Henyey-Greenstein {feature.ScatteringAnisotropy:0.##}."
					: "Scattering settings: isotropic.";

			var profile = profiles[drawn - 1];
			return profile.Source switch
			{
				LightProfileSource.Curve => $"Curve, anisotropy {profile.Anisotropy:0.##}.",
				LightProfileSource.RawTable when profile.RawTable != null => $"Raw table {profile.RawTable.name}.",
				LightProfileSource.RawTable => $"Raw table missing: model, anisotropy {profile.Anisotropy:0.##}.",
				_ => $"Model, anisotropy {profile.Anisotropy:0.##}."
			};
		}

		private static bool SameProfiles(LightProfile[] a, LightProfile[] b)
		{
			if (a.Length != b.Length)
				return false;

			for (var i = 0; i < a.Length; i++)
			{
				if (a[i] != b[i])
					return false;
			}

			return true;
		}
	}
}

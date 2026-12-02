using System.Collections.Generic;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Editor.Components;
using Saesentsessis.Fuluma.Editor.Lookup;
using Saesentsessis.Fuluma.Rendering.Components;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.URP;
using UnityEditor;
using UnityEditor.Experimental.GraphView;
using UnityEngine;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Editor.Data
{
#if UNITY_6000_5_OR_NEWER
	// Immutable: labels. The feature list is scratch, cleared on every use.
	[NoAutoStaticsCleanup]
#endif
	/// <summary>
	/// Draws <see cref="PointLightData"/>: color with a line explaining what its alpha does, intensity and range, as
	/// <see cref="SpotLightDataDrawer"/> does without the cone angles, then the light profile: a searchable dropdown of the
	/// profiles of the render feature drawing the light's store, an edit button opening what the light draws with in a
	/// Properties window, the chosen profile's table preview on the right and a line saying what it draws with.
	/// </summary>
	/// <remarks>
	/// Cheap per repaint: fixed height, the alpha line is formatted again only when the alpha or the intensity changes,
	/// and the feature lookup and profile names refresh at most every half second (or when the profile changes).
	/// </remarks>
	[CustomPropertyDrawer(typeof(PointLightData))]
	internal sealed class PointLightDataDrawer : PropertyDrawer
	{
		/// <summary>
		/// Rows: header, color, alpha note, intensity, range, profile, profile note.
		/// </summary>
		private const int RowCount = 7;

		private const double RefreshInterval = 0.5;
		private const float PreviewWidth = 64f;
		private const float PreviewHeight = 32f;
		private const float PreviewGap = 4f;
		private const float EditButtonGap = 2f;

		private static readonly GUIContent MixedAlphaNote = new("Alpha multiplies the intensity (0 = off, 1 = full).");
		private static readonly GUIContent ProfileLabel = new("Profile",
			"The light profile: how its haze scatters and fades. 0 is the render feature's own Scattering settings, 1 and up its Point Light Profiles.");
		private static readonly GUIContent MixedProfile = new("—");
		private static readonly GUIContent PreviewTooltip = new(string.Empty,
			"The profile's lookup table: the angle along the view ray from left to right, the ray's distance from the lamp from bottom to top (square-root tone).");
		private static readonly List<FulumaRenderFeature> Features = new();

		private readonly GUIContent _alphaNote = new();
		private byte _noteAlpha;
		private float _noteIntensity = float.NaN;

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

		public override float GetPropertyHeight(SerializedProperty property, GUIContent label)
		{
			return RowCount * EditorGUIUtility.singleLineHeight + (RowCount - 1) * EditorGUIUtility.standardVerticalSpacing;
		}

		public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
		{
			var step = EditorGUIUtility.singleLineHeight + EditorGUIUtility.standardVerticalSpacing;
			var row = new Rect(position.x, position.y, position.width, EditorGUIUtility.singleLineHeight);

			EditorGUI.LabelField(row, label);

			var color = property.FindPropertyRelative(nameof(PointLightData.Color));
			var intensity = property.FindPropertyRelative(nameof(PointLightData.Intensity));

			using (new EditorGUI.IndentLevelScope())
			{
				row.y += step;
				EditorGUI.PropertyField(row, color);

				row.y += step;
				DrawAlphaNote(row, color, intensity);

				row.y += step;
				EditorGUI.PropertyField(row, intensity);

				row.y += step;
				EditorGUI.PropertyField(row, property.FindPropertyRelative(nameof(PointLightData.Range)));

				row.y += step;
				DrawProfile(row, step, property, property.FindPropertyRelative(nameof(PointLightData.Profile)));
			}
		}

		/// <summary>
		/// A mini label in the field column: what the alpha does and the resulting brightness.
		/// </summary>
		private void DrawAlphaNote(Rect row, SerializedProperty color, SerializedProperty intensity)
		{
			var note = new Rect(row.x + EditorGUIUtility.labelWidth, row.y, row.width - EditorGUIUtility.labelWidth, row.height);

			if (color.hasMultipleDifferentValues || intensity.hasMultipleDifferentValues)
			{
				EditorGUI.LabelField(note, MixedAlphaNote, EditorStyles.miniLabel);
				return;
			}

			var alpha = ((Color32)color.colorValue).a;
			var value = intensity.floatValue;

			if (alpha != _noteAlpha || value.Equals(_noteIntensity) == false)
			{
				_noteAlpha = alpha;
				_noteIntensity = value;

				var multiplier = alpha / 255f;
				_alphaNote.text = $"Alpha multiplies the intensity: {value:0.###} × {multiplier:0.###} = {value * multiplier:0.###}";
				_alphaNote.tooltip = "The color's alpha is an extra 0..1 brightness multiplier (stored in 8 bits with the color), "
				                     + "e.g. for fading a light without touching its intensity.";
			}

			EditorGUI.LabelField(note, _alphaNote, EditorStyles.miniLabel);
		}

		/// <summary>
		/// Two rows: the profile dropdown and a mini note under it, with the preview spanning both on the right.
		/// </summary>
		private void DrawProfile(Rect row, float step, SerializedProperty data, SerializedProperty profile)
		{
			var mixed = profile.hasMultipleDifferentValues;
			var index = mixed ? -1 : profile.intValue;
			var now = EditorApplication.timeSinceStartup;
			if (index != _shownProfile || now - _refreshedAt >= RefreshInterval)
				Refresh(data, index, now);

			var height = step + row.height;
			var preview = new Rect(row.xMax - PreviewWidth, row.y + 0.5f * (height - PreviewHeight), PreviewWidth, PreviewHeight);
			row.width -= PreviewWidth + PreviewGap;

			var field = EditorGUI.PrefixLabel(row, ProfileLabel);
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
			var profiles = feature != null ? feature.PointLightProfiles : System.Array.Empty<LightProfile>();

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

		private static string Note(FulumaRenderFeature feature, LightProfile[] profiles, int index, int drawn)
		{
			if (feature == null)
				return "No active render feature draws this light's store.";

			for (var i = 1; i < Features.Count; i++)
			{
				if (SameProfiles(Features[i].PointLightProfiles, profiles) == false)
					return $"Renderers list different profiles; these are {feature.name}'s.";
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

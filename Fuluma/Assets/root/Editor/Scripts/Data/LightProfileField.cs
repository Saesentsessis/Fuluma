using System;
using System.Collections.Generic;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Editor.Components;
using Saesentsessis.Fuluma.Editor.Lookup;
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
	// The feature list is scratch, cleared on every use; the rest is immutable.
	[NoAutoStaticsCleanup]
#endif
	/// <summary>
	/// A fake light's profile rows (the field behind <c>FakeLightComponent.Profile</c>, drawn by <see cref="FakeLightComponentEditor"/>):
	/// an object field for the <see cref="LightProfile"/>, a search button listing the project's profile assets with their
	/// table previews, an edit button opening what the light draws with in a Properties window, the chosen profile's table
	/// preview on the right and a line saying what it draws with.
	/// </summary>
	/// <remarks>
	/// Cheap per repaint: the feature lookup and the note refresh at most every half second (or when the profile changes);
	/// the asset search runs only when the list is opened. One instance per editor.
	/// </remarks>
	internal sealed class LightProfileField
	{
		/// <summary>
		/// Rows the field takes: the object field and the note under it.
		/// </summary>
		public const int RowCount = 2;

		private const double RefreshInterval = 0.5;
		private const float PreviewWidth = 64f;
		private const float PreviewHeight = 32f;
		private const float PreviewGap = 4f;
		private const float ButtonGap = 2f;

		private static readonly GUIContent Label = new("Profile",
			"The light profile: how its haze scatters and fades (a Spot Light Profile also shapes a spot light's penumbra). None: the render feature's Scattering settings.");
		private static readonly GUIContent PreviewTooltip = new(string.Empty,
			"The profile's lookup table: the angle along the view ray from left to right, the ray's distance from the lamp from bottom to top (square-root tone).");
		private static readonly GUIContent SearchButton = new("…", "Lists the project's light profiles with their lookup tables.");
		private static readonly List<FulumaRenderFeature> Features = new();
		private static readonly List<LightProfileSearchEntry> Entries = new();

		/// <summary>
		/// Height of the field's rows.
		/// </summary>
		public static float Height => RowCount * EditorGUIUtility.singleLineHeight + (RowCount - 1) * EditorGUIUtility.standardVerticalSpacing;

		private readonly GUIContent _profileNote = new();
		private readonly GUIContent _editButton = new("E");

		private LightProfileSearchWindow _searchWindow;

		/// <summary>
		/// What the edit button opens: the chosen profile, or the render feature when the light draws with its Scattering
		/// settings; null disables it (mixed values, no feature).
		/// </summary>
		private Object _editTarget;
		private Texture2D _profilePreview;
		private double _refreshedAt = double.NegativeInfinity;
		private LightProfile _shownProfile;
		private bool _shownMixed;
		private bool _shownSpot;
		private PointLightChordModel _baseModel;

		/// <summary>
		/// The object field in the first row of <paramref name="position"/> and the note in the second, the preview spanning
		/// both on the right.
		/// </summary>
		/// <param name="profile">The component's <c>profile</c> property.</param>
		/// <param name="spot">Whether the light is a spot light (the list then offers Spot Light Profiles too).</param>
		/// <param name="overrideStore">The light's override store (null: the default store), to find the feature drawing it.</param>
		public void Draw(Rect position, SerializedProperty profile, bool spot, LightStore overrideStore)
		{
			var mixed = profile.hasMultipleDifferentValues;
			var current = mixed ? null : profile.objectReferenceValue as LightProfile;
			var now = EditorApplication.timeSinceStartup;
			if (mixed != _shownMixed || current != _shownProfile || spot != _shownSpot || now - _refreshedAt >= RefreshInterval)
				Refresh(current, mixed, spot, overrideStore, now);

			var step = EditorGUIUtility.singleLineHeight + EditorGUIUtility.standardVerticalSpacing;
			var row = new Rect(position.x, position.y, position.width, EditorGUIUtility.singleLineHeight);
			var preview = new Rect(row.xMax - PreviewWidth, position.y + 0.5f * (position.height - PreviewHeight), PreviewWidth,
				PreviewHeight);
			row.width -= PreviewWidth + PreviewGap;

			var label = EditorGUI.BeginProperty(row, Label, profile);
			var field = EditorGUI.PrefixLabel(row, label);
			var editButton = new Rect(field.xMax - row.height, field.y, row.height, row.height);
			var searchButton = new Rect(editButton.x - ButtonGap - row.height, field.y, row.height, row.height);
			var objectField = new Rect(field.x, field.y, searchButton.x - ButtonGap - field.x, field.height);

			EditorGUI.showMixedValue = mixed;
			EditorGUI.BeginChangeCheck();
			var picked = EditorGUI.ObjectField(objectField, GUIContent.none, current, typeof(LightProfile), false);
			if (EditorGUI.EndChangeCheck())
				profile.objectReferenceValue = picked;

			EditorGUI.showMixedValue = false;
			EditorGUI.EndProperty();

			if (GUI.Button(searchButton, SearchButton, EditorStyles.miniButton))
				OpenSearchWindow(objectField, profile, spot);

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
		/// The search window under the field, as wide as it, listing every light profile asset of the project (a point light
		/// only plain Light Profiles); a pick writes the profile through a serialized object of the selected lights (Undo,
		/// prefab overrides and every selected light), built when the pick comes: the Inspector's own may be gone by then.
		/// </summary>
		private void OpenSearchWindow(Rect field, SerializedProperty profile, bool spot)
		{
			var targets = profile.serializedObject.targetObjects;
			var path = profile.propertyPath;

			if (_searchWindow == null)
			{
				_searchWindow = ScriptableObject.CreateInstance<LightProfileSearchWindow>();
				_searchWindow.hideFlags = HideFlags.HideAndDontSave;
			}

			Entries.Clear();
			Entries.Add(new LightProfileSearchEntry(null, "None  (Scattering settings)",
				LightProfilePreview.Get(new PointLightChordSlice(_baseModel, null))));
			foreach (var guid in AssetDatabase.FindAssets("t:" + nameof(LightProfile)))
			{
				var assetPath = AssetDatabase.GUIDToAssetPath(guid);
				foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(assetPath))
				{
					if (asset is not LightProfile entry || (spot == false && entry is SpotLightProfile))
						continue;

					var slice = new PointLightChordSlice(new PointLightChordModel(entry.Anisotropy, _baseModel.Falloff, _baseModel.Glare), entry);
					Entries.Add(new LightProfileSearchEntry(entry, entry.name, LightProfilePreview.Get(slice)));
				}
			}

			_searchWindow.Set(Entries.ToArray(), picked =>
			{
				var live = System.Array.FindAll(targets, target => target != null);
				if (live.Length == 0)
					return;

				using var serializedObject = new SerializedObject(live);
				var property = serializedObject.FindProperty(path);
				if (property == null)
					return;

				property.objectReferenceValue = picked;
				serializedObject.ApplyModifiedProperties();
			});

			var position = GUIUtility.GUIToScreenPoint(new Vector2(field.center.x, field.yMax));
			SearchWindow.Open(new SearchWindowContext(position, field.width), _searchWindow);
		}

		/// <summary>
		/// Looks up the feature drawing the light's store (the first one, in quality level order) and rebuilds the note, the
		/// preview and the edit target of <paramref name="profile"/>.
		/// </summary>
		private void Refresh(LightProfile profile, bool mixed, bool spot, LightStore overrideStore, double now)
		{
			_refreshedAt = now;
			_shownProfile = profile;
			_shownMixed = mixed;
			_shownSpot = spot;

			StoreFeatureLookup.FindFeatures(overrideStore, Features);
			var feature = Features.Count > 0 ? Features[0] : null;
			_baseModel = feature != null
				? new PointLightChordModel(feature.ScatteringPhase == ScatteringPhase.HenyeyGreenstein ? feature.ScatteringAnisotropy : 0f,
					feature.DistanceFalloff, feature.LampGlare)
				: new PointLightChordModel(0f, DistanceFalloff.RangeScaled, LampGlare.None);

			if (mixed)
			{
				_profilePreview = null;
				_editTarget = null;
				_editButton.tooltip = string.Empty;
				return;
			}

			var model = profile != null ? new PointLightChordModel(profile.Anisotropy, _baseModel.Falloff, _baseModel.Glare) : _baseModel;
			_profilePreview = LightProfilePreview.Get(new PointLightChordSlice(model, profile));
			_profileNote.text = Note(feature, profile, spot);
			_profileNote.tooltip = _profileNote.text;

			_editTarget = profile != null ? profile : feature;
			_editButton.tooltip = profile != null ? $"Opens the light profile '{profile.name}' in a Properties window."
				: feature != null ? $"Opens the render feature '{feature.name}' (its Scattering settings) in a Properties window."
				: "No render feature draws this light's store.";
		}

		private static string Note(FulumaRenderFeature feature, LightProfile profile, bool spot)
		{
			if (profile == null)
			{
				if (feature == null)
					return "No active render feature draws this light's store.";

				return feature.ScatteringPhase == ScatteringPhase.HenyeyGreenstein
					? FormattableString.Invariant($"Scattering settings: Henyey-Greenstein {feature.ScatteringAnisotropy:0.##}.")
					: "Scattering settings: isotropic.";
			}

			var text = profile.Source switch
			{
				LightProfileSource.Curve => FormattableString.Invariant($"Curve, anisotropy {profile.Anisotropy:0.##}."),
				LightProfileSource.RawTable when profile.RawTable != null => $"Raw table {profile.RawTable.name}.",
				LightProfileSource.RawTable => FormattableString.Invariant($"Raw table missing: model, anisotropy {profile.Anisotropy:0.##}."),
				_ => FormattableString.Invariant($"Model, anisotropy {profile.Anisotropy:0.##}.")
			};

			return spot == false && profile is SpotLightProfile ? text + " Point lights ignore its angular profile." : text;
		}
	}
}

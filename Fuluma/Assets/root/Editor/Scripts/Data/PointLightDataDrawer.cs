using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.URP;
using UnityEditor;
using UnityEngine;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Editor.Data
{
#if UNITY_6000_5_OR_NEWER
	// Immutable: labels.
	[NoAutoStaticsCleanup]
#endif
	/// <summary>
	/// Draws <see cref="PointLightData"/>: color with a line explaining what its alpha does, intensity and range, as
	/// <see cref="SpotLightDataDrawer"/> does without the cone angles, then the light profile from the render feature's
	/// Point Light Profiles (<see cref="LightProfileField"/>).
	/// </summary>
	/// <remarks>
	/// Cheap per repaint: fixed height, and the alpha line is formatted again only when the alpha or the intensity changes.
	/// </remarks>
	[CustomPropertyDrawer(typeof(PointLightData))]
	internal sealed class PointLightDataDrawer : PropertyDrawer
	{
		/// <summary>
		/// Rows: header, color, alpha note, intensity, range, then the profile's.
		/// </summary>
		private const int RowCount = 5 + LightProfileField.RowCount;

		private static readonly GUIContent MixedAlphaNote = new("Alpha multiplies the intensity (0 = off, 1 = full).");

		private readonly GUIContent _alphaNote = new();
		private readonly LightProfileField _profile = new("Point Light Profiles", feature => feature.PointLightProfiles);

		private byte _noteAlpha;
		private float _noteIntensity = float.NaN;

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
				_profile.Draw(row, step, property, property.FindPropertyRelative(nameof(PointLightData.Profile)));
			}
		}

		public override float GetPropertyHeight(SerializedProperty property, GUIContent label)
		{
			return RowCount * EditorGUIUtility.singleLineHeight + (RowCount - 1) * EditorGUIUtility.standardVerticalSpacing;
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
	}
}

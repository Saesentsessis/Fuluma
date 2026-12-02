using Saesentsessis.Fuluma.Rendering.Lookup;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Editor.Lookup
{
#if UNITY_6000_5_OR_NEWER
	// Immutable: help texts.
	[NoAutoStaticsCleanup]
#endif
	/// <summary>
	/// <see cref="LightProfile"/> in the Inspector: the source, then only the fields that source bakes from. Model: the
	/// anisotropy; Curve: the anisotropy and the radial profile; Raw Table: the texture, and the anisotropy too while the
	/// slice falls back to the model (no texture, or a texture the CPU bake can't read). A raw table gets warnings when it
	/// is too small, stored in 8 bits or block-compressed, normalized (0 to 1 only), or sRGB (each makes the glow wrong in its own way; a size alone
	/// never stops it from baking: any size is resampled into the feature's table).
	/// </summary>
	[CustomEditor(typeof(LightProfile)), CanEditMultipleObjects]
	internal sealed class LightProfileEditor : UnityEditor.Editor
	{
		private const string MissingTableMessage =
			"No texture: the slice bakes the light model with the anisotropy below.";

		private const string UnreadableTableMessage =
			"The texture isn't readable: CPU baking (Point Light Lookup Baking) uses the light model with the anisotropy below instead. Enable Read/Write in its import settings, or bake on the GPU.";

		private static readonly string SmallTableMessage =
			$"Smaller than the smallest table Fuluma bakes ({PointLightChordTable.MinRows} x {PointLightChordTable.ColumnsFor(PointLightChordTable.MinRows)}): "
			+ "it is stretched to the feature's table size, and the glow between its few samples is only interpolated.";

		private const string LowPrecisionMessage =
			"8 bits per channel or block-compressed: the glow is a difference of two table values, so most of it is lost. Use R32F (or a 16-bit float format).";

		private const string NormalizedMessage =
			"Normalized format (0 to 1 only): the table's values go above 1 (about 3 across a whole row for isotropic haze), so they clip. Use a float format such as R32F.";

		private const string SrgbMessage =
			"sRGB texture: its values are converted from sRGB when read, which distorts the table. Turn sRGB (Color Texture) off in its import settings.";

		private SerializedProperty _source;
		private SerializedProperty _anisotropy;
		private SerializedProperty _radialProfile;
		private SerializedProperty _rawTable;

		private void OnEnable()
		{
			_source = serializedObject.FindProperty("source");
			_anisotropy = serializedObject.FindProperty("anisotropy");
			_radialProfile = serializedObject.FindProperty("radialProfile");
			_rawTable = serializedObject.FindProperty("rawTable");
		}

		public override void OnInspectorGUI()
		{
			serializedObject.Update();

			EditorGUILayout.PropertyField(_source);

			// Several profiles with different sources: every field, since each applies to one of them.
			if (_source.hasMultipleDifferentValues)
			{
				EditorGUILayout.PropertyField(_anisotropy);
				EditorGUILayout.PropertyField(_radialProfile);
				EditorGUILayout.PropertyField(_rawTable);
			}
			else
			{
				switch ((LightProfileSource)_source.enumValueIndex)
				{
					case LightProfileSource.Curve:
						EditorGUILayout.PropertyField(_anisotropy);
						EditorGUILayout.PropertyField(_radialProfile);
						break;
					case LightProfileSource.RawTable:
						DrawRawTable();
						break;
					default:
						EditorGUILayout.PropertyField(_anisotropy);
						break;
				}
			}

			serializedObject.ApplyModifiedProperties();
		}

		/// <summary>
		/// The texture, and the anisotropy with a note while the slice (or its CPU bake) uses the model instead.
		/// </summary>
		private void DrawRawTable()
		{
			EditorGUILayout.PropertyField(_rawTable);
			if (_rawTable.hasMultipleDifferentValues)
				return;

			var texture = _rawTable.objectReferenceValue as Texture2D;
			if (texture == null)
			{
				EditorGUILayout.HelpBox(MissingTableMessage, MessageType.Info);
				EditorGUILayout.PropertyField(_anisotropy);
				return;
			}

			DrawFormatWarnings(texture);
			if (texture.isReadable)
				return;

			EditorGUILayout.HelpBox(UnreadableTableMessage, MessageType.Warning);
			EditorGUILayout.PropertyField(_anisotropy);
		}

		/// <summary>
		/// What about the texture itself makes the glow wrong: too few texels, too few bits, a 0..1 range, an sRGB decode.
		/// </summary>
		private static void DrawFormatWarnings(Texture2D texture)
		{
			if (texture.height < PointLightChordTable.MinRows || texture.width < PointLightChordTable.ColumnsFor(PointLightChordTable.MinRows))
				EditorGUILayout.HelpBox(SmallTableMessage, MessageType.Warning);

			var format = texture.graphicsFormat;
			if (GraphicsFormatUtility.IsCompressedFormat(format) || BytesPerComponent(format) < 2)
				EditorGUILayout.HelpBox(LowPrecisionMessage, MessageType.Warning);

			if (GraphicsFormatUtility.IsUNormFormat(format) || GraphicsFormatUtility.IsSNormFormat(format))
				EditorGUILayout.HelpBox(NormalizedMessage, MessageType.Warning);

			if (GraphicsFormatUtility.IsSRGBFormat(format))
				EditorGUILayout.HelpBox(SrgbMessage, MessageType.Warning);
		}

		/// <summary>
		/// Bytes per channel of an uncompressed format (packed formats like B10G11R11 count as under 2).
		/// </summary>
		private static float BytesPerComponent(GraphicsFormat format)
		{
			var components = GraphicsFormatUtility.GetComponentCount(format);
			return components == 0 ? 0f : (float)GraphicsFormatUtility.GetBlockSize(format) / components;
		}
	}
}

using Saesentsessis.Fuluma.Rendering.Proxy;
using UnityEditor;
using UnityEngine;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Editor.Proxy
{
#if UNITY_6000_5_OR_NEWER
	// Immutable: property names.
	[NoAutoStaticsCleanup]
#endif
	/// <summary>
	/// One <see cref="PointLightProxyDescriptor"/> LOD in the Inspector: screen size, quality and mesh, then only the
	/// chosen mesh's fields (resolution and mapping for an octahedron, the rings for a banded sphere).
	/// </summary>
	[CustomPropertyDrawer(typeof(PointLightProxyDescriptor))]
	internal sealed class PointLightProxyDescriptorDrawer : PropertyDrawer
	{
		private const string MeshPath = "mesh";

		private static readonly string[] CommonPaths = { "screenSize", "quality", MeshPath };
		private static readonly string[] OctahedronPaths = { "resolution", "mapping" };
		private static readonly string[] BandedPaths = { "bandResolutions" };

		/// <inheritdoc/>
		public override float GetPropertyHeight(SerializedProperty property, GUIContent label)
		{
			var height = EditorGUIUtility.singleLineHeight;
			if (!property.isExpanded)
				return height;

			height += ChildrenHeight(property, CommonPaths);
			height += ChildrenHeight(property, MeshPaths(property));
			return height;
		}

		/// <inheritdoc/>
		public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
		{
			EditorGUI.BeginProperty(position, label, property);

			var line = new Rect(position.x, position.y, position.width, EditorGUIUtility.singleLineHeight);
			property.isExpanded = EditorGUI.Foldout(line, property.isExpanded, label, true);

			if (property.isExpanded)
			{
				using (new EditorGUI.IndentLevelScope())
				{
					var y = line.yMax;
					y = DrawChildren(position, y, property, CommonPaths);
					DrawChildren(position, y, property, MeshPaths(property));
				}
			}

			EditorGUI.EndProperty();
		}

		/// <summary>
		/// The fields of the LOD's current mesh.
		/// </summary>
		private static string[] MeshPaths(SerializedProperty property)
		{
			var mesh = property.FindPropertyRelative(MeshPath);
			return mesh != null && mesh.intValue == (int)PointLightProxyMesh.Banded ? BandedPaths : OctahedronPaths;
		}

		private static float ChildrenHeight(SerializedProperty property, string[] paths)
		{
			var height = 0f;
			foreach (var path in paths)
			{
				var child = property.FindPropertyRelative(path);
				if (child != null)
					height += EditorGUIUtility.standardVerticalSpacing + EditorGUI.GetPropertyHeight(child, true);
			}

			return height;
		}

		private static float DrawChildren(Rect position, float y, SerializedProperty property, string[] paths)
		{
			foreach (var path in paths)
			{
				var child = property.FindPropertyRelative(path);
				if (child == null)
					continue;

				y += EditorGUIUtility.standardVerticalSpacing;
				var height = EditorGUI.GetPropertyHeight(child, true);
				EditorGUI.PropertyField(new Rect(position.x, y, position.width, height), child, true);
				y += height;
			}

			return y;
		}
	}
}

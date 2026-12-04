using System;
using System.Collections.Generic;
using System.Reflection;
using Saesentsessis.Fuluma.Utils;
using UnityEditor;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Editor.Drawing
{
#if UNITY_6000_5_OR_NEWER
	// The per-type layouts stay valid until code reloads (which clears them with the domain).
	[NoAutoStaticsCleanup]
#endif
	/// <summary>
	/// An Inspector that draws its target's fields in foldable sections: the fields before the first
	/// <see cref="InspectorSectionAttribute"/> as they are, then one foldout header per section. Each header remembers whether
	/// it is open per user (<see cref="EditorPrefs"/>, keyed by the target type and the section's title), across objects and
	/// projects. Derive a <c>[CustomEditor]</c> from it; nothing to override.
	/// </summary>
	/// <remarks>
	/// The layout (which property paths go in which section) depends only on the target type, so it is built once per
	/// type, from the first editor's serialized object, and cached; each editor only resolves its own properties by path.
	/// </remarks>
	internal abstract class SectionedEditor : UnityEditor.Editor
	{
		private const string ScriptPath = "m_Script";
		private const BindingFlags FieldFlags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public
		                                        | BindingFlags.DeclaredOnly;

		private static readonly Dictionary<Type, SectionLayout> _layouts = new();

		/// <summary>
		/// A foldout header, then the section's fields while it is open. The header group is closed before the fields, so
		/// a field that draws its own foldout (a list) doesn't nest foldout headers.
		/// </summary>
		private static void DrawSection(SectionInfo section, SerializedProperty[] properties)
		{
			var expanded = EditorPrefs.GetBool(section.PrefsKey, section.ExpandedByDefault);
			var open = EditorGUILayout.BeginFoldoutHeaderGroup(expanded, section.Title);
			EditorGUILayout.EndFoldoutHeaderGroup();
			if (open != expanded)
				EditorPrefs.SetBool(section.PrefsKey, open);

			if (open == false)
				return;

			EditorGUI.indentLevel++;
			DrawProperties(properties);
			EditorGUI.indentLevel--;
			EditorGUILayout.Space();
		}

		private static void DrawProperties(SerializedProperty[] properties)
		{
			foreach (var property in properties)
			{
				// A path the type no longer serializes (FindProperty's null) is skipped.
				if (property != null)
					EditorGUILayout.PropertyField(property, true);
			}
		}

		/// <summary>
		/// The cached layout of <paramref name="type"/>, built from <paramref name="serializedObject"/> (an object of that
		/// type) the first time.
		/// </summary>
		private static SectionLayout LayoutOf(Type type, SerializedObject serializedObject)
		{
			if (_layouts.TryGetValue(type, out var layout))
				return layout;

			layout = BuildLayout(type, serializedObject);
			_layouts.Add(type, layout);
			return layout;
		}

		/// <summary>
		/// The visible top-level property paths of <paramref name="serializedObject"/> (the script field aside), split at
		/// each field marked with an <see cref="InspectorSectionAttribute"/> in <paramref name="type"/> or its base types.
		/// </summary>
		private static SectionLayout BuildLayout(Type type, SerializedObject serializedObject)
		{
			var leading = new List<string>();
			var starts = new List<InspectorSectionAttribute>();
			var paths = new List<List<string>>();

			var property = serializedObject.GetIterator();
			for (var enterChildren = true; property.NextVisible(enterChildren); enterChildren = false)
			{
				if (property.propertyPath == ScriptPath)
					continue;

				var start = FieldOf(type, property.propertyPath)?.GetCustomAttribute<InspectorSectionAttribute>();
				if (start != null)
				{
					starts.Add(start);
					paths.Add(new List<string>());
				}

				(paths.Count > 0 ? paths[paths.Count - 1] : leading).Add(property.propertyPath);
			}

			var sections = new SectionInfo[starts.Count];
			for (var i = 0; i < sections.Length; i++)
			{
				sections[i] = new SectionInfo(starts[i].Title, starts[i].ExpandedByDefault, paths[i].ToArray(),
					$"Saesentsessis.Fuluma.{type.FullName}.Section.{starts[i].Title}");
			}

			return new SectionLayout(leading.ToArray(), sections);
		}

		/// <summary>
		/// The field named <paramref name="name"/> declared by <paramref name="type"/> or the nearest base type that has
		/// one (private fields of base types aren't found through the derived type).
		/// </summary>
		private static FieldInfo FieldOf(Type type, string name)
		{
			for (var declaring = type; declaring != null; declaring = declaring.BaseType)
			{
				var field = declaring.GetField(name, FieldFlags);
				if (field != null)
					return field;
			}

			return null;
		}

		private static SerializedProperty[] Resolve(SerializedObject serializedObject, string[] paths)
		{
			var properties = new SerializedProperty[paths.Length];
			for (var i = 0; i < paths.Length; i++)
				properties[i] = serializedObject.FindProperty(paths[i]);

			return properties;
		}

		private SerializedProperty _script;
		private SerializedProperty[] _leading = Array.Empty<SerializedProperty>();
		private SerializedProperty[][] _sectionProperties = Array.Empty<SerializedProperty[]>();
		private SectionLayout _layout;

		protected virtual void OnEnable()
		{
			_layout = LayoutOf(target.GetType(), serializedObject);
			_script = serializedObject.FindProperty(ScriptPath);
			_leading = Resolve(serializedObject, _layout.Leading);
			_sectionProperties = new SerializedProperty[_layout.Sections.Length][];
			for (var i = 0; i < _sectionProperties.Length; i++)
				_sectionProperties[i] = Resolve(serializedObject, _layout.Sections[i].Paths);
		}

		public override void OnInspectorGUI()
		{
			serializedObject.Update();
			if (_script != null)
			{
				using (new EditorGUI.DisabledScope(true))
					EditorGUILayout.PropertyField(_script);
			}

			DrawProperties(_leading);
			for (var i = 0; i < _sectionProperties.Length; i++)
				DrawSection(_layout.Sections[i], _sectionProperties[i]);

			serializedObject.ApplyModifiedProperties();
		}

		/// <summary>
		/// One type's sections: the paths before the first section and each section's.
		/// </summary>
		private sealed class SectionLayout
		{
			public readonly string[] Leading;
			public readonly SectionInfo[] Sections;

			public SectionLayout(string[] leading, SectionInfo[] sections)
			{
				Leading = leading;
				Sections = sections;
			}
		}

		/// <summary>
		/// One section: its header, whether it starts open, its property paths and its <see cref="EditorPrefs"/> key.
		/// </summary>
		private sealed class SectionInfo
		{
			public readonly string Title;
			public readonly bool ExpandedByDefault;
			public readonly string[] Paths;
			public readonly string PrefsKey;

			public SectionInfo(string title, bool expandedByDefault, string[] paths, string prefsKey)
			{
				Title = title;
				ExpandedByDefault = expandedByDefault;
				Paths = paths;
				PrefsKey = prefsKey;
			}
		}
	}
}

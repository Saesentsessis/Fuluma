using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Editor.Data;
using Saesentsessis.Fuluma.Rendering.Components;
using Saesentsessis.Fuluma.Rendering.Lookup;
using UnityEditor;
using UnityEngine;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Editor.Components
{
#if UNITY_6000_5_OR_NEWER
	// Immutable: status reasons.
	[NoAutoStaticsCleanup]
#endif
	/// <summary>
	/// Inspector of every <see cref="FakeLightComponent"/>: a <see cref="RegistrationStatus"/> box on top (whether and
	/// where the light is registered, which renderers draw its store), then the default fields, the light profile drawn
	/// by <see cref="LightProfileField"/>. Editors of specific light types derive from it. With several objects selected
	/// the status is left out.
	/// </summary>
	[CustomEditor(typeof(FakeLightComponent), true), CanEditMultipleObjects]
	internal class FakeLightComponentEditor : UnityEditor.Editor
	{
		private static readonly RegistrationIssue NoLight = new(
			"Not registered: there is no Light on this GameObject.", MessageType.Warning);

		private static readonly RegistrationIssue LightOff = new(
			"Not registered: the linked Light is disabled; the fake light exists only while it is on.", MessageType.Info);

		private static readonly RegistrationIssue UnsupportedType = new(
			"Not registered: only Spot and Point lights have a fake equivalent (Directional and Area lights have none).",
			MessageType.Info);

		/// <summary>
		/// <see cref="SerializedProperty.type"/> of a <see cref="LightProfile"/> reference.
		/// </summary>
		private const string ProfilePropertyType = "PPtr<$" + nameof(LightProfile) + ">";

		/// <summary>
		/// The fake light type <paramref name="light"/> registers as (a linked light: its Light's type; spot without one).
		/// </summary>
		private static FakeLightType TypeOf(FakeLightComponent light)
		{
			if (light is FakePointLight)
				return FakeLightType.Point;

			if (light is LinkedFakeLight linked && linked.Light != null && linked.Light.type == LightType.Point)
				return FakeLightType.Point;

			return FakeLightType.Spot;
		}

		private static RegistrationIssue ReasonOf(FakeLightComponent light)
		{
			if (EditorUtility.IsPersistent(light))
				return RegistrationStatus.PrefabAsset;

			if (light.isActiveAndEnabled == false)
				return RegistrationStatus.Disabled;

			if (light is not LinkedFakeLight linked)
				return RegistrationStatus.Unknown;

			var unityLight = linked.Light;
			if (unityLight == null)
				return NoLight;

			if (unityLight.enabled == false)
				return LightOff;

			return unityLight.type is LightType.Spot or LightType.Point ? RegistrationStatus.Unknown : UnsupportedType;
		}

		private readonly RegistrationStatus _status = new();
		private readonly LightProfileField _profile = new();

		/// <inheritdoc/>
		public override void OnInspectorGUI()
		{
			var light = (FakeLightComponent)target;
			if (serializedObject.isEditingMultipleObjects == false)
				DrawStatus(light);

			DrawFields(light);
		}

		/// <summary>
		/// The default Inspector's fields, with the profile field drawn by <see cref="LightProfileField"/>.
		/// </summary>
		private void DrawFields(FakeLightComponent light)
		{
			serializedObject.Update();
			var property = serializedObject.GetIterator();
			var enterChildren = true;
			while (property.NextVisible(enterChildren))
			{
				enterChildren = false;
				if (property.propertyPath == "m_Script")
				{
					using (new EditorGUI.DisabledScope(true))
						EditorGUILayout.PropertyField(property);

					continue;
				}

				// FakeLightComponent's own profile field (a subclass can't reuse the name), checked by type too.
				if (property.propertyPath == FakeLightComponent.ProfileFieldName &&
				    property.propertyType == SerializedPropertyType.ObjectReference && property.type == ProfilePropertyType)
				{
					var rect = EditorGUILayout.GetControlRect(true, LightProfileField.Height);
					_profile.Draw(rect, property, TypeOf(light) == FakeLightType.Spot, light.OverrideStore);
					continue;
				}

				EditorGUILayout.PropertyField(property, true);
			}

			serializedObject.ApplyModifiedProperties();
		}

		private void DrawStatus(FakeLightComponent light)
		{
			var registered = light.TryGetRegistration(out var store, out var handle);
			var reason = registered ? default : ReasonOf(light);
			_status.Draw(RegistrationStatus.Subject.Light, light.OverrideStore, registered, store, handle.Mode, reason,
				registered ? handle.Type : TypeOf(light), light.Profile);
		}
	}
}

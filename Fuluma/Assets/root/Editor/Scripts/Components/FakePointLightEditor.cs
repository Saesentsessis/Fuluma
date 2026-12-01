using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Editor.Drawing;
using Saesentsessis.Fuluma.Rendering.Components;
using Saesentsessis.Fuluma.Utils;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Editor.Components
{
#if UNITY_6000_5_OR_NEWER
	// Immutable: handle directions.
	[NoAutoStaticsCleanup]
#endif
	/// <summary>
	/// <see cref="FakePointLight"/> in the Scene view: its sphere as three circles (like Unity's point Light), and for the
	/// selected light six dot handles on the axes to drag the range. Edits go through <see cref="FakePointLight.Data"/>, so
	/// the store sees them at once, with Undo. The Inspector is <see cref="FakeLightComponentEditor"/>'s (status box, then
	/// the fields).
	/// </summary>
	[CustomEditor(typeof(FakePointLight)), CanEditMultipleObjects]
	internal sealed class FakePointLightEditor : FakeLightComponentEditor
	{
		private const float HandleSize = 0.04f;
		private const float UnselectedAlpha = 0.35f;

		/// <summary>
		/// Directions of the range handles, in light space.
		/// </summary>
		private static readonly Vector3[] HandleDirections =
		{
			Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back
		};

		[DrawGizmo(GizmoType.NotInSelectionHierarchy | GizmoType.Pickable)]
		private static void DrawUnselected(FakePointLight light, GizmoType type)
		{
			var data = light.Data;
			FulumaShapes.PointLightGizmo(LightToWorld(light.transform), data.Range, GizmoColor(data, UnselectedAlpha));
		}

		[DrawGizmo(GizmoType.InSelectionHierarchy | GizmoType.Pickable)]
		private static void DrawSelected(FakePointLight light, GizmoType type)
		{
			var data = light.Data;
			FulumaShapes.PointLightGizmo(LightToWorld(light.transform), data.Range, GizmoColor(data, 1f));
		}

		/// <summary>
		/// The light's color at full brightness (visible for dark lights) with <paramref name="alpha"/> (the light's alpha
		/// is its intensity multiplier, not opacity).
		/// </summary>
		private static Color GizmoColor(in PointLightData data, float alpha)
		{
			Color color = data.Color;
			color.a = alpha;
			return ColorUtils.WithFullBrightness(color);
		}

		/// <summary>
		/// Six dots on the axes at the range, each dragged along its axis; returns the range of the one moved.
		/// </summary>
		private static float RangeHandles(float range)
		{
			var result = range;
			foreach (var direction in HandleDirections)
			{
				var point = direction * range;
				var size = HandleUtility.GetHandleSize(point) * HandleSize;

				EditorGUI.BeginChangeCheck();
				var moved = Handles.Slider(point, direction, size, Handles.DotHandleCap, 0f);
				if (EditorGUI.EndChangeCheck())
					result = math.max(0f, Vector3.Dot(moved, direction));
			}

			return result;
		}

		private static Matrix4x4 LightToWorld(Transform transform)
		{
			transform.GetPositionAndRotation(out var position, out var rotation);
			return Matrix4x4.TRS(position, rotation, Vector3.one);
		}

		private void OnSceneGUI()
		{
			var light = (FakePointLight)target;
			var data = light.Data;

			using (new Handles.DrawingScope(GizmoColor(data, 1f), LightToWorld(light.transform)))
			{
				EditorGUI.BeginChangeCheck();
				var newRange = RangeHandles(math.max(0f, data.Range));
				if (EditorGUI.EndChangeCheck() == false)
					return;

				Undo.RecordObject(light, "Edit Fake Point Light");
				data.Range = newRange;
				light.Data = data;

				PrefabUtility.RecordPrefabInstancePropertyModifications(light);
			}
		}
	}
}

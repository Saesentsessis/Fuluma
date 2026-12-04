using Saesentsessis.Fuluma.Rendering.Components;
using UnityEditor;
using UnityEngine;

namespace Saesentsessis.Fuluma.Editor.Components
{
	/// <summary>
	/// GameObject &gt; Light &gt; Volumetric: new GameObjects with the fake light components, mirroring their
	/// Add Component menu paths.
	/// </summary>
	internal static class FakeLightMenuItems
	{
		private const string Root = "GameObject/Light/Volumetric/";
		private const int Priority = 20;

		[MenuItem(Root + "Fake Spot Light", false, Priority)]
		private static void CreateFakeSpotLight(MenuCommand command)
			=> Create(command, "Fake Spot Light", typeof(FakeSpotLight));

		/// <summary>
		/// A Unity spot <see cref="Light"/> with a <see cref="LinkedFakeLight"/> that mirrors it.
		/// </summary>
		[MenuItem(Root + "Fake Spot Light (Linked)", false, Priority + 1)]
		private static void CreateLinkedFakeSpotLight(MenuCommand command)
			=> CreateLinked(command, "Fake Spot Light (Linked)", LightType.Spot);

		[MenuItem(Root + "Fake Point Light", false, Priority + 2)]
		private static void CreateFakePointLight(MenuCommand command)
			=> Create(command, "Fake Point Light", typeof(FakePointLight));

		/// <summary>
		/// A Unity point <see cref="Light"/> with a <see cref="LinkedFakeLight"/> that mirrors it.
		/// </summary>
		[MenuItem(Root + "Fake Point Light (Linked)", false, Priority + 3)]
		private static void CreateLinkedFakePointLight(MenuCommand command)
			=> CreateLinked(command, "Fake Point Light (Linked)", LightType.Point);

		[MenuItem(Root + "Fake Light Clip Box", false, Priority + 4)]
		private static void CreateFakeLightClipBox(MenuCommand command)
			=> Create(command, "Fake Light Clip Box", typeof(FakeLightClipBox));

		/// <summary>
		/// A Unity <see cref="Light"/> of <paramref name="type"/> with a <see cref="LinkedFakeLight"/>.
		/// </summary>
		private static void CreateLinked(MenuCommand command, string name, LightType type)
		{
			var go = Create(command, name, typeof(Light), typeof(LinkedFakeLight));
			go.GetComponent<Light>().type = type;
		}

		/// <summary>
		/// Like Unity's own create menu items: under the context object when there is one (aligned to it), else at the
		/// Scene view's pivot; undoable and selected.
		/// </summary>
		private static GameObject Create(MenuCommand command, string name, params System.Type[] components)
		{
			// ObjectFactory registers the creation with Undo and applies the component presets.
			var go = ObjectFactory.CreateGameObject(name, components);

			if (command.context is GameObject parent)
				GameObjectUtility.SetParentAndAlign(go, parent);
			else if (SceneView.lastActiveSceneView != null)
				go.transform.position = SceneView.lastActiveSceneView.pivot;

			// The components registered when they were added, at the origin; a static one doesn't follow the move above.
			foreach (var light in go.GetComponents<FakeLightComponent>())
				light.ApplyTransform();

			foreach (var box in go.GetComponents<FakeLightClipBox>())
				box.ApplyTransform();

			Selection.activeGameObject = go;
			return go;
		}
	}
}

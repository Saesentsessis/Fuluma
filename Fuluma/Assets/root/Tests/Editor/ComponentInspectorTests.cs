using System;
using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Components;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Edits made the way the Inspector makes them: serialized fields written through a <see cref="SerializedObject"/>,
	/// which runs the component's <c>OnValidate</c> instead of its property setters. The other component tests only use
	/// the setters, so nothing else runs <c>FakeLightComponent.OnValidate</c> or <c>FakeLightClipBox.OnValidate</c>,
	/// although the Inspector is how lights and boxes are usually edited. No graphics device needed.
	/// </summary>
	public class ComponentInspectorTests
	{
		private const float Tolerance = 1e-4f;

		private readonly List<Object> _created = new();
		private LightStore _store;
		private LightStore _otherStore;

		[SetUp]
		public void SetUp()
		{
			_store = Track(ScriptableObject.CreateInstance<LightStore>());
			_otherStore = Track(ScriptableObject.CreateInstance<LightStore>());
		}

		[TearDown]
		public void TearDown()
		{
			for (var i = _created.Count - 1; i >= 0; i--)
				if (_created[i] != null)
					Object.DestroyImmediate(_created[i]);

			_created.Clear();
		}

		/// <summary>
		/// A <see cref="FakeSpotLight"/> edited in the Inspector: data edits reach the store without a new registration
		/// (and bring a static light to where its Transform is now), Sync Transform moves the light to the other pool
		/// exactly once, Override Store moves it to the other store, the clip box slots apply, and several fields changed
		/// in one edit end in one consistent registration. Guards an Inspector edit that shows in the component but not
		/// in the picture, and a light registered twice or left behind in its old pool or store.
		/// </summary>
		[Test]
		public void InspectorEdit_FakeSpotLight_PushesDataPoolStoreAndBoxes()
		{
			var light = CreateLight<FakeSpotLight>();
			var first = HandleOf(light);
			Assert.AreEqual(LightTransformMode.Static, first.Mode);

			// Data: the same registration, new values.
			Edit(light, serialized => serialized.FindProperty("data.Range").floatValue = 9f);
			Assert.AreEqual(first, HandleOf(light), "A data edit keeps the registration.");
			Assert.AreEqual(1, _store.SpotLightCount);
			Assert.AreEqual(9f, _store.GetSpotLights(LightTransformMode.Static)[0].Range, Tolerance);
			Assert.AreEqual(9f, light.Data.Range, Tolerance);

			// A static light is brought to its Transform by any Inspector edit.
			light.transform.position = new Vector3(5f, 6f, 7f);
			Edit(light, serialized => serialized.FindProperty("data.Intensity").floatValue = 2.5f);
			AssertPosition(new float3(5f, 6f, 7f), _store.GetSpotLightTransforms(LightTransformMode.Static)[0].Position);
			Assert.AreEqual(2.5f, (float)_store.GetSpotLights(LightTransformMode.Static)[0].Intensity, Tolerance);

			// Sync Transform: the other pool, once.
			Edit(light, serialized => serialized.FindProperty("syncTransform").boolValue = true);
			var dynamic = HandleOf(light);
			Assert.AreEqual(LightTransformMode.Dynamic, dynamic.Mode);
			Assert.IsFalse(_store.Contains(first), "The static registration is gone.");
			Assert.AreEqual(0, _store.StaticSpotLightCount);
			Assert.AreEqual(1, _store.DynamicSpotLightCount);
			Assert.AreEqual(9f, _store.GetSpotLights(LightTransformMode.Dynamic)[0].Range, Tolerance, "The data comes along.");

			// Override Store: the other store, and nothing left in this one.
			Edit(light, serialized => serialized.FindProperty("overrideStore").objectReferenceValue = _otherStore);
			Assert.AreEqual(0, _store.SpotLightCount);
			Assert.AreEqual(1, _otherStore.DynamicSpotLightCount);
			Assert.IsTrue(light.TryGetRegistration(out var registeredStore, out _));
			Assert.AreSame(_otherStore, registeredStore);

			// Several fields in one edit: one registration with all of them.
			Edit(light, serialized =>
			{
				serialized.FindProperty("overrideStore").objectReferenceValue = _store;
				serialized.FindProperty("syncTransform").boolValue = false;
				serialized.FindProperty("data.Range").floatValue = 4f;
			});
			Assert.AreEqual(0, _otherStore.SpotLightCount);
			Assert.AreEqual(1, _store.SpotLightCount);
			Assert.AreEqual(1, _store.StaticSpotLightCount);
			Assert.AreEqual(4f, _store.GetSpotLights(LightTransformMode.Static)[0].Range, Tolerance);

			// Clip box slots.
			var box = CreateBox(_store);
			Edit(light, serialized =>
			{
				serialized.FindProperty("clipBoxes.box0").objectReferenceValue = box;
				serialized.FindProperty("clipBoxes.role0").intValue = (int)ClipBoxRole.Subtract;
			});
			AssertBoxes(_store, HandleOf(light), ClipBoxReference.Subtract(BoxHandleOf(box)));

			Edit(light, serialized => serialized.FindProperty("clipBoxes.box0").objectReferenceValue = null);
			AssertBoxes(_store, HandleOf(light));
		}

		/// <summary>
		/// The same for a <see cref="FakePointLight"/>: its range lives in the transform record and its position is all a
		/// static point light takes from its Transform. Guards the point component's Inspector path (new with point
		/// lights) the same way as the spot one.
		/// </summary>
		[Test]
		public void InspectorEdit_FakePointLight_PushesDataPoolStoreAndBoxes()
		{
			var light = CreateLight<FakePointLight>();
			var first = HandleOf(light);
			Assert.AreEqual(FakeLightType.Point, first.Type);

			Edit(light, serialized => serialized.FindProperty("data.Range").floatValue = 9f);
			Assert.AreEqual(first, HandleOf(light), "A data edit keeps the registration.");
			Assert.AreEqual(1, _store.PointLightCount);
			Assert.AreEqual(9f, _store.GetPointLightTransforms(LightTransformMode.Static)[0].Range, Tolerance);

			light.transform.position = new Vector3(5f, 6f, 7f);
			Edit(light, serialized => serialized.FindProperty("data.Intensity").floatValue = 2.5f);
			AssertPosition(new float3(5f, 6f, 7f), _store.GetPointLightTransforms(LightTransformMode.Static)[0].Position);
			Assert.AreEqual(2.5f, (float)_store.GetPointLights(LightTransformMode.Static)[0].Intensity, Tolerance);

			Edit(light, serialized => serialized.FindProperty("syncTransform").boolValue = true);
			Assert.AreEqual(LightTransformMode.Dynamic, HandleOf(light).Mode);
			Assert.IsFalse(_store.Contains(first), "The static registration is gone.");
			Assert.AreEqual(0, _store.StaticPointLightCount);
			Assert.AreEqual(1, _store.DynamicPointLightCount);
			Assert.AreEqual(9f, _store.GetPointLightTransforms(LightTransformMode.Dynamic)[0].Range, Tolerance);

			Edit(light, serialized => serialized.FindProperty("overrideStore").objectReferenceValue = _otherStore);
			Assert.AreEqual(0, _store.PointLightCount);
			Assert.AreEqual(1, _otherStore.DynamicPointLightCount);

			Edit(light, serialized =>
			{
				serialized.FindProperty("overrideStore").objectReferenceValue = _store;
				serialized.FindProperty("syncTransform").boolValue = false;
				serialized.FindProperty("data.Range").floatValue = 4f;
			});
			Assert.AreEqual(0, _otherStore.PointLightCount);
			Assert.AreEqual(1, _store.StaticPointLightCount);
			Assert.AreEqual(0, _store.DynamicPointLightCount);
			Assert.AreEqual(4f, _store.GetPointLightTransforms(LightTransformMode.Static)[0].Range, Tolerance);

			var box = CreateBox(_store);
			Edit(light, serialized =>
			{
				serialized.FindProperty("clipBoxes.box1").objectReferenceValue = box;
				serialized.FindProperty("clipBoxes.role1").intValue = (int)ClipBoxRole.Keep;
			});
			AssertBoxes(_store, HandleOf(light), ClipBoxReference.Keep(BoxHandleOf(box)));
		}

		/// <summary>
		/// A <see cref="LinkedFakeLight"/> edited in the Inspector: the intensity multiplier is pushed at once, Sync
		/// Transform switches pools, and while the linked <see cref="Light"/> is off an edit registers nothing and throws
		/// nothing (the fake light exists only while the Light is on); the edit shows once the Light is back. Guards the
		/// early return in <c>OnValidate</c> for unregistered components and a linked light registered while its Light
		/// is off.
		/// </summary>
		[Test]
		public void InspectorEdit_LinkedFakeLight_PushesTheMultiplier_AndStaysUnregisteredWhileTheLightIsOff()
		{
			var go = Track(new GameObject("Fuluma Test LinkedFakeLight"));
			go.SetActive(false);
			var unityLight = go.AddComponent<Light>();
			unityLight.type = LightType.Spot;
			unityLight.range = 7f;
			unityLight.intensity = 3f;
			unityLight.useColorTemperature = false;
			var linked = go.AddComponent<LinkedFakeLight>();
			linked.OverrideStore = _store;
			go.SetActive(true);

			Assert.AreEqual(1, _store.StaticSpotLightCount);
			Assert.AreEqual(3f, (float)_store.GetSpotLights(LightTransformMode.Static)[0].Intensity, Tolerance);

			Edit(linked, serialized => serialized.FindProperty("intensityMultiplier").floatValue = 2f);
			Assert.AreEqual(1, _store.SpotLightCount);
			Assert.AreEqual(6f, (float)_store.GetSpotLights(LightTransformMode.Static)[0].Intensity, Tolerance);

			Edit(linked, serialized => serialized.FindProperty("syncTransform").boolValue = true);
			Assert.AreEqual(0, _store.StaticSpotLightCount);
			Assert.AreEqual(1, _store.DynamicSpotLightCount);
			Assert.AreEqual(6f, (float)_store.GetSpotLights(LightTransformMode.Dynamic)[0].Intensity, Tolerance);

			// Light off: the poll removes the fake light, and Inspector edits don't bring it back.
			unityLight.enabled = false;
			LinkedFakeLightSystem.PollAll();
			Assert.AreEqual(0, _store.SpotLightCount);

			Edit(linked, serialized =>
			{
				serialized.FindProperty("intensityMultiplier").floatValue = 0.5f;
				serialized.FindProperty("syncTransform").boolValue = false;
			});
			Assert.AreEqual(0, _store.SpotLightCount, "No fake light while the Light is off.");
			Assert.IsFalse(linked.HasFakeLight);

			unityLight.enabled = true;
			LinkedFakeLightSystem.PollAll();
			Assert.AreEqual(1, _store.StaticSpotLightCount, "Back with the pool edited meanwhile.");
			Assert.AreEqual(1.5f, (float)_store.GetSpotLights(LightTransformMode.Static)[0].Intensity, Tolerance,
				"Back with the multiplier edited meanwhile.");
		}

		/// <summary>
		/// A <see cref="FakeLightClipBox"/> edited in the Inspector: a shape edit re-packs the box and brings a static box
		/// to its Transform, Sync Transform re-registers it once and the light using it follows to the new handle, and
		/// Override Store takes it away from that light (lights only use boxes of their own store) and gives it back.
		/// Guards a box edit that doesn't reach the store, and a light left with a reference to a box's old registration.
		/// </summary>
		[Test]
		public void InspectorEdit_FakeLightClipBox_PushesShapePoolAndStore_AndItsLightsFollow()
		{
			var box = CreateBox(_store);
			var light = CreateLight<FakeSpotLight>();
			light.ClipBoxes = new ClipBoxSlots(new ClipBoxSlot(box, ClipBoxRole.Keep));

			var first = BoxHandleOf(box);
			Assert.AreEqual(LightTransformMode.Static, first.Mode);
			AssertBoxes(_store, HandleOf(light), ClipBoxReference.Keep(first));
			Assert.IsFalse(Packed(_store, first).Contains(new float3(3f, 0f, 0f)));

			// Shape: the same registration, a larger box.
			Edit(box, serialized => serialized.FindProperty("shape.Size").vector3Value = new Vector3(8f, 2f, 2f));
			Assert.AreEqual(first, BoxHandleOf(box), "A shape edit keeps the registration.");
			Assert.AreEqual(1, _store.ClipBoxCount);
			Assert.IsTrue(Packed(_store, first).Contains(new float3(3f, 0f, 0f)));
			Assert.IsFalse(Packed(_store, first).Contains(new float3(5f, 0f, 0f)));

			// A static box is brought to its Transform by any Inspector edit.
			box.transform.position = new Vector3(100f, 0f, 0f);
			Edit(box, serialized => serialized.FindProperty("shape.Center").vector3Value = new Vector3(0f, 0.5f, 0f));
			Assert.IsTrue(Packed(_store, first).Contains(new float3(103f, 0.5f, 0f)));
			Assert.IsFalse(Packed(_store, first).Contains(new float3(3f, 0.5f, 0f)));

			// Sync Transform: a new registration, which the light follows.
			Edit(box, serialized => serialized.FindProperty("syncTransform").boolValue = true);
			var dynamic = BoxHandleOf(box);
			Assert.AreEqual(LightTransformMode.Dynamic, dynamic.Mode);
			Assert.IsFalse(_store.Contains(first), "The static registration is gone.");
			Assert.AreEqual(1, _store.ClipBoxCount);
			AssertBoxes(_store, HandleOf(light), ClipBoxReference.Keep(dynamic));
			Assert.IsTrue(Packed(_store, dynamic).Contains(new float3(103f, 0.5f, 0f)), "The shape comes along.");

			// Another store: the light loses the box; back: it has it again.
			Edit(box, serialized => serialized.FindProperty("overrideStore").objectReferenceValue = _otherStore);
			Assert.AreEqual(0, _store.ClipBoxCount);
			Assert.AreEqual(1, _otherStore.ClipBoxCount);
			AssertBoxes(_store, HandleOf(light));

			Edit(box, serialized => serialized.FindProperty("overrideStore").objectReferenceValue = _store);
			Assert.AreEqual(0, _otherStore.ClipBoxCount);
			Assert.AreEqual(1, _store.ClipBoxCount);
			AssertBoxes(_store, HandleOf(light), ClipBoxReference.Keep(BoxHandleOf(box)));
		}

		// ---------- Helpers ----------

		/// <summary>
		/// Writes serialized fields like the Inspector does and applies them (which runs <c>OnValidate</c>).
		/// </summary>
		private static void Edit(Object target, Action<SerializedObject> edit)
		{
			var serialized = new SerializedObject(target);
			edit(serialized);
			Assert.IsTrue(serialized.ApplyModifiedProperties(), "The edit should change the component.");
		}

		private static void AssertPosition(float3 expected, float3 actual)
			=> Assert.Less(math.distance(expected, actual), Tolerance, $"Expected {expected}, got {actual}.");

		private static LightHandle HandleOf(FakeLightComponent light)
		{
			Assert.IsTrue(light.TryGetRegistration(out _, out var handle), "The light should be registered.");
			return handle;
		}

		private static ClipBoxHandle BoxHandleOf(FakeLightClipBox box)
		{
			Assert.IsTrue(box.TryGetRegistration(out _, out var handle), "The box should be registered.");
			return handle;
		}

		private static PackedClipBoxData Packed(LightStore store, ClipBoxHandle handle) => store.GetClipBoxes()[handle.Slot.Index];

		private static void AssertBoxes(LightStore store, LightHandle light, params ClipBoxReference[] expected)
		{
			var read = new ClipBoxReference[LightStore.MaxClipBoxesPerLight];
			Assert.IsTrue(store.TryGetClipBoxes(light, read, out var count), "The light should be in the store.");
			Assert.AreEqual(expected.Length, count, "Number of boxes the light uses.");
			for (var i = 0; i < count; i++)
				Assert.AreEqual(expected[i], read[i], $"Box {i}.");
		}

		/// <summary>
		/// An enabled light component registered in <see cref="_store"/> (static: Sync Transform off).
		/// </summary>
		private T CreateLight<T>() where T : FakeLightComponent
		{
			var go = Track(new GameObject(typeof(T).Name));
			go.SetActive(false);
			var light = go.AddComponent<T>();
			light.OverrideStore = _store;
			go.SetActive(true);
			return light;
		}

		/// <summary>
		/// An enabled static unit box at the origin, registered in <paramref name="store"/>.
		/// </summary>
		private FakeLightClipBox CreateBox(LightStore store)
		{
			var go = Track(new GameObject("Box"));
			go.SetActive(false);
			var box = go.AddComponent<FakeLightClipBox>();
			box.OverrideStore = store;
			box.Shape = ClipBoxData.Default;
			go.SetActive(true);
			return box;
		}

		private T Track<T>(T obj) where T : Object
		{
			_created.Add(obj);
			return obj;
		}
	}
}

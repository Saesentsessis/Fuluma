using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Core.Lifecycle;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Components;
using ColorUtils = Saesentsessis.Fuluma.Utils.ColorUtils;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TestTools;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Edges of the light and clip box components the other component tests pass by: boxes that change store or are
	/// destroyed, slots set while disabled, the linked light's color temperature, a mode switch with every kind of
	/// component, copies, and the GameObject menu. No graphics device needed.
	/// </summary>
	public class ComponentEdgeTests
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

		// ---------- Boxes and their lights ----------

		/// <summary>
		/// Lights only use boxes of their own store. A box moved to another store (its Override Store set from code) must
		/// leave every light that used it, with a warning naming the mismatch, and come back to them (as a new
		/// registration) when it returns; the lights' other boxes stay in order throughout. For a spot and a point light
		/// sharing the box.
		/// <para>Guards a light keeping a reference to a box index of another store's array (clipped by an unrelated
		/// box), and a box that never comes back after a store round trip.</para>
		/// </summary>
		[Test]
		public void ClipBox_ChangingStore_IsDroppedAndRegainedByItsLights()
		{
			var moving = CreateBox(new Vector3(1f, 0f, 0f));
			var staying = CreateBox(new Vector3(2f, 0f, 0f));
			var spot = CreateLight<FakeSpotLight>(new ClipBoxSlot(staying, ClipBoxRole.Keep), new ClipBoxSlot(moving, ClipBoxRole.Subtract));
			var point = CreateLight<FakePointLight>(new ClipBoxSlot(moving, ClipBoxRole.Keep), new ClipBoxSlot(staying, ClipBoxRole.Subtract));

			AssertBoxes(spot, Reference(staying, ClipBoxRole.Keep), Reference(moving, ClipBoxRole.Subtract));
			AssertBoxes(point, Reference(moving, ClipBoxRole.Keep), Reference(staying, ClipBoxRole.Subtract));

			// One warning per light that still names the box.
			LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("another light store"));
			LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("another light store"));
			moving.OverrideStore = _otherStore;

			Assert.AreEqual(1, _store.ClipBoxCount);
			Assert.AreEqual(1, _otherStore.ClipBoxCount);
			AssertBoxes(spot, Reference(staying, ClipBoxRole.Keep));
			AssertBoxes(point, Reference(staying, ClipBoxRole.Subtract));

			moving.OverrideStore = _store;
			Assert.AreEqual(2, _store.ClipBoxCount);
			Assert.AreEqual(0, _otherStore.ClipBoxCount);
			AssertBoxes(spot, Reference(staying, ClipBoxRole.Keep), Reference(moving, ClipBoxRole.Subtract));
			AssertBoxes(point, Reference(moving, ClipBoxRole.Keep), Reference(staying, ClipBoxRole.Subtract));
		}

		/// <summary>
		/// A box's GameObject destroyed while lights name it in their slots: the lights must lose the box at once, keep
		/// their other boxes, and keep working (disable and enable, new slots, a pool switch) with the destroyed box
		/// still sitting in a slot, without errors or exceptions.
		/// <para>Guards a <c>MissingReferenceException</c> from a light whenever a box it used is deleted from the
		/// scene (every later registration walks the slots), and a light left clipped by a box that no longer
		/// exists.</para>
		/// </summary>
		[Test]
		public void DestroyedBox_LeavesItsLightsWithoutErrors()
		{
			var doomed = CreateBox(new Vector3(1f, 0f, 0f));
			var staying = CreateBox(new Vector3(2f, 0f, 0f), syncTransform: true);
			var spot = CreateLight<FakeSpotLight>(new ClipBoxSlot(doomed, ClipBoxRole.Keep), new ClipBoxSlot(staying, ClipBoxRole.Subtract));
			var point = CreateLight<FakePointLight>(new ClipBoxSlot(staying, ClipBoxRole.Keep), new ClipBoxSlot(doomed, ClipBoxRole.Subtract));

			Object.DestroyImmediate(doomed.gameObject);

			Assert.AreEqual(1, _store.ClipBoxCount);
			AssertBoxes(spot, Reference(staying, ClipBoxRole.Subtract));
			AssertBoxes(point, Reference(staying, ClipBoxRole.Keep));
			Assert.IsTrue(spot.ClipBoxes[0].Box == null, "The slot now holds a destroyed box.");
			Assert.AreEqual(1, spot.ClipBoxes.UsedCount, "A destroyed box doesn't count as used.");

			// Everything that walks the slots again.
			spot.enabled = false;
			spot.enabled = true;
			AssertBoxes(spot, Reference(staying, ClipBoxRole.Subtract));

			point.SyncTransform = true;
			AssertBoxes(point, Reference(staying, ClipBoxRole.Keep));

			staying.enabled = false;
			AssertBoxes(spot);
			staying.enabled = true;
			AssertBoxes(spot, Reference(staying, ClipBoxRole.Subtract));

			var another = CreateBox(new Vector3(3f, 0f, 0f));
			var slots = spot.ClipBoxes;
			slots[2] = new ClipBoxSlot(another, ClipBoxRole.Keep);
			spot.ClipBoxes = slots;
			AssertBoxes(spot, Reference(staying, ClipBoxRole.Subtract), Reference(another, ClipBoxRole.Keep));

			FulumaLifecycle.OnLeavingMode();
			FulumaLifecycle.OnEnteredMode();
			AssertBoxes(spot, Reference(staying, ClipBoxRole.Subtract), Reference(another, ClipBoxRole.Keep));

			LogAssert.NoUnexpectedReceived();
		}

		/// <summary>
		/// Slots set on a disabled light are kept and applied when the light is enabled. Once a light's slots are replaced,
		/// the boxes it no longer names must stop reaching it: an old box being disabled, enabled or re-registered must not
		/// change the light's references (it would bring a dropped box back, or re-apply for nothing).
		/// <para>Guards a light that keeps listening to boxes it dropped (a leaked event subscription): stale boxes
		/// reappearing on the light, and destroyed lights kept alive by boxes.</para>
		/// </summary>
		[Test]
		public void ClipBoxesSetter_WhileDisabled_AppliesOnEnable_AndOldBoxesStopNotifying()
		{
			var first = CreateBox(new Vector3(1f, 0f, 0f));
			var second = CreateBox(new Vector3(2f, 0f, 0f));

			var light = CreateLight<FakePointLight>();
			light.enabled = false;
			Assert.AreEqual(0, _store.PointLightCount);

			light.ClipBoxes = new ClipBoxSlots(new ClipBoxSlot(first, ClipBoxRole.Keep));
			Assert.AreEqual(new ClipBoxSlot(first, ClipBoxRole.Keep), light.ClipBoxes[0], "The slots are kept while disabled.");
			Assert.AreEqual(0, _store.PointLightCount, "Setting slots doesn't register a disabled light.");

			light.enabled = true;
			AssertBoxes(light, Reference(first, ClipBoxRole.Keep));

			// Replaced: only the second box from now on.
			light.ClipBoxes = new ClipBoxSlots(new ClipBoxSlot(second, ClipBoxRole.Subtract));
			AssertBoxes(light, Reference(second, ClipBoxRole.Subtract));

			var handle = HandleOf(light);
			_store.ConsumePointLightClipBoxDirtyRange(LightTransformMode.Static);

			// The dropped box goes through everything that notifies its lights.
			first.enabled = false;
			first.enabled = true;
			first.SyncTransform = true;
			first.Shape = new ClipBoxData { Size = new Vector3(3f, 3f, 3f) };

			AssertBoxes(light, Reference(second, ClipBoxRole.Subtract));
			Assert.AreEqual(handle, HandleOf(light), "The light wasn't re-registered.");
			Assert.IsTrue(_store.ConsumePointLightClipBoxDirtyRange(LightTransformMode.Static).IsEmpty,
				"A box the light no longer names made it write its references again.");

			// The same slots set again change nothing either.
			light.ClipBoxes = new ClipBoxSlots(new ClipBoxSlot(second, ClipBoxRole.Subtract));
			Assert.IsTrue(_store.ConsumePointLightClipBoxDirtyRange(LightTransformMode.Static).IsEmpty, "Equal slots are not applied again.");

			// Only the role changed: applied.
			light.ClipBoxes = new ClipBoxSlots(new ClipBoxSlot(second, ClipBoxRole.Keep));
			AssertBoxes(light, Reference(second, ClipBoxRole.Keep));
		}

		// ---------- Linked lights ----------

		/// <summary>
		/// A <see cref="LinkedFakeLight"/> takes its color from the Unity Light. When the project uses color temperature
		/// (<c>GraphicsSettings.lightsUseColorTemperature</c>) and the Light does too, the filter color is multiplied by
		/// the temperature's color in linear space, as Unity lights surfaces; with either switch off the plain filter
		/// color is used. A warm temperature must tint a white light toward red, and changing the temperature must be
		/// pushed by the next poll. For spot and point lights.
		/// <para>Guards fake beams that don't match the color of the light they belong to (a warm lamp with a white
		/// beam), and a temperature change that never reaches the fake light.</para>
		/// </summary>
		[Test]
		public void LinkedFakeLight_ColorTemperature_TintsOnlyWhenProjectAndLightUseIt([Values(LightType.Spot, LightType.Point)] LightType type)
		{
			var previous = GraphicsSettings.lightsUseColorTemperature;
			try
			{
				var go = Track(new GameObject("Linked"));
				go.SetActive(false);
				var unityLight = go.AddComponent<Light>();
				unityLight.type = type;
				unityLight.color = new Color(1f, 1f, 1f);
				unityLight.intensity = 2f;
				unityLight.colorTemperature = 2000f;
				unityLight.useColorTemperature = true;
				var linked = go.AddComponent<LinkedFakeLight>();
				linked.OverrideStore = _store;

				GraphicsSettings.lightsUseColorTemperature = true;
				go.SetActive(true);

				Color32 Tinted(float kelvin)
				{
					var color = (Color.white.linear * Mathf.CorrelatedColorTemperatureToRGB(kelvin)).gamma;
					color.a = 1f;
					return color;
				}

				uint Stored() => type == LightType.Point
					? _store.GetPointLights(LightTransformMode.Static)[0].PackedColor
					: _store.GetSpotLights(LightTransformMode.Static)[0].PackedColor;

				var warm = Tinted(2000f);
				Assert.Greater(warm.r, warm.b + 50, "2000 K is a warm color: the expectation itself should be tinted.");
				Assert.AreEqual(ColorUtils.ToPackedRGBA(warm), Stored(), "Project and Light use color temperature: tinted.");

				// A change of temperature is a change of color for the poll.
				unityLight.colorTemperature = 10000f;
				LinkedFakeLightSystem.PollAll();
				var cold = Tinted(10000f);
				Assert.Greater(cold.b, cold.r, "10000 K is a cold color.");
				Assert.AreEqual(ColorUtils.ToPackedRGBA(cold), Stored(), "The new temperature after a poll.");

				// The Light doesn't use it: the plain filter color.
				var white = ColorUtils.ToPackedRGBA(new Color32(255, 255, 255, 255));
				unityLight.useColorTemperature = false;
				LinkedFakeLightSystem.PollAll();
				Assert.AreEqual(white, Stored(), "The Light doesn't use color temperature.");

				// The project doesn't use it.
				unityLight.useColorTemperature = true;
				LinkedFakeLightSystem.PollAll();
				Assert.AreEqual(ColorUtils.ToPackedRGBA(cold), Stored());
				GraphicsSettings.lightsUseColorTemperature = false;
				LinkedFakeLightSystem.PollAll();
				Assert.AreEqual(white, Stored(), "The project doesn't use color temperature.");
			}
			finally
			{
				GraphicsSettings.lightsUseColorTemperature = previous;
			}
		}

		/// <summary>
		/// The intensity multiplier scales the Light's intensity and can't make it negative: a negative or NaN value
		/// becomes 0 (the fake light emits nothing), and the new value is pushed at once, without waiting for a poll.
		/// <para>Guards a negative or NaN intensity reaching the store (negative glow subtracts from the picture).</para>
		/// </summary>
		[Test]
		public void LinkedFakeLight_IntensityMultiplier_ClampsNegativeAndNaN_AndPushesAtOnce()
		{
			var go = Track(new GameObject("Linked"));
			go.SetActive(false);
			var unityLight = go.AddComponent<Light>();
			unityLight.type = LightType.Spot;
			unityLight.intensity = 3f;
			var linked = go.AddComponent<LinkedFakeLight>();
			linked.OverrideStore = _store;
			go.SetActive(true);

			float Stored() => (float)_store.GetSpotLights(LightTransformMode.Static)[0].Intensity;

			linked.IntensityMultiplier = 2f;
			Assert.AreEqual(6f, Stored(), Tolerance, "Pushed without a poll.");

			linked.IntensityMultiplier = -4f;
			Assert.AreEqual(0f, linked.IntensityMultiplier);
			Assert.AreEqual(0f, Stored());

			linked.IntensityMultiplier = float.NaN;
			Assert.AreEqual(0f, linked.IntensityMultiplier);
			Assert.AreEqual(0f, Stored());

			linked.IntensityMultiplier = 0.5f;
			Assert.AreEqual(1.5f, Stored(), Tolerance);
		}

		/// <summary>
		/// The linked lights' poll list across sessions: a linked light destroyed without its <c>OnDisable</c> having
		/// removed it (what a play-mode switch without domain reload can leave behind) must be pruned by
		/// <c>ResetForNewSession</c> and by the poll itself, without exceptions, and the remaining lights must still be
		/// polled.
		/// <para>Guards a <c>MissingReferenceException</c> every frame from a stale entry, which would also stop the
		/// lights after it in the list from being polled.</para>
		/// </summary>
		[Test]
		public void LinkedFakeLightSystem_PrunesDestroyedLights_AndKeepsPollingTheRest()
		{
			LinkedFakeLight Create(float range)
			{
				var go = Track(new GameObject("Linked"));
				go.SetActive(false);
				var unityLight = go.AddComponent<Light>();
				unityLight.type = LightType.Spot;
				unityLight.range = range;
				var linked = go.AddComponent<LinkedFakeLight>();
				linked.OverrideStore = _store;
				go.SetActive(true);
				return linked;
			}

			var before = LinkedFakeLightSystem.Count;
			var first = Create(3f);
			var second = Create(4f);
			var third = Create(5f);
			Assert.AreEqual(before + 3, LinkedFakeLightSystem.Count);

			// Destroyed the normal way: OnDisable takes it off the list.
			Object.DestroyImmediate(first.gameObject);
			Assert.AreEqual(before + 2, LinkedFakeLightSystem.Count);

			// A stale entry: the same object added again after its OnDisable would be the leftover of a switch. The list
			// only holds live objects here, so make one by re-adding a light and destroying it while disabled.
			second.enabled = false;
			LinkedFakeLightSystem.Add(second);
			Assert.AreEqual(before + 2, LinkedFakeLightSystem.Count);
			Object.DestroyImmediate(second.gameObject);
			Assert.AreEqual(before + 2, LinkedFakeLightSystem.Count, "The destroyed light is still listed.");

			// The poll skips and prunes it, and still reaches the third light.
			third.Light.range = 9f;
			LinkedFakeLightSystem.PollAll();
			Assert.AreEqual(before + 1, LinkedFakeLightSystem.Count, "The poll prunes destroyed lights.");
			Assert.AreEqual(9f, _store.GetSpotLights(LightTransformMode.Static)[0].Range, Tolerance, "The live light was polled.");

			// The same through the session reset.
			var fourth = Create(6f);
			fourth.enabled = false;
			LinkedFakeLightSystem.Add(fourth);
			Object.DestroyImmediate(fourth.gameObject);
			LinkedFakeLightSystem.ResetForNewSession();
			Assert.AreEqual(before + 1, LinkedFakeLightSystem.Count, "The reset prunes destroyed lights.");

			LogAssert.NoUnexpectedReceived();
		}

		// ---------- Lifecycle ----------

		/// <summary>
		/// A mode switch releases every store and then asks every enabled component to register again, in whatever order
		/// they sit in the client list. With a point light, a linked point light, a linked spot light and boxes enabled
		/// before and after the lights that use them, everything must be back afterwards: each light in its pool with its
		/// current data, each box, and each light's boxes; disabled components stay out.
		/// <para>Guards point lights, linked lights or their boxes missing after entering or leaving play mode (the
		/// existing lifecycle tests use spot light components and one box).</para>
		/// </summary>
		[Test]
		public void Lifecycle_RestoresPointLinkedLightsAndBoxes_InAnyClientOrder()
		{
			// Enable order: a box, lights, another box (so some lights restore before their box and some after).
			var early = CreateBox(new Vector3(1f, 0f, 0f));
			var late = CreateBox(new Vector3(2f, 0f, 0f), syncTransform: true, active: false);

			var point = CreateLight<FakePointLight>(new ClipBoxSlot(early, ClipBoxRole.Keep), new ClipBoxSlot(late, ClipBoxRole.Subtract));
			point.Data = new PointLightData { Color = new Color32(255, 255, 255, 255), Intensity = 2f, Range = 7f };

			var dynamicPoint = CreateLight<FakePointLight>(new ClipBoxSlot(late, ClipBoxRole.Keep));
			dynamicPoint.SyncTransform = true;

			var linkedPoint = CreateLinked(LightType.Point, range: 5f, new ClipBoxSlot(late, ClipBoxRole.Keep), new ClipBoxSlot(early, ClipBoxRole.Subtract));
			var linkedSpot = CreateLinked(LightType.Spot, range: 6f, new ClipBoxSlot(early, ClipBoxRole.Keep));
			var disabled = CreateLight<FakePointLight>();
			disabled.enabled = false;

			late.gameObject.SetActive(true);

			void AssertEverythingIsThere(string when)
			{
				Assert.AreEqual(2, _store.StaticPointLightCount, $"{when}: static point lights (component and linked).");
				Assert.AreEqual(1, _store.DynamicPointLightCount, $"{when}: dynamic point lights.");
				Assert.AreEqual(1, _store.StaticSpotLightCount, $"{when}: the linked spot light.");
				Assert.AreEqual(2, _store.ClipBoxCount, $"{when}: boxes.");

				AssertBoxes(point, Reference(early, ClipBoxRole.Keep), Reference(late, ClipBoxRole.Subtract));
				AssertBoxes(dynamicPoint, Reference(late, ClipBoxRole.Keep));
				AssertBoxes(linkedPoint, Reference(late, ClipBoxRole.Keep), Reference(early, ClipBoxRole.Subtract));
				AssertBoxes(linkedSpot, Reference(early, ClipBoxRole.Keep));
				Assert.IsFalse(disabled.TryGetRegistration(out _, out _), $"{when}: a disabled light stays out.");

				// Current data: the point component's range 7, the linked point light's 5.
				var ranges = new List<float>();
				foreach (var transform in _store.GetPointLightTransforms(LightTransformMode.Static))
					ranges.Add(transform.Range);
				CollectionAssert.AreEquivalent(new[] { 7f, 5f }, ranges, $"{when}: the static point lights' ranges.");
				Assert.AreEqual(6f, _store.GetSpotLights(LightTransformMode.Static)[0].Range, Tolerance, $"{when}: the linked spot light's range.");
			}

			AssertEverythingIsThere("Before the switch");
			var oldHandle = HandleOf(point);

			FulumaLifecycle.OnLeavingMode();
			Assert.IsFalse(_store.IsAllocated, "Leaving a mode releases the store.");
			Assert.IsFalse(point.TryGetRegistration(out _, out _));

			FulumaLifecycle.OnEnteredMode();
			AssertEverythingIsThere("After the switch");
			Assert.AreNotEqual(oldHandle, HandleOf(point), "A new registration.");
			Assert.IsFalse(_store.Contains(oldHandle));

			// Still working: a linked light follows its Light, a box removal reaches the lights.
			linkedPoint.Light.range = 8f;
			LinkedFakeLightSystem.PollAll();
			early.enabled = false;
			AssertBoxes(linkedPoint, Reference(late, ClipBoxRole.Keep));
			AssertBoxes(linkedSpot);
		}

		/// <summary>
		/// The lifecycle's client list holds every enabled light and box component exactly once: enabling adds, disabling
		/// and destroying remove, and repeated enable/disable cycles leave no duplicates behind.
		/// <para>Guards components restored twice after a mode switch (a duplicate registration each), and destroyed
		/// components kept in the list forever.</para>
		/// </summary>
		[Test]
		public void FulumaLifecycle_ClientCount_FollowsEnableDisableAndDestroy()
		{
			var before = FulumaLifecycle.ClientCount;

			var spot = CreateLight<FakeSpotLight>();
			var point = CreateLight<FakePointLight>();
			var box = CreateBox(Vector3.zero);
			var linked = CreateLinked(LightType.Spot, 3f);
			Assert.AreEqual(before + 4, FulumaLifecycle.ClientCount);

			for (var i = 0; i < 3; i++)
			{
				spot.enabled = false;
				box.enabled = false;
				Assert.AreEqual(before + 2, FulumaLifecycle.ClientCount);
				spot.enabled = true;
				box.enabled = true;
				Assert.AreEqual(before + 4, FulumaLifecycle.ClientCount);
			}

			point.gameObject.SetActive(false);
			Assert.AreEqual(before + 3, FulumaLifecycle.ClientCount, "A deactivated GameObject's component is no client.");

			Object.DestroyImmediate(linked.gameObject);
			Object.DestroyImmediate(spot.gameObject);
			Assert.AreEqual(before + 1, FulumaLifecycle.ClientCount);

			// A switch with what is left: one box, nothing else from this test.
			FulumaLifecycle.OnLeavingMode();
			FulumaLifecycle.OnEnteredMode();
			Assert.AreEqual(1, _store.ClipBoxCount);
			Assert.AreEqual(0, _store.SpotLightCount + _store.PointLightCount);
		}

		/// <summary>
		/// A copy of a registered light (<c>Object.Instantiate</c>, a duplicated GameObject) is its own light: it
		/// registers its own handle with the same data and boxes, and each of the two can change or disappear without the
		/// other noticing.
		/// <para>Guards a copy sharing its original's registration (the handle isn't serialized, but a copied private
		/// field would make two components fight over one light).</para>
		/// </summary>
		[Test]
		public void InstantiatedCopy_RegistersItsOwnLight([Values(false, true)] bool pointLight)
		{
			var box = CreateBox(Vector3.zero);
			FakeLightComponent original = pointLight
				? CreateLight<FakePointLight>(new ClipBoxSlot(box, ClipBoxRole.Keep))
				: CreateLight<FakeSpotLight>(new ClipBoxSlot(box, ClipBoxRole.Keep));

			var copy = Track(Object.Instantiate(original.gameObject)).GetComponent<FakeLightComponent>();

			int Count() => pointLight ? _store.PointLightCount : _store.SpotLightCount;
			Assert.AreEqual(2, Count());
			Assert.AreNotEqual(HandleOf(original), HandleOf(copy));
			AssertBoxes(copy, Reference(box, ClipBoxRole.Keep));
			AssertBoxes(original, Reference(box, ClipBoxRole.Keep));

			copy.ClipBoxes = ClipBoxSlots.None;
			AssertBoxes(original, Reference(box, ClipBoxRole.Keep));
			AssertBoxes(copy);

			var originalHandle = HandleOf(original);
			Object.DestroyImmediate(copy.gameObject);
			Assert.AreEqual(1, Count());
			Assert.AreEqual(originalHandle, HandleOf(original), "The original keeps its registration.");
		}

		// ---------- Menu ----------

		/// <summary>
		/// The GameObject > Light > Volumetric menu: each item creates a selected GameObject with the right components,
		/// and the linked items a Unity Light of the right type whose fake light is of that type too (the Light's type is
		/// set after the components are added, so the fake light may start as another type and must follow).
		/// <para>Guards a menu item that creates the wrong component, and "Fake Spot Light (Linked)" ending up with a
		/// fake point light.</para>
		/// </summary>
		[TestCase("Fake Spot Light", typeof(FakeSpotLight), false, LightType.Spot)]
		[TestCase("Fake Point Light", typeof(FakePointLight), false, LightType.Point)]
		[TestCase("Fake Light Clip Box", typeof(FakeLightClipBox), false, LightType.Spot)]
		[TestCase("Fake Spot Light (Linked)", typeof(LinkedFakeLight), true, LightType.Spot)]
		[TestCase("Fake Point Light (Linked)", typeof(LinkedFakeLight), true, LightType.Point)]
		public void MenuItems_CreateRegisteredObjectsOfTheRightType(string item, System.Type component, bool linked, LightType lightType)
		{
			var previousSelection = Selection.activeGameObject;
			GameObject created = null;

			try
			{
				Assert.IsTrue(EditorApplication.ExecuteMenuItem("GameObject/Light/Volumetric/" + item), $"The menu item '{item}' exists.");
				created = Selection.activeGameObject;
				Assert.IsNotNull(created, "The new object is selected.");
				Assert.AreNotSame(previousSelection, created);
				Assert.AreEqual(item, created.name);
				Assert.IsNotNull(created.GetComponent(component), $"'{item}' has a {component.Name}.");

				if (linked == false)
				{
					Assert.IsNull(created.GetComponent<Light>(), "Only the linked items add a Unity Light.");
					if (created.TryGetComponent<FakeLightComponent>(out var light))
					{
						Assert.IsTrue(light.TryGetRegistration(out _, out var handle), "The new light is registered.");
						Assert.AreEqual(lightType == LightType.Point ? FakeLightType.Point : FakeLightType.Spot, handle.Type);
					}
					else
					{
						Assert.IsTrue(created.GetComponent<FakeLightClipBox>().TryGetRegistration(out _, out _), "The new box is registered.");
					}

					return;
				}

				Assert.AreEqual(lightType, created.GetComponent<Light>().type);

				// The next poll at the latest brings the fake light to the Light's type.
				LinkedFakeLightSystem.PollAll();
				var linkedLight = created.GetComponent<LinkedFakeLight>();
				Assert.IsTrue(linkedLight.TryGetRegistration(out _, out var linkedHandle), "The linked light has a fake light.");
				Assert.AreEqual(lightType == LightType.Point ? FakeLightType.Point : FakeLightType.Spot, linkedHandle.Type);
			}
			finally
			{
				if (created != null && created != previousSelection)
					Object.DestroyImmediate(created);

				Selection.activeGameObject = previousSelection;
			}
		}

		/// <summary>
		/// A component's four clip box slots may name the same box more than once (the Inspector marks the later slot as
		/// a duplicate). The light then uses that box once, with the role of the first slot that names it, and its other
		/// boxes keep their order: no refusal, no warning, for spot and point lights, whether the repeat has the same or
		/// the opposite role.
		/// <para>Guards a component whose whole box list is refused because of one repeated slot (the store refuses
		/// such a list from code), which would leave the light unclipped.</para>
		/// </summary>
		[Test]
		public void ClipBoxSlots_NamingABoxTwice_UseItOnceWithTheFirstSlotsRole()
		{
			var a = CreateBox(new Vector3(1f, 0f, 0f));
			var b = CreateBox(new Vector3(2f, 0f, 0f));

			var spot = CreateLight<FakeSpotLight>(new ClipBoxSlot(a, ClipBoxRole.Keep), new ClipBoxSlot(b, ClipBoxRole.Subtract),
				new ClipBoxSlot(a, ClipBoxRole.Subtract), new ClipBoxSlot(b, ClipBoxRole.Subtract));
			AssertBoxes(spot, Reference(a, ClipBoxRole.Keep), Reference(b, ClipBoxRole.Subtract));

			var point = CreateLight<FakePointLight>(new ClipBoxSlot(b, ClipBoxRole.Subtract), new ClipBoxSlot(b, ClipBoxRole.Keep),
				new ClipBoxSlot(a, ClipBoxRole.Keep));
			AssertBoxes(point, Reference(b, ClipBoxRole.Subtract), Reference(a, ClipBoxRole.Keep));

			// Set again from code, the repeat first this time: its first slot's role wins.
			spot.ClipBoxes = new ClipBoxSlots(new ClipBoxSlot(a, ClipBoxRole.Subtract), new ClipBoxSlot(a, ClipBoxRole.Keep));
			AssertBoxes(spot, Reference(a, ClipBoxRole.Subtract));

			// The same through the store's overload.
			Assert.IsTrue(_store.SetClipBoxes(HandleOf(point),
				new ClipBoxSlots(new ClipBoxSlot(a, ClipBoxRole.Keep), new ClipBoxSlot(b, ClipBoxRole.Keep), new ClipBoxSlot(a, ClipBoxRole.Keep))));
			AssertBoxes(point, Reference(a, ClipBoxRole.Keep), Reference(b, ClipBoxRole.Keep));
			LogAssert.NoUnexpectedReceived();
		}

		// ---------- Helpers ----------

		private static ClipBoxReference Reference(FakeLightClipBox box, ClipBoxRole role)
		{
			Assert.IsTrue(box.TryGetRegistration(out _, out var handle), $"'{box.name}' should be registered.");
			return new ClipBoxReference(handle, role);
		}

		private static LightHandle HandleOf(FakeLightComponent light)
		{
			Assert.IsTrue(light.TryGetRegistration(out _, out var handle), $"'{light.name}' should be registered.");
			return handle;
		}

		private void AssertBoxes(FakeLightComponent light, params ClipBoxReference[] expected)
		{
			var read = new ClipBoxReference[LightStore.MaxClipBoxesPerLight];
			Assert.IsTrue(_store.TryGetClipBoxes(HandleOf(light), read, out var count), "The light should be in the store.");
			Assert.AreEqual(expected.Length, count, $"Number of boxes '{light.name}' uses.");
			for (var i = 0; i < count; i++)
				Assert.AreEqual(expected[i], read[i], $"Box {i} of '{light.name}'.");
		}

		private FakeLightClipBox CreateBox(Vector3 position, bool syncTransform = false, bool active = true)
		{
			var go = Track(new GameObject("Box"));
			go.SetActive(false);
			go.transform.position = position;
			var box = go.AddComponent<FakeLightClipBox>();
			box.OverrideStore = _store;
			box.SyncTransform = syncTransform;
			box.Shape = ClipBoxData.Default;
			go.SetActive(active);
			return box;
		}

		private T CreateLight<T>(params ClipBoxSlot[] boxes) where T : FakeLightComponent
		{
			var go = Track(new GameObject(typeof(T).Name));
			go.SetActive(false);
			var light = go.AddComponent<T>();
			light.OverrideStore = _store;

			var slots = ClipBoxSlots.None;
			for (var i = 0; i < boxes.Length; i++)
				slots[i] = boxes[i];

			light.ClipBoxes = slots;
			go.SetActive(true);
			return light;
		}

		private LinkedFakeLight CreateLinked(LightType type, float range, params ClipBoxSlot[] boxes)
		{
			var go = Track(new GameObject("Linked " + type));
			go.SetActive(false);
			var unityLight = go.AddComponent<Light>();
			unityLight.type = type;
			unityLight.range = range;
			unityLight.useColorTemperature = false;
			var linked = go.AddComponent<LinkedFakeLight>();
			linked.OverrideStore = _store;

			var slots = ClipBoxSlots.None;
			for (var i = 0; i < boxes.Length; i++)
				slots[i] = boxes[i];

			linked.ClipBoxes = slots;
			go.SetActive(true);
			return linked;
		}

		private T Track<T>(T obj) where T : Object
		{
			_created.Add(obj);
			return obj;
		}
	}
}

using System.Collections.Generic;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Components;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// The store's profile table (<see cref="LightStore.SetProfile"/>): one slot per profile, counted per light type,
	/// released when the lights go (removed or cleared) and freed only at the next upload; the components' profiles.
	/// </summary>
	public class LightProfileStoreTests
	{
		private readonly List<Object> _created = new();
		private LightStore _store;

		[SetUp]
		public void SetUp() => _store = Track(ScriptableObject.CreateInstance<LightStore>());

		[TearDown]
		public void TearDown()
		{
			for (var i = _created.Count - 1; i >= 0; i--)
			{
				if (_created[i] != null)
					Object.DestroyImmediate(_created[i]);
			}

			_created.Clear();
		}

		[Test]
		public void SetProfile_TryGetProfile_SpotAndPoint()
		{
			var profile = NewProfile();
			var spot = AddSpot();
			var point = AddPoint();

			Assert.IsTrue(_store.TryGetProfile(spot, out var none));
			Assert.IsNull(none, "No profile until one is set.");

			Assert.IsTrue(_store.SetProfile(spot, profile));
			Assert.IsTrue(_store.SetProfile(point, profile));
			Assert.IsTrue(_store.TryGetProfile(spot, out var spotProfile));
			Assert.IsTrue(_store.TryGetProfile(point, out var pointProfile));
			Assert.AreSame(profile, spotProfile);
			Assert.AreSame(profile, pointProfile);

			var slot = _store.ProfileSlotOf(profile);
			Assert.Greater(slot, 0);
			Assert.AreEqual(slot, _store.GetSpotLights(LightTransformMode.Static)[0].Profile, "The slot is in the packed data.");
			Assert.AreEqual(slot, _store.GetPointLights(LightTransformMode.Static)[0].Profile);

			Assert.IsTrue(_store.SetProfile(spot, null));
			Assert.IsTrue(_store.TryGetProfile(spot, out var cleared));
			Assert.IsNull(cleared);
			Assert.AreEqual(0, _store.GetSpotLights(LightTransformMode.Static)[0].Profile);
		}

		[Test]
		public void SetProfile_OneSlotPerProfile_CountedPerLightType()
		{
			var profile = NewProfile();
			var other = NewProfile();
			var spots = new[] { AddSpot(), AddSpot(dynamic: true) };
			var point = AddPoint();
			foreach (var spot in spots)
				Assert.IsTrue(_store.SetProfile(spot, profile));

			Assert.IsTrue(_store.SetProfile(point, profile));
			var slot = _store.ProfileSlotOf(profile);
			Assert.AreEqual(1, _store.ProfileCount, "One slot for one profile, whatever the light types.");
			Assert.AreEqual(2, _store.SpotLightProfileUsers(slot), "Both spot pools.");
			Assert.AreEqual(1, _store.PointLightProfileUsers(slot));
			Assert.IsTrue(_store.HasSpotLightProfiles);
			Assert.IsTrue(_store.HasPointLightProfiles);

			Assert.IsTrue(_store.SetProfile(point, other));
			Assert.AreEqual(0, _store.PointLightProfileUsers(slot), "Moved to the other profile's slot.");
			Assert.AreEqual(1, _store.PointLightProfileUsers(_store.ProfileSlotOf(other)));
			Assert.AreEqual(2, _store.ProfileCount);
		}

		[Test]
		public void SetProfile_DeadHandle_ReturnsFalse_AndBumpsTheGeneration()
		{
			var profile = NewProfile();
			var light = AddSpot();
			var generation = _store.Generation;
			Assert.IsTrue(_store.SetProfile(light, profile));
			Assert.AreNotEqual(generation, _store.Generation, "Culling reuse sees the change.");

			Assert.IsTrue(_store.Remove(light));
			Assert.IsFalse(_store.SetProfile(light, profile));
			Assert.IsFalse(_store.TryGetProfile(light, out _));
			Assert.IsFalse(_store.SetProfile(LightHandle.Null, profile));
		}

		[Test]
		public void SetSpotLight_KeepsTheProfile()
		{
			var profile = NewProfile();
			var light = AddSpot();
			Assert.IsTrue(_store.SetProfile(light, profile));

			var data = SpotLightData.Default;
			data.Range = 9f;
			Assert.IsTrue(_store.SetSpotLight(light, data));
			Assert.IsTrue(_store.TryGetProfile(light, out var kept));
			Assert.AreSame(profile, kept);
		}

		[Test]
		public void DestroyedProfile_ReadsAsNone()
		{
			var profile = NewProfile();
			var light = AddPoint();
			Assert.IsTrue(_store.SetProfile(light, profile));
			Object.DestroyImmediate(profile);

			Assert.IsTrue(_store.TryGetProfile(light, out var read));
			Assert.IsNull(read);
			Assert.IsNull(_store.ProfileOfSlot(_store.GetPointLights(LightTransformMode.Static)[0].Profile));

			// Setting a destroyed profile is setting none.
			var other = AddSpot();
			Assert.IsTrue(_store.SetProfile(other, profile));
			Assert.AreEqual(0, _store.GetSpotLights(LightTransformMode.Static)[0].Profile);
		}

		[Test]
		public void RemovedLights_ReleaseTheSlot_AtTheNextUploadOnly()
		{
			var first = NewProfile();
			var second = NewProfile();
			var third = NewProfile();
			var light = AddSpot();
			Assert.IsTrue(_store.SetProfile(light, first));
			var firstSlot = _store.ProfileSlotOf(first);

			Assert.IsTrue(_store.Remove(light));
			Assert.AreEqual(0, _store.SpotLightProfileUsers(firstSlot));
			Assert.AreEqual(firstSlot, _store.ProfileSlotOf(first), "Kept until the next upload.");

			// Within the frame a new profile takes another slot: the freed one could still be named by the frame's GPU copy.
			var other = AddSpot();
			Assert.IsTrue(_store.SetProfile(other, second));
			Assert.AreNotEqual(firstSlot, _store.ProfileSlotOf(second));

			NextUpload();
			Assert.AreEqual(0, _store.ProfileSlotOf(first), "Freed at the upload.");
			Assert.AreEqual(1, _store.ProfileCount);

			var another = AddPoint();
			Assert.IsTrue(_store.SetProfile(another, third));
			Assert.AreEqual(firstSlot, _store.ProfileSlotOf(third), "Reused after the upload.");
		}

		[Test]
		public void ProfileSetAgainBeforeTheUpload_KeepsItsSlot()
		{
			var profile = NewProfile();
			var light = AddSpot();
			Assert.IsTrue(_store.SetProfile(light, profile));
			var slot = _store.ProfileSlotOf(profile);

			Assert.IsTrue(_store.SetProfile(light, null));
			Assert.IsTrue(_store.SetProfile(AddPoint(), profile));
			NextUpload();
			Assert.AreEqual(slot, _store.ProfileSlotOf(profile), "Still used at the upload: kept.");
		}

		[Test]
		public void Clears_ReleaseTheirLightsSlots_AtTheNextUpload()
		{
			var spotProfile = NewProfile();
			var pointProfile = NewProfile();
			Assert.IsTrue(_store.SetProfile(AddSpot(), spotProfile));
			Assert.IsTrue(_store.SetProfile(AddPoint(), pointProfile));

			_store.ClearSpotLights();
			NextUpload();
			Assert.AreEqual(0, _store.ProfileSlotOf(spotProfile), "The spot lights' profile went with them.");
			Assert.Greater(_store.ProfileSlotOf(pointProfile), 0, "The point light still uses its profile.");

			_store.Clear();
			NextUpload();
			Assert.AreEqual(0, _store.ProfileCount);
			Assert.AreEqual(1, _store.ProfileSlotRange);
		}

		[Test]
		public void DeferredRemoval_KeepsTheSlot_UntilTheUploadAfterIt()
		{
			var profile = NewProfile();
			var light = AddSpot();
			Assert.IsTrue(_store.SetProfile(light, profile));
			var slot = _store.ProfileSlotOf(profile);

			// This frame's upload has read the store: the removal waits for the next one, and so does the slot.
			NextUpload();
			Assert.IsTrue(_store.Remove(light));
			Assert.AreEqual(1, _store.SpotLightProfileUsers(slot), "The light is still drawn this frame.");

			NextUpload();
			Assert.AreEqual(0, _store.ProfileSlotOf(profile), "Removed, then freed, at the next upload.");
		}

		[Test]
		public void FakeLights_ApplyTheirProfile()
		{
			var profile = NewProfile();
			var other = NewProfile();

			var spotObject = Track(new GameObject("Fuluma Test Profiled Spot"));
			spotObject.SetActive(false);
			var spot = spotObject.AddComponent<FakeSpotLight>();
			spot.OverrideStore = _store;
			spot.Profile = profile;
			spotObject.SetActive(true);

			var pointObject = Track(new GameObject("Fuluma Test Profiled Point"));
			pointObject.SetActive(false);
			var point = pointObject.AddComponent<FakePointLight>();
			point.OverrideStore = _store;
			point.Profile = profile;
			pointObject.SetActive(true);

			Assert.AreSame(profile, ProfileOf(spot), "Registered with its profile.");
			Assert.AreSame(profile, ProfileOf(point));
			Assert.AreEqual(1, _store.SpotLightProfileUsers(_store.ProfileSlotOf(profile)));

			spot.Profile = other;
			point.Profile = null;
			Assert.AreSame(other, ProfileOf(spot), "The setter pushes the profile.");
			Assert.IsNull(ProfileOf(point));

			// Data changes keep it; a re-registration (the other pool) applies it again.
			spot.Data = SpotLightData.Default;
			spot.SyncTransform = true;
			Assert.AreSame(other, ProfileOf(spot));

			spotObject.SetActive(false);
			Assert.AreEqual(0, _store.SpotLightProfileUsers(_store.ProfileSlotOf(other)), "A disabled light uses no profile.");
		}

		/// <summary>
		/// Finding 1: a profile's identity that comes back as a new object (an undone destroy) while the slot still holds the
		/// dead one: setting the profile again points the slot at the live object, in the same slot.
		/// </summary>
		[Test]
		public void SameIdentityAsANewObject_SetProfile_PointsTheSlotAtIt()
		{
			var profile = NewProfile();
			var light = AddSpot();
			Assert.IsTrue(_store.SetProfile(light, profile));
			var slot = _store.ProfileSlotOf(profile);

			var dead = NewProfile();
			Object.DestroyImmediate(dead);
			_store.SetProfileObjectForTests(slot, dead);
			Assert.IsTrue(_store.TryGetProfile(light, out var read));
			Assert.IsNull(read, "The dead object reads as none.");

			var version = _store.ProfileTableVersion;
			Assert.IsTrue(_store.SetProfile(light, profile));
			Assert.AreEqual(slot, _store.ProfileSlotOf(profile), "The same slot.");
			Assert.IsTrue(_store.TryGetProfile(light, out read));
			Assert.AreSame(profile, read, "The live object.");
			Assert.AreNotEqual(version, _store.ProfileTableVersion, "The passes look at the slot again.");
		}

		/// <summary>
		/// Finding 4: a profile set once the frame's upload has read the store waits for the next upload (the frame's culling
		/// and GPU copy keep naming the old slot), while <see cref="LightStore.TryGetProfile"/> already reads it.
		/// </summary>
		[Test]
		public void SetProfile_AfterTheUpload_AppliesAtTheNextUpload()
		{
			var first = NewProfile();
			var second = NewProfile();
			var light = AddSpot();
			Assert.IsTrue(_store.SetProfile(light, first));
			var firstSlot = _store.ProfileSlotOf(first);

			NextUpload();
			Assert.IsTrue(_store.SetProfile(light, second));
			Assert.AreEqual(1, _store.PendingProfileChanges);
			Assert.IsTrue(_store.TryGetProfile(light, out var read));
			Assert.AreSame(second, read, "Reads what was set.");
			Assert.AreEqual(firstSlot, _store.GetSpotLights(LightTransformMode.Static)[0].Profile, "The frame keeps the old slot.");
			Assert.AreEqual(1, _store.SpotLightProfileUsers(firstSlot));

			NextUpload();
			Assert.AreEqual(0, _store.PendingProfileChanges);
			Assert.AreEqual(_store.ProfileSlotOf(second), _store.GetSpotLights(LightTransformMode.Static)[0].Profile);
			Assert.AreEqual(0, _store.ProfileSlotOf(first), "Freed at that upload.");
		}

		/// <summary>
		/// A profile set after the upload on a light removed after it too: dropped at the next upload, its slot freed.
		/// </summary>
		[Test]
		public void SetProfile_AfterTheUpload_OnALightRemovedSince_IsDropped()
		{
			var profile = NewProfile();
			var light = AddPoint();
			NextUpload();
			Assert.IsTrue(_store.SetProfile(light, profile));
			Assert.IsTrue(_store.Remove(light));
			Assert.AreEqual(1, _store.ProfileCount, "Taken already.");

			NextUpload();
			Assert.AreEqual(0, _store.PointLightCount);
			Assert.AreEqual(0, _store.PendingProfileChanges);
			Assert.AreEqual(0, _store.ProfileCount, "No light uses it: freed.");
		}

		/// <summary>
		/// Findings 6 and 10: a full table refuses another profile and changes nothing, warned once per store; before the
		/// frame's upload it first lets the slots no light uses go.
		/// </summary>
		[Test]
		public void FullTable_ReturnsFalse_ChangesNothing_AndWarnsOnce()
		{
			_store.ProfileCapacity = 2;
			var lights = new[] { AddSpot(), AddSpot(), AddPoint() };
			Assert.IsTrue(_store.SetProfile(lights[0], NewProfile()));
			Assert.IsTrue(_store.SetProfile(lights[1], NewProfile()));

			// The frame's upload read the store: nothing can be freed before the next one.
			NextUpload();
			var third = NewProfile();
			LogAssert.Expect(LogType.Warning, new Regex("holds 2 light profiles"));
			Assert.IsFalse(_store.SetProfile(lights[2], third));
			Assert.IsTrue(_store.TryGetProfile(lights[2], out var read));
			Assert.IsNull(read, "Nothing changed.");
			Assert.AreEqual(0, _store.ProfileSlotOf(third));
			Assert.AreEqual(2, _store.ProfileCount);

			Assert.IsFalse(_store.SetProfile(lights[2], third), "Still full: no second warning.");
			using (var handles = new NativeArray<LightHandle>(new[] { lights[2] }, Allocator.Temp))
				Assert.AreEqual(0, _store.SetProfile(handles, third));

			LogAssert.NoUnexpectedReceived();
		}

		[Test]
		public void FullTable_BeforeTheUpload_FreesUnusedSlots_AndTakesOne()
		{
			_store.ProfileCapacity = 2;
			var first = NewProfile();
			var lights = new[] { AddSpot(), AddPoint() };
			Assert.IsTrue(_store.SetProfile(lights[0], first));
			Assert.IsTrue(_store.SetProfile(lights[1], NewProfile()));
			Assert.IsTrue(_store.SetProfile(lights[0], null));

			var third = NewProfile();
			Assert.IsTrue(_store.SetProfile(lights[0], third), "The unused slot is freed for it.");
			Assert.AreEqual(0, _store.ProfileSlotOf(first));
			Assert.Greater(_store.ProfileSlotOf(third), 0);
			Assert.AreEqual(2, _store.ProfileCount);
		}

		/// <summary>
		/// Finding 12: one profile for many lights of any type, dead handles skipped.
		/// </summary>
		[Test]
		public void SetProfile_Batch_SetsEveryLiveLight()
		{
			var profile = NewProfile();
			var dead = AddSpot();
			Assert.IsTrue(_store.Remove(dead));
			var live = new[] { AddSpot(), AddPoint(), AddSpot(dynamic: true) };
			using var handles = new NativeArray<LightHandle>(new[] { live[0], live[1], dead, live[2], LightHandle.Null }, Allocator.Temp);

			Assert.AreEqual(3, _store.SetProfile(handles, profile));
			foreach (var light in live)
			{
				Assert.IsTrue(_store.TryGetProfile(light, out var read));
				Assert.AreSame(profile, read);
			}

			var slot = _store.ProfileSlotOf(profile);
			Assert.AreEqual(2, _store.SpotLightProfileUsers(slot));
			Assert.AreEqual(1, _store.PointLightProfileUsers(slot));

			// Only dead handles: nothing set, the slot taken for them goes at the next upload.
			var unused = NewProfile();
			using (var deadOnly = new NativeArray<LightHandle>(new[] { dead }, Allocator.Temp))
				Assert.AreEqual(0, _store.SetProfile(deadOnly, unused));

			NextUpload();
			Assert.AreEqual(0, _store.ProfileSlotOf(unused));
		}

		/// <summary>
		/// Finding 12: replacing a profile with one the store doesn't hold gives it the slot (the lights' data stays).
		/// </summary>
		[Test]
		public void ReplaceProfile_WithANewProfile_TakesItsSlot()
		{
			var from = NewProfile();
			var to = NewProfile();
			var lights = new[] { AddSpot(), AddPoint() };
			foreach (var light in lights)
				Assert.IsTrue(_store.SetProfile(light, from));

			var slot = _store.ProfileSlotOf(from);
			Assert.IsTrue(_store.ReplaceProfile(from, to));
			Assert.AreEqual(slot, _store.ProfileSlotOf(to));
			Assert.AreEqual(0, _store.ProfileSlotOf(from));
			Assert.AreEqual(slot, _store.GetSpotLights(LightTransformMode.Static)[0].Profile, "The data stays.");
			foreach (var light in lights)
			{
				Assert.IsTrue(_store.TryGetProfile(light, out var read));
				Assert.AreSame(to, read);
			}

			Assert.IsFalse(_store.ReplaceProfile(from, to), "Not in the store any more.");
			Assert.IsFalse(_store.ReplaceProfile(null, to));
		}

		/// <summary>
		/// Finding 12: replacing a profile with one the store holds moves the lights (after the upload: at the next one);
		/// null takes their profile away.
		/// </summary>
		[Test]
		public void ReplaceProfile_WithAProfileInTheStore_MovesTheLights()
		{
			var from = NewProfile();
			var to = NewProfile();
			var spots = new[] { AddSpot(), AddSpot(dynamic: true) };
			var point = AddPoint();
			foreach (var spot in spots)
				Assert.IsTrue(_store.SetProfile(spot, from));

			Assert.IsTrue(_store.SetProfile(point, to));
			var fromSlot = _store.ProfileSlotOf(from);
			var toSlot = _store.ProfileSlotOf(to);

			NextUpload();
			Assert.IsTrue(_store.ReplaceProfile(from, to));
			Assert.AreEqual(2, _store.SpotLightProfileUsers(fromSlot), "The frame keeps the old slot.");
			Assert.IsTrue(_store.TryGetProfile(spots[1], out var read));
			Assert.AreSame(to, read);

			NextUpload();
			Assert.AreEqual(2, _store.SpotLightProfileUsers(toSlot));
			Assert.AreEqual(0, _store.ProfileSlotOf(from), "Freed.");

			Assert.IsTrue(_store.ReplaceProfile(to, null));
			NextUpload();
			foreach (var light in new[] { spots[0], spots[1], point })
			{
				Assert.IsTrue(_store.TryGetProfile(light, out read));
				Assert.IsNull(read);
			}

			Assert.AreEqual(0, _store.ProfileCount);
		}

		/// <summary>
		/// A released store (what a play mode switch or a code reload does) holds no profile: old handles are dead, the same
		/// profile takes a slot again, and a component registering again applies its profile.
		/// </summary>
		[Test]
		public void ReleasedStore_EmptiesTheTable_AndComponentsApplyTheirProfileAgain()
		{
			var profile = NewProfile();
			var spotObject = Track(new GameObject("Fuluma Test Released Spot"));
			spotObject.SetActive(false);
			var spot = spotObject.AddComponent<FakeSpotLight>();
			spot.OverrideStore = _store;
			spot.Profile = profile;
			spotObject.SetActive(true);
			var point = AddPoint();
			Assert.IsTrue(_store.SetProfile(point, profile));

			LightStore.ReleaseAll();
			Assert.AreEqual(0, _store.ProfileCount);
			Assert.AreEqual(1, _store.ProfileSlotRange);
			Assert.IsFalse(_store.TryGetProfile(point, out _), "Old handles are dead.");

			spotObject.SetActive(false);
			spotObject.SetActive(true);
			Assert.AreSame(profile, ProfileOf(spot), "Applied again on registration.");
			Assert.AreEqual(1, _store.ProfileCount);
			var again = AddPoint();
			Assert.IsTrue(_store.SetProfile(again, profile));
			Assert.AreEqual(1, _store.ProfileCount, "The same profile, the same slot.");
		}

		/// <summary>
		/// A dynamic light removed from the middle of its pool: the last one moves into its place with its slot, and the
		/// counts follow.
		/// </summary>
		[Test]
		public void DynamicLightRemovedFromTheMiddle_TheMovedLightKeepsItsProfile()
		{
			var first = NewProfile();
			var second = NewProfile();
			var lights = new[] { AddSpot(dynamic: true), AddSpot(dynamic: true), AddSpot(dynamic: true) };
			Assert.IsTrue(_store.SetProfile(lights[0], first));
			Assert.IsTrue(_store.SetProfile(lights[1], first));
			Assert.IsTrue(_store.SetProfile(lights[2], second));

			Assert.IsTrue(_store.Remove(lights[1]));
			Assert.IsTrue(_store.TryGetProfile(lights[2], out var moved));
			Assert.AreSame(second, moved);
			Assert.IsTrue(_store.TryGetProfile(lights[0], out var kept));
			Assert.AreSame(first, kept);
			Assert.AreEqual(1, _store.SpotLightProfileUsers(_store.ProfileSlotOf(first)));
			Assert.AreEqual(1, _store.SpotLightProfileUsers(_store.ProfileSlotOf(second)));
			Assert.AreEqual(_store.ProfileSlotOf(second), _store.GetSpotLights(LightTransformMode.Dynamic)[1].Profile);
		}

		[Test]
		public void DeferredClear_KeepsTheSlots_UntilTheNextUpload()
		{
			var profile = NewProfile();
			Assert.IsTrue(_store.SetProfile(AddSpot(), profile));
			Assert.IsTrue(_store.SetProfile(AddPoint(), profile));
			var slot = _store.ProfileSlotOf(profile);

			NextUpload();
			_store.Clear();
			Assert.AreEqual(1, _store.SpotLightProfileUsers(slot), "Still drawn this frame.");
			Assert.AreEqual(1, _store.PointLightProfileUsers(slot));

			NextUpload();
			Assert.AreEqual(0, _store.ProfileCount);
		}

		/// <summary>
		/// Finding 9: the components' setters push only what changed: setting the same profile changes nothing, Data pushes
		/// the data alone and Profile the profile alone.
		/// </summary>
		[Test]
		public void ComponentSetters_PushOnlyWhatChanged()
		{
			var profile = NewProfile();
			var other = NewProfile();
			var spotObject = Track(new GameObject("Fuluma Test Setter Spot"));
			spotObject.SetActive(false);
			var spot = spotObject.AddComponent<FakeSpotLight>();
			spot.OverrideStore = _store;
			spot.Profile = profile;
			spotObject.SetActive(true);
			Assert.IsTrue(spot.TryGetRegistration(out _, out var handle));

			var generation = _store.Generation;
			spot.Profile = profile;
			Assert.AreEqual(generation, _store.Generation, "The same profile: nothing pushed.");

			Assert.IsTrue(_store.SetProfile(handle, other));
			spot.Data = SpotLightData.Default;
			Assert.AreSame(other, ProfileOf(spot), "Data doesn't push the profile.");

			var data = SpotLightData.Default;
			data.Range = 3f;
			Assert.IsTrue(_store.SetSpotLight(handle, data));
			spot.Profile = null;
			Assert.IsNull(ProfileOf(spot));
			Assert.AreEqual(3f, _store.GetSpotLights(LightTransformMode.Static)[0].Range, "Profile doesn't push the data.");
		}

		/// <summary>
		/// Inspector edits (through a serialized object, which runs <c>OnValidate</c>): one object of either light type, or
		/// several at once, push the profile. Several objects are of one type, as the Inspector only multi-edits one type
		/// (Unity 2022.3 asserts on a serialized object over different component types).
		/// </summary>
		[Test]
		public void InspectorEdit_PushesTheProfile_ForEveryEditedLight()
		{
			var profile = NewProfile();
			var lights = new FakeLightComponent[3];
			for (var i = 0; i < lights.Length; i++)
			{
				var go = Track(new GameObject("Fuluma Test Inspector Light"));
				go.SetActive(false);
				lights[i] = i < 2 ? go.AddComponent<FakeSpotLight>() : go.AddComponent<FakePointLight>();
				lights[i].OverrideStore = _store;
				go.SetActive(true);
			}

			SetProfileThroughInspector(new Object[] { lights[0] }, profile);
			Assert.AreSame(profile, ProfileOf(lights[0]), "One spot light.");
			Assert.IsNull(ProfileOf(lights[1]));

			SetProfileThroughInspector(new Object[] { lights[2] }, profile);
			Assert.AreSame(profile, ProfileOf(lights[2]), "One point light.");

			SetProfileThroughInspector(new Object[] { lights[0], lights[1] }, null);
			Assert.IsNull(ProfileOf(lights[0]), "Both spot lights cleared.");
			Assert.IsNull(ProfileOf(lights[1]));

			SetProfileThroughInspector(new Object[] { lights[0], lights[1] }, profile);
			Assert.AreSame(profile, ProfileOf(lights[0]), "Both spot lights.");
			Assert.AreSame(profile, ProfileOf(lights[1]));
		}

		[Test]
		public void InspectorEdit_OfAPrefabAsset_RegistersNothing()
		{
			const string path = "Assets/Fuluma Test Profile Prefab.prefab";
			var profile = NewProfile();
			var source = Track(new GameObject("Fuluma Test Prefab Light"));
			source.SetActive(false);
			source.AddComponent<FakePointLight>();
			try
			{
				var prefab = PrefabUtility.SaveAsPrefabAsset(source, path);
				Assert.IsNotNull(prefab);
				var light = prefab.GetComponent<FakePointLight>();
				var before = LightStore.Default.PointLightCount;
				using (var serialized = new SerializedObject(light))
				{
					serialized.FindProperty(FakeLightComponent.ProfileFieldName).objectReferenceValue = profile;
					serialized.ApplyModifiedPropertiesWithoutUndo();
				}

				Assert.IsFalse(light.TryGetRegistration(out _, out _));
				Assert.AreEqual(before, LightStore.Default.PointLightCount);
			}
			finally
			{
				AssetDatabase.DeleteAsset(path);
			}
		}

		private static void SetProfileThroughInspector(Object[] targets, LightProfile profile)
		{
			using var serialized = new SerializedObject(targets);
			serialized.FindProperty(FakeLightComponent.ProfileFieldName).objectReferenceValue = profile;
			Assert.IsTrue(serialized.ApplyModifiedProperties());
		}

		private static LightProfile ProfileOf(FakeLightComponent light)
		{
			Assert.IsTrue(light.TryGetRegistration(out var store, out var handle));
			Assert.IsTrue(store.TryGetProfile(handle, out var profile));
			return profile;
		}

		private LightProfile NewProfile() => Track(ScriptableObject.CreateInstance<LightProfile>());

		private LightHandle AddSpot(bool dynamic = false)
		{
			if (dynamic == false)
				return _store.AddSpotLight(new Placement { Rotation = quaternion.identity }, SpotLightData.Default);

			var go = Track(new GameObject("Fuluma Test Spot"));
			return _store.AddSpotLight(go.transform, SpotLightData.Default);
		}

		private LightHandle AddPoint() => _store.AddPointLight(float3.zero, PointLightData.Default);

		/// <summary>
		/// The next frame's upload reading the store: removals deferred last frame carried out, unused slots freed (removals
		/// after it wait for the next one).
		/// </summary>
		private void NextUpload()
		{
			_store.ForgetUploadFrame();
			_store.BeginFrameUse();
		}

		private T Track<T>(T obj) where T : Object
		{
			_created.Add(obj);
			return obj;
		}
	}
}

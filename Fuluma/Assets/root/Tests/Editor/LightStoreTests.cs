using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Core.Lifecycle;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Components;
using Saesentsessis.Rendering.Buffers;
using Unity.Mathematics;
using UnityEngine;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	public class LightStoreTests
	{
		private const float Tolerance = 1e-4f;

		private static Placement StaticAt(float x)
		{
			return new Placement { Position = new Vector3(x, 0f, 0f), Rotation = Quaternion.identity };
		}

		private static SpotLightData SpotData(float radius)
		{
			return new SpotLightData
			{
				Color = new Color32(255, 255, 255, 255),
				Range = radius,
				InnerAngleDegrees = 20f,
				OuterAngleDegrees = 30f
			};
		}

		private static void AssertPosition(float3 expected, float3 actual)
		{
			Assert.AreEqual(expected.x, actual.x, Tolerance);
			Assert.AreEqual(expected.y, actual.y, Tolerance);
			Assert.AreEqual(expected.z, actual.z, Tolerance);
		}

		private static PointLightData PointData(float range) => new()
		{
			Color = new Color32(255, 200, 100, 128),
			Intensity = 2f,
			Range = range
		};

		private readonly List<Object> _created = new();
		private LightStore _store;

		[SetUp]
		public void SetUp()
		{
			_store = Track(ScriptableObject.CreateInstance<LightStore>());
		}

		[TearDown]
		public void TearDown()
		{
			// Destroying a store runs OnDisable, which releases its native memory.
			for (var i = _created.Count - 1; i >= 0; i--)
			{
				if (_created[i] != null)
					Object.DestroyImmediate(_created[i]);
			}

			_created.Clear();
		}

		// ---------- Handles ----------

		[Test]
		public void DefaultHandle_IsNull_AndNotValid()
		{
			Assert.IsTrue(default(LightHandle).IsNull);
			Assert.IsTrue(LightHandle.Null.IsNull);
			Assert.IsFalse(_store.Contains(LightHandle.Null));
			Assert.IsFalse(_store.Remove(LightHandle.Null));
		}

		[Test]
		public void NewStore_IsNotAllocated_UntilFirstAdd()
		{
			Assert.IsFalse(_store.IsAllocated);
			Assert.AreEqual(0, _store.SpotLightCount);

			_store.AddSpotLight(StaticAt(0f), SpotData(1f));

			Assert.IsTrue(_store.IsAllocated);
			Assert.AreEqual(1, _store.SpotLightCount);
		}

		[Test]
		public void HandleFromOneStore_IsRejectedByAnother()
		{
			var other = Track(ScriptableObject.CreateInstance<LightStore>());

			var handle = _store.AddSpotLight(StaticAt(0f), SpotData(1f));
			other.AddSpotLight(StaticAt(0f), SpotData(1f));

			Assert.IsTrue(_store.Contains(handle));
			Assert.IsFalse(other.Contains(handle), "Same slot and version in another store must not validate.");
			Assert.IsFalse(other.Remove(handle));
			Assert.AreEqual(1, other.SpotLightCount);
		}

		[Test]
		public void ClearSpotLights_KeepsEpoch_AndRejectsStaleHandles()
		{
			var handle = _store.AddSpotLight(StaticAt(0f), SpotData(1f));
			var epochBefore = _store.Epoch;

			_store.ClearSpotLights();

			Assert.IsFalse(_store.Contains(handle));
			Assert.AreEqual(epochBefore, _store.Epoch, "Clear keeps memory, so the epoch stays.");

			var fresh = _store.AddSpotLight(StaticAt(0f), SpotData(1f));
			Assert.IsTrue(_store.Contains(fresh));
			Assert.IsFalse(_store.Contains(handle), "A stale handle must not validate against a reused slot.");
		}

		/// <summary>
		/// A removed light's slot is handed out again by the next add (same index, newer version). The removed light's
		/// handle must stay dead for every call that takes one, and none of those calls may touch the light that now
		/// lives in the slot. For spot and point lights, static and dynamic.
		/// <para>Guards a component or script that kept a handle past the light's removal editing, clipping or removing
		/// somebody else's light. <see cref="ClearSpotLights_KeepsEpoch_AndRejectsStaleHandles"/> covers the clear path
		/// only.</para>
		/// </summary>
		[Test]
		public void Handle_OfARemovedLight_StaysDeadAfterItsSlotIsReused(
			[Values(FakeLightType.Spot, FakeLightType.Point)] FakeLightType type,
			[Values(LightTransformMode.Static, LightTransformMode.Dynamic)] LightTransformMode mode)
		{
			var box = _store.AddClipBox(StaticAt(0f), ClipBoxData.Default);
			var keep = AddLight(type, mode, 1f);
			var removed = AddLight(type, mode, 2f);
			Assert.IsTrue(_store.SetClipBoxes(removed, new[] { ClipBoxReference.Keep(box) }));

			Assert.IsTrue(_store.Remove(removed));
			var reused = AddLight(type, mode, 3f);

			Assert.AreEqual(removed.Slot.Index, reused.Slot.Index, "The setup should hand the removed light's slot out again.");
			Assert.AreNotEqual(removed.Slot.Version, reused.Slot.Version);
			Assert.AreNotEqual(removed, reused);

			// Dead for every call.
			Assert.IsFalse(_store.Contains(removed));
			Assert.IsFalse(_store.Remove(removed));
			Assert.IsFalse(_store.SetSpotLight(removed, SpotData(9f)));
			Assert.IsFalse(_store.SetPointLight(removed, new PointLightData { Color = new Color32(255, 255, 255, 255), Intensity = 1f, Range = 9f }));
			Assert.IsFalse(_store.SetSpotLightPlacement(removed, StaticAt(50f)));
			Assert.IsFalse(_store.SetPointLightPosition(removed, new float3(50f, 0f, 0f)));
			Assert.IsFalse(_store.SetClipBoxes(removed, new[] { ClipBoxReference.Subtract(box) }));
			Assert.IsFalse(_store.TryGetClipBoxes(removed, new ClipBoxReference[LightStore.MaxClipBoxesPerLight], out var staleCount));
			Assert.AreEqual(0, staleCount);

			// The lights that are there are untouched: still two, at x = 1 and x = 3, range 2, no boxes on the new one.
			Assert.AreEqual(2, CountOf(type));
			Assert.IsTrue(_store.Contains(keep));
			Assert.IsTrue(_store.Contains(reused));

			var xs = new List<float>();
			if (type == FakeLightType.Point)
			{
				foreach (var transform in _store.GetPointLightTransforms(mode))
				{
					xs.Add(transform.Position.x);
					Assert.AreEqual(2f, transform.Range, Tolerance, "A stale handle changed a live light's range.");
				}
			}
			else
			{
				foreach (var transform in _store.GetSpotLightTransforms(mode))
					xs.Add(transform.Position.x);
				foreach (var light in _store.GetSpotLights(mode))
					Assert.AreEqual(2f, light.Range, Tolerance, "A stale handle changed a live light's range.");
			}

			CollectionAssert.AreEquivalent(new[] { 1f, 3f }, xs, "A stale handle moved a live light.");

			Assert.IsTrue(_store.TryGetClipBoxes(reused, new ClipBoxReference[LightStore.MaxClipBoxesPerLight], out var count));
			Assert.AreEqual(0, count, "The new light in the slot starts without the removed light's boxes.");
		}

		/// <summary>
		/// Releasing a store (leaving a play or edit mode, a code reload) frees its slots: the first lights and boxes added
		/// afterwards get the same slot indices and versions the first ones had before. Only the store's epoch tells the
		/// old handles from the new ones, so every old handle (spot, point, static, dynamic, clip box) must be rejected
		/// while its exact slot twin is alive.
		/// <para>Guards handles kept across a play-mode switch reaching the new session's lights.
		/// <c>ClipBoxStoreTests.StoreRelease_KillsBoxHandles</c> checks boxes before anything is added again.</para>
		/// </summary>
		[Test]
		public void Release_ThenFirstAdd_KeepsOldHandlesDead_ThoughSlotAndVersionRepeat()
		{
			LightHandle[] AddOneOfEach() => new[]
			{
				AddLight(FakeLightType.Spot, LightTransformMode.Static, 1f),
				AddLight(FakeLightType.Spot, LightTransformMode.Dynamic, 2f),
				AddLight(FakeLightType.Point, LightTransformMode.Static, 3f),
				AddLight(FakeLightType.Point, LightTransformMode.Dynamic, 4f)
			};

			var oldLights = AddOneOfEach();
			var oldStaticBox = _store.AddClipBox(StaticAt(0f), ClipBoxData.Default);
			var oldDynamicBox = _store.AddClipBox(CreateTransform(Vector3.zero), ClipBoxData.Default);
			var oldEpoch = _store.Epoch;

			// What the Editor does when a mode is left: every store releases its native memory.
			FulumaLifecycle.OnLeavingMode();
			Assert.IsFalse(_store.IsAllocated);
			foreach (var handle in oldLights)
				Assert.IsFalse(_store.Contains(handle), "A released store holds nothing.");

			var newLights = AddOneOfEach();
			var newStaticBox = _store.AddClipBox(StaticAt(0f), ClipBoxData.Default);
			var newDynamicBox = _store.AddClipBox(CreateTransform(Vector3.zero), ClipBoxData.Default);

			Assert.AreNotEqual(oldEpoch, _store.Epoch, "A new allocation is a new epoch.");

			for (var i = 0; i < oldLights.Length; i++)
			{
				Assert.AreEqual(oldLights[i].Slot, newLights[i].Slot, $"Light {i}: the setup should repeat the slot and version.");
				Assert.AreEqual(oldLights[i].Type, newLights[i].Type);
				Assert.AreEqual(oldLights[i].Mode, newLights[i].Mode);
				Assert.AreNotEqual(oldLights[i], newLights[i], $"Light {i}: the epoch tells the handles apart.");

				Assert.IsTrue(_store.Contains(newLights[i]));
				Assert.IsFalse(_store.Contains(oldLights[i]), $"Light {i}: a handle from before the release is valid again.");
				Assert.IsFalse(_store.SetClipBoxes(oldLights[i], new[] { ClipBoxReference.Keep(newStaticBox) }));
				Assert.IsFalse(_store.Remove(oldLights[i]), $"Light {i}: a handle from before the release removed a new light.");
			}

			Assert.AreEqual(oldStaticBox.Slot, newStaticBox.Slot, "The setup should repeat the box's slot and version.");
			Assert.AreEqual(oldDynamicBox.Slot, newDynamicBox.Slot);
			Assert.IsFalse(_store.Contains(oldStaticBox), "A box handle from before the release is valid again.");
			Assert.IsFalse(_store.Contains(oldDynamicBox));
			Assert.IsFalse(_store.Remove(oldStaticBox));
			Assert.IsFalse(_store.SetClipBoxShape(oldDynamicBox, ClipBoxData.Default));
			Assert.IsFalse(_store.SetClipBoxes(newLights[0], new[] { ClipBoxReference.Keep(oldStaticBox) }),
				"An old box handle must not become a reference to the new box in its slot.");

			Assert.AreEqual(2, _store.SpotLightCount);
			Assert.AreEqual(2, _store.PointLightCount);
			Assert.AreEqual(2, _store.ClipBoxCount);
		}

		// ---------- Static pool ----------

		[Test]
		public void AddStatic_StoresPackedTransformAndData()
		{
			var handle = _store.AddSpotLight(StaticAt(3f), SpotData(7f));

			Assert.AreEqual(LightTransformMode.Static, handle.Mode);
			Assert.AreEqual(FakeLightType.Spot, handle.Type);
			Assert.AreEqual(1, _store.StaticSpotLightCount);
			Assert.AreEqual(0, _store.DynamicSpotLightCount);

			AssertPosition(new float3(3f, 0f, 0f), _store.GetSpotLightTransforms(LightTransformMode.Static)[0].Position);
			Assert.AreEqual(7f, _store.GetSpotLights(LightTransformMode.Static)[0].Range, Tolerance);
		}

		[Test]
		public void RemoveStatic_SwapsBack_AndKeepsTransformsAlignedWithData()
		{
			// Light i sits at x = i and has range = i, so alignment is checkable from the arrays alone.
			var handles = new LightHandle[4];
			for (var i = 0; i < handles.Length; i++)
				handles[i] = _store.AddSpotLight(StaticAt(i), SpotData(i));

			Assert.IsTrue(_store.Remove(handles[1]));

			Assert.AreEqual(3, _store.StaticSpotLightCount);
			Assert.IsFalse(_store.Contains(handles[1]));
			Assert.IsTrue(_store.Contains(handles[0]));
			Assert.IsTrue(_store.Contains(handles[2]));
			Assert.IsTrue(_store.Contains(handles[3]));
			AssertStaticAligned();

			// Removing twice fails, and the count does not change.
			Assert.IsFalse(_store.Remove(handles[1]));
			Assert.AreEqual(3, _store.StaticSpotLightCount);
		}

		[Test]
		public void RemoveStatic_Last_DoesNotDisturbOthers()
		{
			var a = _store.AddSpotLight(StaticAt(0f), SpotData(0f));
			var b = _store.AddSpotLight(StaticAt(1f), SpotData(1f));

			Assert.IsTrue(_store.Remove(b));

			Assert.IsTrue(_store.Contains(a));
			Assert.AreEqual(1, _store.StaticSpotLightCount);
			AssertStaticAligned();
		}

		[Test]
		public void HandlesSurviveManySwapBacks()
		{
			var live = new List<(LightHandle handle, float key)>();

			for (var i = 0; i < 200; i++)
				live.Add((_store.AddSpotLight(StaticAt(i), SpotData(i)), i));

			// Remove every third light (by insertion order), forcing many swap-backs.
			for (var i = live.Count - 1; i >= 0; i -= 3)
			{
				Assert.IsTrue(_store.Remove(live[i].handle));
				live.RemoveAt(i);
			}

			Assert.AreEqual(live.Count, _store.StaticSpotLightCount);
			AssertStaticAligned();

			// Every surviving handle still addresses its own light: give it a new, unique range
			// and check that exactly the entry at its position picked it up.
			foreach (var (handle, key) in live)
				Assert.IsTrue(_store.SetSpotLight(handle, SpotData(key + 1000f)));

			var lights = _store.GetSpotLights(LightTransformMode.Static);
			var transforms = _store.GetSpotLightTransforms(LightTransformMode.Static);
			for (var i = 0; i < lights.Length; i++)
				Assert.AreEqual(transforms[i].Position.x + 1000f, lights[i].Range, Tolerance);
		}

		[Test]
		public void SetStaticTransform_UpdatesOnlyThatLight()
		{
			var a = _store.AddSpotLight(StaticAt(0f), SpotData(0f));
			_store.AddSpotLight(StaticAt(1f), SpotData(1f));
			_store.ConsumeSpotLightDirtyRanges(LightTransformMode.Static, out _, out _);

			Assert.IsTrue(_store.SetSpotLightPlacement(a, StaticAt(5f)));

			AssertPosition(new float3(5f, 0f, 0f), _store.GetSpotLightTransforms(LightTransformMode.Static)[0].Position);
			AssertPosition(new float3(1f, 0f, 0f), _store.GetSpotLightTransforms(LightTransformMode.Static)[1].Position);
			_store.ConsumeSpotLightDirtyRanges(LightTransformMode.Static, out var transforms, out _);
			Assert.AreEqual(new BufferRange(0, 1), transforms);
		}

		[Test]
		public void StaticChanges_LeaveTheDynamicPoolClean()
		{
			_store.AddSpotLight(CreateTransform(Vector3.zero), SpotData(0f));
			_store.AddSpotLight(StaticAt(0f), SpotData(0f));
			_store.ConsumeSpotLightDirtyRanges(LightTransformMode.Static, out _, out _);
			_store.ConsumeSpotLightDirtyRanges(LightTransformMode.Dynamic, out _, out _);

			var h = _store.AddSpotLight(StaticAt(1f), SpotData(1f));
			_store.SetSpotLight(h, SpotData(2f));

			_store.ConsumeSpotLightDirtyRanges(LightTransformMode.Dynamic, out var dynamicTransforms, out var dynamicLights);
			_store.ConsumeSpotLightDirtyRanges(LightTransformMode.Static, out var staticTransforms, out var staticLights);
			Assert.IsTrue(dynamicTransforms.IsEmpty && dynamicLights.IsEmpty);
			Assert.AreEqual(new BufferRange(1, 1), staticTransforms);
			Assert.AreEqual(new BufferRange(1, 1), staticLights);
		}

		// ---------- Dynamic pool ----------

		[Test]
		public void AddDynamic_CapturesInitialTransform()
		{
			var t = CreateTransform(new Vector3(1f, 2f, 3f));

			var handle = _store.AddSpotLight(t, SpotData(4f));

			Assert.AreEqual(LightTransformMode.Dynamic, handle.Mode);
			Assert.AreEqual(1, _store.DynamicSpotLightCount);
			Assert.AreEqual(0, _store.StaticSpotLightCount);
			AssertPosition(new float3(1f, 2f, 3f), _store.GetSpotLightTransforms(LightTransformMode.Dynamic)[0].Position);
			Assert.AreEqual(4f, _store.GetSpotLights(LightTransformMode.Dynamic)[0].Range, Tolerance);
		}

		[Test]
		public void AddDynamic_NullTransform_Throws()
		{
			Assert.Throws<System.ArgumentNullException>(() => _store.AddSpotLight((Transform)null, SpotData(1f)));
		}

		[Test]
		public void SetTransform_OnDynamicLight_IsRejected()
		{
			var t = CreateTransform(Vector3.zero);
			var handle = _store.AddSpotLight(t, SpotData(1f));

			Assert.IsFalse(_store.SetSpotLightPlacement(handle, StaticAt(9f)));
			AssertPosition(float3.zero, _store.GetSpotLightTransforms(LightTransformMode.Dynamic)[0].Position);
		}

		[Test]
		public void DynamicSync_FollowsTransforms_AfterSwapBackRemoval()
		{
			var transforms = new Transform[4];
			var handles = new LightHandle[4];

			for (var i = 0; i < transforms.Length; i++)
			{
				transforms[i] = CreateTransform(new Vector3(i, 0f, 0f));
				handles[i] = _store.AddSpotLight(transforms[i], SpotData(i));
			}

			Assert.IsTrue(_store.Remove(handles[0]));

			// Move every surviving light to x = 10 * range, so the sync result is checkable against its data.
			for (var i = 1; i < transforms.Length; i++)
				transforms[i].position = new Vector3(10f * i, 0f, 0f);

			_store.ScheduleDynamicSpotLightSync();
			_store.CompleteSpotLightJobs(LightTransformMode.Dynamic);

			var lights = _store.GetSpotLights(LightTransformMode.Dynamic);
			var packed = _store.GetSpotLightTransforms(LightTransformMode.Dynamic);

			Assert.AreEqual(3, lights.Length);
			for (var i = 0; i < lights.Length; i++)
				Assert.AreEqual(10f * lights[i].Range, packed[i].Position.x, Tolerance, $"Dense index {i} is out of sync with its Transform.");
		}

		[Test]
		public void DynamicSync_PacksRotation()
		{
			var t = CreateTransform(Vector3.zero);
			t.rotation = Quaternion.LookRotation(Vector3.up + Vector3.right);
			_store.AddSpotLight(t, SpotData(1f));

			t.rotation = Quaternion.LookRotation(Vector3.left);
			_store.ScheduleDynamicSpotLightSync();
			_store.CompleteSpotLightJobs(LightTransformMode.Dynamic);

			var expected = new Placement { Position = Vector3.zero, Rotation = t.rotation }.Pack();
			Assert.AreEqual(expected.PackedDirection, _store.GetSpotLightTransforms(LightTransformMode.Dynamic)[0].PackedDirection);
		}

		[Test]
		public void RemoveDynamic_WhileSyncIsPending_CompletesSyncFirst()
		{
			var a = _store.AddSpotLight(CreateTransform(Vector3.zero), SpotData(0f));
			_store.AddSpotLight(CreateTransform(Vector3.one), SpotData(1f));

			_store.ScheduleDynamicSpotLightSync();

			// Would throw a job-safety exception if the store did not complete the pending sync.
			Assert.IsTrue(_store.Remove(a));
			Assert.AreEqual(1, _store.DynamicSpotLightCount);
		}

		[Test]
		public void ClearSpotLights_EmptiesBothPools_AndInvalidatesHandles()
		{
			var s = _store.AddSpotLight(StaticAt(0f), SpotData(0f));
			var d = _store.AddSpotLight(CreateTransform(Vector3.zero), SpotData(0f));

			_store.ClearSpotLights();

			Assert.AreEqual(0, _store.SpotLightCount);
			Assert.IsFalse(_store.Contains(s));
			Assert.IsFalse(_store.Contains(d));

			// The dynamic pool still works after a clear (TransformAccessArray emptied in step).
			var t = CreateTransform(new Vector3(2f, 0f, 0f));
			_store.AddSpotLight(t, SpotData(1f));
			_store.ScheduleDynamicSpotLightSync();
			_store.CompleteSpotLightJobs(LightTransformMode.Dynamic);
			AssertPosition(new float3(2f, 0f, 0f), _store.GetSpotLightTransforms(LightTransformMode.Dynamic)[0].Position);
		}

		// ---------- FakeSpotLight component ----------

		[Test]
		public void FakeSpotLight_RegistersOnEnable_AndRemovesOnDisable()
		{
			var light = CreateFakeSpotLight(syncTransform: false);

			light.gameObject.SetActive(true);
			Assert.AreEqual(1, _store.StaticSpotLightCount);

			light.enabled = false;
			Assert.AreEqual(0, _store.SpotLightCount);

			light.enabled = true;
			Assert.AreEqual(1, _store.StaticSpotLightCount);
		}

		[Test]
		public void FakeSpotLight_TogglingSyncTransform_MovesLightBetweenPools()
		{
			var light = CreateFakeSpotLight(syncTransform: false);
			light.gameObject.SetActive(true);

			light.SyncTransform = true;
			Assert.AreEqual(0, _store.StaticSpotLightCount);
			Assert.AreEqual(1, _store.DynamicSpotLightCount);

			light.SyncTransform = false;
			Assert.AreEqual(1, _store.StaticSpotLightCount);
			Assert.AreEqual(0, _store.DynamicSpotLightCount);
		}

		// ---------- FakePointLight component ----------

		[Test]
		public void FakePointLight_RegistersOnEnable_AndRemovesOnDisable()
		{
			var light = CreateFakePointLight(syncTransform: false);
			light.transform.position = new Vector3(1f, 2f, 3f);

			light.gameObject.SetActive(true);
			Assert.AreEqual(1, _store.StaticPointLightCount);
			Assert.AreEqual(0, _store.SpotLightCount);
			AssertPosition(new float3(1f, 2f, 3f), _store.GetPointLightTransforms(LightTransformMode.Static)[0].Position);
			Assert.AreEqual(PointData(6f).Pack(), _store.GetPointLights(LightTransformMode.Static)[0]);

			light.enabled = false;
			Assert.AreEqual(0, _store.PointLightCount);

			light.enabled = true;
			Assert.AreEqual(1, _store.StaticPointLightCount);
		}

		[Test]
		public void FakePointLight_TogglingSyncTransform_MovesLightBetweenPools()
		{
			var light = CreateFakePointLight(syncTransform: false);
			light.gameObject.SetActive(true);

			light.SyncTransform = true;
			Assert.AreEqual(0, _store.StaticPointLightCount);
			Assert.AreEqual(1, _store.DynamicPointLightCount);

			light.SyncTransform = false;
			Assert.AreEqual(1, _store.StaticPointLightCount);
			Assert.AreEqual(0, _store.DynamicPointLightCount);
		}

		[Test]
		public void FakePointLight_StaticLight_MovesOnlyOnApplyTransform_AndKeepsItsRange()
		{
			var light = CreateFakePointLight(syncTransform: false);
			light.gameObject.SetActive(true);

			light.transform.position = new Vector3(4f, 0f, 0f);
			light.transform.localScale = new Vector3(3f, 3f, 3f);
			AssertPosition(float3.zero, _store.GetPointLightTransforms(LightTransformMode.Static)[0].Position);

			light.ApplyTransform();
			var transform = _store.GetPointLightTransforms(LightTransformMode.Static)[0];
			AssertPosition(new float3(4f, 0f, 0f), transform.Position);
			Assert.AreEqual(6f, transform.Range, Tolerance, "Moving (or scaling) must not change the range.");
		}

		[Test]
		public void FakePointLight_DynamicLight_FollowsItsTransform()
		{
			var light = CreateFakePointLight(syncTransform: true);
			light.gameObject.SetActive(true);

			light.transform.position = new Vector3(0f, 5f, 0f);
			_store.ScheduleDynamicPointLightSync();
			_store.CompletePointLightJobs(LightTransformMode.Dynamic);

			var transform = _store.GetPointLightTransforms(LightTransformMode.Dynamic)[0];
			AssertPosition(new float3(0f, 5f, 0f), transform.Position);
			Assert.AreEqual(6f, transform.Range, Tolerance);
		}

		[Test]
		public void FakePointLight_DataSetter_PushesToStore()
		{
			var light = CreateFakePointLight(syncTransform: true);
			light.gameObject.SetActive(true);

			light.Data = PointData(12f);

			Assert.AreEqual(12f, _store.GetPointLightTransforms(LightTransformMode.Dynamic)[0].Range, Tolerance);
			Assert.AreEqual(PointData(12f).Pack(), _store.GetPointLights(LightTransformMode.Dynamic)[0]);
		}

		[Test]
		public void FakePointLight_ChangingOverrideStore_MovesLightBetweenStores()
		{
			var other = Track(ScriptableObject.CreateInstance<LightStore>());
			var light = CreateFakePointLight(syncTransform: false);
			light.gameObject.SetActive(true);

			light.OverrideStore = other;

			Assert.AreEqual(0, _store.PointLightCount);
			Assert.AreEqual(1, other.StaticPointLightCount);
		}

		// ---------- Play-mode switch (FulumaLifecycle) ----------

		[Test]
		public void Lifecycle_LeavingMode_ReleasesStores_AndEnteringMode_RestoresEnabledLights()
		{
			var staticLight = CreateFakeSpotLight(syncTransform: false);
			var dynamicLight = CreateFakeSpotLight(syncTransform: true);
			staticLight.gameObject.SetActive(true);
			dynamicLight.gameObject.SetActive(true);

			FulumaLifecycle.OnLeavingMode();

			Assert.IsFalse(_store.IsAllocated, "Leaving a mode must release every store.");
			Assert.AreEqual(0, _store.SpotLightCount);

			FulumaLifecycle.OnEnteredMode();

			Assert.IsTrue(_store.IsAllocated);
			Assert.AreEqual(1, _store.StaticSpotLightCount, "Static light must come back into the static pool.");
			Assert.AreEqual(1, _store.DynamicSpotLightCount, "Dynamic light must come back into the dynamic pool.");

			// Restored lights are fully functional: removal through the component works.
			staticLight.enabled = false;
			dynamicLight.enabled = false;
			Assert.AreEqual(0, _store.SpotLightCount);
		}

		[Test]
		public void Lifecycle_EnteringMode_WithLiveHandles_IsNoOp()
		{
			var light = CreateFakeSpotLight(syncTransform: false);
			light.gameObject.SetActive(true);
			var epoch = _store.Epoch;

			FulumaLifecycle.OnEnteredMode();
			FulumaLifecycle.OnEnteredMode();

			Assert.AreEqual(1, _store.SpotLightCount, "Restoring a live registration must not add a duplicate.");
			Assert.AreEqual(epoch, _store.Epoch);
		}

		[Test]
		public void Lifecycle_DisabledOrDestroyedLights_AreNotRestored()
		{
			var disabled = CreateFakeSpotLight(syncTransform: false);
			var destroyed = CreateFakeSpotLight(syncTransform: true);
			disabled.gameObject.SetActive(true);
			destroyed.gameObject.SetActive(true);
			var clientsBefore = FulumaLifecycle.ClientCount;

			disabled.enabled = false;
			Object.DestroyImmediate(destroyed.gameObject);
			Assert.AreEqual(clientsBefore - 2, FulumaLifecycle.ClientCount, "Disabled and destroyed lights must leave the client list.");

			FulumaLifecycle.OnLeavingMode();
			FulumaLifecycle.OnEnteredMode();

			Assert.AreEqual(0, _store.SpotLightCount);
		}

		[Test]
		public void Lifecycle_LightOnDefaultStore_ComesBack()
		{
			var go = Track(new GameObject("Fuluma Test Default Light"));
			go.AddComponent<FakeSpotLight>();
			var before = LightStore.Default.StaticSpotLightCount;

			FulumaLifecycle.OnLeavingMode();
			Assert.AreEqual(0, LightStore.Default.SpotLightCount);

			FulumaLifecycle.OnEnteredMode();
			Assert.AreEqual(before, LightStore.Default.StaticSpotLightCount);
		}

		[Test]
		public void FakeSpotLight_StaticLight_MovesOnlyOnApplyTransform()
		{
			var light = CreateFakeSpotLight(syncTransform: false);
			light.gameObject.SetActive(true);

			light.transform.position = new Vector3(4f, 0f, 0f);
			AssertPosition(float3.zero, _store.GetSpotLightTransforms(LightTransformMode.Static)[0].Position);

			light.ApplyTransform();
			AssertPosition(new float3(4f, 0f, 0f), _store.GetSpotLightTransforms(LightTransformMode.Static)[0].Position);
		}

		[Test]
		public void FakeSpotLight_ChangingOverrideStore_MovesLightBetweenStores()
		{
			var other = Track(ScriptableObject.CreateInstance<LightStore>());
			var light = CreateFakeSpotLight(syncTransform: true);
			light.gameObject.SetActive(true);

			light.OverrideStore = other;

			Assert.AreEqual(0, _store.SpotLightCount);
			Assert.AreEqual(1, other.DynamicSpotLightCount);
		}

		[Test]
		public void FakeSpotLight_DataSetter_PushesToStore()
		{
			var light = CreateFakeSpotLight(syncTransform: true);
			light.gameObject.SetActive(true);

			light.Data = SpotData(12f);

			Assert.AreEqual(12f, _store.GetSpotLights(LightTransformMode.Dynamic)[0].Range, Tolerance);
		}

		// ---------- Helpers ----------

		/// <summary>
		/// A light of the given kind (spot or point, static or following a new Transform), placed at x.
		/// </summary>
		private LightHandle AddLight(FakeLightType type, LightTransformMode mode, float x)
		{
			var point = new PointLightData { Color = new Color32(255, 255, 255, 255), Intensity = 1f, Range = 2f };
			if (mode == LightTransformMode.Dynamic)
			{
				var transform = CreateTransform(new Vector3(x, 0f, 0f));
				return type == FakeLightType.Point ? _store.AddPointLight(transform, point) : _store.AddSpotLight(transform, SpotData(2f));
			}

			return type == FakeLightType.Point
				? _store.AddPointLight(new float3(x, 0f, 0f), point)
				: _store.AddSpotLight(StaticAt(x), SpotData(2f));
		}

		private int CountOf(FakeLightType type) => type == FakeLightType.Point ? _store.PointLightCount : _store.SpotLightCount;

		private T Track<T>(T obj) where T : Object
		{
			_created.Add(obj);
			return obj;
		}

		private Transform CreateTransform(Vector3 position)
		{
			var go = Track(new GameObject("Fuluma Test Light"));
			go.transform.position = position;
			return go.transform;
		}

		/// <summary>
		/// Creates an inactive light pointing at the test store; activate it to register.
		/// </summary>
		private FakeSpotLight CreateFakeSpotLight(bool syncTransform)
		{
			var go = Track(new GameObject("Fuluma Test FakeSpotLight"));
			go.SetActive(false);

			var light = go.AddComponent<FakeSpotLight>();
			light.OverrideStore = _store;
			light.SyncTransform = syncTransform;
			light.Data = SpotData(1f);

			return light;
		}

		/// <summary>
		/// Creates an inactive point light (range 6) pointing at the test store; activate it to register.
		/// </summary>
		private FakePointLight CreateFakePointLight(bool syncTransform)
		{
			var go = Track(new GameObject("Fuluma Test FakePointLight"));
			go.SetActive(false);

			var light = go.AddComponent<FakePointLight>();
			light.OverrideStore = _store;
			light.SyncTransform = syncTransform;
			light.Data = PointData(6f);

			return light;
		}

		/// <summary>
		/// Every static light was created with position.x == range; swap-back must keep that true.
		/// </summary>
		private void AssertStaticAligned()
		{
			var lights = _store.GetSpotLights(LightTransformMode.Static);
			var transforms = _store.GetSpotLightTransforms(LightTransformMode.Static);

			Assert.AreEqual(lights.Length, transforms.Length);
			for (var i = 0; i < lights.Length; i++)
				Assert.AreEqual(transforms[i].Position.x, lights[i].Range, Tolerance, $"Dense index {i}: transform and data belong to different lights.");
		}
	}
}

using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.URP;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Lazy light profile slices: the store's per-profile light counts, and <see cref="PointLightProfileSlots"/> (which
	/// profiles get a slice, when unused ones are freed, how the slice count follows each
	/// <see cref="LookupTableStrategy"/>), without rendering.
	/// </summary>
	public class PointLightProfileSlotsTests
	{
		private LightStore _store;
		private LightProfile[] _profiles;

		// A field, not a using local: a using variable is read-only, and the struct's updates would land in copies.
		private PointLightProfileSlots _slots;

		[SetUp]
		public void SetUp()
		{
			_slots = new PointLightProfileSlots(Allocator.Persistent);
			_store = ScriptableObject.CreateInstance<LightStore>();
			_profiles = new LightProfile[5];
			for (var i = 0; i < _profiles.Length; i++)
			{
				_profiles[i] = ScriptableObject.CreateInstance<LightProfile>();
				_profiles[i].name = $"Profile {i + 1}";
			}
		}

		[TearDown]
		public void TearDown()
		{
			_slots.Dispose();
			Object.DestroyImmediate(_store);
			foreach (var profile in _profiles)
				Object.DestroyImmediate(profile);
		}

		private LightHandle Add(ushort profile, bool dynamic = false)
		{
			var data = new PointLightData { Color = new Color32(255, 255, 255, 255), Intensity = 1f, Range = 1f, Profile = profile };
			if (dynamic == false)
				return _store.AddPointLight(float3.zero, data);

			var go = new GameObject("Fuluma Profile Test Light") { hideFlags = HideFlags.HideAndDontSave };
			return _store.AddPointLight(go.transform, data);
		}

		// ---------- Store counts ----------

		[Test]
		public void Store_CountsLightsPerProfile_InBothPools()
		{
			var key = _store.PointLightProfileUsageKey;
			Add(2);
			Assert.IsTrue(_store.IsPointLightProfileUsed(2));
			Assert.IsFalse(_store.IsPointLightProfileUsed(0));
			Assert.AreEqual(3, _store.PointLightProfileRange);
			Assert.AreNotEqual(key, _store.PointLightProfileUsageKey, "A first light of a profile changes the key.");

			key = _store.PointLightProfileUsageKey;
			Add(2);
			Assert.AreEqual(key, _store.PointLightProfileUsageKey, "A second light of a used profile changes nothing.");
			var b = Add(2, dynamic: true);

			_store.ClearPointLights();
			b = Add(2, dynamic: true);
			Assert.IsTrue(_store.IsPointLightProfileUsed(2), "A dynamic light counts too.");
			Assert.IsTrue(_store.Remove(b));
			Assert.IsFalse(_store.IsPointLightProfileUsed(2));
			Assert.AreEqual(0, _store.PointLightProfileRange);
		}

		[Test]
		public void Store_SetPointLight_MovesTheCount()
		{
			var handle = Add(1);
			var data = new PointLightData { Color = new Color32(255, 255, 255, 255), Intensity = 1f, Range = 1f, Profile = 4 };
			Assert.IsTrue(_store.SetPointLight(handle, data));

			Assert.IsFalse(_store.IsPointLightProfileUsed(1));
			Assert.IsTrue(_store.IsPointLightProfileUsed(4));

			_store.ClearPointLights();
			Assert.IsFalse(_store.IsPointLightProfileUsed(4));
		}

		// ---------- Slots ----------

		[Test]
		public void OnlyUsedProfilesGetSlices_KeyedByTheProfile()
		{
			Add(0);
			Add(3);
			Add(3);
			Add(9); // past the list: the Scattering settings, like 0

			Assert.IsTrue(_slots.Update(_store, _profiles, 0.0, 15f, LookupTableStrategy.LeastMemory, false));
			Assert.AreEqual(2, _slots.Occupied, "The Scattering settings and profile 3.");
			Assert.AreEqual(2, _slots.Capacity);
			Assert.AreEqual(_slots.Remap[0], _slots.Remap[9], "Profile 0 and an index past the list share one slice.");
			Assert.AreNotEqual(_slots.Remap[0], _slots.Remap[3]);

			// Reordering the list moves no slice: profile 3's asset keeps its slice under its new index.
			var slice = _slots.Remap[3];
			(_profiles[1], _profiles[2]) = (_profiles[2], _profiles[1]);
			Assert.IsTrue(_slots.Update(_store, _profiles, 0.0, 15f, LookupTableStrategy.LeastMemory, false));
			Assert.AreEqual(slice, _slots.Remap[2], "The asset now at entry 2 (index 2) keeps its slice.");
		}

		[Test]
		public void UnusedSlices_WaitForTheReleaseDelay_UnlessReleasedExplicitly()
		{
			var light = Add(2);
			Add(0);
			_slots.Update(_store, _profiles, 0.0, 15f, LookupTableStrategy.LeastMemory, false);
			Assert.AreEqual(2, _slots.Occupied);

			_store.Remove(light);
			_slots.Update(_store, _profiles, 10.0, 15f, LookupTableStrategy.LeastMemory, false);
			Assert.AreEqual(2, _slots.Occupied, "Within the delay the slice stays.");

			_slots.Update(_store, _profiles, 15.0, 15f, LookupTableStrategy.LeastMemory, false);
			Assert.AreEqual(1, _slots.Occupied, "Past the delay it is freed.");
			Assert.AreEqual(1, _slots.Capacity);

			// Explicitly: at once.
			light = Add(4);
			_slots.Update(_store, _profiles, 20.0, 15f, LookupTableStrategy.LeastMemory, false);
			_store.Remove(light);
			_slots.Update(_store, _profiles, 20.5, 15f, LookupTableStrategy.LeastMemory, true);
			Assert.AreEqual(1, _slots.Occupied);
		}

		[Test]
		public void FewerRebuilds_DoublesAndShrinksAtAQuarter()
		{
			var lights = new LightHandle[5];
			for (var i = 0; i < 5; i++)
				lights[i] = Add((ushort)(i + 1));

			_slots.Update(_store, _profiles, 0.0, 0f, LookupTableStrategy.FewerRebuilds, false);
			Assert.AreEqual(5, _slots.Occupied);
			Assert.AreEqual(8, _slots.Capacity, "Doubled to the next power of two.");

			// Down to 3 used: more than a quarter of 8, the capacity stays and the freed slices are reused.
			_store.Remove(lights[0]);
			_store.Remove(lights[1]);
			Assert.IsTrue(_slots.Update(_store, _profiles, 1.0, 0f, LookupTableStrategy.FewerRebuilds, false));
			Assert.AreEqual(3, _slots.Occupied);
			Assert.AreEqual(8, _slots.Capacity);

			Add(1);
			_slots.Update(_store, _profiles, 2.0, 0f, LookupTableStrategy.FewerRebuilds, false);
			Assert.AreEqual(8, _slots.Capacity, "A new profile takes a free slice.");

			// Down to 2 of 8 (a quarter): shrinks to 2.
			_store.ClearPointLights();
			Add(4);
			Add(5);
			_slots.Update(_store, _profiles, 3.0, 0f, LookupTableStrategy.FewerRebuilds, false);
			Assert.AreEqual(2, _slots.Occupied);
			Assert.AreEqual(2, _slots.Capacity);

			// No lights: no slices at all.
			_store.ClearPointLights();
			_slots.Update(_store, _profiles, 4.0, 0f, LookupTableStrategy.FewerRebuilds, false);
			Assert.AreEqual(0, _slots.Capacity);
		}

		[Test]
		public void LeastMemory_HoldsExactlyTheUsedSlices()
		{
			for (var i = 0; i < 5; i++)
				Add((ushort)(i + 1));

			_slots.Update(_store, _profiles, 0.0, 0f, LookupTableStrategy.LeastMemory, false);
			Assert.AreEqual(5, _slots.Capacity);

			var described = new PointLightChordSlice[_slots.Capacity];
			var used = new bool[_slots.Capacity];
			_slots.Describe(_profiles, new PointLightChordModel(0.3f, DistanceFalloff.RangeScaled, LampGlare.None), described, used);
			for (var i = 0; i < 5; i++)
			{
				Assert.IsTrue(used[i]);
				Assert.AreSame(_profiles[i], described[_slots.Remap[i + 1]].Profile, $"Profile {i + 1}'s slice.");
			}
		}
	}
}

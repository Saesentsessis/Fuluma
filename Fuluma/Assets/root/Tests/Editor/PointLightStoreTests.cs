using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Point lights in a <see cref="LightStore"/>: adding, moving, changing and removing them in both pools, the
	/// dynamic sync, culling spheres (dark lights included), clip box references, and that they live beside spot lights
	/// without disturbing them.
	/// </summary>
	public class PointLightStoreTests
	{
		private const float Tolerance = 1e-4f;

		private static PointLightData PointData(float range, byte alpha = 255, float intensity = 1f) => new()
		{
			Color = new Color32(255, 255, 255, alpha),
			Intensity = intensity,
			Range = range
		};

		private static void AssertPosition(float3 expected, float3 actual, string message = null)
		{
			Assert.AreEqual(expected.x, actual.x, Tolerance, message);
			Assert.AreEqual(expected.y, actual.y, Tolerance, message);
			Assert.AreEqual(expected.z, actual.z, Tolerance, message);
		}

		private readonly List<Object> _created = new();
		private LightStore _store;

		[SetUp]
		public void SetUp() => _store = Track(ScriptableObject.CreateInstance<LightStore>());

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

		// ---------- Static pool ----------

		[Test]
		public void AddStatic_StoresPositionRangeAndPackedData()
		{
			var handle = _store.AddPointLight(new float3(1f, 2f, 3f), PointData(4f, alpha: 128, intensity: 2f));

			Assert.AreEqual(FakeLightType.Point, handle.Type);
			Assert.AreEqual(LightTransformMode.Static, handle.Mode);
			Assert.IsTrue(_store.Contains(handle));
			Assert.AreEqual(1, _store.PointLightCount);
			Assert.AreEqual(1, _store.StaticPointLightCount);
			Assert.AreEqual(0, _store.SpotLightCount);

			var transform = _store.GetPointLightTransforms(LightTransformMode.Static)[0];
			AssertPosition(new float3(1f, 2f, 3f), transform.Position);
			Assert.AreEqual(4f, transform.Range);

			var light = _store.GetPointLights(LightTransformMode.Static)[0];
			Assert.AreEqual(2f, (float)light.Intensity);
			Assert.AreEqual(128u, light.PackedColor >> 24, "Alpha in the highest byte.");
			Assert.AreEqual(0, light.Spare0);
		}

		[Test]
		public void CullingSphere_IsPositionAndRange_OrDarkForLightsThatEmitNothing()
		{
			_store.AddPointLight(new float3(1f, 0f, 0f), PointData(3f));
			var dark = _store.AddPointLight(new float3(2f, 0f, 0f), PointData(3f, alpha: 0));
			_store.AddPointLight(new float3(3f, 0f, 0f), PointData(3f, intensity: 0f));

			_store.GetPointLightCullingInput(LightTransformMode.Static, out var spheres, out _);
			Assert.AreEqual(new float4(1f, 0f, 0f, 3f), spheres[0]);
			Assert.AreEqual(SpotLightCullingData.DarkRadius, spheres[1].w, "Zero alpha");
			Assert.AreEqual(SpotLightCullingData.DarkRadius, spheres[2].w, "Zero intensity");

			// Lighting it up gives it its range back; moving it keeps the radius.
			Assert.IsTrue(_store.SetPointLight(dark, PointData(5f)));
			Assert.IsTrue(_store.SetPointLightPosition(dark, new float3(7f, 0f, 0f)));
			_store.GetPointLightCullingInput(LightTransformMode.Static, out spheres, out _);
			Assert.AreEqual(new float4(7f, 0f, 0f, 5f), spheres[1]);
		}

		[Test]
		public void SetPointLight_UpdatesRangeInTheTransform_AndMarksBothDirty()
		{
			var handle = _store.AddPointLight(float3.zero, PointData(1f));
			_store.ConsumePointLightDirtyRanges(LightTransformMode.Static, out _, out _);

			Assert.IsTrue(_store.SetPointLight(handle, PointData(6f, intensity: 3f)));

			Assert.AreEqual(6f, _store.GetPointLightTransforms(LightTransformMode.Static)[0].Range);
			Assert.AreEqual(3f, (float)_store.GetPointLights(LightTransformMode.Static)[0].Intensity);

			_store.ConsumePointLightDirtyRanges(LightTransformMode.Static, out var transforms, out var lights);
			Assert.AreEqual(1, transforms.Length, "The range lives in the transform record.");
			Assert.AreEqual(1, lights.Length);
		}

		[Test]
		public void RemoveStatic_SwapsBack_AndKeepsTransformsAlignedWithData()
		{
			var handles = new LightHandle[4];
			for (var i = 0; i < handles.Length; i++)
				handles[i] = _store.AddPointLight(new float3(i, 0f, 0f), PointData(i + 1f));

			Assert.IsTrue(_store.Remove(handles[1]));
			Assert.IsFalse(_store.Contains(handles[1]));
			Assert.IsFalse(_store.Remove(handles[1]), "Already removed.");
			Assert.AreEqual(3, _store.PointLightCount);

			var transforms = _store.GetPointLightTransforms(LightTransformMode.Static);
			_store.GetPointLightCullingInput(LightTransformMode.Static, out var spheres, out _);
			for (var i = 0; i < transforms.Length; i++)
			{
				// Light i was added at x = i with range i + 1.
				Assert.AreEqual(transforms[i].Position.x + 1f, transforms[i].Range, Tolerance, $"Dense index {i}");
				Assert.AreEqual(transforms[i].Position.x, spheres[i].x, Tolerance, $"Sphere {i}");
			}

			foreach (var handle in new[] { handles[0], handles[2], handles[3] })
				Assert.IsTrue(_store.Contains(handle));
		}

		[Test]
		public void SetPointLightPositions_MovesOnlyLiveStaticPointLights()
		{
			var a = _store.AddPointLight(float3.zero, PointData(1f));
			var b = _store.AddPointLight(float3.zero, PointData(1f));
			var spot = _store.AddSpotLight(new Placement { Rotation = quaternion.identity }, SpotLightData.Default);
			var dynamic = _store.AddPointLight(CreateTransform(Vector3.zero), PointData(1f));

			using var handles = new NativeArray<LightHandle>(new[] { a, spot, dynamic, b, LightHandle.Null }, Allocator.TempJob);
			using var positions = new NativeArray<float3>(new[]
			{
				new float3(1f, 0f, 0f), new float3(2f, 0f, 0f), new float3(3f, 0f, 0f), new float3(4f, 0f, 0f), new float3(5f, 0f, 0f)
			}, Allocator.TempJob);

			Assert.AreEqual(2, _store.SetPointLightPositions(handles, positions));

			var transforms = _store.GetPointLightTransforms(LightTransformMode.Static);
			AssertPosition(new float3(1f, 0f, 0f), transforms[0].Position);
			AssertPosition(new float3(4f, 0f, 0f), transforms[1].Position);
			Assert.AreEqual(1f, transforms[1].Range, "Moving keeps the range.");
			AssertPosition(float3.zero, _store.GetSpotLightTransforms(LightTransformMode.Static)[0].Position, "The spot light is untouched.");
		}

		// ---------- Dynamic pool ----------

		[Test]
		public void AddDynamic_CapturesInitialPosition_AndRejectsSetPosition()
		{
			var handle = _store.AddPointLight(CreateTransform(new Vector3(1f, 2f, 3f)), PointData(2f));

			Assert.AreEqual(LightTransformMode.Dynamic, handle.Mode);
			Assert.AreEqual(1, _store.DynamicPointLightCount);
			AssertPosition(new float3(1f, 2f, 3f), _store.GetPointLightTransforms(LightTransformMode.Dynamic)[0].Position);
			Assert.IsFalse(_store.SetPointLightPosition(handle, new float3(9f, 0f, 0f)));
			Assert.Throws<System.ArgumentNullException>(() => _store.AddPointLight((Transform)null, PointData(1f)));
		}

		[Test]
		public void DynamicSync_FollowsTransforms_AfterSwapBackRemoval_KeepingRanges()
		{
			var transforms = new Transform[4];
			var handles = new LightHandle[4];
			for (var i = 0; i < transforms.Length; i++)
			{
				transforms[i] = CreateTransform(new Vector3(i, 0f, 0f));
				handles[i] = _store.AddPointLight(transforms[i], PointData(i + 1f));
			}

			Assert.IsTrue(_store.Remove(handles[0]));

			// Move every surviving light to x = 10 * range, so the sync result is checkable against its data.
			for (var i = 1; i < transforms.Length; i++)
				transforms[i].position = new Vector3(10f * (i + 1), 0f, 0f);

			_store.ScheduleDynamicPointLightSync();
			_store.CompletePointLightJobs(LightTransformMode.Dynamic);

			var packed = _store.GetPointLightTransforms(LightTransformMode.Dynamic);
			_store.GetPointLightCullingInput(LightTransformMode.Dynamic, out var spheres, out _);
			Assert.AreEqual(3, packed.Length);
			for (var i = 0; i < packed.Length; i++)
			{
				Assert.AreEqual(10f * packed[i].Range, packed[i].Position.x, Tolerance, $"Dense index {i} is out of sync with its Transform.");
				Assert.AreEqual(new float4(packed[i].Position, packed[i].Range), spheres[i], $"Sphere {i}");
			}
		}

		[Test]
		public void RemoveDynamic_WhileSyncIsPending_CompletesSyncFirst()
		{
			var a = _store.AddPointLight(CreateTransform(Vector3.zero), PointData(1f));
			_store.AddPointLight(CreateTransform(Vector3.one), PointData(1f));

			_store.ScheduleDynamicPointLightSync();

			// Would throw a job-safety exception if the store did not complete the pending sync.
			Assert.IsTrue(_store.Remove(a));
			Assert.AreEqual(1, _store.DynamicPointLightCount);
		}

		// ---------- Next to spot lights ----------

		[Test]
		public void SpotAndPointHandles_AreNotInterchangeable()
		{
			var spot = _store.AddSpotLight(new Placement { Rotation = quaternion.identity }, SpotLightData.Default);
			var point = _store.AddPointLight(float3.zero, PointData(1f));

			// Both are the first light of their static pool: same slot, different type.
			Assert.AreEqual(spot.Slot, point.Slot);
			Assert.IsFalse(_store.SetPointLight(spot, PointData(2f)));
			Assert.IsFalse(_store.SetSpotLight(point, SpotLightData.Default));
			Assert.IsFalse(_store.SetPointLightPosition(spot, float3.zero));

			Assert.IsTrue(_store.Remove(point));
			Assert.IsTrue(_store.Contains(spot), "Removing the point light left the spot light alone.");
			Assert.AreEqual(1, _store.SpotLightCount);
		}

		[Test]
		public void Clear_RemovesPointLights_AndClearPointLights_KeepsSpotLights()
		{
			var spot = _store.AddSpotLight(new Placement { Rotation = quaternion.identity }, SpotLightData.Default);
			var point = _store.AddPointLight(float3.zero, PointData(1f));
			var dynamicPoint = _store.AddPointLight(CreateTransform(Vector3.zero), PointData(1f));

			_store.ClearPointLights();
			Assert.AreEqual(0, _store.PointLightCount);
			Assert.IsFalse(_store.Contains(point));
			Assert.IsFalse(_store.Contains(dynamicPoint));
			Assert.IsTrue(_store.Contains(spot));

			_store.AddPointLight(float3.zero, PointData(1f));
			_store.Clear();
			Assert.AreEqual(0, _store.PointLightCount);
			Assert.AreEqual(0, _store.SpotLightCount);
		}

		[Test]
		public void HandleFromOneStore_IsRejectedByAnother()
		{
			var other = Track(ScriptableObject.CreateInstance<LightStore>());
			var handle = _store.AddPointLight(float3.zero, PointData(1f));
			other.AddPointLight(float3.zero, PointData(1f));

			Assert.IsFalse(other.Contains(handle));
			Assert.IsFalse(other.SetPointLight(handle, PointData(2f)));
		}

		// ---------- Clip boxes ----------

		[Test]
		public void ClipBoxes_AreSetAndRead_AndDroppedWhenTheBoxIsRemoved()
		{
			var light = _store.AddPointLight(float3.zero, PointData(5f));
			var box = _store.AddClipBox(new Placement { Rotation = quaternion.identity }, new ClipBoxData { Size = Vector3.one });

			Assert.IsTrue(_store.SetClipBoxes(light, new[] { new ClipBoxReference(box, ClipBoxRole.Subtract) }));

			var read = new ClipBoxReference[LightStore.MaxClipBoxesPerLight];
			Assert.IsTrue(_store.TryGetClipBoxes(light, read, out var count));
			Assert.AreEqual(1, count);
			Assert.AreEqual(box, read[0].Handle);
			Assert.AreEqual(ClipBoxRole.Subtract, read[0].Role);

			// The removal is queued (the store has lights) and dropped from the references before they are read.
			Assert.IsTrue(_store.Remove(box));
			Assert.AreEqual(1, _store.PendingClipBoxRemovals);
			var references = _store.GetPointLightClipBoxReferences(LightTransformMode.Static);
			Assert.AreEqual(0, _store.PendingClipBoxRemovals);
			Assert.AreEqual(PackedClipBoxReferences.Empty, references[0]);
		}

		/// <summary>
		/// Several point lights in both pools, each with its own set of boxes; then lights are removed from the middle of
		/// each pool (the last light is swapped into the gap, and its references must move with it) and boxes are removed
		/// (the references to them are dropped lazily, the remaining ones moving down in order). Every surviving light must
		/// read exactly its own boxes, through the API and in the packed (GPU) list at its own index. Point twin of
		/// <c>ClipBoxStoreTests.RemovingALight_KeepsReferencesAlignedWithTheLights</c> and
		/// <c>RemovingABox_DropsItFromEveryLight_AndKeepsTheOtherReferencesFirst</c>; the point pool keeps its own
		/// reference list.
		/// <para>Guards a point light clipped by the boxes of the light that used to sit at its index, or by a box that
		/// was removed.</para>
		/// </summary>
		[Test]
		public void PointLights_KeepClipBoxReferencesAligned_ThroughRemovalsOfLightsAndBoxes()
		{
			var boxes = new ClipBoxHandle[5];
			for (var i = 0; i < boxes.Length; i++)
				boxes[i] = _store.AddClipBox(new Placement { Position = new Vector3(i, 0f, 0f), Rotation = quaternion.identity }, new ClipBoxData { Size = Vector3.one });

			// Light i (range i + 1, which identifies it in the arrays) references boxes by this table; even lights are
			// static, odd ones dynamic.
			var table = new[]
			{
				new[] { 0 }, new[] { 1, 2 }, new int[0], new[] { 3 }, new[] { 0, 1, 2, 3 }, new[] { 4, 0 }, new[] { 2, 4 },
				new[] { 1 }, new[] { 3, 2, 1 }, new[] { 4 }
			};
			var expected = new List<(LightHandle handle, float range, List<ClipBoxReference> references)>();

			for (var i = 0; i < table.Length; i++)
			{
				var range = i + 1f;
				var handle = i % 2 == 0
					? _store.AddPointLight(new float3(i, 0f, 0f), PointData(range))
					: _store.AddPointLight(CreateTransform(new Vector3(i, 0f, 0f)), PointData(range));

				var references = new List<ClipBoxReference>();
				for (var b = 0; b < table[i].Length; b++)
					references.Add(new ClipBoxReference(boxes[table[i][b]], b % 2 == 0 ? ClipBoxRole.Keep : ClipBoxRole.Subtract));

				Assert.IsTrue(_store.SetClipBoxes(handle, references.ToArray()));
				expected.Add((handle, range, references));
			}

			void RemoveLight(int index)
			{
				Assert.IsTrue(_store.Remove(expected[index].handle));
				expected.RemoveAt(index);
			}

			void RemoveBox(int box)
			{
				Assert.IsTrue(_store.Remove(boxes[box]));
				foreach (var light in expected)
					light.references.RemoveAll(reference => reference.Handle == boxes[box]);
			}

			void Verify(string when)
			{
				var read = new ClipBoxReference[LightStore.MaxClipBoxesPerLight];
				foreach (var (handle, range, references) in expected)
				{
					Assert.IsTrue(_store.TryGetClipBoxes(handle, read, out var count), $"{when}: light with range {range}.");
					Assert.AreEqual(references.Count, count, $"{when}: box count of the light with range {range}.");
					for (var i = 0; i < count; i++)
						Assert.AreEqual(references[i], read[i], $"{when}: box {i} of the light with range {range}.");

					// The packed list, at the index where the light's transform record is.
					var transforms = _store.GetPointLightTransforms(handle.Mode);
					var packed = _store.GetPointLightClipBoxReferences(handle.Mode);
					Assert.AreEqual(transforms.Length, packed.Length, $"{when}: one reference record per light ({handle.Mode}).");

					var dense = -1;
					for (var i = 0; i < transforms.Length; i++)
					{
						if (transforms[i].Range == range)
							dense = i;
					}

					Assert.GreaterOrEqual(dense, 0, $"{when}: the light with range {range} is in its pool.");
					Assert.AreEqual(references.Count, packed[dense].UsedCount, $"{when}: packed box count of the light with range {range}.");
					for (var i = 0; i < references.Count; i++)
					{
						Assert.AreEqual(PackedClipBoxReferences.Encode(references[i].Handle.Slot.Index, references[i].Role), packed[dense][i],
							$"{when}: packed box {i} of the light with range {range} (dense index {dense}).");
					}
				}

				Assert.AreEqual(0, _store.PendingClipBoxRemovals, $"{when}: reading the packed lists flushes the queued removals.");
			}

			Verify("at the start");

			// The first static and the first dynamic light: the last of each pool is swapped into its place.
			RemoveLight(0);
			RemoveLight(0);
			Verify("after removing the first light of each pool");

			// A box used by many lights, in different slots.
			RemoveBox(2);
			Assert.Greater(_store.PendingClipBoxRemovals, 0, "The removal is queued while the store has lights.");
			Verify("after removing box 2");

			// A box removal still queued when lights are removed.
			RemoveBox(0);
			RemoveLight(1);
			RemoveLight(1);
			Verify("after removing box 0 and two more lights");

			// A new box takes a freed index; the lights that referenced the old box at that index don't get it.
			var reused = _store.AddClipBox(new Placement { Rotation = quaternion.identity }, new ClipBoxData { Size = Vector3.one });
			Assert.That(reused.Slot.Index, Is.EqualTo(boxes[2].Slot.Index).Or.EqualTo(boxes[0].Slot.Index), "The new box should reuse a freed index.");
			Verify("after a new box reused an index");

			RemoveBox(1);
			RemoveBox(3);
			RemoveBox(4);
			Verify("after removing every original box");
			foreach (var light in expected)
				Assert.AreEqual(0, light.references.Count);
		}

		[Test]
		public void ClearClipBoxes_EmptiesPointLightReferences()
		{
			var light = _store.AddPointLight(float3.zero, PointData(5f));
			var box = _store.AddClipBox(new Placement { Rotation = quaternion.identity }, new ClipBoxData { Size = Vector3.one });
			_store.SetClipBoxes(light, new[] { new ClipBoxReference(box, ClipBoxRole.Keep) });

			_store.ClearClipBoxes();

			Assert.AreEqual(PackedClipBoxReferences.Empty, _store.GetPointLightClipBoxReferences(LightTransformMode.Static)[0]);
		}

		// ---------- Light profile usage (which profiles get a lookup table slice) ----------

		[Test]
		public void ProfileUsage_CountsLightsPerProfile_InBothPools()
		{
			var profile = Track(ScriptableObject.CreateInstance<LightProfile>());
			var lights = new[]
			{
				_store.AddPointLight(float3.zero, PointData(1f)), _store.AddPointLight(float3.zero, PointData(1f)),
				_store.AddPointLight(float3.zero, PointData(1f))
			};
			var key = _store.PointLightProfileUsageKey;
			Assert.IsTrue(_store.SetProfile(lights[0], profile));
			var slot = _store.ProfileSlotOf(profile);
			Assert.Greater(slot, 0);
			Assert.IsTrue(_store.IsPointLightProfileUsed(slot));
			Assert.IsTrue(_store.IsPointLightProfileUsed(0), "Two lights without a profile left.");
			Assert.AreEqual(slot + 1, _store.PointLightProfileRange);
			Assert.AreNotEqual(key, _store.PointLightProfileUsageKey, "A first light of a profile changes the key.");

			key = _store.PointLightProfileUsageKey;
			Assert.IsTrue(_store.SetProfile(lights[1], profile));
			Assert.AreEqual(key, _store.PointLightProfileUsageKey, "A second light of a used profile changes nothing.");

			_store.ClearPointLights();
			var dynamicLight = AddWithProfile(profile, dynamic: true);
			Assert.AreEqual(slot, _store.ProfileSlotOf(profile), "Freed only at the next upload: the same slot.");
			Assert.IsTrue(_store.IsPointLightProfileUsed(slot), "A dynamic light counts too.");
			Assert.IsTrue(_store.Remove(dynamicLight));
			Assert.IsFalse(_store.IsPointLightProfileUsed(slot));
			Assert.AreEqual(0, _store.PointLightProfileRange);
		}

		[Test]
		public void ProfileUsage_SetProfile_MovesTheCount_AndSetPointLightKeepsIt()
		{
			var first = Track(ScriptableObject.CreateInstance<LightProfile>());
			var second = Track(ScriptableObject.CreateInstance<LightProfile>());
			var handle = AddWithProfile(first);
			Assert.IsTrue(_store.SetProfile(handle, second));

			Assert.IsFalse(_store.IsPointLightProfileUsed(_store.ProfileSlotOf(first)));
			Assert.IsTrue(_store.IsPointLightProfileUsed(_store.ProfileSlotOf(second)));

			Assert.IsTrue(_store.SetPointLight(handle, PointData(3f)));
			Assert.IsTrue(_store.TryGetProfile(handle, out var kept));
			Assert.AreSame(second, kept, "New data keeps the light's profile.");

			_store.ClearPointLights();
			Assert.IsFalse(_store.IsPointLightProfileUsed(_store.ProfileSlotOf(second)));
		}

		// ---------- Helpers ----------

		private LightHandle AddWithProfile(LightProfile profile, bool dynamic = false)
		{
			var data = PointData(1f);
			var handle = dynamic ? _store.AddPointLight(CreateTransform(Vector3.zero), data) : _store.AddPointLight(float3.zero, data);
			Assert.IsTrue(_store.SetProfile(handle, profile));
			return handle;
		}

		private T Track<T>(T obj) where T : Object
		{
			_created.Add(obj);
			return obj;
		}

		private Transform CreateTransform(Vector3 position)
		{
			var go = Track(new GameObject("Fuluma Test Point Light"));
			go.transform.position = position;
			return go.transform;
		}
	}
}

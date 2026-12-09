using System;
using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Rendering.Buffers;
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	public class ClipBoxStoreTests
	{
		private const float Tolerance = 1e-4f;

		// ---------- Helpers ----------

		private static Placement PlacementAt(float3 position)
			=> new() { Position = position, Rotation = Quaternion.identity };

		/// <summary>
		/// Every corner of the box (given by <paramref name="cornerToWorld"/> from a corner in {-1, 1}³) maps to that
		/// corner, the center maps to 0, and points just inside / outside along each axis are classified correctly.
		/// </summary>
		private static void AssertCornersOnUnitCube(PackedClipBoxData packed, Func<float3, float3> cornerToWorld)
		{
			for (var x = -1; x <= 1; x += 2)
			for (var y = -1; y <= 1; y += 2)
			for (var z = -1; z <= 1; z += 2)
			{
				var corner = new float3(x, y, z);
				var mapped = packed.ToBox(cornerToWorld(corner));
				Assert.That(math.distance(mapped, corner), Is.LessThan(Tolerance), $"Corner {corner} mapped to {mapped}.");
			}

			Assert.That(math.length(packed.ToBox(cornerToWorld(float3.zero))), Is.LessThan(Tolerance));
			Assert.IsTrue(packed.Contains(cornerToWorld(new float3(0.99f, -0.99f, 0.5f))));
			Assert.IsFalse(packed.Contains(cornerToWorld(new float3(1.01f, 0f, 0f))));
			Assert.IsFalse(packed.Contains(cornerToWorld(new float3(0f, -1.01f, 0f))));
			Assert.IsFalse(packed.Contains(cornerToWorld(new float3(0f, 0f, 1.01f))));
		}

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

		// ---------- Allocation ----------

		[Test]
		public void StoreWithoutBoxes_AllocatesClipBoxMemoryWithTheLights()
		{
			Assert.IsFalse(_store.GetClipBoxes().IsCreated, "Nothing before the first add.");

			var light = _store.AddSpotLight(PlacementAt(float3.zero), SpotLightData.Default);
			_store.AddSpotLight(Track(new GameObject()).transform, SpotLightData.Default);

			Assert.AreEqual(0, _store.ClipBoxCount);
			Assert.IsTrue(_store.GetClipBoxes().IsCreated);
			Assert.AreEqual(1, _store.GetSpotLightClipBoxReferences(LightTransformMode.Static).Length);
			Assert.AreEqual(1, _store.GetSpotLightClipBoxReferences(LightTransformMode.Dynamic).Length);
			Assert.IsTrue(_store.SetClipBoxes(light, ReadOnlySpan<ClipBoxReference>.Empty));
			Assert.AreEqual(PackedClipBoxReferences.Empty, _store.GetSpotLightClipBoxReferences(LightTransformMode.Static)[0]);
		}

		[Test]
		public void References_AreIndexAlignedWithTheLights()
		{
			var first = _store.AddSpotLight(PlacementAt(float3.zero), SpotLightData.Default);
			var second = _store.AddSpotLight(PlacementAt(new float3(1f, 0f, 0f)), SpotLightData.Default);
			var box = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);

			Assert.IsTrue(_store.SetClipBoxes(second, new[] { ClipBoxReference.Keep(box) }));

			var references = _store.GetSpotLightClipBoxReferences(LightTransformMode.Static);
			Assert.AreEqual(2, references.Length);
			Assert.AreEqual(PackedClipBoxReferences.Empty, references[0], "Lights without boxes have empty references.");
			Assert.AreEqual(1, references[1].UsedCount);
			Assert.AreEqual(0, _store.GetSpotLightClipBoxReferences(LightTransformMode.Dynamic).Length);

			// Lights added afterwards get empty references too.
			var third = _store.AddSpotLight(PlacementAt(float3.zero), SpotLightData.Default);
			Assert.AreEqual(3, _store.GetSpotLightClipBoxReferences(LightTransformMode.Static).Length);
			Assert.IsTrue(_store.TryGetClipBoxes(third, new ClipBoxReference[4], out var count));
			Assert.AreEqual(0, count);
			Assert.IsTrue(_store.TryGetClipBoxes(first, new ClipBoxReference[4], out count));
			Assert.AreEqual(0, count);
		}

		// ---------- Packing ----------

		[Test]
		public void StaticBox_MapsItsCornersOntoTheUnitCube()
		{
			var placement = new Placement
			{
				Position = new Vector3(1f, 2f, 3f),
				Rotation = Quaternion.Euler(10f, 30f, -20f)
			};
			var shape = new ClipBoxData { Center = new Vector3(0.5f, -1f, 2f), Size = new Vector3(2f, 4f, 6f) };

			var handle = _store.AddClipBox(placement, shape);
			var packed = _store.GetClipBoxes()[handle.Slot.Index];

			var toWorld = float4x4.TRS(placement.Position, placement.Rotation, new float3(1f));
			AssertCornersOnUnitCube(packed, corner => math.transform(toWorld, (float3)shape.Center + corner * (float3)shape.Size * 0.5f));
		}

		[Test]
		public void DynamicBox_FollowsItsTransform_ScaleAndShearIncluded()
		{
			// A rotated child under a non-uniformly scaled parent: a sheared box.
			var parent = Track(new GameObject("Parent")).transform;
			parent.SetPositionAndRotation(new Vector3(-2f, 1f, 4f), Quaternion.Euler(0f, 25f, 0f));
			parent.localScale = new Vector3(2f, 0.5f, 3f);
			var child = Track(new GameObject("Child")).transform;
			child.SetParent(parent, false);
			child.localRotation = Quaternion.Euler(35f, 0f, 15f);
			child.localPosition = new Vector3(0.3f, 1f, -0.2f);

			var shape = new ClipBoxData { Center = new Vector3(0f, 0.25f, 0f), Size = new Vector3(1f, 2f, 0.5f) };
			var handle = _store.AddClipBox(child, shape);

			AssertCornersOnUnitCube(_store.GetClipBoxes()[handle.Slot.Index],
				corner => (float3)child.TransformPoint(shape.Center + Vector3.Scale(corner, shape.Size) * 0.5f));

			// Moved: the sync re-packs it.
			child.localPosition += new Vector3(1f, -2f, 0.5f);
			parent.Rotate(0f, 40f, 10f);
			_store.ScheduleDynamicClipBoxSync().Complete();

			AssertCornersOnUnitCube(_store.GetClipBoxes()[handle.Slot.Index],
				corner => (float3)child.TransformPoint(shape.Center + Vector3.Scale(corner, shape.Size) * 0.5f));
		}

		[Test]
		public void DegenerateBox_ContainsNothing()
		{
			var flat = _store.AddClipBox(PlacementAt(float3.zero), new ClipBoxData { Size = new Vector3(1f, 0f, 1f) });
			Assert.IsFalse(_store.GetClipBoxes()[flat.Slot.Index].Contains(float3.zero));

			var transform = Track(new GameObject()).transform;
			transform.localScale = new Vector3(1f, 1f, 0f);
			var squashed = _store.AddClipBox(transform, ClipBoxData.Default);
			Assert.IsFalse(_store.GetClipBoxes()[squashed.Slot.Index].Contains(float3.zero));
		}

		[Test]
		public void SetShapeAndTransform_RepackTheBox()
		{
			var handle = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);
			Assert.IsTrue(_store.GetClipBoxes()[handle.Slot.Index].Contains(new float3(0.4f, 0f, 0f)));

			Assert.IsTrue(_store.SetClipBoxShape(handle, new ClipBoxData { Size = new Vector3(0.5f, 1f, 1f) }));
			Assert.IsFalse(_store.GetClipBoxes()[handle.Slot.Index].Contains(new float3(0.4f, 0f, 0f)));

			Assert.IsTrue(_store.SetClipBoxPlacement(handle, PlacementAt(new float3(10f, 0f, 0f))));
			Assert.IsTrue(_store.GetClipBoxes()[handle.Slot.Index].Contains(new float3(10.2f, 0f, 0f)));
			Assert.IsFalse(_store.GetClipBoxes()[handle.Slot.Index].Contains(float3.zero));

			var dynamic = _store.AddClipBox(Track(new GameObject()).transform, ClipBoxData.Default);
			Assert.IsFalse(_store.SetClipBoxPlacement(dynamic, PlacementAt(float3.zero)), "A dynamic box follows its transform.");
			Assert.IsTrue(_store.SetClipBoxShape(dynamic, new ClipBoxData { Size = new Vector3(4f, 4f, 4f) }));
			Assert.IsTrue(_store.GetClipBoxes()[dynamic.Slot.Index].Contains(new float3(1.9f, 0f, 0f)));
		}

		// ---------- Handles ----------

		[Test]
		public void Handles_DieOnRemoval_AndIndicesAreReused()
		{
			Assert.IsFalse(_store.Contains(ClipBoxHandle.Null));
			Assert.IsTrue(ClipBoxHandle.Null.IsNull);

			var a = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);
			var b = _store.AddClipBox(Track(new GameObject()).transform, ClipBoxData.Default);
			Assert.IsTrue(_store.Contains(a));
			Assert.IsTrue(_store.Contains(b));
			Assert.AreEqual(2, _store.ClipBoxCount);
			Assert.AreNotEqual(a.Slot.Index, b.Slot.Index);

			Assert.IsTrue(_store.Remove(a));
			Assert.IsFalse(_store.Contains(a));
			Assert.IsFalse(_store.Remove(a));
			Assert.IsTrue(_store.Contains(b), "Removing one box leaves the others' indices alone.");
			Assert.IsFalse(_store.GetClipBoxes()[a.Slot.Index].Contains(float3.zero), "A removed box becomes an empty hole.");

			var c = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);
			Assert.AreEqual(a.Slot.Index, c.Slot.Index, "The hole is reused.");
			Assert.IsFalse(_store.Contains(a), "The old handle stays dead.");
			Assert.IsTrue(_store.Contains(c));

			// The wrong mode, or another store's handle, never validates.
			Assert.IsFalse(_store.Contains(new ClipBoxHandle(c.Slot, c.Epoch, LightTransformMode.Dynamic)));
			var other = Track(ScriptableObject.CreateInstance<LightStore>());
			Assert.IsFalse(other.Contains(c));
		}

		[Test]
		public void DynamicBoxRemoval_KeepsTheOtherDynamicBoxesInStep()
		{
			var transforms = new Transform[3];
			var handles = new ClipBoxHandle[3];
			for (var i = 0; i < 3; i++)
			{
				transforms[i] = Track(new GameObject()).transform;
				transforms[i].position = new Vector3(i * 10f, 0f, 0f);
				handles[i] = _store.AddClipBox(transforms[i], ClipBoxData.Default);
			}

			Assert.IsTrue(_store.Remove(handles[0]));

			// The last box was swapped into the removed one's dense place; its transform must have moved with it.
			transforms[2].position = new Vector3(100f, 0f, 0f);
			_store.ScheduleDynamicClipBoxSync().Complete();

			Assert.IsTrue(_store.GetClipBoxes()[handles[2].Slot.Index].Contains(new float3(100f, 0f, 0f)));
			Assert.IsTrue(_store.GetClipBoxes()[handles[1].Slot.Index].Contains(new float3(10f, 0f, 0f)));
		}

		[Test]
		public void StoreRelease_KillsBoxHandles()
		{
			var box = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);
			_store.Clear();
			Assert.IsFalse(_store.Contains(box));
			Assert.AreEqual(0, _store.ClipBoxCount);

			box = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);
			Object.DestroyImmediate(_store);
			_store = Track(ScriptableObject.CreateInstance<LightStore>());
			Assert.IsFalse(_store.Contains(box));
		}

		[Test]
		public void BoxCount_IsLimitedTo15BitIndices()
		{
			for (var i = 0; i < LightStore.MaxClipBoxes; i++)
			{
				var handle = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);
				Assert.LessOrEqual(handle.Slot.Index, PackedClipBoxReferences.MaxBoxIndex);
				Assert.AreNotEqual(PackedClipBoxReferences.EmptyBoxIndex, handle.Slot.Index, "A box got the reserved index.");
			}

			Assert.AreEqual(32767, _store.ClipBoxCount);
			Assert.Throws<InvalidOperationException>(() => _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default));
		}

		// ---------- Light references ----------

		[Test]
		public void LightReferences_RoundTrip_WithRoles()
		{
			var light = _store.AddSpotLight(Track(new GameObject()).transform, SpotLightData.Default);
			var keep = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);
			var subtract = _store.AddClipBox(Track(new GameObject()).transform, ClipBoxData.Default);

			var set = new[] { ClipBoxReference.Keep(keep), ClipBoxReference.Subtract(subtract) };
			Assert.IsTrue(_store.SetClipBoxes(light, set));

			var read = new ClipBoxReference[LightStore.MaxClipBoxesPerLight];
			Assert.IsTrue(_store.TryGetClipBoxes(light, read, out var count));
			Assert.AreEqual(2, count);
			Assert.AreEqual(set[0], read[0]);
			Assert.AreEqual(set[1], read[1]);

			// GPU form: index in the low 15 bits, subtract in the top bit, unused slots 0 (the reserved empty box).
			var packed = _store.GetSpotLightClipBoxReferences(LightTransformMode.Dynamic)[0];
			Assert.AreEqual((ushort)keep.Slot.Index, packed[0]);
			Assert.AreEqual((ushort)(subtract.Slot.Index | 0x8000), packed[1]);
			Assert.AreEqual(PackedClipBoxReferences.None, packed[2]);
			Assert.AreEqual(PackedClipBoxReferences.None, packed[3]);

			// An empty span removes them.
			Assert.IsTrue(_store.SetClipBoxes(light, ReadOnlySpan<ClipBoxReference>.Empty));
			Assert.IsTrue(_store.TryGetClipBoxes(light, read, out count));
			Assert.AreEqual(0, count);
		}

		[Test]
		public void LightReferences_RejectDeadHandles_AndTooManyBoxes()
		{
			var light = _store.AddSpotLight(PlacementAt(float3.zero), SpotLightData.Default);
			var boxes = new ClipBoxHandle[5];
			for (var i = 0; i < boxes.Length; i++)
				boxes[i] = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);

			Assert.IsTrue(_store.SetClipBoxes(light, new[] { ClipBoxReference.Keep(boxes[0]) }));

			var five = new ClipBoxReference[5];
			for (var i = 0; i < five.Length; i++)
				five[i] = ClipBoxReference.Keep(boxes[i]);
			Assert.Throws<ArgumentException>(() => _store.SetClipBoxes(light, five));

			_store.Remove(boxes[4]);
			Assert.IsFalse(_store.SetClipBoxes(light, new[] { ClipBoxReference.Keep(boxes[1]), ClipBoxReference.Keep(boxes[4]) }));
			Assert.IsTrue(_store.TryGetClipBoxes(light, new ClipBoxReference[4], out var count));
			Assert.AreEqual(1, count, "A rejected call changes nothing.");

			Assert.IsFalse(_store.SetClipBoxes(LightHandle.Null, new[] { ClipBoxReference.Keep(boxes[0]) }));
			Assert.IsFalse(_store.TryGetClipBoxes(LightHandle.Null, new ClipBoxReference[4], out _));
		}

		[Test]
		public void RemovingABox_DropsItFromEveryLight_AndKeepsTheOtherReferencesFirst()
		{
			var a = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);
			var b = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);
			var c = _store.AddClipBox(Track(new GameObject()).transform, ClipBoxData.Default);

			var staticLight = _store.AddSpotLight(PlacementAt(float3.zero), SpotLightData.Default);
			var dynamicLight = _store.AddSpotLight(Track(new GameObject()).transform, SpotLightData.Default);
			_store.SetClipBoxes(staticLight, new[] { ClipBoxReference.Keep(a), ClipBoxReference.Subtract(b), ClipBoxReference.Keep(c) });
			_store.SetClipBoxes(dynamicLight, new[] { ClipBoxReference.Subtract(b) });

			_store.ConsumeSpotLightClipBoxDirtyRange(LightTransformMode.Static);
			_store.ConsumeSpotLightClipBoxDirtyRange(LightTransformMode.Dynamic);

			Assert.IsTrue(_store.Remove(b));

			var read = new ClipBoxReference[4];
			_store.TryGetClipBoxes(staticLight, read, out var count);
			Assert.AreEqual(2, count);
			Assert.AreEqual(ClipBoxReference.Keep(a), read[0]);
			Assert.AreEqual(ClipBoxReference.Keep(c), read[1]);

			_store.TryGetClipBoxes(dynamicLight, read, out count);
			Assert.AreEqual(0, count);

			Assert.AreEqual(new BufferRange(0, 1), _store.ConsumeSpotLightClipBoxDirtyRange(LightTransformMode.Static));
			Assert.AreEqual(new BufferRange(0, 1), _store.ConsumeSpotLightClipBoxDirtyRange(LightTransformMode.Dynamic));

			// A new box reusing b's index doesn't reach the lights.
			var reused = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);
			Assert.AreEqual(b.Slot.Index, reused.Slot.Index);
			Assert.IsFalse(_store.GetSpotLightClipBoxReferences(LightTransformMode.Static)[0].References(reused.Slot.Index));
		}

		[Test]
		public void RemovingBoxes_DefersTheReferenceCleanup_UntilUploadOrReuse()
		{
			var boxes = new ClipBoxHandle[4];
			for (var i = 0; i < boxes.Length; i++)
				boxes[i] = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);

			var light = _store.AddSpotLight(PlacementAt(float3.zero), SpotLightData.Default);
			_store.SetClipBoxes(light, new[]
			{
				ClipBoxReference.Keep(boxes[0]), ClipBoxReference.Subtract(boxes[1]),
				ClipBoxReference.Keep(boxes[2]), ClipBoxReference.Subtract(boxes[3])
			});

			// Removals only queue.
			_store.Remove(boxes[0]);
			_store.Remove(boxes[2]);
			Assert.AreEqual(2, _store.PendingClipBoxRemovals);

			// Reading skips the removed boxes without flushing.
			var read = new ClipBoxReference[4];
			Assert.IsTrue(_store.TryGetClipBoxes(light, read, out var count));
			Assert.AreEqual(2, count);
			Assert.AreEqual(ClipBoxReference.Subtract(boxes[1]), read[0]);
			Assert.AreEqual(ClipBoxReference.Subtract(boxes[3]), read[1]);
			Assert.AreEqual(2, _store.PendingClipBoxRemovals);

			// The GPU read flushes all of them in one pass.
			var references = _store.GetSpotLightClipBoxReferences(LightTransformMode.Static);
			Assert.AreEqual(0, _store.PendingClipBoxRemovals);
			Assert.AreEqual(2, references[0].UsedCount);

			// So does adding a box (it may reuse a removed index).
			_store.Remove(boxes[1]);
			Assert.AreEqual(1, _store.PendingClipBoxRemovals);
			var reused = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);
			Assert.AreEqual(0, _store.PendingClipBoxRemovals);
			Assert.AreEqual(boxes[1].Slot.Index, reused.Slot.Index);
			Assert.IsFalse(_store.GetSpotLightClipBoxReferences(LightTransformMode.Static)[0].References(reused.Slot.Index));
		}

		[Test]
		public void RemovingBoxes_QueuesNothing_WhenTheStoreHasNoLights()
		{
			var box = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);
			_store.Remove(box);
			Assert.AreEqual(0, _store.PendingClipBoxRemovals);
		}

		[Test]
		public void RemovingALight_KeepsReferencesAlignedWithTheLights()
		{
			var boxes = new ClipBoxHandle[3];
			var lights = new LightHandle[3];
			for (var i = 0; i < 3; i++)
			{
				boxes[i] = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);
				lights[i] = _store.AddSpotLight(PlacementAt(new float3(i, 0f, 0f)), SpotLightData.Default);
				_store.SetClipBoxes(lights[i], new[] { ClipBoxReference.Keep(boxes[i]) });
			}

			Assert.IsTrue(_store.Remove(lights[0]));

			var read = new ClipBoxReference[4];
			for (var i = 1; i < 3; i++)
			{
				Assert.IsTrue(_store.TryGetClipBoxes(lights[i], read, out var count));
				Assert.AreEqual(1, count);
				Assert.AreEqual(boxes[i], read[0].Handle, $"Light {i} lost its own box after the swap-back.");
			}

			Assert.AreEqual(2, _store.GetSpotLightClipBoxReferences(LightTransformMode.Static).Length);
		}

		[Test]
		public void ClearClipBoxes_EmptiesEveryLightsReferences()
		{
			var light = _store.AddSpotLight(PlacementAt(float3.zero), SpotLightData.Default);
			var box = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);
			_store.SetClipBoxes(light, new[] { ClipBoxReference.Keep(box) });

			_store.ClearClipBoxes();

			Assert.IsFalse(_store.Contains(box));
			Assert.AreEqual(0, _store.ClipBoxCount);
			Assert.AreEqual(PackedClipBoxReferences.Empty, _store.GetSpotLightClipBoxReferences(LightTransformMode.Static)[0]);
			Assert.IsTrue(_store.Contains(light), "Lights stay.");
		}

		/// <summary>
		/// Boxes added after <see cref="LightStore.ClearClipBoxes"/>: removals before the clear shuffle the order in which
		/// the slot allocator hands indices out again, so the first new box lands on a non-zero index with empty holes
		/// below it (the only way into <c>ClipBoxArray.EnsureIndex</c>). Every old handle must stay dead even where its
		/// index is reused, each new box must be the one stored at its index, the holes must contain nothing, and lights
		/// must be able to reference the new boxes. Guards a stale handle reaching a new box (the same index after a
		/// clear) and a light clipped by whatever a hole holds.
		/// </summary>
		[Test]
		public void ClearClipBoxes_ThenAdd_KeepsIndicesHandlesAndBoxesConsistent()
		{
			var spot = _store.AddSpotLight(PlacementAt(float3.zero), SpotLightData.Default);
			var point = _store.AddPointLight(float3.zero, PointLightData.Default);

			var old = new ClipBoxHandle[6];
			for (var i = 0; i < old.Length; i++)
				old[i] = _store.AddClipBox(PlacementAt(new float3(i * 10f, 0f, 0f)), ClipBoxData.Default);

			Assert.IsTrue(_store.SetClipBoxes(spot, new[] { ClipBoxReference.Keep(old[5]), ClipBoxReference.Subtract(old[2]) }));
			Assert.IsTrue(_store.SetClipBoxes(point, new[] { ClipBoxReference.Keep(old[4]) }));

			// Each removal swaps the allocator's last live slot into the freed place: the free order is no longer 0, 1, 2...
			Assert.IsTrue(_store.Remove(old[1]));
			Assert.IsTrue(_store.Remove(old[3]));
			Assert.IsTrue(_store.Remove(old[0]));

			_store.ClearClipBoxes();

			Assert.AreEqual(0, _store.ClipBoxCount);
			Assert.AreEqual(1, _store.ClipBoxIndexCount, "Only the reserved empty box's index is in use after a clear.");
			foreach (var handle in old)
				Assert.IsFalse(_store.Contains(handle), "A box from before the clear.");

			var read = new ClipBoxReference[LightStore.MaxClipBoxesPerLight];
			Assert.IsTrue(_store.TryGetClipBoxes(spot, read, out var count));
			Assert.AreEqual(0, count, "The clear empties the lights' references.");
			Assert.IsTrue(_store.TryGetClipBoxes(point, read, out count));
			Assert.AreEqual(0, count);

			// New boxes, each around its own point x = 100 + 10 i (unit cubes: they don't overlap).
			var fresh = new List<ClipBoxHandle>();
			var centers = new List<float3>();
			var indices = new List<int>();

			for (var i = 0; i < 9; i++)
			{
				var center = new float3(100f + i * 10f, 0f, 0f);
				ClipBoxHandle handle;
				if (i % 3 == 2)
				{
					// Every third box follows a Transform.
					var transform = Track(new GameObject()).transform;
					transform.position = center;
					handle = _store.AddClipBox(transform, ClipBoxData.Default);
				}
				else
				{
					handle = _store.AddClipBox(PlacementAt(center), ClipBoxData.Default);
				}

				CollectionAssert.DoesNotContain(indices, handle.Slot.Index, "A live box's index was handed out again.");
				fresh.Add(handle);
				centers.Add(center);
				indices.Add(handle.Slot.Index);

				Assert.AreEqual(fresh.Count, _store.ClipBoxCount);
				Assert.Less(handle.Slot.Index, _store.ClipBoxIndexCount, "The index count covers every live box.");

				// Old handles stay dead, also the ones whose index a new box now has.
				foreach (var stale in old)
					Assert.IsFalse(_store.Contains(stale), $"The handle of old box {stale.Slot.Index} is valid again after {fresh.Count} adds.");

				// Every box so far is the one stored at its index.
				var boxes = _store.GetClipBoxes();
				for (var b = 0; b < fresh.Count; b++)
				{
					Assert.IsTrue(_store.Contains(fresh[b]), $"New box {b}.");
					for (var c = 0; c < centers.Count; c++)
						Assert.AreEqual(b == c, boxes[indices[b]].Contains(centers[c]), $"Box {b} (index {indices[b]}) and the center of box {c}.");
				}

				// Indices without a live box hold a box that contains nothing (the reserved empty box at 0 stays zeros).
				Assert.AreEqual(default(PackedClipBoxData), boxes[PackedClipBoxReferences.EmptyBoxIndex], "The reserved empty box.");
				for (var index = 1; index < _store.ClipBoxIndexCount; index++)
				{
					if (indices.Contains(index))
						continue;

					foreach (var holePoint in centers)
						Assert.IsFalse(boxes[index].Contains(holePoint), $"The hole at index {index} contains a point.");
					for (var o = 0; o < old.Length; o++)
						Assert.IsFalse(boxes[index].Contains(new float3(o * 10f, 0f, 0f)), $"The hole at index {index} still holds old box {o}.");
				}
			}

			TestContext.WriteLine($"Indices after the clear: {string.Join(", ", indices)}");
			Assert.AreNotEqual(1, indices[0],
				"The setup no longer makes the first box after the clear skip indices: this test doesn't reach the holes any more.");

			// Lights reference the new boxes like any others (packed with the new indices).
			var spotBoxes = new[] { ClipBoxReference.Keep(fresh[0]), ClipBoxReference.Subtract(fresh[2]) };
			var pointBoxes = new[] { ClipBoxReference.Subtract(fresh[8]), ClipBoxReference.Keep(fresh[1]) };
			Assert.IsTrue(_store.SetClipBoxes(spot, spotBoxes));
			Assert.IsTrue(_store.SetClipBoxes(point, pointBoxes));

			Assert.IsTrue(_store.TryGetClipBoxes(spot, read, out count));
			Assert.AreEqual(2, count);
			Assert.AreEqual(spotBoxes[0], read[0]);
			Assert.AreEqual(spotBoxes[1], read[1]);
			Assert.IsTrue(_store.TryGetClipBoxes(point, read, out count));
			Assert.AreEqual(2, count);
			Assert.AreEqual(pointBoxes[0], read[0]);
			Assert.AreEqual(pointBoxes[1], read[1]);

			var packed = _store.GetSpotLightClipBoxReferences(LightTransformMode.Static)[0];
			Assert.AreEqual(PackedClipBoxReferences.Encode(indices[0], ClipBoxRole.Keep), packed[0]);
			Assert.AreEqual(PackedClipBoxReferences.Encode(indices[2], ClipBoxRole.Subtract), packed[1]);

			// The dynamic boxes follow their own Transforms after the clear.
			_store.ScheduleDynamicClipBoxSync().Complete();
			for (var b = 0; b < fresh.Count; b++)
				Assert.IsTrue(_store.GetClipBoxes()[indices[b]].Contains(centers[b]), $"Box {b} after a dynamic sync.");

			// An old reference can't be set, and removing a new box drops it from its lights only.
			Assert.IsFalse(_store.SetClipBoxes(spot, new[] { ClipBoxReference.Keep(old[4]) }));
			Assert.IsTrue(_store.Remove(fresh[2]));
			Assert.IsTrue(_store.TryGetClipBoxes(spot, read, out count));
			Assert.AreEqual(1, count);
			Assert.AreEqual(spotBoxes[0], read[0]);
		}

		// ---------- Dirty ranges ----------

		[Test]
		public void BoxChanges_AndDynamicSync_MarkBoxIndices()
		{
			var a = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);
			var b = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);
			// The reserved empty box at index 0 is dirty from the store's allocation, boxes a and b follow it.
			Assert.AreEqual(new BufferRange(0, 3), _store.ConsumeClipBoxDirtyRange());
			Assert.IsTrue(_store.ConsumeClipBoxDirtyRange().IsEmpty);

			_store.SetClipBoxShape(b, ClipBoxData.Default);
			Assert.AreEqual(new BufferRange(b.Slot.Index, 1), _store.ConsumeClipBoxDirtyRange());

			var dynamic = _store.AddClipBox(Track(new GameObject()).transform, ClipBoxData.Default);
			_store.ConsumeClipBoxDirtyRange();
			_store.ScheduleDynamicClipBoxSync().Complete();
			Assert.AreEqual(new BufferRange(dynamic.Slot.Index, 1), _store.ConsumeClipBoxDirtyRange(),
				"Dynamic boxes are re-packed, and marked, every sync.");

			_store.Remove(a);
			Assert.AreEqual(new BufferRange(a.Slot.Index, 1), _store.ConsumeClipBoxDirtyRange());
		}

		[Test]
		public void QueuedRemoval_FlushesWhileTheDynamicBoxSyncRuns()
		{
			// The mirror schedules the dynamic box sync before it reads the references, which flushes queued removals.
			var light = _store.AddSpotLight(PlacementAt(float3.zero), SpotLightData.Default);
			var removed = _store.AddClipBox(PlacementAt(float3.zero), ClipBoxData.Default);
			_store.AddClipBox(Track(new GameObject()).transform, ClipBoxData.Default);
			Assert.IsTrue(_store.SetClipBoxes(light, new[] { ClipBoxReference.Keep(removed) }));
			Assert.IsTrue(_store.Remove(removed));

			var sync = _store.ScheduleDynamicClipBoxSync();
			try
			{
				Assert.DoesNotThrow(() => _store.GetSpotLightClipBoxReferences(LightTransformMode.Static));
				Assert.AreEqual(0, _store.GetSpotLightClipBoxReferences(LightTransformMode.Static)[0].UsedCount);
			}
			finally
			{
				sync.Complete();
			}
		}

		// ---------- PackedClipBoxReferences ----------

		[Test]
		public void PackedReferences_EncodeSlotsAndRoles()
		{
			var references = PackedClipBoxReferences.Empty;
			Assert.AreEqual(0, references.UsedCount);

			references[0] = PackedClipBoxReferences.Encode(5, ClipBoxRole.Keep);
			references[1] = PackedClipBoxReferences.Encode(PackedClipBoxReferences.MaxBoxIndex, ClipBoxRole.Subtract);
			references[2] = PackedClipBoxReferences.Encode(9, ClipBoxRole.Subtract);
			Assert.AreEqual(3, references.UsedCount);

			Assert.IsTrue(PackedClipBoxReferences.TryDecode(references[1], out var index, out var role));
			Assert.AreEqual(PackedClipBoxReferences.MaxBoxIndex, index);
			Assert.AreEqual(ClipBoxRole.Subtract, role);
			Assert.IsFalse(PackedClipBoxReferences.TryDecode(references[3], out _, out _));
			Assert.Throws<ArgumentOutOfRangeException>(() => PackedClipBoxReferences.Encode(PackedClipBoxReferences.MaxBoxIndex + 1, ClipBoxRole.Keep));
			Assert.Throws<ArgumentOutOfRangeException>(() => PackedClipBoxReferences.Encode(PackedClipBoxReferences.EmptyBoxIndex, ClipBoxRole.Keep),
				"The reserved empty box can't be referenced.");

			Assert.IsTrue(references.RemoveBox(PackedClipBoxReferences.MaxBoxIndex));
			Assert.AreEqual(2, references.UsedCount);
			Assert.AreEqual(PackedClipBoxReferences.Encode(9, ClipBoxRole.Subtract), references[1], "Later references move down.");
			Assert.IsFalse(references.RemoveBox(42));
		}

		private T Track<T>(T obj) where T : Object
		{
			_created.Add(obj);
			return obj;
		}
	}
}

using System;
using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Culling;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Rendering.Buffers;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Edges of the <see cref="LightStore"/> API the other store tests pass by: lights that stop and start emitting, data
	/// changes on lights that follow a Transform, batches spanning several job batches, growth, release and destruction,
	/// clip box removals racing new references, degenerate box transforms. No graphics device needed.
	/// </summary>
	public class LightStoreEdgeTests
	{
		private const float Tolerance = 1e-4f;

		private static Placement At(float x) => new() { Position = new Vector3(x, 0f, 0f), Rotation = Quaternion.identity };

		private static SpotLightData Spot(float range, float intensity = 1f, byte alpha = 255, byte rgb = 255) => new()
		{
			Color = new Color32(rgb, rgb, rgb, alpha),
			Intensity = intensity,
			Range = range,
			InnerAngleDegrees = 20f,
			OuterAngleDegrees = 40f
		};

		private static PointLightData Point(float range, float intensity = 1f, byte alpha = 255, byte rgb = 255) => new()
		{
			Color = new Color32(rgb, rgb, rgb, alpha),
			Intensity = intensity,
			Range = range
		};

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

		// ---------- Lights that emit nothing ----------

		/// <summary>
		/// A light that emits nothing (zero intensity, zero alpha or black) gets a culling sphere no frustum contains, so
		/// culling skips it for free. Turning the light on must bring the real sphere back, turning it off again must
		/// remove it, and a light moved while dark must come back at its new place. For spot and point lights in both
		/// pools, and each of the three ways of being dark.
		/// <para>Guards a flickering or switched-off light that never reappears (or reappears where it used to be): the
		/// dark state lives only in the culling records, which no picture of a lit light exercises. The existing dark
		/// tests check lights that are dark when added.</para>
		/// </summary>
		[Test]
		public void DarkLight_TurnedOn_GetsItsCullingSphereBack(
			[Values(FakeLightType.Spot, FakeLightType.Point)] FakeLightType type,
			[Values(LightTransformMode.Static, LightTransformMode.Dynamic)] LightTransformMode mode,
			[Values("intensity", "alpha", "black")] string darkBy)
		{
			var point = type == FakeLightType.Point;
			var transform = mode == LightTransformMode.Dynamic ? NewTransform(1f) : null;

			var intensity = darkBy == "intensity" ? 0f : 1f;
			var alpha = (byte)(darkBy == "alpha" ? 0 : 255);
			var rgb = (byte)(darkBy == "black" ? 0 : 255);

			bool Set(LightHandle light, bool dark) => point
				? _store.SetPointLight(light, dark ? Point(3f, intensity, alpha, rgb) : Point(3f))
				: _store.SetSpotLight(light, dark ? Spot(3f, intensity, alpha, rgb) : Spot(3f));

			float4 Sphere()
			{
				if (point)
				{
					_store.GetPointLightCullingInput(mode, out var pointSpheres, out _);
					return pointSpheres[0];
				}

				_store.GetSpotLightCullingInput(mode, out var spheres, out _, out _);
				return spheres[0];
			}

			void MoveTo(LightHandle light, float x)
			{
				if (mode == LightTransformMode.Dynamic)
				{
					transform.position = new Vector3(x, 0f, 0f);
					if (point)
					{
						_store.ScheduleDynamicPointLightSync();
						_store.CompletePointLightJobs(mode);
					}
					else
					{
						_store.ScheduleDynamicSpotLightSync();
						_store.CompleteSpotLightJobs(mode);
					}
				}
				else if (point)
				{
					Assert.IsTrue(_store.SetPointLightPosition(light, new float3(x, 0f, 0f)));
				}
				else
				{
					Assert.IsTrue(_store.SetSpotLightPlacement(light, At(x)));
				}
			}

			void AssertLit(float x, string when)
			{
				var sphere = Sphere();
				Assert.Greater(sphere.w, 0f, $"{when}: a lit light has a real culling sphere.");
				Assert.LessOrEqual(sphere.w, 3f + Tolerance, $"{when}: no larger than the range.");

				// The light's own position is on or in its sphere (the sphere's centre for a point light).
				Assert.LessOrEqual(math.distance(sphere.xyz, new float3(x, 0f, 0f)), sphere.w + Tolerance, $"{when}: the sphere is at the light.");
			}

			void AssertDark(string when)
				=> Assert.AreEqual(SpotLightCullingData.DarkRadius, Sphere().w, $"{when}: a dark light has the dark radius.");

			// Dark when added.
			LightHandle handle;
			if (point)
				handle = transform != null ? _store.AddPointLight(transform, Point(3f, intensity, alpha, rgb)) : _store.AddPointLight(new float3(1f, 0f, 0f), Point(3f, intensity, alpha, rgb));
			else
				handle = transform != null ? _store.AddSpotLight(transform, Spot(3f, intensity, alpha, rgb)) : _store.AddSpotLight(At(1f), Spot(3f, intensity, alpha, rgb));

			AssertDark("Added dark");

			Assert.IsTrue(Set(handle, dark: false));
			AssertLit(1f, "Turned on");

			Assert.IsTrue(Set(handle, dark: true));
			AssertDark("Turned off");

			// Moved while dark: still dark, and back at the new place.
			MoveTo(handle, 50f);
			AssertDark("Moved while dark");

			Assert.IsTrue(Set(handle, dark: false));
			AssertLit(50f, "Turned on after the move");

			// Moved while lit: the sphere follows.
			MoveTo(handle, -20f);
			AssertLit(-20f, "Moved while lit");
		}

		// ---------- Data changes on dynamic lights ----------

		/// <summary>
		/// A dynamic light's position comes from its Transform at each sync; its data comes from <c>SetSpotLight</c> /
		/// <c>SetPointLight</c>. Both write the same culling record, from different sides: a data change after a sync must
		/// keep the synced position (not the one from when the light was added), and the next sync must keep the new
		/// range.
		/// <para>Guards a moving light that jumps back to its spawn point for culling when its color or range is
		/// animated (culled where it is drawn). The existing sync tests only change Transforms.</para>
		/// </summary>
		[Test]
		public void SetLight_OnADynamicLight_KeepsTheSyncedPosition([Values(FakeLightType.Spot, FakeLightType.Point)] FakeLightType type)
		{
			const LightTransformMode mode = LightTransformMode.Dynamic;
			var point = type == FakeLightType.Point;
			var transform = NewTransform(1f);
			var handle = point ? _store.AddPointLight(transform, Point(2f)) : _store.AddSpotLight(transform, Spot(2f));

			void Sync()
			{
				if (point)
				{
					_store.ScheduleDynamicPointLightSync();
					_store.CompletePointLightJobs(mode);
				}
				else
				{
					_store.ScheduleDynamicSpotLightSync();
					_store.CompleteSpotLightJobs(mode);
				}
			}

			void AssertAt(float x, float range, string when)
			{
				if (point)
				{
					var record = _store.GetPointLightTransforms(mode)[0];
					_store.GetPointLightCullingInput(mode, out var spheres, out _);
					Assert.AreEqual(x, record.Position.x, Tolerance, $"{when}: packed position.");
					Assert.AreEqual(range, record.Range, Tolerance, $"{when}: packed range.");
					Assert.AreEqual(x, spheres[0].x, Tolerance, $"{when}: culling sphere centre.");
					Assert.AreEqual(range, spheres[0].w, Tolerance, $"{when}: culling sphere radius.");
				}
				else
				{
					_store.GetSpotLightCullingInput(mode, out var spheres, out var culling, out _);
					Assert.AreEqual(x, _store.GetSpotLightTransforms(mode)[0].Position.x, Tolerance, $"{when}: packed position.");
					Assert.AreEqual(range, _store.GetSpotLights(mode)[0].Range, Tolerance, $"{when}: packed range.");
					Assert.AreEqual(x, culling[0].PositionRange.x, Tolerance, $"{when}: culling position.");
					Assert.AreEqual(range, culling[0].PositionRange.w, Tolerance, $"{when}: culling range.");

					var expected = culling[0].BoundingSphere();
					Assert.Less(math.distance(expected, spheres[0]), 1e-3f, $"{when}: the sphere belongs to the culling record.");
					Assert.LessOrEqual(math.distance(spheres[0].xyz, new float3(x, 0f, 0f)), spheres[0].w + Tolerance, $"{when}: the sphere is at the light.");
				}
			}

			transform.position = new Vector3(10f, 0f, 0f);
			Sync();
			AssertAt(10f, 2f, "After the sync");

			Assert.IsTrue(point ? _store.SetPointLight(handle, Point(7f)) : _store.SetSpotLight(handle, Spot(7f)));
			AssertAt(10f, 7f, "After the data change");

			transform.position = new Vector3(-4f, 0f, 0f);
			Sync();
			AssertAt(-4f, 7f, "After the next sync");
		}

		// ---------- Batched moves ----------

		/// <summary>
		/// The batched moves run as parallel jobs over batches of 256 handles; each batch reports the lowest and highest
		/// light it moved, and the store merges them into one dirty range. With 1000 handles in shuffled order that reach
		/// both ends of a 1200-light pool (and dead, dynamic and wrong-type handles mixed in), the count must be the live
		/// static lights of the right type, every one of them must be at its new place, the untouched ones at their old
		/// place, and the dirty range must cover the lowest to the highest moved light. For spot and point lights.
		/// <para>Guards a wrong merge of the per-batch results: moved lights that are never uploaded stay where they
		/// were on the GPU while culling uses the new place. The existing batch tests stay within one batch for the dirty
		/// range.</para>
		/// </summary>
		[Test]
		public void Batch_AcrossSeveralBatches_MarksOneCoveringRange_AndCountsOnlyLiveLights(
			[Values(FakeLightType.Spot, FakeLightType.Point)] FakeLightType type)
		{
			const int seed = 5150;
			const int lightCount = 1200;
			var random = new System.Random(seed);
			var point = type == FakeLightType.Point;

			var lights = new LightHandle[lightCount];
			for (var i = 0; i < lightCount; i++)
				lights[i] = point ? _store.AddPointLight(new float3(i, 0f, 0f), Point(2f)) : _store.AddSpotLight(At(i), Spot(2f));

			// Handles that must not move anything.
			var dead = point ? _store.AddPointLight(float3.zero, Point(2f)) : _store.AddSpotLight(At(0f), Spot(2f));
			Assert.IsTrue(_store.Remove(dead));
			var dynamic = point ? _store.AddPointLight(NewTransform(0f), Point(2f)) : _store.AddSpotLight(NewTransform(0f), Spot(2f));
			var otherType = point ? _store.AddSpotLight(At(-5f), Spot(2f)) : _store.AddPointLight(new float3(-5f, 0f, 0f), Point(2f));

			// 1000 distinct lights in random order, between dense index 3 and 1190 with both ends included.
			var picked = new List<int> { 3, 1190 };
			var taken = new HashSet<int>(picked);
			while (picked.Count < 1000)
			{
				var index = random.Next(3, 1191);
				if (taken.Add(index))
					picked.Add(index);
			}

			for (var i = picked.Count - 1; i > 0; i--)
			{
				var j = random.Next(i + 1);
				(picked[i], picked[j]) = (picked[j], picked[i]);
			}

			var handles = new List<LightHandle>();
			var targets = new List<float>();
			foreach (var index in picked)
			{
				handles.Add(lights[index]);
				targets.Add(10000f + index);
			}

			foreach (var extra in new[] { dead, dynamic, otherType, LightHandle.Null })
			{
				var at = random.Next(handles.Count + 1);
				handles.Insert(at, extra);
				targets.Insert(at, -777f);
			}

			if (point)
				_store.ConsumePointLightDirtyRanges(LightTransformMode.Static, out _, out _);
			else
				_store.ConsumeSpotLightDirtyRanges(LightTransformMode.Static, out _, out _);

			using var nativeHandles = new NativeArray<LightHandle>(handles.ToArray(), Allocator.TempJob);
			int moved;
			if (point)
			{
				using var positions = new NativeArray<float3>(handles.Count, Allocator.TempJob);
				var writable = positions;
				for (var i = 0; i < handles.Count; i++)
					writable[i] = new float3(targets[i], 0f, 0f);

				moved = _store.SetPointLightPositions(nativeHandles, positions);
			}
			else
			{
				using var placements = new NativeArray<Placement>(handles.Count, Allocator.TempJob);
				var writable = placements;
				for (var i = 0; i < handles.Count; i++)
					writable[i] = At(targets[i]);

				moved = _store.SetSpotLightPlacements(nativeHandles, placements);
			}

			Assert.AreEqual(1000, moved, $"Seed {seed}: only the live static lights of the batch's type move.");

			BufferRange transformRange, lightRange;
			if (point)
				_store.ConsumePointLightDirtyRanges(LightTransformMode.Static, out transformRange, out lightRange);
			else
				_store.ConsumeSpotLightDirtyRanges(LightTransformMode.Static, out transformRange, out lightRange);

			Assert.AreEqual(new BufferRange(3, 1188), transformRange, $"Seed {seed}: one range from the lowest to the highest moved light.");
			Assert.IsTrue(lightRange.IsEmpty, "Light data didn't change.");

			// Every light is where it should be (no removal happened among the static lights: dense index = add order).
			var wrong = 0;
			var firstWrong = -1;
			for (var i = 0; i < lightCount; i++)
			{
				var expected = taken.Contains(i) ? 10000f + i : i;
				var actual = point
					? _store.GetPointLightTransforms(LightTransformMode.Static)[i].Position.x
					: _store.GetSpotLightTransforms(LightTransformMode.Static)[i].Position.x;
				if (math.abs(actual - expected) <= Tolerance)
					continue;

				wrong++;
				if (firstWrong < 0)
					firstWrong = i;
			}

			Assert.AreEqual(0, wrong, $"Seed {seed}: lights at the wrong place after the batch (first: light {firstWrong}).");

			// The culling spheres moved with them.
			NativeArray<float4> spheres;
			if (point)
				_store.GetPointLightCullingInput(LightTransformMode.Static, out spheres, out _);
			else
				_store.GetSpotLightCullingInput(LightTransformMode.Static, out spheres, out _, out _);

			Assert.Less(math.abs(spheres[1190].x - 11190f), 3f, "The culling sphere of the highest moved light.");
			Assert.Less(math.abs(spheres[3].x - 10003f), 3f, "The culling sphere of the lowest moved light.");
			Assert.Less(math.abs(spheres[0].x), 3f, "The culling sphere of an untouched light.");
		}

		// ---------- Clears, growth, release ----------

		/// <summary>
		/// <c>ClearPointLights</c> keeps the store's memory and epoch, so the next point lights get the cleared lights'
		/// slots: the old handles must stay dead while their slots are in use again. Point twin of
		/// <c>LightStoreTests.ClearSpotLights_KeepsEpoch_AndRejectsStaleHandles</c>, for both pools.
		/// <para>Guards a handle kept across a clear editing or removing a new light.</para>
		/// </summary>
		[Test]
		public void ClearPointLights_ThenAdd_RejectsStaleHandles()
		{
			var oldStatic = _store.AddPointLight(float3.zero, Point(1f));
			var oldDynamic = _store.AddPointLight(NewTransform(0f), Point(1f));
			var spot = _store.AddSpotLight(At(0f), Spot(1f));
			var epoch = _store.Epoch;

			_store.ClearPointLights();

			Assert.AreEqual(epoch, _store.Epoch, "A clear keeps the memory, so the epoch stays.");
			Assert.IsFalse(_store.Contains(oldStatic));
			Assert.IsFalse(_store.Contains(oldDynamic));
			Assert.IsTrue(_store.Contains(spot), "Spot lights stay.");

			var newStatic = _store.AddPointLight(new float3(5f, 0f, 0f), Point(2f));
			var newDynamic = _store.AddPointLight(NewTransform(6f), Point(2f));
			Assert.AreEqual(oldStatic.Slot.Index, newStatic.Slot.Index, "The setup should hand the cleared slot out again.");
			Assert.AreEqual(oldDynamic.Slot.Index, newDynamic.Slot.Index);

			foreach (var stale in new[] { oldStatic, oldDynamic })
			{
				Assert.IsFalse(_store.Contains(stale), "A stale handle must not validate against a reused slot.");
				Assert.IsFalse(_store.SetPointLight(stale, Point(9f)));
				Assert.IsFalse(_store.SetPointLightPosition(stale, new float3(9f, 0f, 0f)));
				Assert.IsFalse(_store.Remove(stale));
			}

			Assert.AreEqual(2, _store.PointLightCount);
			Assert.AreEqual(2f, _store.GetPointLightTransforms(LightTransformMode.Static)[0].Range, Tolerance);
			Assert.AreEqual(5f, _store.GetPointLightTransforms(LightTransformMode.Static)[0].Position.x, Tolerance);
			Assert.AreEqual(2f, _store.GetPointLightTransforms(LightTransformMode.Dynamic)[0].Range, Tolerance);
		}

		/// <summary>
		/// Every pool starts with room for 64 lights. Filling each of the four pools to 200 reallocates every list of the
		/// pool and its TransformAccessArray; afterwards every light must still be itself (its range identifies it, its
		/// position is derived from it), and a sync must move each dynamic light to its own Transform.
		/// <para>Guards growth losing or mixing up lights, or a dynamic sync writing through views of the lists from
		/// before they grew.</para>
		/// </summary>
		[Test]
		public void Pools_GrowPastInitialCapacity_KeepDataAndDynamicSync()
		{
			const int count = 200;
			var spotTransforms = new Transform[count];
			var pointTransforms = new Transform[count];

			for (var i = 0; i < count; i++)
			{
				var range = i + 1f;
				_store.AddSpotLight(At(range), Spot(range));
				_store.AddPointLight(new float3(range, 0f, 0f), Point(range));
				spotTransforms[i] = NewTransform(range);
				_store.AddSpotLight(spotTransforms[i], Spot(range));
				pointTransforms[i] = NewTransform(range);
				_store.AddPointLight(pointTransforms[i], Point(range));
			}

			Assert.AreEqual(count, _store.StaticSpotLightCount);
			Assert.AreEqual(count, _store.DynamicSpotLightCount);
			Assert.AreEqual(count, _store.StaticPointLightCount);
			Assert.AreEqual(count, _store.DynamicPointLightCount);
			Assert.GreaterOrEqual(_store.StaticSpotLightCapacity, count);
			Assert.GreaterOrEqual(_store.DynamicPointLightCapacity, count);

			// Each dynamic light's Transform goes to x = 3 * range.
			for (var i = 0; i < count; i++)
			{
				spotTransforms[i].position = new Vector3(3f * (i + 1f), 0f, 0f);
				pointTransforms[i].position = new Vector3(3f * (i + 1f), 0f, 0f);
			}

			_store.ScheduleDynamicSpotLightSync();
			_store.CompleteSpotLightJobs(LightTransformMode.Dynamic);
			_store.ScheduleDynamicPointLightSync();
			_store.CompletePointLightJobs(LightTransformMode.Dynamic);

			foreach (var mode in new[] { LightTransformMode.Static, LightTransformMode.Dynamic })
			{
				var factor = mode == LightTransformMode.Static ? 1f : 3f;

				var spotLights = _store.GetSpotLights(mode);
				var spotRecords = _store.GetSpotLightTransforms(mode);
				_store.GetSpotLightCullingInput(mode, out _, out var culling, out _);
				var pointRecords = _store.GetPointLightTransforms(mode);
				_store.GetPointLightCullingInput(mode, out var pointSpheres, out _);

				var wrong = 0;
				var seenSpot = new HashSet<float>();
				var seenPoint = new HashSet<float>();
				for (var i = 0; i < count; i++)
				{
					seenSpot.Add(spotLights[i].Range);
					seenPoint.Add(pointRecords[i].Range);

					if (math.abs(spotRecords[i].Position.x - factor * spotLights[i].Range) > Tolerance
					    || math.abs(culling[i].PositionRange.x - factor * spotLights[i].Range) > Tolerance
					    || math.abs(culling[i].PositionRange.w - spotLights[i].Range) > Tolerance
					    || math.abs(pointRecords[i].Position.x - factor * pointRecords[i].Range) > Tolerance
					    || math.abs(pointSpheres[i].x - factor * pointRecords[i].Range) > Tolerance
					    || math.abs(pointSpheres[i].w - pointRecords[i].Range) > Tolerance)
						wrong++;
				}

				Assert.AreEqual(0, wrong, $"{mode}: lights whose position doesn't belong to their data after growth.");
				Assert.AreEqual(count, seenSpot.Count, $"{mode}: every spot light is still there, once.");
				Assert.AreEqual(count, seenPoint.Count, $"{mode}: every point light is still there, once.");
			}
		}

		/// <summary>
		/// <c>LightStore.ReleaseAll</c> is what runs before a code reload: every store that holds native memory releases
		/// it. Both stores must be empty and unallocated afterwards with every handle dead, must allocate again on their
		/// next add, and must be released again by the next <c>ReleaseAll</c> (a store used after a release is tracked
		/// again).
		/// <para>Guards native memory surviving a domain reload (leak reports, or lists written through after they
		/// were freed), and a store that is forgotten after its first release.</para>
		/// </summary>
		[Test]
		public void ReleaseAll_ReleasesEveryStore_AndTheyReallocateOnNextUse()
		{
			var other = Track(ScriptableObject.CreateInstance<LightStore>());

			var spot = _store.AddSpotLight(NewTransform(0f), Spot(1f));
			var box = _store.AddClipBox(NewTransform(0f), ClipBoxData.Default);
			var point = other.AddPointLight(float3.zero, Point(1f));

			LightStore.ReleaseAll();

			Assert.IsFalse(_store.IsAllocated);
			Assert.IsFalse(other.IsAllocated);
			Assert.AreEqual(0, _store.SpotLightCount + _store.PointLightCount + _store.ClipBoxCount);
			Assert.AreEqual(0, other.PointLightCount);
			Assert.IsFalse(_store.Contains(spot));
			Assert.IsFalse(_store.Contains(box));
			Assert.IsFalse(other.Contains(point));
			Assert.IsFalse(_store.Remove(spot), "A released store removes nothing.");
			Assert.IsFalse(_store.SetSpotLight(spot, Spot(2f)));

			// Used again: allocated again, and released again by the next call.
			var again = _store.AddSpotLight(At(1f), Spot(1f));
			Assert.IsTrue(_store.IsAllocated);
			Assert.IsTrue(_store.Contains(again));
			Assert.IsFalse(other.IsAllocated, "The other store wasn't used.");

			LightStore.ReleaseAll();
			Assert.IsFalse(_store.IsAllocated, "A store used after a release is released by the next one too.");
			Assert.IsFalse(_store.Contains(again));

			LightStore.ReleaseAll();
			LogAssert.NoUnexpectedReceived();
		}

		/// <summary>
		/// Destroying a store asset that holds lights, boxes and Transforms (a scene unload, an asset deleted) must free
		/// everything without errors or leak reports, leave its handles dead, and take it off the list of stores to
		/// release, so a later <c>ReleaseAll</c> doesn't touch the destroyed object.
		/// <para>Guards errors and leaks on scene unload, and a release pass walking over a destroyed store.</para>
		/// </summary>
		[Test]
		public void DestroyedStore_FreesItsMemory_AndIsUntracked()
		{
			var store = ScriptableObject.CreateInstance<LightStore>();
			var spot = store.AddSpotLight(NewTransform(0f), Spot(1f));
			var point = store.AddPointLight(float3.zero, Point(1f));
			var box = store.AddClipBox(NewTransform(0f), ClipBoxData.Default);
			store.SetClipBoxes(spot, new[] { ClipBoxReference.Keep(box) });
			store.ScheduleDynamicSpotLightSync();
			store.ScheduleDynamicClipBoxSync();

			Object.DestroyImmediate(store);

			// The managed object is still reachable; it holds nothing.
			Assert.IsFalse(store.IsAllocated);
			Assert.IsFalse(store.Contains(spot));
			Assert.IsFalse(store.Contains(point));
			Assert.IsFalse(store.Contains(box));

			LightStore.ReleaseAll();
			LogAssert.NoUnexpectedReceived();
		}

		/// <summary>
		/// A dynamic light or box needs a Transform to follow: a null one must throw at the call (not later, in a job).
		/// Twin of <c>LightStoreTests.AddDynamic_NullTransform_Throws</c> for point lights and clip boxes; nothing may be
		/// added.
		/// <para>Guards a null Transform ending up in a TransformAccessArray.</para>
		/// </summary>
		[Test]
		public void AddPointLight_And_AddClipBox_NullTransform_Throw()
		{
			Assert.Throws<ArgumentNullException>(() => _store.AddPointLight((Transform)null, Point(1f)));
			Assert.Throws<ArgumentNullException>(() => _store.AddClipBox((Transform)null, ClipBoxData.Default));
			Assert.AreEqual(0, _store.PointLightCount);
			Assert.AreEqual(0, _store.ClipBoxCount);
		}

		/// <summary>
		/// Culling jobs read the store's lists on worker threads; the store keeps their handles and must complete them
		/// before anything changes a list they read. With a spot and a point culling scheduled over 3000 lights, every
		/// kind of change (add, remove, data, placement, box references, clears) must go through without a job-safety
		/// error, and the cullers must still complete.
		/// <para>Guards a store change racing a culling job: a safety exception in the Editor, memory corruption in a
		/// player. The existing tests cover removals during the dynamic sync.</para>
		/// </summary>
		[Test]
		public void Mutation_WhileCullingJobsRead_CompletesTheReadersFirst()
		{
			var spotLods = SpotLightProxyMeshBuilder.CreateLods(null);
			var pointLods = PointLightProxyMeshBuilder.CreateLods((PointLightProxyArrayDescriptor)null);
			var spotCuller = new SpotLightCuller();
			var pointCuller = new PointLightCuller();

			try
			{
				var view = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(1f, 1f, -1f)).inverse;
				var projection = Matrix4x4.Perspective(60f, 16f / 9f, 0.3f, 500f);
				var spotCamera = SpotLightCullingCamera.Create(view, projection, Vector3.zero, false, 0.3f, spotLods.ScreenSizes, spotLods.Shapes);
				var pointCamera = PointLightCullingCamera.Create(view, projection, Vector3.zero, false, 0.3f, pointLods.ScreenSizes, pointLods.Inflations);

				var spots = new List<LightHandle>();
				var points = new List<LightHandle>();
				for (var i = 0; i < 3000; i++)
				{
					spots.Add(_store.AddSpotLight(At(i % 60 - 30f), Spot(2f)));
					points.Add(_store.AddPointLight(new float3(i % 60 - 30f, 0f, 20f), Point(2f)));
				}

				var box = _store.AddClipBox(At(0f), ClipBoxData.Default);

				void Schedule()
				{
					spotCuller.Schedule(_store, spotCamera, _store.StaticSpotLightCount, _store.DynamicSpotLightCount, partitionByClipClass: true);
					pointCuller.Schedule(_store, pointCamera, _store.StaticPointLightCount, _store.DynamicPointLightCount, partitionByClipClass: true);
				}

				var changes = new Action[]
				{
					() => _store.AddSpotLight(At(1f), Spot(2f)),
					() => _store.AddPointLight(NewTransform(1f), Point(2f)),
					() => Assert.IsTrue(_store.Remove(spots[10])),
					() => Assert.IsTrue(_store.Remove(points[10])),
					() => Assert.IsTrue(_store.SetSpotLight(spots[20], Spot(5f))),
					() => Assert.IsTrue(_store.SetPointLight(points[20], Point(5f))),
					() => Assert.IsTrue(_store.SetSpotLightPlacement(spots[30], At(3f))),
					() => Assert.IsTrue(_store.SetPointLightPosition(points[30], new float3(3f, 0f, 20f))),
					() => Assert.IsTrue(_store.SetClipBoxes(spots[40], new[] { ClipBoxReference.Keep(box) })),
					() => Assert.IsTrue(_store.SetClipBoxes(points[40], new[] { ClipBoxReference.Subtract(box) })),
					() => Assert.IsTrue(_store.Remove(box)),
					() => _store.AddClipBox(At(2f), ClipBoxData.Default),
					() => _store.ClearClipBoxes(),
					() => _store.ClearPointLights(),
					() => _store.ClearSpotLights()
				};

				foreach (var change in changes)
				{
					Schedule();
					change();
					spotCuller.Complete(65536);
					pointCuller.Complete(65536);
				}

				LogAssert.NoUnexpectedReceived();
			}
			finally
			{
				spotCuller.Dispose();
				pointCuller.Dispose();
				Object.DestroyImmediate(spotLods.Mesh);
				Object.DestroyImmediate(pointLods.Mesh);
			}
		}

		// ---------- Clip boxes ----------

		/// <summary>
		/// Removing a box only queues its index; the references to it are dropped later, in one pass. Between the removal
		/// and that pass a light gets new references: one light replaces its list (removed box gone, another box in), one
		/// keeps a list that still names the removed box. After the pass only the removed box may be missing, the other
		/// references keep their order and roles, and the freshly set list is untouched. For spot and point lights.
		/// <para>Guards the deferred cleanup dropping a reference that was set after the removal, or leaving the removed
		/// box in a list (a light clipped by whatever box takes that index next).</para>
		/// </summary>
		[Test]
		public void QueuedRemoval_ThenNewReferences_DropsOnlyTheRemovedBox()
		{
			var a = _store.AddClipBox(At(0f), ClipBoxData.Default);
			var b = _store.AddClipBox(At(1f), ClipBoxData.Default);
			var c = _store.AddClipBox(NewTransform(2f), ClipBoxData.Default);

			var replaced = _store.AddSpotLight(At(0f), Spot(1f));
			var kept = _store.AddPointLight(NewTransform(0f), Point(1f));
			var untouched = _store.AddSpotLight(NewTransform(0f), Spot(1f));

			Assert.IsTrue(_store.SetClipBoxes(replaced, new[] { ClipBoxReference.Keep(a), ClipBoxReference.Subtract(b) }));
			Assert.IsTrue(_store.SetClipBoxes(kept, new[] { ClipBoxReference.Subtract(c), ClipBoxReference.Keep(a), ClipBoxReference.Keep(b) }));
			Assert.IsTrue(_store.SetClipBoxes(untouched, new[] { ClipBoxReference.Keep(c) }));

			Assert.IsTrue(_store.Remove(a));
			Assert.AreEqual(1, _store.PendingClipBoxRemovals, "The removal is queued.");

			// New references while the removal is queued; the removed box can't be among them.
			Assert.IsFalse(_store.SetClipBoxes(replaced, new[] { ClipBoxReference.Keep(a) }), "A removed box isn't a valid reference.");
			Assert.IsTrue(_store.SetClipBoxes(replaced, new[] { ClipBoxReference.Subtract(c), ClipBoxReference.Keep(b) }));
			Assert.AreEqual(1, _store.PendingClipBoxRemovals, "Setting references doesn't run the cleanup.");

			// Reading through the API skips the removed box without running the cleanup.
			var read = new ClipBoxReference[LightStore.MaxClipBoxesPerLight];
			Assert.IsTrue(_store.TryGetClipBoxes(kept, read, out var count));
			Assert.AreEqual(2, count);
			Assert.AreEqual(ClipBoxReference.Subtract(c), read[0]);
			Assert.AreEqual(ClipBoxReference.Keep(b), read[1]);
			Assert.AreEqual(1, _store.PendingClipBoxRemovals);

			// The cleanup (what the GPU upload triggers).
			var staticSpot = _store.GetSpotLightClipBoxReferences(LightTransformMode.Static)[0];
			Assert.AreEqual(0, _store.PendingClipBoxRemovals);
			Assert.AreEqual(2, staticSpot.UsedCount);
			Assert.AreEqual(PackedClipBoxReferences.Encode(c.Slot.Index, ClipBoxRole.Subtract), staticSpot[0]);
			Assert.AreEqual(PackedClipBoxReferences.Encode(b.Slot.Index, ClipBoxRole.Keep), staticSpot[1]);

			var dynamicPoint = _store.GetPointLightClipBoxReferences(LightTransformMode.Dynamic)[0];
			Assert.AreEqual(2, dynamicPoint.UsedCount, "The removed box is gone, the others moved down.");
			Assert.AreEqual(PackedClipBoxReferences.Encode(c.Slot.Index, ClipBoxRole.Subtract), dynamicPoint[0]);
			Assert.AreEqual(PackedClipBoxReferences.Encode(b.Slot.Index, ClipBoxRole.Keep), dynamicPoint[1]);

			var dynamicSpot = _store.GetSpotLightClipBoxReferences(LightTransformMode.Dynamic)[0];
			Assert.AreEqual(1, dynamicSpot.UsedCount);
			Assert.AreEqual(PackedClipBoxReferences.Encode(c.Slot.Index, ClipBoxRole.Keep), dynamicSpot[0]);

			// A new box takes the freed index: nobody references it.
			var reused = _store.AddClipBox(At(5f), ClipBoxData.Default);
			Assert.AreEqual(a.Slot.Index, reused.Slot.Index, "The setup should hand the removed box's index out again.");
			foreach (var light in new[] { replaced, kept, untouched })
			{
				Assert.IsTrue(_store.TryGetClipBoxes(light, read, out count));
				for (var i = 0; i < count; i++)
					Assert.AreNotEqual(reused, read[i].Handle, "A light got the box that reused a removed box's index.");
			}
		}

		/// <summary>
		/// A box's packed form is the inverse of its transform; a transform that flattens the box (a zero scale on one
		/// axis, or all of them) has none. Such a box must contain nothing, with finite numbers in its packed form; a
		/// mirrored transform (negative scale) and a sheared one are fine and must contain exactly their box. Through the
		/// matrix overload, a Transform and a placement change.
		/// <para>Guards NaN or infinity reaching the shader from a box scaled to zero in an animation (every pixel of
		/// its lights would be garbage), and mirrored rooms clipping inside out.</para>
		/// </summary>
		[Test]
		public void Box_UnderZeroMirroredOrShearedTransforms_IsEmptyOrExact_NeverNaN()
		{
			static bool Finite(PackedClipBoxData box)
				=> math.all(math.isfinite(box.Row0)) && math.all(math.isfinite(box.Row1)) && math.all(math.isfinite(box.Row2));

			var probes = new[]
			{
				float3.zero, new float3(0.2f, 0.2f, 0.2f), new float3(5f, 0f, 0f), new float3(0f, -3f, 0f), new float3(0f, 0f, 0.4f),
				new float3(100f, 100f, 100f)
			};

			void AssertEmpty(ClipBoxHandle handle, string what)
			{
				var packed = _store.GetClipBoxes()[handle.Slot.Index];
				Assert.IsTrue(Finite(packed), $"{what}: the packed box has NaN or infinite numbers.");
				foreach (var probe in probes)
					Assert.IsFalse(packed.Contains(probe), $"{what}: contains {probe}.");
			}

			var shape = new ClipBoxData { Size = new Vector3(2f, 2f, 2f) };

			// Flattened by a matrix.
			AssertEmpty(_store.AddClipBox((float4x4)Matrix4x4.Scale(new Vector3(1f, 0f, 1f)), shape), "Zero scale on one axis (matrix)");
			AssertEmpty(_store.AddClipBox((float4x4)Matrix4x4.Scale(Vector3.zero), shape), "Zero scale (matrix)");

			// Squeezed very thin but not flat: still a box, with large but finite numbers.
			var thinHandle = _store.AddClipBox((float4x4)Matrix4x4.Scale(new Vector3(1e-4f, 1f, 1f)), shape);
			var thin = _store.GetClipBoxes()[thinHandle.Slot.Index];
			Assert.IsTrue(Finite(thin), "A very thin box has NaN or infinite numbers.");
			Assert.IsTrue(thin.Contains(float3.zero));
			Assert.IsFalse(thin.Contains(new float3(0.01f, 0f, 0f)), "A very thin box is thin.");

			// Flattened by a Transform, at the add and at a sync.
			var transform = NewTransform(0f);
			transform.localScale = new Vector3(1f, 1f, 0f);
			var dynamic = _store.AddClipBox(transform, shape);
			AssertEmpty(dynamic, "Zero scale on one axis (Transform)");

			transform.localScale = Vector3.one;
			_store.ScheduleDynamicClipBoxSync().Complete();
			Assert.IsTrue(_store.GetClipBoxes()[dynamic.Slot.Index].Contains(new float3(0.9f, 0.9f, 0.9f)), "Back to a real box after the sync.");

			transform.localScale = Vector3.zero;
			_store.ScheduleDynamicClipBoxSync().Complete();
			AssertEmpty(dynamic, "Zero scale after a sync");

			// A real box becoming flat through a placement change, and back.
			var box = _store.AddClipBox(At(0f), shape);
			Assert.IsTrue(_store.SetClipBoxPlacement(box, (float4x4)Matrix4x4.Scale(new Vector3(0f, 1f, 1f))));
			AssertEmpty(box, "Flattened by a placement change");
			Assert.IsTrue(_store.SetClipBoxPlacement(box, At(0f)));
			Assert.IsTrue(_store.GetClipBoxes()[box.Slot.Index].Contains(new float3(0.9f, -0.9f, 0.9f)));

			// Mirrored: x in [-4, 0] becomes the box's x in [0, 4] with scale -2 on x and the box centered at x = 1.
			var mirroredShape = new ClipBoxData { Center = new Vector3(1f, 0f, 0f), Size = new Vector3(2f, 2f, 2f) };
			var mirroredHandle = _store.AddClipBox((float4x4)Matrix4x4.Scale(new Vector3(-2f, 1f, 1f)), mirroredShape);
			var mirrored = _store.GetClipBoxes()[mirroredHandle.Slot.Index];
			Assert.IsTrue(Finite(mirrored));
			Assert.IsTrue(mirrored.Contains(new float3(-3.9f, 0.9f, -0.9f)), "Mirrored box: a point inside.");
			Assert.IsTrue(mirrored.Contains(new float3(-0.1f, 0f, 0f)));
			Assert.IsFalse(mirrored.Contains(new float3(0.1f, 0f, 0f)), "Mirrored box: the unmirrored side.");
			Assert.IsFalse(mirrored.Contains(new float3(-4.1f, 0f, 0f)));

			// Sheared: x' = x + y. The unit cube's corner (1, 1, 1) lands at (2, 1, 1).
			var shear = Matrix4x4.identity;
			shear.m01 = 1f;
			var shearedHandle = _store.AddClipBox((float4x4)shear, shape);
			var sheared = _store.GetClipBoxes()[shearedHandle.Slot.Index];
			Assert.IsTrue(Finite(sheared));
			Assert.IsTrue(sheared.Contains(new float3(1.9f, 0.95f, 0.9f)), "Sheared box: near its moved corner.");
			Assert.IsFalse(sheared.Contains(new float3(-1.9f, 0.95f, 0.9f)), "Sheared box: where the corner would be without the shear.");
		}

		/// <summary>
		/// A light's box list that names the same box twice is ambiguous (keep it and subtract it? count it twice toward
		/// the four-box limit?), so <c>SetClipBoxes</c> refuses the whole list: it returns false and the light keeps the
		/// boxes it had, whether the repeats have the same role or opposite ones, sit next to each other or apart, for
		/// spot and point lights. Distinct boxes in any roles are accepted as before.
		/// <para>Guards a light clipped by "keep A minus A" (nothing glows) or wasting clip slots and a costlier shader
		/// variant on a repeated box (user's decision of 2026-12-02).</para>
		/// </summary>
		[Test]
		public void SetClipBoxes_WithTheSameBoxTwice_IsRefused_AndChangesNothing()
		{
			var a = _store.AddClipBox(new Placement { Position = new Vector3(1f, 0f, 0f), Rotation = Quaternion.identity }, ClipBoxData.Default);
			var b = _store.AddClipBox(new Placement { Position = new Vector3(2f, 0f, 0f), Rotation = Quaternion.identity }, ClipBoxData.Default);
			var c = _store.AddClipBox(new Placement { Position = new Vector3(3f, 0f, 0f), Rotation = Quaternion.identity }, ClipBoxData.Default);
			var lights = new[]
			{
				_store.AddSpotLight(new Placement { Position = Vector3.zero, Rotation = Quaternion.identity }, SpotLightData.Default),
				_store.AddPointLight(new float3(0f, 1f, 0f), PointLightData.Default)
			};

			var read = new ClipBoxReference[LightStore.MaxClipBoxesPerLight];
			foreach (var light in lights)
			{
				var before = new[] { ClipBoxReference.Keep(a), ClipBoxReference.Subtract(b) };
				Assert.IsTrue(_store.SetClipBoxes(light, before), $"{light.Type}: a valid list.");

				var repeats = new[]
				{
					new[] { ClipBoxReference.Keep(c), ClipBoxReference.Keep(c) },
					new[] { ClipBoxReference.Keep(c), ClipBoxReference.Subtract(c) },
					new[] { ClipBoxReference.Subtract(a), ClipBoxReference.Keep(b), ClipBoxReference.Keep(a) },
					new[] { ClipBoxReference.Keep(a), ClipBoxReference.Keep(b), ClipBoxReference.Keep(c), ClipBoxReference.Subtract(b) }
				};

				for (var i = 0; i < repeats.Length; i++)
				{
					Assert.IsFalse(_store.SetClipBoxes(light, repeats[i]), $"{light.Type}: list {i} names a box twice.");
					Assert.IsTrue(_store.TryGetClipBoxes(light, read, out var count));
					Assert.AreEqual(2, count, $"{light.Type}: after refused list {i} the light keeps its boxes.");
					Assert.AreEqual(before[0], read[0]);
					Assert.AreEqual(before[1], read[1]);
				}

				// The same boxes once each, in any roles, are fine; so is a full list of distinct boxes.
				var d = _store.AddClipBox(new Placement { Position = new Vector3(4f, 0f, 0f), Rotation = Quaternion.identity }, ClipBoxData.Default);
				Assert.IsTrue(_store.SetClipBoxes(light, new[]
				{
					ClipBoxReference.Subtract(a), ClipBoxReference.Keep(b), ClipBoxReference.Keep(c), ClipBoxReference.Subtract(d)
				}), $"{light.Type}: four distinct boxes.");
				Assert.IsTrue(_store.TryGetClipBoxes(light, read, out var full));
				Assert.AreEqual(4, full);
				Assert.IsTrue(_store.Remove(d));
			}

			LogAssert.NoUnexpectedReceived();
		}

		/// <summary>
		/// <c>TryGetClipBoxes</c> writes into the caller's span: a span shorter than the light's list gets the first
		/// boxes that fit and their count, an empty span gets nothing, and neither throws.
		/// <para>Guards a write past the caller's buffer (stack memory with <c>stackalloc</c>).</para>
		/// </summary>
		[Test]
		public void TryGetClipBoxes_ShortSpan_ReturnsWhatFits()
		{
			var boxes = new ClipBoxHandle[4];
			var references = new ClipBoxReference[4];
			for (var i = 0; i < 4; i++)
			{
				boxes[i] = _store.AddClipBox(At(i), ClipBoxData.Default);
				references[i] = new ClipBoxReference(boxes[i], i % 2 == 0 ? ClipBoxRole.Keep : ClipBoxRole.Subtract);
			}

			foreach (var light in new[] { _store.AddSpotLight(At(0f), Spot(1f)), _store.AddPointLight(float3.zero, Point(1f)) })
			{
				Assert.IsTrue(_store.SetClipBoxes(light, references));

				var two = new ClipBoxReference[2];
				Assert.IsTrue(_store.TryGetClipBoxes(light, two, out var count));
				Assert.AreEqual(2, count);
				Assert.AreEqual(references[0], two[0]);
				Assert.AreEqual(references[1], two[1]);

				Assert.IsTrue(_store.TryGetClipBoxes(light, Span<ClipBoxReference>.Empty, out count));
				Assert.AreEqual(0, count);

				// With a removed box in the list, the span still fills with live boxes only.
				Assert.IsTrue(_store.Remove(boxes[0]));
				Assert.IsTrue(_store.TryGetClipBoxes(light, two, out count));
				Assert.AreEqual(2, count);
				Assert.AreEqual(references[1], two[0]);
				Assert.AreEqual(references[2], two[1]);

				// Put the box back for the next light (a new handle at the same index).
				boxes[0] = _store.AddClipBox(At(0f), ClipBoxData.Default);
				references[0] = new ClipBoxReference(boxes[0], ClipBoxRole.Keep);
			}
		}

		// ---------- Helpers ----------

		private Transform NewTransform(float x)
		{
			var transform = Track(new GameObject("Fuluma Test Transform") { hideFlags = HideFlags.HideAndDontSave }).transform;
			transform.position = new Vector3(x, 0f, 0f);
			return transform;
		}

		private T Track<T>(T obj) where T : Object
		{
			_created.Add(obj);
			return obj;
		}
	}
}

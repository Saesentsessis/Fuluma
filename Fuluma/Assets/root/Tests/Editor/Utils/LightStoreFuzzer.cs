using System;
using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Utils;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;
using Random = System.Random;

namespace Saesentsessis.Fuluma.Tests.Editor.Utils
{
	/// <summary>
	/// Drives a <see cref="LightStore"/> with a seeded random sequence of calls (lights and clip boxes of every kind added,
	/// removed, changed, moved, cleared and synced) while keeping a managed model of what the store should hold, and
	/// checks the store against the model (<see cref="Verify"/>). Every assertion message carries the seed, the step and
	/// the operation. Lights are told apart by their range, which is unique per add and per data change.
	/// </summary>
	internal sealed class LightStoreFuzzer : IDisposable
	{
		private const float PositionTolerance = 1e-5f;

		/// <summary>
		/// Degrees allowed between a rotation's forward axis and the direction decoded from its packed form. This only has
		/// to tell one light's direction from another's (random rotations, tens of degrees apart). How accurate the
		/// packing is (at most 0.0031 degrees since the rounded atan2 elevation, 2026-12-02) is
		/// <see cref="DataPackingTests"/>' subject.
		/// </summary>
		private const float DirectionToleranceDegrees = 0.5f;

		/// <summary>
		/// How often each operation is picked (relative weights) when the lights are the subject.
		/// </summary>
		public static readonly (Operation operation, int weight)[] LightWeights =
		{
			(Operation.AddStaticSpot, 10), (Operation.AddDynamicSpot, 10), (Operation.AddStaticPoint, 10),
			(Operation.AddDynamicPoint, 10), (Operation.RemoveLight, 28), (Operation.SetLightData, 12),
			(Operation.SetLightPlacement, 10), (Operation.MoveLightsInABatch, 5), (Operation.MoveDynamicLights, 8),
			(Operation.SyncDynamicLights, 8), (Operation.ClearSpotLights, 1), (Operation.ClearPointLights, 1),
			(Operation.AddStaticBox, 3), (Operation.AddDynamicBox, 2), (Operation.RemoveBox, 3), (Operation.SetLightBoxes, 8),
			(Operation.ClearEverything, 1)
		};

		/// <summary>
		/// How often each operation is picked when the clip boxes are the subject.
		/// </summary>
		public static readonly (Operation operation, int weight)[] ClipBoxWeights =
		{
			(Operation.AddStaticSpot, 4), (Operation.AddDynamicSpot, 4), (Operation.AddStaticPoint, 4),
			(Operation.AddDynamicPoint, 4), (Operation.RemoveLight, 10), (Operation.SyncDynamicLights, 2),
			(Operation.AddStaticBox, 12), (Operation.AddDynamicBox, 10), (Operation.RemoveBox, 16), (Operation.SetBoxShape, 8),
			(Operation.SetBoxPlacement, 8), (Operation.MoveAndSyncDynamicBoxes, 8), (Operation.SetLightBoxes, 24),
			(Operation.ClearBoxes, 1), (Operation.ClearSpotLights, 1), (Operation.ClearEverything, 1)
		};

		// ---------- Checks with messages built only on failure ----------

		/// <summary>
		/// <c>Assert.AreEqual</c>, formatting <paramref name="message"/> only when the values differ (the same failure
		/// output; the fuzz tests check thousands of values per step).
		/// </summary>
		private static void Equal<T>(T expected, T actual, Func<string> message)
		{
			if (EqualityComparer<T>.Default.Equals(expected, actual) == false)
				Assert.AreEqual(expected, actual, message());
		}

		private static void Near(float expected, float actual, float delta, Func<string> message)
		{
			if (math.abs(expected - actual) > delta || float.IsNaN(actual))
				Assert.AreEqual(expected, actual, delta, message());
		}

		private static void Less(float value, float limit, Func<string> message)
		{
			if ((value < limit) == false)
				Assert.Less(value, limit, message());
		}

		private static void Less(int value, int limit, Func<string> message)
		{
			if (value >= limit)
				Assert.Less(value, limit, message());
		}

		private static void True(bool condition, Func<string> message)
		{
			if (condition == false)
				Assert.Fail(message());
		}

		/// <summary>
		/// The shader's decode (<c>FulumaDecodePolarDirection</c>): azimuth in the high 16 bits, elevation in the low.
		/// </summary>
		private static float3 DecodeDirection(uint packed)
		{
			var azimuth = ((packed >> 16) / 65535f * 2f - 1f) * math.PI;
			var elevation = ((packed & 0xFFFF) / 65535f * 2f - 1f) * (0.5f * math.PI);
			return new float3(math.cos(elevation) * math.sin(azimuth), math.sin(elevation), math.cos(elevation) * math.cos(azimuth));
		}

		/// <summary>
		/// A light emits with a positive (half) intensity, alpha and at least one color channel.
		/// </summary>
		private static bool Emits(Color32 color, float packedIntensity)
			=> packedIntensity > 0f && color.a != 0 && (color.r | color.g | color.b) != 0;

		private static void AssertPosition(Vector3 expected, float3 actual, Func<string> message)
		{
			if ((math.distance(expected, actual) < PositionTolerance) == false)
				Assert.Fail($"{message()} Expected {expected}, got {actual}.");
		}

		private readonly List<Object> _created = new();
		private readonly List<ModelLight> _lights = new();
		private readonly List<ModelBox> _boxes = new();
		private readonly List<LightHandle> _deadLights = new();
		private readonly List<ClipBoxHandle> _deadBoxes = new();
		private readonly ClipBoxReference[] _readReferences = new ClipBoxReference[LightStore.MaxClipBoxesPerLight];
		private readonly LightStore _store;
		private readonly Random _random;
		private readonly (Operation operation, int weight)[] _weights;
		private readonly int _totalWeight;
		private readonly int _seed;
		private int _nextKey;
		private int _step;
		private string _context;

		/// <param name="store">The store to drive (the caller owns it).</param>
		/// <param name="seed">Seed of every random choice; part of every failure message.</param>
		/// <param name="weights">How often each operation is picked (relative weights).</param>
		public LightStoreFuzzer(LightStore store, int seed, (Operation operation, int weight)[] weights)
		{
			_store = store;
			_seed = seed;
			_random = new Random(seed);
			_weights = weights;

			foreach (var (_, weight) in weights)
				_totalWeight += weight;

			_context = $"seed {seed}, before the first step";
		}

		/// <summary>
		/// "seed, step (operation)" of the last step, for failure messages.
		/// </summary>
		public string Context => _context;

		public int LightCount => _lights.Count;

		public int DeadLightHandleCount => _deadLights.Count;

		public int DeadBoxHandleCount => _deadBoxes.Count;

		/// <summary>
		/// Applies one random operation to the store and the model.
		/// </summary>
		public Operation Step()
		{
			var operation = Pick(_weights, _totalWeight);
			_context = $"seed {_seed}, step {_step++} ({operation})";
			Apply(operation);
			return operation;
		}

		/// <summary>
		/// Tells the model that the store synced every dynamic light and box with its Transform outside
		/// <see cref="Step"/> (a GPU upload does).
		/// </summary>
		public void NoteEverythingSynced()
		{
			foreach (var light in _lights)
			{
				if (light.Dynamic == false)
					continue;

				light.Position = light.Transform.position;
				light.Rotation = light.Transform.rotation;
			}

			foreach (var box in _boxes)
			{
				if (box.Alive && box.Dynamic)
					box.Matrix = box.Transform.localToWorldMatrix;
			}
		}

		/// <summary>
		/// The store indices of the live boxes.
		/// </summary>
		public void GetLiveBoxIndices(List<int> indices)
		{
			indices.Clear();
			foreach (var box in _boxes)
			{
				if (box.Alive)
					indices.Add(box.Handle.Slot.Index);
			}
		}

		/// <summary>
		/// Checks the whole store against the model: counts, every live light's arrays, every live box, and a sample of
		/// dead handles.
		/// </summary>
		public void Verify()
		{
			VerifyCounts();
			VerifyPool(point: false, LightTransformMode.Static);
			VerifyPool(point: false, LightTransformMode.Dynamic);
			VerifyPool(point: true, LightTransformMode.Static);
			VerifyPool(point: true, LightTransformMode.Dynamic);
			VerifyBoxes();
			VerifyDeadHandles();
		}

		public int LiveBoxCount()
		{
			var count = 0;
			foreach (var box in _boxes)
			{
				if (box.Alive)
					count++;
			}

			return count;
		}

		private Operation Pick((Operation operation, int weight)[] weights, int totalWeight)
		{
			var roll = _random.Next(totalWeight);
			foreach (var (operation, weight) in weights)
			{
				if (roll < weight)
					return operation;

				roll -= weight;
			}

			return weights[0].operation;
		}

		private void Apply(Operation operation)
		{
			switch (operation)
			{
				case Operation.AddStaticSpot: AddLight(point: false, dynamic: false); break;
				case Operation.AddDynamicSpot: AddLight(point: false, dynamic: true); break;
				case Operation.AddStaticPoint: AddLight(point: true, dynamic: false); break;
				case Operation.AddDynamicPoint: AddLight(point: true, dynamic: true); break;
				case Operation.RemoveLight: RemoveLight(); break;
				case Operation.SetLightData: SetLightData(); break;
				case Operation.SetLightPlacement: SetLightPlacement(); break;
				case Operation.MoveLightsInABatch: MoveLightsInABatch(); break;
				case Operation.MoveDynamicLights: MoveDynamicLights(); break;
				case Operation.SyncDynamicLights: SyncDynamicLights(); break;
				case Operation.ClearSpotLights: ClearLights(point: false); break;
				case Operation.ClearPointLights: ClearLights(point: true); break;
				case Operation.AddStaticBox: AddBox(dynamic: false); break;
				case Operation.AddDynamicBox: AddBox(dynamic: true); break;
				case Operation.RemoveBox: RemoveBox(); break;
				case Operation.SetBoxShape: SetBoxShape(); break;
				case Operation.SetBoxPlacement: SetBoxPlacement(); break;
				case Operation.MoveAndSyncDynamicBoxes: MoveAndSyncDynamicBoxes(); break;
				case Operation.SetLightBoxes: SetLightBoxes(); break;
				case Operation.ClearBoxes: ClearBoxes(); break;
				case Operation.ClearEverything: ClearEverything(); break;
				default: throw new ArgumentOutOfRangeException(nameof(operation), operation, null);
			}
		}

		// ---------- Operations ----------

		private void AddLight(bool point, bool dynamic)
		{
			if (_lights.Count >= 120)
			{
				RemoveLight();
				return;
			}

			var light = new ModelLight
			{
				Point = point,
				Dynamic = dynamic,
				Position = RandomPosition(),
				Rotation = RandomRotation()
			};

			if (dynamic)
			{
				light.Transform = Track(new GameObject("Fuluma Fuzz Light") { hideFlags = HideFlags.HideAndDontSave }).transform;
				light.Transform.SetPositionAndRotation(light.Position, light.Rotation);
			}

			if (point)
			{
				light.Data = RandomPointData();
				light.Handle = dynamic
					? _store.AddPointLight(light.Transform, light.Data.Point)
					: _store.AddPointLight((float3)light.Position, light.Data.Point);
			}
			else
			{
				light.Data = RandomSpotData();
				light.Handle = dynamic
					? _store.AddSpotLight(light.Transform, light.Data.Spot)
					: _store.AddSpotLight(new Placement { Position = light.Position, Rotation = light.Rotation }, light.Data.Spot);
			}

			Assert.AreEqual(point ? FakeLightType.Point : FakeLightType.Spot, light.Handle.Type, _context);
			Assert.AreEqual(dynamic ? LightTransformMode.Dynamic : LightTransformMode.Static, light.Handle.Mode, _context);
			_lights.Add(light);
		}

		private void RemoveLight()
		{
			if (_lights.Count == 0)
				return;

			var index = _random.Next(_lights.Count);
			var light = _lights[index];

			Assert.IsTrue(_store.Remove(light.Handle), $"{_context}: removing a live light.");
			Assert.IsFalse(_store.Remove(light.Handle), $"{_context}: removing it twice.");

			_deadLights.Add(light.Handle);
			_lights.RemoveAt(index);
		}

		private void SetLightData()
		{
			if (_lights.Count == 0)
				return;

			var light = _lights[_random.Next(_lights.Count)];
			if (light.Point)
			{
				light.Data = RandomPointData();
				Assert.IsTrue(_store.SetPointLight(light.Handle, light.Data.Point), _context);
				Assert.IsFalse(_store.SetSpotLight(light.Handle, SpotLightData.Default), $"{_context}: a point handle as a spot light.");
			}
			else
			{
				light.Data = RandomSpotData();
				Assert.IsTrue(_store.SetSpotLight(light.Handle, light.Data.Spot), _context);
				Assert.IsFalse(_store.SetPointLight(light.Handle, PointLightData.Default), $"{_context}: a spot handle as a point light.");
			}
		}

		private void SetLightPlacement()
		{
			if (_lights.Count == 0)
				return;

			var light = _lights[_random.Next(_lights.Count)];
			var position = RandomPosition();
			var rotation = RandomRotation();

			var moved = light.Point
				? _store.SetPointLightPosition(light.Handle, position)
				: _store.SetSpotLightPlacement(light.Handle, new Placement { Position = position, Rotation = rotation });

			// Dynamic lights only follow their Transform.
			Assert.AreEqual(light.Dynamic == false, moved, _context);
			if (moved == false)
				return;

			light.Position = position;
			light.Rotation = rotation;
		}

		/// <summary>
		/// One batched move of each type, over a shuffled subset of every light plus dead handles: only live static
		/// lights of the batch's type move.
		/// </summary>
		private void MoveLightsInABatch()
		{
			var handles = new List<LightHandle>();
			foreach (var light in _lights)
			{
				if (_random.Next(3) != 0)
					handles.Add(light.Handle);
			}

			for (var i = 0; i < _deadLights.Count && i < 8; i++)
				handles.Insert(_random.Next(handles.Count + 1), _deadLights[_random.Next(_deadLights.Count)]);

			// Dead handles have no light in the model.
			var byHandle = new Dictionary<LightHandle, ModelLight>();
			foreach (var light in _lights)
				byHandle[light.Handle] = light;

			var positions = new Vector3[handles.Count];
			var rotations = new Quaternion[handles.Count];
			for (var i = 0; i < handles.Count; i++)
			{
				positions[i] = RandomPosition();
				rotations[i] = RandomRotation();
			}

			var spot = _random.Next(2) == 0;
			var nativeHandles = new NativeArray<LightHandle>(handles.ToArray(), Allocator.TempJob);
			var expectedMoved = 0;
			int moved;

			if (spot)
			{
				var placements = new NativeArray<Placement>(handles.Count, Allocator.TempJob);
				for (var i = 0; i < handles.Count; i++)
					placements[i] = new Placement { Position = positions[i], Rotation = rotations[i] };

				moved = _store.SetSpotLightPlacements(nativeHandles, placements);
				placements.Dispose();
			}
			else
			{
				var nativePositions = new NativeArray<float3>(handles.Count, Allocator.TempJob);
				for (var i = 0; i < handles.Count; i++)
					nativePositions[i] = positions[i];

				moved = _store.SetPointLightPositions(nativeHandles, nativePositions);
				nativePositions.Dispose();
			}

			nativeHandles.Dispose();

			for (var i = 0; i < handles.Count; i++)
			{
				if (byHandle.TryGetValue(handles[i], out var light) == false || light.Dynamic || light.Point == spot)
					continue;

				light.Position = positions[i];
				if (spot)
					light.Rotation = rotations[i];

				expectedMoved++;
			}

			Assert.AreEqual(expectedMoved, moved, $"{_context}: lights moved by the {(spot ? "spot" : "point")} batch.");
		}

		/// <summary>
		/// Moves Transforms without syncing: the store must keep the old placements until the next sync.
		/// </summary>
		private void MoveDynamicLights()
		{
			foreach (var light in _lights)
			{
				if (light.Dynamic && _random.Next(2) == 0)
					light.Transform.SetPositionAndRotation(RandomPosition(), RandomRotation());
			}
		}

		private void SyncDynamicLights()
		{
			var point = _random.Next(2) == 0;
			if (point)
			{
				_store.ScheduleDynamicPointLightSync();
				_store.CompletePointLightJobs(LightTransformMode.Dynamic);
			}
			else
			{
				_store.ScheduleDynamicSpotLightSync();
				_store.CompleteSpotLightJobs(LightTransformMode.Dynamic);
			}

			foreach (var light in _lights)
			{
				if (light.Dynamic == false || light.Point != point)
					continue;

				light.Position = light.Transform.position;
				light.Rotation = light.Transform.rotation;
			}
		}

		private void ClearLights(bool point)
		{
			if (point)
				_store.ClearPointLights();
			else
				_store.ClearSpotLights();

			for (var i = _lights.Count - 1; i >= 0; i--)
			{
				if (_lights[i].Point != point)
					continue;

				_deadLights.Add(_lights[i].Handle);
				_lights.RemoveAt(i);
			}
		}

		private void AddBox(bool dynamic)
		{
			if (LiveBoxCount() >= 40)
			{
				RemoveBox();
				return;
			}

			var box = new ModelBox { Dynamic = dynamic, Shape = RandomShape(), Alive = true };

			if (dynamic)
			{
				box.Transform = Track(new GameObject("Fuluma Fuzz Box") { hideFlags = HideFlags.HideAndDontSave }).transform;
				MoveBoxTransform(box.Transform);
				box.Matrix = box.Transform.localToWorldMatrix;
				box.Handle = _store.AddClipBox(box.Transform, box.Shape);
			}
			else if (_random.Next(2) == 0)
			{
				var placement = new Placement { Position = RandomPosition(), Rotation = RandomRotation() };
				box.Matrix = Matrix4x4.TRS(placement.Position, placement.Rotation, Vector3.one);
				box.Handle = _store.AddClipBox(placement, box.Shape);
			}
			else
			{
				box.Matrix = Matrix4x4.TRS(RandomPosition(), RandomRotation(), RandomScale());
				box.Handle = _store.AddClipBox((float4x4)box.Matrix, box.Shape);
			}

			Assert.AreEqual(dynamic ? LightTransformMode.Dynamic : LightTransformMode.Static, box.Handle.Mode, _context);

			// Stable indices: no two live boxes share one.
			foreach (var other in _boxes)
			{
				if (other.Alive)
					Assert.AreNotEqual(other.Handle.Slot.Index, box.Handle.Slot.Index, $"{_context}: a live box's index was handed out again.");
			}

			_boxes.Add(box);
		}

		private void RemoveBox()
		{
			var box = RandomLiveBox();
			if (box == null)
				return;

			Assert.IsTrue(_store.Remove(box.Handle), $"{_context}: removing a live box.");
			Assert.IsFalse(_store.Remove(box.Handle), $"{_context}: removing it twice.");
			Kill(box);
		}

		private void SetBoxShape()
		{
			var box = RandomLiveBox();
			if (box == null)
				return;

			box.Shape = RandomShape();
			Assert.IsTrue(_store.SetClipBoxShape(box.Handle, box.Shape), _context);

			// A dynamic box is re-packed from where its Transform is now.
			if (box.Dynamic)
				box.Matrix = box.Transform.localToWorldMatrix;
		}

		private void SetBoxPlacement()
		{
			var box = RandomLiveBox();
			if (box == null)
				return;

			bool moved;
			Matrix4x4 matrix;
			if (_random.Next(2) == 0)
			{
				var placement = new Placement { Position = RandomPosition(), Rotation = RandomRotation() };
				matrix = Matrix4x4.TRS(placement.Position, placement.Rotation, Vector3.one);
				moved = _store.SetClipBoxPlacement(box.Handle, placement);
			}
			else
			{
				matrix = Matrix4x4.TRS(RandomPosition(), RandomRotation(), RandomScale());
				moved = _store.SetClipBoxPlacement(box.Handle, (float4x4)matrix);
			}

			Assert.AreEqual(box.Dynamic == false, moved, _context);
			if (moved)
				box.Matrix = matrix;
		}

		private void MoveAndSyncDynamicBoxes()
		{
			foreach (var box in _boxes)
			{
				if (box.Alive && box.Dynamic && _random.Next(2) == 0)
					MoveBoxTransform(box.Transform);
			}

			_store.ScheduleDynamicClipBoxSync().Complete();
			_store.CompleteClipBoxJobs();

			foreach (var box in _boxes)
			{
				if (box.Alive && box.Dynamic)
					box.Matrix = box.Transform.localToWorldMatrix;
			}
		}

		private void SetLightBoxes()
		{
			if (_lights.Count == 0)
				return;

			var light = _lights[_random.Next(_lights.Count)];
			var count = _random.Next(LightStore.MaxClipBoxesPerLight + 1);
			var chosen = new List<(ModelBox box, ClipBoxRole role)>();

			for (var i = 0; i < count; i++)
			{
				var box = RandomLiveBox();
				if (box == null || chosen.Exists(entry => entry.box == box))
					continue;

				chosen.Add((box, _random.Next(2) == 0 ? ClipBoxRole.Keep : ClipBoxRole.Subtract));
			}

			var references = new ClipBoxReference[chosen.Count];
			for (var i = 0; i < references.Length; i++)
				references[i] = new ClipBoxReference(chosen[i].box.Handle, chosen[i].role);

			Assert.IsTrue(_store.SetClipBoxes(light.Handle, references), _context);
			light.Boxes.Clear();
			light.Boxes.AddRange(chosen);

			// A dead box in the list rejects the whole call and leaves the light as it was.
			if (_deadBoxes.Count > 0)
			{
				var withDead = new[] { ClipBoxReference.Keep(_deadBoxes[_random.Next(_deadBoxes.Count)]) };
				Assert.IsFalse(_store.SetClipBoxes(light.Handle, withDead), $"{_context}: a removed box as a reference.");
			}
		}

		private void ClearBoxes()
		{
			_store.ClearClipBoxes();
			foreach (var box in _boxes)
			{
				if (box.Alive)
					Kill(box);
			}
		}

		private void ClearEverything()
		{
			_store.Clear();

			foreach (var light in _lights)
				_deadLights.Add(light.Handle);

			_lights.Clear();

			foreach (var box in _boxes)
			{
				if (box.Alive)
					Kill(box);
			}
		}

		private void Kill(ModelBox box)
		{
			box.Alive = false;
			_deadBoxes.Add(box.Handle);

			foreach (var light in _lights)
				light.Boxes.RemoveAll(entry => entry.box == box);
		}

		// ---------- Verification ----------

		private void VerifyCounts()
		{
			Equal(CountLights(false, false), _store.StaticSpotLightCount, () => $"{_context}: static spot lights.");
			Equal(CountLights(false, true), _store.DynamicSpotLightCount, () => $"{_context}: dynamic spot lights.");
			Equal(CountLights(true, false), _store.StaticPointLightCount, () => $"{_context}: static point lights.");
			Equal(CountLights(true, true), _store.DynamicPointLightCount, () => $"{_context}: dynamic point lights.");
			Equal(LiveBoxCount(), _store.ClipBoxCount, () => $"{_context}: clip boxes.");
		}

		/// <summary>
		/// Finds every model light of the pool in the store's arrays by its unique range, then checks every array at that
		/// index against the light.
		/// </summary>
		private void VerifyPool(bool point, LightTransformMode mode)
		{
			if (_store.IsAllocated == false)
				return;

			var dynamic = mode == LightTransformMode.Dynamic;
			var count = CountLights(point, dynamic);

			// Reading the references flushes the queued box removals, like the GPU upload does.
			var references = point ? _store.GetPointLightClipBoxReferences(mode) : _store.GetSpotLightClipBoxReferences(mode);
			Equal(count, references.Length, () => $"{_context}: reference list length ({(point ? "point" : "spot")}, {mode}).");
			Equal(0, _store.PendingClipBoxRemovals, () => $"{_context}: removals left after the flush.");

			var indexOfKey = new Dictionary<float, int>();
			if (point)
			{
				var transforms = _store.GetPointLightTransforms(mode);
				Equal(count, transforms.Length, () => $"{_context}: point transforms ({mode}).");
				Equal(count, _store.GetPointLights(mode).Length, () => $"{_context}: point lights ({mode}).");
				for (var i = 0; i < transforms.Length; i++)
					indexOfKey.Add(transforms[i].Range, i);
			}
			else
			{
				var lights = _store.GetSpotLights(mode);
				Equal(count, lights.Length, () => $"{_context}: spot lights ({mode}).");
				Equal(count, _store.GetSpotLightTransforms(mode).Length, () => $"{_context}: spot transforms ({mode}).");
				for (var i = 0; i < lights.Length; i++)
					indexOfKey.Add(lights[i].Range, i);
			}

			foreach (var light in _lights)
			{
				if (light.Point != point || light.Dynamic != dynamic)
					continue;

				True(_store.Contains(light.Handle), () => $"{_context}: a live handle isn't in the store.");
				True(indexOfKey.TryGetValue(light.Key, out var index), () => $"{_context}: light with range {light.Key} isn't in its pool.");

				if (point)
					VerifyPointLight(light, mode, index);
				else
					VerifySpotLight(light, mode, index);

				VerifyReferences(light, references[index]);
			}
		}

		private void VerifySpotLight(ModelLight light, LightTransformMode mode, int index)
		{
			// Built only when a check fails: formatting every light at every step was most of the fuzz tests' time.
			string What() => $"{_context}: spot light with range {light.Key} at dense index {index} ({mode})";

			PackingKernels.PackSpotLight(light.Data.Spot, out var expected);
			var packed = _store.GetSpotLights(mode)[index];
			Equal(expected, packed, () => $"{What()}: packed light.");

			var transform = _store.GetSpotLightTransforms(mode)[index];
			AssertPosition(light.Position, transform.Position, () => $"{What()}: packed position.");

			var forward = (float3)(light.Rotation * Vector3.forward);
			var decoded = DecodeDirection(transform.PackedDirection);
			var degrees = math.degrees(math.acos(math.saturate(math.dot(decoded, forward))));
			Less(degrees, DirectionToleranceDegrees, () => $"{What()}: packed direction is {degrees} degrees off.");

			_store.GetSpotLightCullingInput(mode, out var spheres, out var cullingData, out _);
			var culling = cullingData[index];
			var emits = Emits(light.Data.Spot.Color, (float)packed.Intensity);

			AssertPosition(light.Position, culling.PositionRange.xyz, () => $"{What()}: culling position.");
			Less(math.distance(culling.DirectionCosOuter.xyz, forward), 1e-4f, () => $"{What()}: culling direction.");
			Equal(packed.CosOuter, culling.DirectionCosOuter.w, () => $"{What()}: culling cosine.");
			Equal(emits == false, culling.IsDark, () => $"{What()}: dark in the culling record.");
			if (emits)
				Equal(packed.Range, culling.PositionRange.w, () => $"{What()}: culling range.");

			// The sphere is the record's own (so the checks above pin it to the light).
			var sphere = culling.BoundingSphere();
			Less(math.distance(sphere.xyz, spheres[index].xyz), 1e-3f, () => $"{What()}: culling sphere center.");
			if (emits)
				Near(sphere.w, spheres[index].w, 1e-4f * sphere.w, () => $"{What()}: culling sphere radius.");
			else
				Equal(SpotLightCullingData.DarkRadius, spheres[index].w, () => $"{What()}: a dark light's sphere.");
		}

		private void VerifyPointLight(ModelLight light, LightTransformMode mode, int index)
		{
			string What() => $"{_context}: point light with range {light.Key} at dense index {index} ({mode})";

			var transform = _store.GetPointLightTransforms(mode)[index];
			AssertPosition(light.Position, transform.Position, () => $"{What()}: packed position.");

			var packed = _store.GetPointLights(mode)[index];
			Equal(ColorUtils.ToPackedRgba(light.Data.Point.Color), packed.PackedColor, () => $"{What()}: packed color.");
			Equal(((half)light.Data.Point.Intensity).value, packed.Intensity.value, () => $"{What()}: packed intensity.");

			_store.GetPointLightCullingInput(mode, out var spheres, out _);
			var emits = Emits(light.Data.Point.Color, (float)packed.Intensity);
			AssertPosition(light.Position, spheres[index].xyz, () => $"{What()}: culling sphere center.");
			Equal(emits ? light.Key : SpotLightCullingData.DarkRadius, spheres[index].w, () => $"{What()}: culling sphere radius.");
		}

		/// <summary>
		/// The light reads exactly its live boxes, in the order they were set, through the API and in the packed (GPU) form.
		/// </summary>
		private void VerifyReferences(ModelLight light, PackedClipBoxReferences packed)
		{
			string What() => $"{_context}: boxes of the light with range {light.Key}";

			True(_store.TryGetClipBoxes(light.Handle, _readReferences, out var count), What);
			Equal(light.Boxes.Count, count, () => $"{What()}: count.");
			Equal(light.Boxes.Count, packed.UsedCount, () => $"{What()}: used slots in the packed references.");

			for (var i = 0; i < count; i++)
			{
				var slot = i;
				var (box, role) = light.Boxes[i];
				Equal(new ClipBoxReference(box.Handle, role), _readReferences[i], () => $"{What()}: reference {slot}.");
				True(PackedClipBoxReferences.TryDecode(packed[i], out var boxIndex, out var packedRole), () => $"{What()}: slot {slot}.");
				Equal(box.Handle.Slot.Index, boxIndex, () => $"{What()}: packed box index {slot}.");
				Equal(role, packedRole, () => $"{What()}: packed role {slot}.");
			}
		}

		private void VerifyBoxes()
		{
			if (_store.IsAllocated == false)
				return;

			var packedBoxes = _store.GetClipBoxes();
			foreach (var box in _boxes)
			{
				if (box.Alive == false)
					continue;

				var index = box.Handle.Slot.Index;
				string What() => $"{_context}: {(box.Dynamic ? "dynamic" : "static")} box at index {index}";

				True(_store.Contains(box.Handle), () => $"{What()} isn't in the store.");
				Less(index, _store.ClipBoxIndexCount, () => $"{What()}: beyond the index count.");

				var packed = packedBoxes[index];
				var halfSize = 0.5f * (float3)box.Shape.Size;
				var scale = math.cmax(halfSize);

				for (var x = -1; x <= 1; x += 2)
				for (var y = -1; y <= 1; y += 2)
				for (var z = -1; z <= 1; z += 2)
				{
					var corner = new float3(x, y, z);
					var world = (float3)box.Matrix.MultiplyPoint3x4((float3)box.Shape.Center + corner * halfSize);
					var mapped = packed.ToBox(world);
					Less(math.distance(mapped, corner), 2e-3f, () => $"{What()}: corner {corner} maps to {mapped} (box scale {scale}).");
				}
			}
		}

		private void VerifyDeadHandles()
		{
			// A sample: the lists only grow.
			for (var i = 0; i < 6 && _deadLights.Count > 0; i++)
			{
				var handle = _deadLights[_random.Next(_deadLights.Count)];
				True(_store.Contains(handle) == false, () => $"{_context}: a removed light's handle is valid again.");
			}

			for (var i = 0; i < 6 && _deadBoxes.Count > 0; i++)
			{
				var handle = _deadBoxes[_random.Next(_deadBoxes.Count)];
				True(_store.Contains(handle) == false, () => $"{_context}: a removed box's handle is valid again.");
			}
		}

		// ---------- Helpers ----------

		private int CountLights(bool point, bool dynamic)
		{
			var count = 0;
			foreach (var light in _lights)
			{
				if (light.Point == point && light.Dynamic == dynamic)
					count++;
			}

			return count;
		}

		private ModelBox RandomLiveBox()
		{
			var live = LiveBoxCount();
			if (live == 0)
				return null;

			var pick = _random.Next(live);
			foreach (var box in _boxes)
			{
				if (box.Alive && pick-- == 0)
					return box;
			}

			return null;
		}

		private float NextFloat(float min, float max) => min + (float)_random.NextDouble() * (max - min);

		private Vector3 RandomPosition() => new(NextFloat(-50f, 50f), NextFloat(-50f, 50f), NextFloat(-50f, 50f));

		private Quaternion RandomRotation() => Quaternion.Euler(NextFloat(-180f, 180f), NextFloat(-180f, 180f), NextFloat(-180f, 180f));

		private Vector3 RandomScale() => new(NextFloat(0.5f, 2f), NextFloat(0.5f, 2f), NextFloat(0.5f, 2f));

		private void MoveBoxTransform(Transform transform)
		{
			transform.SetPositionAndRotation(RandomPosition(), RandomRotation());
			transform.localScale = RandomScale();
		}

		private ClipBoxData RandomShape() => new()
		{
			Center = new Vector3(NextFloat(-2f, 2f), NextFloat(-2f, 2f), NextFloat(-2f, 2f)),
			Size = new Vector3(NextFloat(0.5f, 4f), NextFloat(0.5f, 4f), NextFloat(0.5f, 4f))
		};

		/// <summary>
		/// Every sixth light or so emits nothing (zero intensity, zero alpha or black): its culling sphere is the dark one.
		/// </summary>
		private Color32 RandomColor()
		{
			var kind = _random.Next(12);
			if (kind == 0)
				return new Color32(200, 100, 50, 0);

			if (kind == 1)
				return new Color32(0, 0, 0, 255);

			return new Color32((byte)_random.Next(1, 256), (byte)_random.Next(256), (byte)_random.Next(256), (byte)_random.Next(1, 256));
		}

		/// <summary>
		/// The range is the light's identity in the store's arrays: a new one for every add and every data change.
		/// Quarter steps are exact in a float.
		/// </summary>
		private float NextKey() => 1f + 0.25f * _nextKey++;

		private SpotLightData RandomSpotData()
		{
			var outer = NextFloat(2f, 178f);
			return new SpotLightData
			{
				Color = RandomColor(),
				Intensity = _random.Next(12) == 0 ? 0f : NextFloat(0.1f, 20f),
				Range = NextKey(),
				InnerAngleDegrees = NextFloat(0f, outer),
				OuterAngleDegrees = outer
			};
		}

		private PointLightData RandomPointData() => new()
		{
			Color = RandomColor(),
			Intensity = _random.Next(12) == 0 ? 0f : NextFloat(0.1f, 20f),
			Range = NextKey()
		};

		private T Track<T>(T obj) where T : Object
		{
			_created.Add(obj);
			return obj;
		}

		/// <summary>
		/// Destroys the GameObjects the dynamic lights and boxes follow. Empty or destroy the store first: its
		/// TransformAccessArrays hold them.
		/// </summary>
		public void Dispose()
		{
			foreach (var obj in _created)
			{
				if (obj != null)
					Object.DestroyImmediate(obj);
			}

			_created.Clear();
		}

		public enum Operation
		{
			AddStaticSpot,
			AddDynamicSpot,
			AddStaticPoint,
			AddDynamicPoint,
			RemoveLight,
			SetLightData,
			SetLightPlacement,
			MoveLightsInABatch,
			MoveDynamicLights,
			SyncDynamicLights,
			ClearSpotLights,
			ClearPointLights,
			AddStaticBox,
			AddDynamicBox,
			RemoveBox,
			SetBoxShape,
			SetBoxPlacement,
			MoveAndSyncDynamicBoxes,
			SetLightBoxes,
			ClearBoxes,
			ClearEverything
		}

		private sealed class ModelLight
		{
			public readonly List<(ModelBox box, ClipBoxRole role)> Boxes = new();
			public LightHandle Handle;
			public bool Point;
			public bool Dynamic;
			public Vector3 Position;
			public Quaternion Rotation;
			/// <summary>
			/// The light's data, of its type (the point flag).
			/// </summary>
			public UnionLightData Data;
			public Transform Transform;

			/// <summary>
			/// The light's current range: unique among every light the test ever made.
			/// </summary>
			public float Key => Point ? Data.Point.Range : Data.Spot.Range;
		}

		private sealed class ModelBox
		{
			public ClipBoxHandle Handle;
			public bool Dynamic;
			public bool Alive;
			public ClipBoxData Shape;

			/// <summary>
			/// Local-to-world matrix the store last packed the box with.
			/// </summary>
			public Matrix4x4 Matrix;
			public Transform Transform;
		}
	}
}

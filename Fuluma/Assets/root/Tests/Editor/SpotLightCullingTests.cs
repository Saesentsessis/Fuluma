using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Culling;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Unity.Collections;
using Unity.Jobs.LowLevel.Unsafe;
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;
using Random = System.Random;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// CPU culling of spot lights (<see cref="SpotLightCuller"/>): never drops a visible light, sorts lights into the two
	/// shader passes, and its cost for 65536 lights. No graphics device needed.
	/// </summary>
	public class SpotLightCullingTests
	{
		private const int MaxLights = FulumaSpotLightRenderPass.DefaultMaxVisibleLights;

		/// <summary>
		/// The LOD a screen size maps to (the number of switch sizes it's below, the last LOD's excluded), or -1 within
		/// 2% of a switch size.
		/// </summary>
		private static int ExpectedLod(float screenSize, float[] screenSizes)
		{
			var lod = 0;

			for (var i = 0; i < screenSizes.Length - 1; i++)
			{
				if (math.abs(screenSize / screenSizes[i] - 1f) < 0.02f)
					return -1;

				if (screenSize < screenSizes[i])
					lod++;
			}

			return lod;
		}

		/// <summary>
		/// Wall-clock milliseconds of each run, sorted, after <paramref name="warmUp"/> untimed runs (Burst compile,
		/// worker threads, caches).
		/// </summary>
		private static List<double> TimeMilliseconds(System.Action action, int iterations = 200, int warmUp = 10)
		{
			for (var i = 0; i < warmUp; i++)
				action();

			var samples = new List<double>(iterations);
			var stopwatch = new Stopwatch();

			for (var i = 0; i < iterations; i++)
			{
				stopwatch.Restart();
				action();
				stopwatch.Stop();
				samples.Add(stopwatch.Elapsed.TotalMilliseconds);
			}

			samples.Sort();
			return samples;
		}

		private static T WithoutJobWorkers<T>(System.Func<T> action)
		{
			var workers = JobsUtility.JobWorkerCount;
			JobsUtility.JobWorkerCount = 0;

			try
			{
				return action();
			}
			finally
			{
				JobsUtility.JobWorkerCount = workers;
			}
		}

		private static double Median(List<double> sorted) => sorted[sorted.Count / 2];

		private static string Percentiles(List<double> sorted)
			=> $"median {Median(sorted):F3} ms, p10 {sorted[sorted.Count / 10]:F3}, p90 {sorted[sorted.Count * 9 / 10]:F3}";

		private static Vector3 RandomDirection(Random random)
		{
			Vector3 v;
			do
			{
				v = new Vector3((float)(random.NextDouble() * 2.0 - 1.0), (float)(random.NextDouble() * 2.0 - 1.0), (float)(random.NextDouble() * 2.0 - 1.0));
			} while (v.sqrMagnitude < 0.01f || v.sqrMagnitude > 1f);

			return v.normalized;
		}

		/// <summary>
		/// Points of the true volume: apex, cone side, cap and interior (cone of the clamped outer half-angle, range sphere).
		/// </summary>
		private static IEnumerable<Vector3> SampleVolume(Vector3 position, Quaternion rotation, SpotLightData data)
		{
			var halfAngle = math.radians(math.min(data.OuterAngleDegrees * 0.5f, SpotLightData.MaxOuterHalfAngleDegrees));

			yield return position;

			for (var a = 0; a < 24; a++)
			{
				var azimuth = a * (2f * math.PI / 24);

				for (var p = 1; p <= 6; p++)
				{
					var polar = halfAngle * p / 6f;
					var direction = rotation * new Vector3(math.cos(azimuth) * math.sin(polar), math.sin(azimuth) * math.sin(polar), math.cos(polar));

					for (var t = 1; t <= 6; t++)
						yield return position + direction * (data.Range * t / 6f);
				}
			}

			yield return position + rotation * Vector3.forward * data.Range;
		}

		private static bool InClip(Matrix4x4 clip, Vector3 point)
		{
			var c = clip * new Vector4(point.x, point.y, point.z, 1f);
			return c.w > 0f && math.abs(c.x) <= c.w && math.abs(c.y) <= c.w && math.abs(c.z) <= c.w;
		}

		private LightStore _store;
		private SpotLightCuller _culler;
		private GameObject _cameraObject;
		private Camera _camera;
		private float[] _lodScreenSizes;
		private SpotLightProxyShape[] _lodShapes;

		// Scratch lists of Culling_OutsideLights_NeverReachTheNearPlane's geometric check.
		private readonly List<Vector3> _proxyVertices = new();
		private readonly List<(Vector3 normal, float offset)> _proxyPlanes = new();
		private readonly List<Vector3> _polygonA = new();
		private readonly List<Vector3> _polygonB = new();

		[SetUp]
		public void SetUp()
		{
			_store = ScriptableObject.CreateInstance<LightStore>();
			_culler = new SpotLightCuller();

			_cameraObject = new GameObject("Fuluma Culling Test Camera") { hideFlags = HideFlags.HideAndDontSave };
			_camera = _cameraObject.AddComponent<Camera>();
			_camera.enabled = false;
			_camera.aspect = 16f / 9f;
			_camera.fieldOfView = 60f;
			_camera.nearClipPlane = 0.3f;
			_camera.farClipPlane = 150f;

			// The built-in LOD set (3 LODs: screen sizes 0.25, 0.08, 0).
			var lods = SpotLightProxyMeshBuilder.CreateLods(null);
			_lodScreenSizes = lods.ScreenSizes;
			_lodShapes = lods.Shapes;
			Object.DestroyImmediate(lods.Mesh);
		}

		[TearDown]
		public void TearDown()
		{
			_culler.Dispose();
			Object.DestroyImmediate(_store);
			Object.DestroyImmediate(_cameraObject);
		}

		[Test]
		public void Culling_NeverDropsAVisibleLight_AndCullsMostHiddenOnes([Values(false, true)] bool orthographic)
		{
			_camera.orthographic = orthographic;
			_camera.orthographicSize = 20f;
			_camera.transform.SetPositionAndRotation(new Vector3(3f, 2f, -5f), Quaternion.Euler(10f, 25f, 0f));

			var random = new Random(777);
			var lights = new List<(Vector3 position, Quaternion rotation, SpotLightData data)>();

			for (var i = 0; i < 3000; i++)
			{
				var data = SpotLightData.Default;
				data.Range = (float)(0.5 + random.NextDouble() * 12.0);
				data.OuterAngleDegrees = (float)(2.0 + random.NextDouble() * 158.0);
				data.InnerAngleDegrees = data.OuterAngleDegrees * 0.5f;

				var position = new Vector3((float)(random.NextDouble() * 160.0 - 80.0), (float)(random.NextDouble() * 60.0 - 30.0),
					(float)(random.NextDouble() * 160.0 - 80.0));
				var rotation = Quaternion.LookRotation(RandomDirection(random));

				lights.Add((position, rotation, data));
				_store.AddSpotLight(new Placement { Position = position, Rotation = rotation }, data);
			}

			Cull();

			var visible = new HashSet<uint>(StaticInside().Concat(StaticOutside()));
			var clip = _camera.projectionMatrix * _camera.worldToCameraMatrix;
			var sampledVisible = 0;
			var keptWithoutVisibleSample = 0;

			for (var i = 0; i < lights.Count; i++)
			{
				var (position, rotation, data) = lights[i];
				var anyInside = SampleVolume(position, rotation, data).Any(p => InClip(clip, p));

				if (anyInside)
				{
					sampledVisible++;
					Assert.IsTrue(visible.Contains((uint)i), $"Light {i} at {position} has a visible part but was culled.");
				}
				else if (visible.Contains((uint)i))
				{
					keptWithoutVisibleSample++;
				}
			}

			TestContext.WriteLine($"{lights.Count} lights: {sampledVisible} with a visible sample, culling kept {visible.Count} " +
			                      $"({keptWithoutVisibleSample} without a visible sample).");

			Assert.Greater(sampledVisible, 50, "The test scene should have visible lights.");
			Assert.Less(keptWithoutVisibleSample, sampledVisible / 4 + 10, "Culling keeps too many hidden lights.");
		}

		[Test]
		public void Culling_SortsLightsIntoInsideAndOutsidePasses()
		{
			_camera.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);

			var data = SpotLightData.Default;
			data.Range = 5f;
			data.OuterAngleDegrees = 60f;

			// 0: the camera sits at the apex. 1: in the cone near the cap. 2: far ahead. 3: beside the cone, within range.
			_store.AddSpotLight(new Placement { Position = Vector3.zero, Rotation = Quaternion.LookRotation(Vector3.forward) }, data);
			_store.AddSpotLight(new Placement { Position = new Vector3(0f, 0f, -4f), Rotation = Quaternion.LookRotation(Vector3.forward) }, data);
			_store.AddSpotLight(new Placement { Position = new Vector3(0f, 0f, 40f), Rotation = Quaternion.LookRotation(Vector3.forward) }, data);
			_store.AddSpotLight(new Placement { Position = new Vector3(-3f, 0f, 4f), Rotation = Quaternion.LookRotation(Vector3.left) }, data);

			Cull();

			var inside = StaticInside();
			var outside = StaticOutside();

			CollectionAssert.AreEquivalent(new uint[] { 0, 1 }, inside);
			CollectionAssert.AreEquivalent(new uint[] { 2, 3 }, outside);
		}

		[Test]
		public void Culling_CapsVisibleLights_AndReportsDropped()
		{
			_camera.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);

			for (var i = 0; i < 20; i++)
				_store.AddSpotLight(new Placement { Position = new Vector3(0f, 0f, 10f + i), Rotation = Quaternion.identity }, SpotLightData.Default);

			Cull(maxLights: 8);

			Assert.AreEqual(8, _culler.Visible);
			Assert.AreEqual(12, _culler.Dropped);
		}

		/// <summary>
		/// Lights that emit nothing (zero intensity, zero alpha or a black color) are never visible, however they move:
		/// one at a time, in a batch, or as a dynamic light following its Transform. Giving one light back to them makes it
		/// visible again.
		/// </summary>
		[Test]
		public void Culling_SkipsLightsThatEmitNothing()
		{
			_camera.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
			Placement Ahead(float z) => new() { Position = new Vector3(0f, 0f, z), Rotation = Quaternion.identity };

			var zeroIntensity = SpotLightData.Default;
			zeroIntensity.Intensity = 0f;
			var zeroAlpha = SpotLightData.Default;
			zeroAlpha.Color = new Color32(255, 255, 255, 0);
			var black = SpotLightData.Default;
			black.Color = new Color32(0, 0, 0, 255);

			_store.AddSpotLight(Ahead(10f), SpotLightData.Default);
			var dark = _store.AddSpotLight(Ahead(12f), zeroIntensity);
			_store.AddSpotLight(Ahead(14f), zeroAlpha);
			var blackLight = _store.AddSpotLight(Ahead(16f), black);

			var lamp = new GameObject("Fuluma Culling Test Dark Lamp") { hideFlags = HideFlags.HideAndDontSave };
			try
			{
				lamp.transform.SetPositionAndRotation(new Vector3(0f, 0f, 18f), Quaternion.identity);
				_store.AddSpotLight(lamp.transform, zeroIntensity);

				Cull();
				Assert.AreEqual(1, _culler.Visible, "Only the light that emits is visible.");

				// Moved one at a time, in a batch job, and as a dynamic light: still dark.
				_store.SetSpotLightPlacement(dark, Ahead(20f));
				using (var handles = new Unity.Collections.NativeArray<LightHandle>(new[] { blackLight }, Unity.Collections.Allocator.TempJob))
				using (var placements = new Unity.Collections.NativeArray<Placement>(new[] { Ahead(22f) }, Unity.Collections.Allocator.TempJob))
					Assert.AreEqual(1, _store.SetSpotLightPlacements(handles, placements));

				lamp.transform.position = new Vector3(0f, 0f, 24f);
				_store.ScheduleDynamicSpotLightSync().Complete();

				Cull();
				Assert.AreEqual(1, _culler.Visible, "Moving dark lights keeps them culled.");

				_store.SetSpotLight(dark, SpotLightData.Default);
				Cull();
				Assert.AreEqual(2, _culler.Visible, "A light given back its intensity is visible again.");
			}
			finally
			{
				Object.DestroyImmediate(lamp);
			}
		}

		[Test]
		public void Culling_FollowsMovedAndRemovedLights()
		{
			_camera.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);

			var a = _store.AddSpotLight(new Placement { Position = new Vector3(0f, 0f, 10f), Rotation = Quaternion.identity }, SpotLightData.Default);
			var b = _store.AddSpotLight(new Placement { Position = new Vector3(0f, 0f, -50f), Rotation = Quaternion.identity }, SpotLightData.Default);

			Cull();
			Assert.AreEqual(1, _culler.Visible);

			// Move b in front of the camera, then remove a (b swaps into its dense slot).
			_store.SetSpotLightPlacement(b, new Placement { Position = new Vector3(1f, 0f, 12f), Rotation = Quaternion.identity });
			Cull();
			Assert.AreEqual(2, _culler.Visible);

			_store.Remove(a);
			Cull();
			CollectionAssert.AreEquivalent(new uint[] { 0 }, StaticOutside());
		}

		[Test]
		public void Culling_PicksLodsByScreenSize([Values(false, true)] bool orthographic)
		{
			_camera.orthographic = orthographic;
			_camera.orthographicSize = 20f;
			_camera.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);

			var tanHalfY = orthographic ? _camera.orthographicSize : math.tan(math.radians(0.5f * _camera.fieldOfView));
			var expected = new List<int>();
			var used = new HashSet<int>();

			// Pointing sideways, ahead of the camera: always the outside pass.
			foreach (var radius in new[] { 0.5f, 2f, 6f })
			foreach (var distance in new[] { 8f, 16f, 32f, 64f, 128f })
			{
				var data = SpotLightData.Default;
				data.Range = radius;
				data.OuterAngleDegrees = 60f;

				var position = new Vector3(0f, 0f, distance);
				var rotation = Quaternion.LookRotation(Vector3.right);
				var sphere = new SpotLightCullingData(position, rotation * Vector3.forward, radius, math.cos(math.radians(30f))).BoundingSphere();

				var sphereDistance = orthographic ? 1f : math.length(sphere.xyz);
				var screenSize = sphere.w / (sphereDistance * tanHalfY);
				var lod = ExpectedLod(screenSize, _lodScreenSizes);
				if (lod < 0)
					continue; // within 2% of a switch size: either LOD is fine

				_store.AddSpotLight(new Placement { Position = position, Rotation = rotation }, data);
				expected.Add(lod);
				used.Add(lod);
			}

			Cull();

			for (var i = 0; i < expected.Count; i++)
				CollectionAssert.Contains(StaticOutside(expected[i]), (uint)i, $"Light {i} should use LOD{expected[i]}.");

			Assert.IsEmpty(StaticInside());
			Assert.Greater(used.Count, 1, "The scene should cover more than one LOD.");
			TestContext.WriteLine($"Lights per LOD: {OutsidePerLod()}");
		}

		[Test]
		public void Culling_Orthographic_OnlyLightsNearTheNearPlaneUseTheInsidePass()
		{
			_camera.orthographic = true;
			_camera.orthographicSize = 20f;
			_camera.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);

			var data = SpotLightData.Default;
			data.Range = 5f;
			data.OuterAngleDegrees = 60f;

			// 0: apex behind the camera, cone reaching through the near plane. 1: far ahead, pointing sideways.
			_store.AddSpotLight(new Placement { Position = new Vector3(0f, 0f, -2f), Rotation = Quaternion.LookRotation(Vector3.forward) }, data);
			_store.AddSpotLight(new Placement { Position = new Vector3(0f, 0f, 60f), Rotation = Quaternion.LookRotation(Vector3.right) }, data);

			Cull();

			CollectionAssert.AreEquivalent(new uint[] { 0 }, StaticInside());
			CollectionAssert.AreEquivalent(new uint[] { 1 }, StaticOutside());
		}

		[Test]
		public void Culling_SingleLod_DrawsEveryOutsideLightWithIt()
		{
			_camera.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);

			for (var i = 0; i < 10; i++)
				_store.AddSpotLight(new Placement { Position = new Vector3(0f, 0f, 10f + 12f * i), Rotation = Quaternion.LookRotation(Vector3.right) }, SpotLightData.Default);

			_culler.Schedule(_store, SingleLodCullingCamera(), _store.StaticSpotLightCount, 0);
			_culler.Complete(MaxLights);

			Assert.AreEqual(1, _culler.LodCount);
			Assert.AreEqual(10, StaticOutside(0).Length);
			Assert.AreEqual(0, _culler.OutsideDraw(LightTransformMode.Static, 1).length, "There is no LOD1.");
		}

		/// <summary>
		/// With clip classes, every draw region lists its lights without boxes first, then with one box, then keep +
		/// subtract (either order), then two keeps, then two subtracts, then the rest, and the counts it reports match (also
		/// when the maximum cuts regions short).
		/// </summary>
		[TestCase(true, MaxLights)]
		[TestCase(false, MaxLights)]
		[TestCase(true, 25)]
		public void Culling_ClipClasses_OrderEveryRegionByBoxCount(bool lods, int maxLights)
		{
			_camera.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);

			var room = _store.AddClipBox(new Placement { Position = new Vector3(0f, 0f, 20f), Rotation = Quaternion.identity }, ClipBoxData.Default);
			var hole = _store.AddClipBox(new Placement { Position = new Vector3(0f, 0f, 20f), Rotation = Quaternion.identity }, ClipBoxData.Default);
			var hall = _store.AddClipBox(new Placement { Position = new Vector3(0f, 0f, 30f), Rotation = Quaternion.identity }, ClipBoxData.Default);
			// A fourth box: a light's list may name each box only once.
			var pillar = _store.AddClipBox(new Placement { Position = new Vector3(0f, 0f, 30f), Rotation = Quaternion.identity }, ClipBoxData.Default);

			// Per configuration: its references and the class they belong to.
			var configurations = new (ClipBoxReference[] boxes, int clipClass)[]
			{
				(new ClipBoxReference[0], 0),
				(new[] { ClipBoxReference.Keep(room) }, 1),
				(new[] { ClipBoxReference.Subtract(hole) }, 1),
				(new[] { ClipBoxReference.Keep(room), ClipBoxReference.Subtract(hole) }, 2),
				(new[] { ClipBoxReference.Subtract(hole), ClipBoxReference.Keep(room) }, 2),
				(new[] { ClipBoxReference.Keep(room), ClipBoxReference.Keep(hall) }, 3),
				(new[] { ClipBoxReference.Subtract(hole), ClipBoxReference.Subtract(hall) }, 4),
				(new[] { ClipBoxReference.Keep(room), ClipBoxReference.Subtract(hole), ClipBoxReference.Subtract(hall) }, 5),
				(new[] { ClipBoxReference.Keep(room), ClipBoxReference.Keep(hall), ClipBoxReference.Subtract(hole), ClipBoxReference.Subtract(pillar) }, 5)
			};

			// Lights from right at the camera (inside pass) to far away (coarse LODs), classes interleaved.
			var classes = new int[90];
			for (var i = 0; i < classes.Length; i++)
			{
				var light = _store.AddSpotLight(new Placement
				{
					Position = new Vector3((i % 5 - 2) * 0.7f, 0f, 0.5f + i * 1.3f),
					Rotation = Quaternion.LookRotation(Vector3.right)
				}, SpotLightData.Default);

				var configuration = configurations[i % configurations.Length];
				classes[i] = configuration.clipClass;
				Assert.IsTrue(_store.SetClipBoxes(light, configuration.boxes));
			}

			var camera = lods ? CullingCamera(0.3f) : SingleLodCullingCamera(0.3f);
			_culler.Schedule(_store, camera, _store.StaticSpotLightCount, 0, partitionByClipClass: true);
			_culler.Complete(maxLights);
			Assert.IsTrue(_culler.PartitionedByClipClass);

			var seen = new int[ClipClasses.Count];
			void Check(RangeInt range, LightClassCounts counts, string name)
			{
				Assert.AreEqual(range.length, counts.Before(LightClasses.Count), name);
				var indices = _culler.GetIndices(range);
				for (var i = 0; i < indices.Length; i++)
				{
					// The class whose run holds position i; every light is unprofiled.
					var key = 0;
					while (counts.Before(key + 1) <= i)
						key++;

					Assert.AreEqual(0, key % LightClasses.FlagCount, $"{name}: light {indices[i]} counted as profiled.");
					var expected = key / LightClasses.FlagCount;
					Assert.AreEqual(expected, classes[indices[i]], $"{name}: light {indices[i]} at {i} of {indices.Length} ({counts}).");
					seen[expected]++;
				}
			}

			Check(_culler.InsideDraw(LightTransformMode.Static, out var insideClasses), insideClasses, "inside");
			for (var lod = 0; lod < _culler.LodCount; lod++)
			{
				Check(_culler.OutsideDraw(LightTransformMode.Static, lod, out var outsideClasses), outsideClasses, $"lod{lod}");
				Check(_culler.LargeDraw(LightTransformMode.Static, lod, out var largeClasses), largeClasses, $"large{lod}");
			}

			TestContext.WriteLine($"CLASSES visible {_culler.Visible} (dropped {_culler.Dropped}): {string.Join(" / ", seen)}");
			Assert.AreEqual(_culler.Visible, seen.Sum());
			// Every class shows up when nothing is cut (a cut keeps each region's beginning: the first classes).
			for (var c = 0; c < (maxLights < MaxLights ? 1 : seen.Length); c++)
				Assert.Greater(seen[c], 0, $"class {c}");
			if (maxLights < MaxLights)
				Assert.Greater(_culler.Dropped, 0, "The maximum should cut some regions short.");

			// Without the partition: every light in the default class (without boxes unless told otherwise).
			_culler.Schedule(_store, camera, _store.StaticSpotLightCount, 0);
			_culler.Complete(maxLights);
			Assert.IsFalse(_culler.PartitionedByClipClass);
			var range = _culler.OutsideDraw(LightTransformMode.Static, 0, out var none);
			Assert.AreEqual(range.length, none[LightClasses.Key(ClipClasses.NoBoxes, false)]);

			_culler.Schedule(_store, camera, _store.StaticSpotLightCount, 0, defaultClipClass: ClipClasses.General);
			_culler.Complete(maxLights);
			range = _culler.OutsideDraw(LightTransformMode.Static, 0, out var general);
			Assert.AreEqual(range.length, general[LightClasses.Key(ClipClasses.General, false)]);
		}

		[Test]
		public void Culling_DrawRanges_AreBackToBack_AndUploadedTogether([Values(MaxLights, 25)] int maxLights,
			[Values(false, true)] bool splitLargeLights)
		{
			// Lights from right at the camera (inside pass) to far away (coarse LODs), large and small ones.
			for (var i = 0; i < 90; i++)
				_store.AddSpotLight(new Placement
				{
					Position = new Vector3((i % 5 - 2) * 0.7f, 0f, 0.5f + i * 1.3f),
					Rotation = Quaternion.LookRotation(Vector3.right)
				}, SpotLightData.Default);

			var largeScreenSize = splitLargeLights ? LightBufferScaling.DefaultLargeLightScreenSize : 0f;
			_culler.Schedule(_store, CullingCamera(largeScreenSize), _store.StaticSpotLightCount, 0);
			_culler.Complete(maxLights);

			// Slot order: inside, the LODs, the large LODs; every range starts where the previous one ends.
			var ranges = new List<RangeInt> { _culler.InsideDraw(LightTransformMode.Static) };
			for (var lod = 0; lod < _culler.LodCount; lod++)
				ranges.Add(_culler.OutsideDraw(LightTransformMode.Static, lod));
			for (var lod = 0; lod < _culler.LodCount; lod++)
				ranges.Add(_culler.LargeDraw(LightTransformMode.Static, lod));

			var expected = new List<uint>();
			var next = 0;
			foreach (var range in ranges)
			{
				if (range.length == 0)
					continue;

				Assert.AreEqual(next, range.start, "Draw ranges are back to back.");
				next = range.end;
				expected.AddRange(_culler.GetIndices(range));
			}

			Assert.AreEqual(_culler.Visible, next);
			Assert.AreEqual(_culler.Visible, expected.Distinct().Count(), "No light is listed twice.");
			Assert.Greater(ranges.Count(range => range.length > 0), 2, "The scene should fill several buckets.");
			if (maxLights < MaxLights)
				Assert.Greater(_culler.Dropped, 0);

			GpuRequirement.IgnoreWithoutGraphicsDevice();
			_culler.Upload();
			Assert.AreEqual(math.ceilpow2(math.max(_culler.Visible, 64)), _culler.Buffer.count, "Sized for the visible lights.");
			var uploaded = new uint[_culler.Visible];
			_culler.Buffer.GetData(uploaded, 0, 0, uploaded.Length);
			CollectionAssert.AreEqual(expected, uploaded);
		}

		[Test]
		public void Culling_FastJob_MatchesTheLodJobWithOneLod([Values(false, true)] bool orthographic)
		{
			_camera.orthographic = orthographic;
			_camera.orthographicSize = 20f;
			_camera.transform.SetPositionAndRotation(new Vector3(3f, 2f, -5f), Quaternion.Euler(10f, 25f, 0f));

			var random = new Random(4040);
			for (var i = 0; i < 3000; i++)
			{
				var data = SpotLightData.Default;
				data.Range = (float)(0.5 + random.NextDouble() * 12.0);
				data.OuterAngleDegrees = (float)(2.0 + random.NextDouble() * 158.0);

				var position = new Vector3((float)(random.NextDouble() * 60.0 - 30.0), (float)(random.NextDouble() * 20.0 - 10.0),
					(float)(random.NextDouble() * 60.0 - 30.0));
				_store.AddSpotLight(new Placement { Position = position, Rotation = Quaternion.LookRotation(RandomDirection(random)) }, data);
			}

			var camera = SingleLodCullingCamera();

			_culler.ForceLodJob = true;
			_culler.Schedule(_store, camera, _store.StaticSpotLightCount, 0);
			_culler.Complete(MaxLights);
			Assert.IsFalse(_culler.LastUsedFastJob);
			var lodInside = StaticInside().OrderBy(i => i).ToArray();
			var lodOutside = StaticOutside(0).OrderBy(i => i).ToArray();

			_culler.ForceLodJob = false;
			_culler.Schedule(_store, camera, _store.StaticSpotLightCount, 0);
			_culler.Complete(MaxLights);
			Assert.IsTrue(_culler.LastUsedFastJob);

			CollectionAssert.AreEqual(lodInside, StaticInside().OrderBy(i => i).ToArray(), "Inside lights differ.");
			CollectionAssert.AreEqual(lodOutside, StaticOutside(0).OrderBy(i => i).ToArray(), "Outside lights differ.");
			Assert.Greater(lodInside.Length + lodOutside.Length, 100, "The scene should have visible lights.");
		}

		/// <summary>
		/// LargeOnly light buffer: with a large-light screen size, outside lights at least that large on screen move from
		/// their LOD bucket to the matching large bucket; nothing else changes (inside lights, LODs, small lights), and no
		/// light is lost or duplicated.
		/// </summary>
		[Test]
		public void Culling_LargeLightSplit_MovesOnlyLargeOutsideLights([Values(false, true)] bool orthographic,
			[Values(true, false)] bool lods)
		{
			const float largeScreenSize = 0.15f;

			_camera.orthographic = orthographic;
			_camera.orthographicSize = 20f;
			_camera.transform.SetPositionAndRotation(new Vector3(3f, 2f, -5f), Quaternion.Euler(10f, 25f, 0f));
			AddRandomLights(5151);

			_culler.Schedule(_store, lods ? CullingCamera() : SingleLodCullingCamera(), _store.StaticSpotLightCount, 0);
			_culler.Complete(MaxLights);
			Assert.IsFalse(_culler.SplitsLargeLights);
			Assert.AreEqual(0, _culler.LowResolutionLights);
			var before = StaticBuckets();

			_culler.Schedule(_store, lods ? CullingCamera(largeScreenSize) : SingleLodCullingCamera(largeScreenSize), _store.StaticSpotLightCount, 0);
			_culler.Complete(MaxLights);
			Assert.IsTrue(_culler.SplitsLargeLights);
			Assert.AreEqual(lods == false, _culler.LastUsedFastJob);
			var after = StaticBuckets();

			CollectionAssert.AreEquivalent(before.Keys, after.Keys, "The split should keep exactly the same visible lights.");

			_store.GetSpotLightCullingInput(LightTransformMode.Static, out var spheres, out _, out _);
			var tanHalfY = orthographic ? _camera.orthographicSize : math.tan(math.radians(0.5f * _camera.fieldOfView));
			int large = 0, small = 0, inside = 0;

			foreach (var (index, bucket) in before)
			{
				if (bucket == "inside")
				{
					inside++;
					Assert.AreEqual("inside", after[index], $"Inside light {index} should stay inside.");
					continue;
				}

				var sphere = spheres[(int)index];
				var distance = orthographic ? 1f : math.distance(sphere.xyz, (float3)_camera.transform.position);
				var screenSize = sphere.w / (distance * tanHalfY);
				var lod = bucket.Substring("lod".Length);

				if (math.abs(screenSize / largeScreenSize - 1f) < 0.02f)
				{
					// Within 2% of the switch size: either bucket is fine, but the LOD must not change.
					Assert.That(after[index], Is.EqualTo("lod" + lod).Or.EqualTo("large" + lod), $"Light {index}");
					continue;
				}

				var isLarge = screenSize >= largeScreenSize;
				large += isLarge ? 1 : 0;
				small += isLarge ? 0 : 1;
				Assert.AreEqual((isLarge ? "large" : "lod") + lod, after[index], $"Light {index}, screen size {screenSize:F3}");
			}

			TestContext.WriteLine($"Split {(lods ? "LOD job" : "fast job")}{(orthographic ? ", orthographic" : "")}: inside {inside}, " +
			                      $"large {large}, small {small}, low resolution {_culler.LowResolutionLights}");

			Assert.AreEqual(after.Values.Count(b => b == "inside" || b.StartsWith("large")), _culler.LowResolutionLights);
			Assert.Greater(large, 10, "The scene should have large lights.");
			Assert.Greater(small, 10, "The scene should have small lights.");
		}

		[Test]
		public void Culling_LargeLightSplit_FastJobMatchesTheLodJobWithOneLod([Values(false, true)] bool orthographic)
		{
			_camera.orthographic = orthographic;
			_camera.orthographicSize = 20f;
			_camera.transform.SetPositionAndRotation(new Vector3(3f, 2f, -5f), Quaternion.Euler(10f, 25f, 0f));
			AddRandomLights(6262);

			var camera = SingleLodCullingCamera(0.15f);

			_culler.ForceLodJob = true;
			_culler.Schedule(_store, camera, _store.StaticSpotLightCount, 0);
			_culler.Complete(MaxLights);
			Assert.IsFalse(_culler.LastUsedFastJob);
			var lodJob = StaticBuckets();
			var lodJobLowResolution = _culler.LowResolutionLights;

			_culler.ForceLodJob = false;
			_culler.Schedule(_store, camera, _store.StaticSpotLightCount, 0);
			_culler.Complete(MaxLights);
			Assert.IsTrue(_culler.LastUsedFastJob);

			CollectionAssert.AreEquivalent(lodJob, StaticBuckets(), "The jobs should sort every light into the same bucket.");
			Assert.AreEqual(lodJobLowResolution, _culler.LowResolutionLights);
			Assert.Greater(lodJob.Values.Count(b => b == "large0"), 10, "The scene should have large lights.");
		}

		// ---------- Inside / outside against the real proxy ----------

		/// <summary>
		/// An outside-pass light is drawn by its proxy's front faces with no near-plane fade, so its proxy must stay clear
		/// of everything the near plane could cut or the fade could dim: the camera's near rectangle and, with a fade
		/// distance, the whole slab of the frustum from the near plane to near + fade. Random lights (ranges 0.3 to 6,
		/// half-angles 1 to 89.9 degrees, any direction) are placed around random cameras and culled with the default
		/// asset's five LODs and with each of those LODs alone (a coarse shape right at the camera, as with LODs turned
		/// off); every light the culler puts in the outside pass is then tested against that region with its real proxy:
		/// the LOD's mesh mapped like the vertex shader maps it. Both jobs run (LOD job, one-LOD fast job).
		/// <para>Guards the two bugs reported on the inside/outside switch: holes where the near plane cut an outside
		/// proxy, and the fade popping in at the switch (2026-11-18, 2026-11-20). The existing pass-sorting test places
		/// four lights by hand. A control run with the culler's padding taken away must find violations, which shows the
		/// geometric check can fail.</para>
		/// </summary>
		[Test]
		public void Culling_OutsideLights_NeverReachTheNearPlane([Values(false, true)] bool orthographic,
			[Values(0f, 0.5f)] float fadeDistance)
		{
			const int seed = 90210;
			const int lightsPerRun = 500;
			var random = new Random(seed);
			var lods = BuildProxyLods(out var screenSizes, out var shapes);
			for (var lod = 0; lod < shapes.Length; lod++)
			{
				TestContext.WriteLine($"LOD {lod}: cos segment {shapes[lod].CosSegment}, cap angle per widened " +
				                      $"{shapes[lod].CapAnglePerWidened}, max inflation {shapes[lod].MaxInflation}");
			}

			// (field of view or orthographic size, aspect, near plane)
			var cameras = orthographic
				? new[] { (2f, 16f / 9f, 0.3f), (10f, 0.6f, 0.05f), (5f, 1f, 1f) }
				: new[] { (60f, 16f / 9f, 0.3f), (30f, 0.6f, 0.05f), (100f, 2.2f, 1f), (75f, 1f, 0.1f) };

			var checkedOutside = 0;
			var insideCount = 0;
			var controlViolations = 0;
			var violations = new List<string>();
			var violationsPerCase = new SortedDictionary<string, int>();

			foreach (var (size, aspect, near) in cameras)
			{
				_camera.orthographic = orthographic;
				_camera.orthographicSize = size;
				_camera.fieldOfView = size;
				_camera.aspect = aspect;
				_camera.nearClipPlane = near;
				_camera.farClipPlane = 200f;
				_camera.transform.SetPositionAndRotation(
					new Vector3((float)random.NextDouble() * 20f - 10f, (float)random.NextDouble() * 20f - 10f, (float)random.NextDouble() * 20f - 10f),
					Quaternion.LookRotation(RandomDirection(random), RandomDirection(random)));

				var region = NearRegion(_camera, fadeDistance);

				// -1: every LOD, picked by screen size (the LOD job); else that LOD alone (the fast job).
				for (var onlyLod = -1; onlyLod < lods.Length; onlyLod++)
				{
					var sizes = onlyLod < 0 ? screenSizes : new[] { 0f };
					var runShapes = onlyLod < 0 ? shapes : new[] { shapes[onlyLod] };
					var lights = AddLightsAroundTheNearPlane(random, lightsPerRun, runShapes, near + fadeDistance);

					var cullingCamera = SpotLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix,
						_camera.transform.position, orthographic, near, sizes, runShapes, 0f, fadeDistance);
					CullOnce(cullingCamera, lights.Count);
					Assert.AreEqual(onlyLod >= 0, _culler.LastUsedFastJob, "Which job ran.");
					insideCount += StaticInside().Length;

					for (var lod = 0; lod < _culler.LodCount; lod++)
					{
						var proxy = lods[onlyLod < 0 ? lod : onlyLod];
						foreach (var index in StaticOutside(lod))
						{
							checkedOutside++;
							if (ProxyReaches(region, proxy, lights[(int)index]) == false)
								continue;

							var caseName = onlyLod < 0 ? $"every LOD, drawn with LOD {lod}" : $"LOD {onlyLod} alone";
							violationsPerCase[caseName] = violationsPerCase.GetValueOrDefault(caseName) + 1;
							if (violations.Count < 5)
							{
								var light = lights[(int)index];
								violations.Add($"camera (size {size}, aspect {aspect}, near {near}) at {_camera.transform.position}, " +
								               $"LOD {(onlyLod < 0 ? lod : onlyLod)}{(onlyLod < 0 ? "" : " alone")}: light at {light.Position}, " +
								               $"direction {light.Rotation * Vector3.forward}, range {light.Range}, cos outer {light.CosOuter}");
							}
						}
					}

					// Control: the same lights sorted without the culler's near padding (perspective: a zero near plane, so
					// only "the camera point is in the proxy's cone" is left; orthographic: a near plane far behind the
					// camera, so nothing counts as near). Outside lights of that sorting do reach the real near region.
					var controlProjection = orthographic
						? Matrix4x4.Ortho(-size * aspect, size * aspect, -size, size, -1000f, 200f)
						: _camera.projectionMatrix;
					var control = SpotLightCullingCamera.Create(_camera.worldToCameraMatrix, controlProjection,
						_camera.transform.position, orthographic, 0f, sizes, runShapes);
					CullOnce(control, lights.Count);
					for (var lod = 0; lod < _culler.LodCount; lod++)
					{
						var proxy = lods[onlyLod < 0 ? lod : onlyLod];
						foreach (var index in StaticOutside(lod))
							controlViolations += ProxyReaches(region, proxy, lights[(int)index]) ? 1 : 0;
					}

					_store.ClearSpotLights();
				}
			}

			TestContext.WriteLine($"NEAR REGION seed {seed}, orthographic {orthographic}, fade {fadeDistance}: {checkedOutside} outside lights " +
			                      $"checked, {insideCount} inside; the control sorting (no near padding) had {controlViolations} lights " +
			                      $"reaching the region");
			Assert.Greater(checkedOutside, 300, "The scenes should put many lights in the outside pass.");
			Assert.Greater(insideCount, 300, "The scenes should put many lights in the inside pass.");
			Assert.Greater(controlViolations, 20, "Without the near padding some outside proxies must reach the near region, or the check sees nothing.");
			Assert.IsEmpty(violations, $"Seed {seed}: outside-pass proxies reach the near region (" +
			                           string.Join(", ", violationsPerCase.Select(pair => $"{pair.Key}: {pair.Value}")) +
			                           $"; first {violations.Count} listed).");
		}

		/// <summary>
		/// The same rule for cameras whose frustum isn't centred on the view axis: a physical camera with lens shift, an
		/// oblique or sheared projection, each eye of a headset. The near rectangle then reaches farther from the camera
		/// on one side than a centred frustum of the same field of view, and the padding that moves a light to the inside
		/// pass has to cover that far corner. Random lights around the camera, the default asset's LODs together and each
		/// alone, with and without a fade distance, checked against the real proxies like
		/// <see cref="Culling_OutsideLights_NeverReachTheNearPlane"/>.
		/// <para>Guards holes in a light (and the fade popping in) near the camera on off-centre projections only: the
		/// near padding is computed from the projection's two scale terms, as if the frustum were centred.</para>
		/// </summary>
		[TestCase(-1.2f, 0.7f, -1.1f, 0.8f, 0f, TestName = "Culling_OffCentreProjection_OutsideLightsNeverReachTheNearPlane(headset eye)")]
		[TestCase(-1.2f, 0.7f, -1.1f, 0.8f, 0.5f, TestName = "Culling_OffCentreProjection_OutsideLightsNeverReachTheNearPlane(headset eye, fade)")]
		[TestCase(-0.2f, 1.4f, -0.3f, 1f, 0f, TestName = "Culling_OffCentreProjection_OutsideLightsNeverReachTheNearPlane(lens shift)")]
		[TestCase(-0.2f, 1.4f, -0.3f, 1f, 0.5f, TestName = "Culling_OffCentreProjection_OutsideLightsNeverReachTheNearPlane(lens shift, fade)")]
		public void Culling_OffCentreProjection_OutsideLightsNeverReachTheNearPlane(float tanLeft, float tanRight, float tanBottom,
			float tanTop, float fadeDistance)
		{
			const int seed = 31337;
			const int lightsPerRun = 500;
			const float near = 0.3f;
			var random = new Random(seed);
			var lods = BuildProxyLods(out var screenSizes, out var shapes);

			var checkedOutside = 0;
			var insideCount = 0;
			var violationCount = 0;
			var violations = new List<string>();
			var cornerBeyondPadding = 0f;

			try
			{
				_camera.orthographic = false;
				_camera.nearClipPlane = near;
				_camera.farClipPlane = 200f;
				_camera.projectionMatrix = Matrix4x4.Frustum(tanLeft * near, tanRight * near, tanBottom * near, tanTop * near, near, 200f);

				for (var view = 0; view < 3; view++)
				{
					_camera.transform.SetPositionAndRotation(
						new Vector3((float)random.NextDouble() * 20f - 10f, (float)random.NextDouble() * 20f - 10f, (float)random.NextDouble() * 20f - 10f),
						Quaternion.LookRotation(RandomDirection(random), RandomDirection(random)));

					var region = NearRegion(_camera, fadeDistance);

					// The far corner of the region really is farther than a centred frustum's.
					var farthestCorner = 0f;
					foreach (var face in region)
					foreach (var corner in face)
						farthestCorner = math.max(farthestCorner, Vector3.Distance(corner, _camera.transform.position));

					// -1: every LOD, picked by screen size (the LOD job); else that LOD alone (the fast job).
					for (var onlyLod = -1; onlyLod < lods.Length; onlyLod++)
					{
						var sizes = onlyLod < 0 ? screenSizes : new[] { 0f };
						var runShapes = onlyLod < 0 ? shapes : new[] { shapes[onlyLod] };
						var lights = AddLightsAroundTheNearPlane(random, lightsPerRun, runShapes, farthestCorner);

						var cullingCamera = SpotLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix,
							_camera.transform.position, false, near, sizes, runShapes, 0f, fadeDistance);
						CullOnce(cullingCamera, lights.Count);
						insideCount += StaticInside().Length;
						cornerBeyondPadding = math.max(cornerBeyondPadding, farthestCorner - cullingCamera.NearPadding);

						if (view == 0 && onlyLod < 0)
						{
							TestContext.WriteLine($"OFF-CENTRE farthest corner of the near region {farthestCorner:F3} from the camera; the " +
							                      $"culler's near padding {cullingCamera.NearPadding:F3}");
						}

						for (var lod = 0; lod < _culler.LodCount; lod++)
						{
							var proxy = lods[onlyLod < 0 ? lod : onlyLod];
							foreach (var index in StaticOutside(lod))
							{
								checkedOutside++;
								if (ProxyReaches(region, proxy, lights[(int)index]) == false)
									continue;

								violationCount++;
								if (violations.Count < 3)
								{
									var light = lights[(int)index];
									violations.Add($"camera at {_camera.transform.position}, LOD {(onlyLod < 0 ? lod : onlyLod)}: light at {light.Position}, " +
									               $"direction {light.Rotation * Vector3.forward}, range {light.Range}, cos outer {light.CosOuter}");
								}
							}
						}

						_store.ClearSpotLights();
					}
				}
			}
			finally
			{
				_camera.ResetProjectionMatrix();
			}

			TestContext.WriteLine($"OFF-CENTRE seed {seed}, tangents {tanLeft}/{tanRight}/{tanBottom}/{tanTop}, fade {fadeDistance}: " +
			                      $"{checkedOutside} outside lights checked, {insideCount} inside, {violationCount} reach the near region");
			Assert.Greater(checkedOutside, 300, "The scenes should put many lights in the outside pass.");
			Assert.Greater(insideCount, 300, "The scenes should put many lights in the inside pass.");
			Assert.AreEqual(0, violationCount, $"Seed {seed}: outside-pass proxies reach the near region of an off-centre frustum (first " +
			                                   $"{violations.Count}: {string.Join("; ", violations)}).");

			// The rule itself, whether or not one of the random lights happened to sit at the far corner: the padding reaches
			// every point of the region.
			Assert.LessOrEqual(cornerBeyondPadding, 0f,
				$"The near region's far corner lies {cornerBeyondPadding} beyond the culler's near padding: a proxy can reach it from the outside pass.");
		}

		/// <summary>
		/// A test light as the culler and the vertex shader see it.
		/// </summary>
		private readonly struct ProxyLight
		{
			public readonly Vector3 Position;
			public readonly Quaternion Rotation;
			public readonly float Range;
			public readonly float CosOuter;

			public ProxyLight(Vector3 position, Quaternion rotation, float range, float cosOuter)
			{
				Position = position;
				Rotation = rotation;
				Range = range;
				CosOuter = cosOuter;
			}
		}

		/// <summary>
		/// One LOD's proxy mesh in proxy space, with the shape the vertex shader maps it by.
		/// </summary>
		private sealed class ProxyLod
		{
			public Vector3[] Vertices;
			public int[] Indices;
			public SpotLightProxyShape Shape;
		}

		/// <summary>
		/// The default descriptor asset's LODs (five, down to a 3-segment rim): each one's proxy-space mesh, and the
		/// screen sizes and shapes <see cref="SpotLightProxyMeshBuilder.CreateLods(SpotLightProxyArrayDescriptor, int)"/>
		/// gives the pass.
		/// </summary>
		private static ProxyLod[] BuildProxyLods(out float[] screenSizes, out SpotLightProxyShape[] shapes)
		{
			var descriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			var data = descriptor.CreateData(Allocator.Persistent);
			var built = SpotLightProxyMeshBuilder.CreateLods(descriptor);

			try
			{
				screenSizes = built.ScreenSizes;
				shapes = built.Shapes;

				var lods = new ProxyLod[built.Count];
				for (var lod = 0; lod < lods.Length; lod++)
				{
					var mesh = SpotLightProxyMeshBuilder.Create(data, lod, out _);
					lods[lod] = new ProxyLod { Vertices = mesh.vertices, Indices = mesh.GetIndices(0), Shape = built.Shapes[lod] };
					Object.DestroyImmediate(mesh);
				}

				return lods;
			}
			finally
			{
				data.Dispose();
				Object.DestroyImmediate(built.Mesh);
				Object.DestroyImmediate(descriptor);
			}
		}

		/// <summary>
		/// Static lights of random size, angle and direction, each within reach of the camera: no farther than 1.3 times
		/// the distance at which its inflated proxy (the largest of <paramref name="shapes"/>) could touch a ball of
		/// <paramref name="nearReach"/> times 3 around the camera, so a large share sits right at the inside/outside switch.
		/// </summary>
		private List<ProxyLight> AddLightsAroundTheNearPlane(Random random, int count, SpotLightProxyShape[] shapes, float nearReach)
		{
			var lights = new List<ProxyLight>(count);
			for (var i = 0; i < count; i++)
			{
				var data = SpotLightData.Default;
				data.Range = (float)(0.3 + random.NextDouble() * 5.7);
				data.OuterAngleDegrees = (float)(2.0 + random.NextDouble() * 177.8);
				data.InnerAngleDegrees = data.OuterAngleDegrees * 0.5f;
				var cosOuter = data.Pack().CosOuter;

				var inflation = 1f;
				foreach (var shape in shapes)
				{
					shape.Evaluate(cosOuter, out _, out var shapeInflation);
					inflation = math.max(inflation, shapeInflation);
				}

				var reach = 1.3f * (data.Range * inflation + 3f * nearReach);
				var position = _camera.transform.position + RandomDirection(random) * (float)(random.NextDouble() * reach);
				var rotation = Quaternion.LookRotation(RandomDirection(random));

				_store.AddSpotLight(new Placement { Position = position, Rotation = rotation }, data);
				lights.Add(new ProxyLight(position, rotation, data.Range, cosOuter));
			}

			return lights;
		}

		/// <summary>
		/// The faces of the region no outside-pass proxy may enter, in world space: the near rectangle, and with a fade
		/// distance also the rectangle at near + fade and the four frustum sides between them.
		/// </summary>
		private static List<Vector3[]> NearRegion(Camera camera, float fadeDistance)
		{
			Vector3[] Rectangle(float depth) => new[]
			{
				camera.ViewportToWorldPoint(new Vector3(0f, 0f, depth)), camera.ViewportToWorldPoint(new Vector3(1f, 0f, depth)),
				camera.ViewportToWorldPoint(new Vector3(1f, 1f, depth)), camera.ViewportToWorldPoint(new Vector3(0f, 1f, depth))
			};

			var near = Rectangle(camera.nearClipPlane);
			var faces = new List<Vector3[]> { near };
			if (fadeDistance <= 0f)
				return faces;

			var far = Rectangle(camera.nearClipPlane + fadeDistance);
			faces.Add(far);
			for (var i = 0; i < 4; i++)
			{
				var next = (i + 1) % 4;
				faces.Add(new[] { near[i], near[next], far[next], far[i] });
			}

			return faces;
		}

		/// <summary>
		/// Whether the light's proxy (the LOD's mesh, mapped like <c>FulumaSpotProxyVertex</c> maps it) reaches into the
		/// region: one of the region's faces has a part inside every face plane of the proxy, or the proxy's apex is in
		/// the region (a proxy that fits inside it). The proxy is treated as the intersection of its face half-spaces,
		/// each pulled in by 1e-4 of the proxy's size, so touching doesn't count.
		/// </summary>
		private bool ProxyReaches(List<Vector3[]> region, ProxyLod proxy, in ProxyLight light)
		{
			proxy.Shape.Evaluate(light.CosOuter, out var widened, out var inflation);
			var size = light.Range * inflation;
			var margin = 1e-4f * size;

			// Every proxy vertex is within `size` of the apex: far from every region corner means no contact.
			var apex = light.Position;
			var nearest = float.MaxValue;
			foreach (var face in region)
			foreach (var corner in face)
				nearest = math.min(nearest, Vector3.Distance(corner, apex));

			// Near rectangle corner to the opposite corner of the farthest rectangle.
			var regionSpan = Vector3.Distance(region[0][0], region[math.min(1, region.Count - 1)][2]);
			if (nearest > size + regionSpan)
				return false;

			_proxyVertices.Clear();
			foreach (var vertex in proxy.Vertices)
				_proxyVertices.Add(apex + light.Rotation * (Vector3)SpotLightProxyShape.MapVertex(vertex, light.Range, widened, inflation));

			_proxyPlanes.Clear();
			for (var i = 0; i < proxy.Indices.Length; i += 3)
			{
				var a = _proxyVertices[proxy.Indices[i]];
				var normal = Vector3.Cross(_proxyVertices[proxy.Indices[i + 1]] - a, _proxyVertices[proxy.Indices[i + 2]] - a);
				if (normal.sqrMagnitude < 1e-20f)
					continue;

				normal.Normalize();
				_proxyPlanes.Add((normal, Vector3.Dot(normal, a) - margin));
			}

			foreach (var face in region)
			{
				if (ClippedPolygonIsLeft(face))
					return true;
			}

			if (region.Count == 1)
				return false;

			// A proxy lying wholly inside the slab touches none of its faces.
			var viewport = _camera.WorldToViewportPoint(apex);
			return viewport.x > 0f && viewport.x < 1f && viewport.y > 0f && viewport.y < 1f
			       && viewport.z > _camera.nearClipPlane && viewport.z < Vector3.Dot(region[1][0] - _camera.transform.position, _camera.transform.forward);
		}

		/// <summary>
		/// Clips the polygon by every plane in <see cref="_proxyPlanes"/> (keeping the side below each plane) and returns
		/// whether anything is left.
		/// </summary>
		private bool ClippedPolygonIsLeft(Vector3[] polygon)
		{
			var current = _polygonA;
			var next = _polygonB;
			current.Clear();
			current.AddRange(polygon);

			foreach (var (normal, offset) in _proxyPlanes)
			{
				next.Clear();
				for (var i = 0; i < current.Count; i++)
				{
					var a = current[i];
					var b = current[(i + 1) % current.Count];
					var da = Vector3.Dot(normal, a) - offset;
					var db = Vector3.Dot(normal, b) - offset;

					if (da <= 0f)
						next.Add(a);

					if ((da <= 0f) != (db <= 0f))
						next.Add(a + (b - a) * (da / (da - db)));
				}

				(current, next) = (next, current);
				if (current.Count == 0)
					return false;
			}

			return true;
		}

		/// <summary>
		/// CPU time of culling 65536 static lights for one camera (schedule + complete, Burst, all worker threads). Two
		/// scenes: lights all around the camera (about a sixth visible) and all in front of it; with the built-in LOD set
		/// (<see cref="SpotLightCullingJob"/>) and with LOD0 only (<see cref="SpotLightCullingFastJob"/>).
		/// </summary>
		[Test]
		public void Benchmark_Culling65536Lights([Values(false, true)] bool allInFront, [Values(true, false)] bool lods,
			[Values(false, true)] bool splitLargeLights)
		{
			if (string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("FULUMA_BENCHMARK")))
				Assert.Ignore("Set FULUMA_BENCHMARK=1 to run the benchmark.");

			const int count = 65536;
			var scene = (allInFront ? "all in front" : "all around") + (lods ? ", LODs" : ", no LODs (fast job)")
			            + (splitLargeLights ? ", large lights split off" : "");

			_camera.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
			AddBenchmarkLights(count, allInFront);

			var largeScreenSize = splitLargeLights ? LightBufferScaling.DefaultLargeLightScreenSize : 0f;
			var cullingCamera = lods ? CullingCamera(largeScreenSize) : SingleLodCullingCamera(largeScreenSize);
			void CullAll() => CullOnce(cullingCamera, count);

			var samples = TimeMilliseconds(CullAll);
			TestContext.WriteLine($"BENCHMARK culling {count} lights ({scene}), {SystemInfo.processorType}, " +
			                      $"{JobsUtility.JobWorkerCount} workers: {Percentiles(samples)}, visible {_culler.Visible} " +
			                      $"(inside {StaticInside().Length}, outside per LOD {OutsidePerLod()}, low resolution {_culler.LowResolutionLights})");

			// Same work on one thread (no workers: jobs run on the main thread): the job's own cost, without scheduling
			// and work-stealing noise. What a single mobile core would spend, scaled by its speed.
			samples = WithoutJobWorkers(() => TimeMilliseconds(CullAll));
			TestContext.WriteLine($"BENCHMARK culling {count} lights ({scene}), single thread: {Percentiles(samples)} " +
			                      $"({Median(samples) * 1e6 / count:F1} ns per light)");

			// Main-thread cost of uploading the visible indices (compacting them, then SetData), when there is a graphics
			// device. Complete again first: an upload compacts once per Complete.
			if (GpuRequirement.HasGraphicsDevice == false)
				return;

			samples = TimeMilliseconds(() =>
			{
				_culler.Complete(MaxLights);
				_culler.Upload();
			}, warmUp: 1);
			TestContext.WriteLine($"BENCHMARK upload of {_culler.Visible} visible indices ({SystemInfo.graphicsDeviceType}): " +
			                      $"{Percentiles(samples)}");
		}

		/// <summary>
		/// Static lights of random size and direction, all around the camera or all in front of it.
		/// </summary>
		private void AddBenchmarkLights(int count, bool allInFront)
		{
			var random = new Random(4242);

			for (var i = 0; i < count; i++)
			{
				var data = SpotLightData.Default;
				data.Range = (float)(1.0 + random.NextDouble() * 4.0);
				data.OuterAngleDegrees = (float)(20.0 + random.NextDouble() * 100.0);

				var position = allInFront
					? new Vector3((float)(random.NextDouble() * 40.0 - 20.0), (float)(random.NextDouble() * 20.0 - 10.0), (float)(10.0 + random.NextDouble() * 60.0))
					: new Vector3((float)(random.NextDouble() * 200.0 - 100.0), (float)(random.NextDouble() * 40.0 - 20.0), (float)(random.NextDouble() * 200.0 - 100.0));

				_store.AddSpotLight(new Placement { Position = position, Rotation = Quaternion.LookRotation(RandomDirection(random)) }, data);
			}
		}

		// ---------- Helpers ----------

		private void Cull(int maxLights = MaxLights)
		{
			_culler.Schedule(_store, CullingCamera(), _store.StaticSpotLightCount, _store.DynamicSpotLightCount);
			_culler.Complete(maxLights);
		}

		private void CullOnce(in SpotLightCullingCamera camera, int count)
		{
			_culler.Schedule(_store, camera, count, 0);
			_culler.Complete(MaxLights);
		}

		/// <param name="largeLightScreenSize">Above 0: split large outside lights off (LargeOnly light buffer).</param>
		private SpotLightCullingCamera CullingCamera(float largeLightScreenSize = 0f)
			=> SpotLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix, _camera.transform.position,
				_camera.orthographic, _camera.nearClipPlane, _lodScreenSizes, _lodShapes, largeLightScreenSize);

		/// <summary>
		/// The camera with only the first LOD.
		/// </summary>
		private SpotLightCullingCamera SingleLodCullingCamera(float largeLightScreenSize = 0f)
			=> SpotLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix, _camera.transform.position,
				_camera.orthographic, _camera.nearClipPlane, _lodScreenSizes.AsSpan(0, 1), _lodShapes.AsSpan(0, 1), largeLightScreenSize);

		private uint[] StaticLarge(int lod) => _culler.GetIndices(_culler.LargeDraw(LightTransformMode.Static, lod)).ToArray();

		/// <summary>
		/// Every static light's bucket after the last culling: "inside", "lod{n}" or "large{n}".
		/// </summary>
		private Dictionary<uint, string> StaticBuckets()
		{
			var buckets = new Dictionary<uint, string>();

			void Put(IEnumerable<uint> indices, string bucket)
			{
				foreach (var index in indices)
				{
					Assert.IsFalse(buckets.ContainsKey(index), $"Light {index} is in two buckets ({buckets.GetValueOrDefault(index)}, {bucket}).");
					buckets[index] = bucket;
				}
			}

			Put(StaticInside(), "inside");
			for (var lod = 0; lod < _culler.LodCount; lod++)
			{
				Put(StaticOutside(lod), $"lod{lod}");
				Put(StaticLarge(lod), $"large{lod}");
			}

			return buckets;
		}

		/// <summary>
		/// 3000 static lights of random size, angle and direction around a tilted camera.
		/// </summary>
		private void AddRandomLights(int seed)
		{
			var random = new Random(seed);
			for (var i = 0; i < 3000; i++)
			{
				var data = SpotLightData.Default;
				data.Range = (float)(0.5 + random.NextDouble() * 12.0);
				data.OuterAngleDegrees = (float)(2.0 + random.NextDouble() * 158.0);

				var position = new Vector3((float)(random.NextDouble() * 60.0 - 30.0), (float)(random.NextDouble() * 20.0 - 10.0),
					(float)(random.NextDouble() * 60.0 - 30.0));
				_store.AddSpotLight(new Placement { Position = position, Rotation = Quaternion.LookRotation(RandomDirection(random)) }, data);
			}
		}

		private uint[] StaticInside() => _culler.GetIndices(_culler.InsideDraw(LightTransformMode.Static)).ToArray();

		private uint[] StaticOutside(int lod) => _culler.GetIndices(_culler.OutsideDraw(LightTransformMode.Static, lod)).ToArray();

		/// <summary>
		/// Outside-pass lights of every LOD.
		/// </summary>
		private uint[] StaticOutside()
			=> Enumerable.Range(0, _culler.LodCount).SelectMany(StaticOutside).ToArray();

		private string OutsidePerLod()
			=> string.Join("/", Enumerable.Range(0, _culler.LodCount).Select(lod => _culler.OutsideDraw(LightTransformMode.Static, lod).length));
	}
}

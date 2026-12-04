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
using Unity.Jobs.LowLevel.Unsafe;
using Unity.Mathematics;
using UnityEngine;
using Random = System.Random;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// <see cref="PointLightCuller"/> on the CPU: visibility (never dropping a visible light), the inside/outside pass,
	/// LODs, the large-light split, the cap, dark lights, and the fast job against the LOD job.
	/// </summary>
	public class PointLightCullingTests
	{
		private const int MaxLights = 65536;

		private static PointLightData Point(float range, byte alpha = 255) => new()
		{
			Color = new Color32(255, 255, 255, alpha),
			Intensity = 1f,
			Range = range
		};

		/// <summary>
		/// Wall-clock milliseconds of each run, sorted, after <paramref name="warmUp"/> untimed runs.
		/// </summary>
		private static List<double> TimeMilliseconds(Action action, int iterations = 200, int warmUp = 10)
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

		private static double Median(List<double> sorted) => sorted[sorted.Count / 2];

		private static string Percentiles(List<double> sorted)
			=> $"median {Median(sorted):F3} ms, p10 {sorted[sorted.Count / 10]:F3}, p90 {sorted[sorted.Count * 9 / 10]:F3}";

		private LightStore _store;
		private PointLightCuller _culler;
		private GameObject _cameraObject;
		private Camera _camera;
		private float[] _lodScreenSizes;
		private float[] _lodInflations;

		[SetUp]
		public void SetUp()
		{
			_store = ScriptableObject.CreateInstance<LightStore>();
			_culler = new PointLightCuller();

			_cameraObject = new GameObject("Fuluma Point Culling Test Camera") { hideFlags = HideFlags.HideAndDontSave };
			_camera = _cameraObject.AddComponent<Camera>();
			_camera.enabled = false;
			_camera.aspect = 16f / 9f;
			_camera.fieldOfView = 60f;
			_camera.nearClipPlane = 0.3f;
			_camera.farClipPlane = 150f;
			_camera.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);

			// The built-in LOD set (3 octahedron LODs: screen sizes 0.25, 0.08, 0).
			var lods = PointLightProxyMeshBuilder.CreateLods((PointLightProxyArrayDescriptor)null);
			_lodScreenSizes = lods.ScreenSizes;
			_lodInflations = lods.Inflations;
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
		public void Culling_KeepsEveryLightTouchingTheFrustum_AndCullsTheRest([Values(false, true)] bool orthographic)
		{
			_camera.orthographic = orthographic;
			_camera.orthographicSize = 20f;
			_camera.transform.SetPositionAndRotation(new Vector3(3f, 2f, -5f), Quaternion.Euler(10f, 25f, 0f));

			var random = new Random(777);
			var lights = new List<(float3 position, float range)>();
			for (var i = 0; i < 3000; i++)
			{
				var position = new float3((float)(random.NextDouble() * 160.0 - 80.0), (float)(random.NextDouble() * 60.0 - 30.0),
					(float)(random.NextDouble() * 160.0 - 80.0));
				var range = (float)(0.5 + random.NextDouble() * 12.0);
				lights.Add((position, range));
				_store.AddPointLight(position, Point(range));
			}

			Cull(CullingCamera());

			// A sphere touches the frustum exactly when it isn't wholly outside one plane: the culler's test is exact.
			var planes = GeometryUtility.CalculateFrustumPlanes(_camera);
			var visible = new HashSet<uint>(All(LightTransformMode.Static));
			var expected = 0;
			for (var i = 0; i < lights.Count; i++)
			{
				var (position, range) = lights[i];
				var touches = planes.All(p => p.GetDistanceToPoint(position) >= -range * 1.0001f);
				var clearlyTouches = planes.All(p => p.GetDistanceToPoint(position) >= -range * 0.9999f);
				expected += touches ? 1 : 0;

				if (clearlyTouches)
					Assert.IsTrue(visible.Contains((uint)i), $"Light {i} at {position} touches the frustum but was culled.");
				else if (touches == false)
					Assert.IsFalse(visible.Contains((uint)i), $"Light {i} at {position} is outside the frustum but was kept.");
			}

			Assert.Greater(expected, 50, "The test scene should have visible lights.");
		}

		[Test]
		public void Culling_SortsLightsIntoInsideAndOutsidePasses()
		{
			// 0: around the camera. 1: just within reach (range 5 × inflation + near padding). 2: far ahead. 3: ahead, but
			// farther than its inflated range plus padding.
			_store.AddPointLight(new float3(0f, 0f, 2f), Point(5f));
			var inflated = 5f * _lodInflations[0];
			_store.AddPointLight(new float3(0f, 0f, inflated + 0.1f), Point(5f));
			_store.AddPointLight(new float3(0f, 0f, 40f), Point(5f));
			_store.AddPointLight(new float3(0f, 0f, inflated + 2f), Point(5f));

			Cull(CullingCamera());

			CollectionAssert.AreEquivalent(new uint[] { 0, 1 }, Indices(_culler.InsideDraw(LightTransformMode.Static)));
			CollectionAssert.AreEquivalent(new uint[] { 2, 3 }, Outside(LightTransformMode.Static));
		}

		[Test]
		public void Culling_PicksLodsByScreenSize()
		{
			// Bounding-sphere diameter over screen height: 2r / (2 d tan(30°)). Far, mid and near lights by that size.
			var tanHalf = math.tan(math.radians(30f));
			float DistanceFor(float screenSize, float range) => range / (screenSize * tanHalf);

			_store.AddPointLight(new float3(0f, 0f, DistanceFor(0.5f, 1f)), Point(1f));   // LOD0 (>= 0.25)
			_store.AddPointLight(new float3(0f, 0f, DistanceFor(0.15f, 1f)), Point(1f));  // LOD1 (0.08..0.25)
			_store.AddPointLight(new float3(0f, 0f, DistanceFor(0.03f, 1f)), Point(1f));  // LOD2 (< 0.08)

			Cull(CullingCamera());

			Assert.AreEqual(3, _culler.LodCount);
			CollectionAssert.AreEqual(new uint[] { 0 }, Indices(_culler.OutsideDraw(LightTransformMode.Static, 0)));
			CollectionAssert.AreEqual(new uint[] { 1 }, Indices(_culler.OutsideDraw(LightTransformMode.Static, 1)));
			CollectionAssert.AreEqual(new uint[] { 2 }, Indices(_culler.OutsideDraw(LightTransformMode.Static, 2)));
		}

		[Test]
		public void Culling_SkipsLightsThatEmitNothing_AndCapsVisibleLights()
		{
			_store.AddPointLight(new float3(0f, 0f, 10f), Point(2f, alpha: 0));
			for (var i = 0; i < 10; i++)
				_store.AddPointLight(new float3(i - 5f, 0f, 20f), Point(1f));

			Cull(CullingCamera(), maxLights: 6);

			Assert.AreEqual(6, _culler.Visible);
			Assert.AreEqual(4, _culler.Dropped);
			Assert.IsFalse(All(LightTransformMode.Static).Contains(0u), "The dark light is culled.");
		}

		[Test]
		public void Culling_DynamicPool_FollowsTransforms()
		{
			var go = new GameObject("Fuluma Point Culling Test Light") { hideFlags = HideFlags.HideAndDontSave };
			try
			{
				go.transform.position = new Vector3(0f, 0f, -20f); // behind the camera
				_store.AddPointLight(go.transform, Point(1f));
				go.transform.position = new Vector3(0f, 0f, 20f);
				_store.ScheduleDynamicPointLightSync();

				_culler.Schedule(_store, CullingCamera(), 0, _store.DynamicPointLightCount);
				_culler.Complete(MaxLights);

				CollectionAssert.AreEqual(new uint[] { 0 }, Outside(LightTransformMode.Dynamic));
			}
			finally
			{
				_store.CompletePointLightJobs(LightTransformMode.Dynamic);
				Object.DestroyImmediate(go);
			}
		}

		[Test]
		public void Culling_LargeLightSplit_MovesOnlyLargeOutsideLights()
		{
			var tanHalf = math.tan(math.radians(30f));
			_store.AddPointLight(new float3(0f, 0f, 1f / (0.6f * tanHalf)), Point(1f));   // screen size 0.6: large
			_store.AddPointLight(new float3(0f, 0f, 1f / (0.05f * tanHalf)), Point(1f));  // 0.05: small
			_store.AddPointLight(new float3(0f, 0f, 1f), Point(3f));                       // camera inside: inside pass

			Cull(CullingCamera(largeLightScreenSize: 0.15f));

			Assert.IsTrue(_culler.SplitsLargeLights);
			CollectionAssert.AreEqual(new uint[] { 0 }, Indices(_culler.LargeDraw(LightTransformMode.Static, 0)));
			CollectionAssert.AreEqual(new uint[] { 1 }, Outside(LightTransformMode.Static));
			CollectionAssert.AreEqual(new uint[] { 2 }, Indices(_culler.InsideDraw(LightTransformMode.Static)));
			Assert.AreEqual(2, _culler.LowResolutionLights, "Inside and large lights.");
		}

		[Test]
		public void Culling_FastJob_MatchesTheLodJobWithOneLod([Values(false, true)] bool orthographic, [Values(0f, 0.15f)] float large)
		{
			_camera.orthographic = orthographic;
			_camera.orthographicSize = 20f;

			var random = new Random(11);
			for (var i = 0; i < 2000; i++)
			{
				var position = new float3((float)(random.NextDouble() * 80.0 - 40.0), (float)(random.NextDouble() * 40.0 - 20.0),
					(float)(random.NextDouble() * 80.0 - 20.0));
				_store.AddPointLight(position, Point((float)(0.2 + random.NextDouble() * 8.0)));
			}

			var camera = SingleLodCullingCamera(large);
			Cull(camera);
			Assert.IsTrue(_culler.LastUsedFastJob);
			var fast = Snapshot();

			_culler.ForceLodJob = true;
			Cull(camera);
			Assert.IsFalse(_culler.LastUsedFastJob);
			var lod = Snapshot();

			CollectionAssert.AreEquivalent(lod.inside, fast.inside, "Inside");
			CollectionAssert.AreEquivalent(lod.outside, fast.outside, "Outside");
			CollectionAssert.AreEquivalent(lod.large, fast.large, "Large");
		}

		/// <summary>
		/// With clip boxes in use the point pass draws every region class by class (no boxes, one box, keep minus
		/// subtract, two keeps, two subtracts, general), each with its own shader variant, from the counts the culler
		/// reports: <see cref="PointLightCuller"/> must order every region of both pools by class and report each class's
		/// run, also when the visible-light maximum cuts a region short. Point twin of
		/// <c>SpotLightCullingTests.Culling_ClipClasses_OrderEveryRegionByBoxCount</c> (the culler's partition code is its
		/// own copy). Guards lights drawn with the wrong clip variant: a light without boxes clipped by another light's
		/// boxes, or a boxed light drawn unclipped.
		/// </summary>
		[TestCase(true, MaxLights)]
		[TestCase(false, MaxLights)]
		[TestCase(true, 25)]
		public void Culling_ClipClasses_OrderEveryRegionByBoxCount(bool lods, int maxLights)
		{
			var room = _store.AddClipBox(new Placement { Position = new Vector3(0f, 0f, 20f), Rotation = Quaternion.identity }, ClipBoxData.Default);
			var hole = _store.AddClipBox(new Placement { Position = new Vector3(0f, 0f, 20f), Rotation = Quaternion.identity }, ClipBoxData.Default);
			var hall = _store.AddClipBox(new Placement { Position = new Vector3(0f, 0f, 30f), Rotation = Quaternion.identity }, ClipBoxData.Default);
			// A fourth box: a light's list may name each box only once.
			var pillar = _store.AddClipBox(new Placement { Position = new Vector3(0f, 0f, 30f), Rotation = Quaternion.identity }, ClipBoxData.Default);

			// Per configuration: its references and the class they belong to.
			var configurations = new (ClipBoxReference[] boxes, int clipClass)[]
			{
				(new ClipBoxReference[0], ClipClasses.NoBoxes),
				(new[] { ClipBoxReference.Keep(room) }, ClipClasses.OneBox),
				(new[] { ClipBoxReference.Subtract(hole) }, ClipClasses.OneBox),
				(new[] { ClipBoxReference.Keep(room), ClipBoxReference.Subtract(hole) }, ClipClasses.KeepMinusSubtract),
				(new[] { ClipBoxReference.Subtract(hole), ClipBoxReference.Keep(room) }, ClipClasses.KeepMinusSubtract),
				(new[] { ClipBoxReference.Keep(room), ClipBoxReference.Keep(hall) }, ClipClasses.TwoKeeps),
				(new[] { ClipBoxReference.Subtract(hole), ClipBoxReference.Subtract(hall) }, ClipClasses.TwoSubtracts),
				(new[] { ClipBoxReference.Keep(room), ClipBoxReference.Subtract(hole), ClipBoxReference.Subtract(hall) }, ClipClasses.General),
				(new[] { ClipBoxReference.Keep(room), ClipBoxReference.Keep(hall), ClipBoxReference.Subtract(hole), ClipBoxReference.Subtract(pillar) }, ClipClasses.General)
			};

			// Lights from right at the camera (inside pass) to far away (coarse LODs), classes interleaved; every third
			// one follows a Transform (the dynamic pool), with the configurations shifted so both pools hold every class.
			var transforms = new List<GameObject>();
			var staticClasses = new List<int>();
			var dynamicClasses = new List<int>();

			try
			{
				for (var i = 0; i < 135; i++)
				{
					var position = new Vector3((i % 5 - 2) * 0.7f, 0f, 0.5f + i * 0.9f);
					var dynamic = i % 3 == 2;
					var configuration = configurations[(i + (dynamic ? i / 3 : 0)) % configurations.Length];
					LightHandle light;

					if (dynamic)
					{
						var go = new GameObject("Fuluma Culling Test Light") { hideFlags = HideFlags.HideAndDontSave };
						go.transform.position = position;
						transforms.Add(go);
						light = _store.AddPointLight(go.transform, Point(2.5f));
						dynamicClasses.Add(configuration.clipClass);
					}
					else
					{
						light = _store.AddPointLight((float3)position, Point(2.5f));
						staticClasses.Add(configuration.clipClass);
					}

					Assert.IsTrue(_store.SetClipBoxes(light, configuration.boxes));
				}

				var camera = lods ? CullingCamera(0.3f) : SingleLodCullingCamera(0.3f);
				_culler.Schedule(_store, camera, _store.StaticPointLightCount, _store.DynamicPointLightCount, partitionByClipClass: true);
				_culler.Complete(maxLights);
				Assert.IsTrue(_culler.PartitionedByClipClass);
				Assert.IsTrue(_culler.SplitsLargeLights);

				var seen = new int[ClipClasses.Count];
				var seenPerPool = new int[2];

				void Check(LightTransformMode pool, RangeInt range, LightClassCounts counts, string name)
				{
					var classes = pool == LightTransformMode.Static ? staticClasses : dynamicClasses;
					Assert.AreEqual(range.length, counts.Before(LightClasses.Count), name);

					var indices = _culler.GetIndices(range);
					for (var i = 0; i < indices.Length; i++)
					{
						// The class whose run holds position i; no colored profiles, so every light is monochrome.
						var key = 0;
						while (i >= counts.Before(key + 1))
							key++;

						Assert.AreEqual(LightClasses.Key(classes[(int)indices[i]], false), key,
							$"{pool} {name}: light {indices[i]} at {i} of {indices.Length} ({counts}).");
						seen[key / LightClasses.FlagCount]++;
						seenPerPool[(int)pool]++;
					}
				}

				foreach (var pool in new[] { LightTransformMode.Static, LightTransformMode.Dynamic })
				{
					Check(pool, _culler.InsideDraw(pool, out var insideClasses), insideClasses, "inside");
					for (var lod = 0; lod < _culler.LodCount; lod++)
					{
						Check(pool, _culler.OutsideDraw(pool, lod, out var outsideClasses), outsideClasses, $"lod{lod}");
						Check(pool, _culler.LargeDraw(pool, lod, out var largeClasses), largeClasses, $"large{lod}");
					}
				}

				TestContext.WriteLine($"POINT CLASSES visible {_culler.Visible} (dropped {_culler.Dropped}; static {seenPerPool[0]}, " +
				                      $"dynamic {seenPerPool[1]}): {string.Join(" / ", seen)}");
				Assert.AreEqual(_culler.Visible, seen.Sum(), "Every visible light sits in exactly one class run.");

				if (maxLights < MaxLights)
				{
					// A cut keeps each region's beginning (the first classes) and the static pool before the dynamic one.
					Assert.Greater(_culler.Dropped, 0, "The maximum should cut some regions short.");
					Assert.AreEqual(maxLights, _culler.Visible);
					Assert.Greater(seen[ClipClasses.NoBoxes], 0, "class 0");
				}
				else
				{
					for (var c = 0; c < seen.Length; c++)
						Assert.Greater(seen[c], 0, $"class {c}");

					Assert.Greater(seenPerPool[0], 0, "Static lights should be visible.");
					Assert.Greater(seenPerPool[1], 0, "Dynamic lights should be visible.");
					Assert.Greater(_culler.InsideDraw(LightTransformMode.Static).length, 0, "Some lights should use the inside pass.");
				}

				// Without the partition: every light in the default class (here without boxes, monochrome).
				_culler.Schedule(_store, camera, _store.StaticPointLightCount, _store.DynamicPointLightCount);
				_culler.Complete(maxLights);
				Assert.IsFalse(_culler.PartitionedByClipClass);
				var unordered = _culler.OutsideDraw(LightTransformMode.Static, 0, out var none);
				Assert.AreEqual(unordered.length, none[0]);
			}
			finally
			{
				// Empty the store first: its TransformAccessArray holds these Transforms.
				_store.Clear();
				foreach (var go in transforms)
					Object.DestroyImmediate(go);
			}
		}

		/// <summary>
		/// The point pass draws every bucket (inside, each LOD, each LOD's large lights, per pool) as a range of one index
		/// buffer: the kept lights of every slot back to back, static pool first, uploaded with one call into a buffer
		/// sized for the visible lights. The ranges must tile [0, Visible) without gap or overlap, list no light twice
		/// within a pool, hold only lights of their own pool, and the uploaded buffer must be those indices in that order;
		/// also when the visible-light maximum cuts the list. Point twin of
		/// <c>SpotLightCullingTests.Culling_DrawRanges_AreBackToBack_AndUploadedTogether</c> (the point culler's
		/// compaction is its own copy), with both pools.
		/// <para>Guards draws reading another bucket's lights (the wrong LOD mesh, the wrong pass) or indices past the
		/// uploaded ones.</para>
		/// </summary>
		[Test]
		public void Culling_DrawRanges_AreBackToBack_AndUploadedTogether([Values(MaxLights, 25)] int maxLights,
			[Values(false, true)] bool splitLargeLights)
		{
			// Lights from right at the camera (inside pass) to far away (coarse LODs), large and small ones; every third
			// one follows a Transform (the dynamic pool).
			var transforms = new List<GameObject>();
			try
			{
				for (var i = 0; i < 120; i++)
				{
					var position = new Vector3((i % 5 - 2) * 0.7f, 0f, 0.5f + i * 1.1f);
					var range = 1f + i % 4;
					if (i % 3 == 2)
					{
						var go = new GameObject("Fuluma Culling Test Light") { hideFlags = HideFlags.HideAndDontSave };
						go.transform.position = position;
						transforms.Add(go);
						_store.AddPointLight(go.transform, Point(range));
					}
					else
					{
						_store.AddPointLight((float3)position, Point(range));
					}
				}

				var largeScreenSize = splitLargeLights ? LightBufferScaling.DefaultLargeLightScreenSize : 0f;
				_culler.Schedule(_store, CullingCamera(largeScreenSize), _store.StaticPointLightCount, _store.DynamicPointLightCount);
				_culler.Complete(maxLights);
				Assert.AreEqual(splitLargeLights, _culler.SplitsLargeLights);

				var expected = new List<uint>();
				var next = 0;
				var filledRanges = 0;
				var perPool = new int[2];

				foreach (var pool in new[] { LightTransformMode.Static, LightTransformMode.Dynamic })
				{
					// Slot order within a pool: inside, the LODs, the large LODs.
					var ranges = new List<RangeInt> { _culler.InsideDraw(pool) };
					for (var lod = 0; lod < _culler.LodCount; lod++)
						ranges.Add(_culler.OutsideDraw(pool, lod));
					for (var lod = 0; lod < _culler.LodCount; lod++)
						ranges.Add(_culler.LargeDraw(pool, lod));

					var poolCount = pool == LightTransformMode.Static ? _store.StaticPointLightCount : _store.DynamicPointLightCount;
					var inPool = new HashSet<uint>();

					foreach (var range in ranges)
					{
						if (range.length == 0)
							continue;

						Assert.AreEqual(next, range.start, $"{pool}: draw ranges are back to back.");
						next = range.end;
						filledRanges++;

						foreach (var index in _culler.GetIndices(range))
						{
							Assert.Less(index, (uint)poolCount, $"{pool}: an index beyond the pool.");
							Assert.IsTrue(inPool.Add(index), $"{pool}: light {index} is listed twice.");
							expected.Add(index);
						}
					}

					perPool[(int)pool] = inPool.Count;
				}

				Assert.AreEqual(_culler.Visible, next, "The ranges cover every visible light.");
				// A cut list ends inside the static pool's first buckets.
				Assert.Greater(filledRanges, maxLights < MaxLights ? 1 : 3, "The scene should fill several buckets.");
				if (splitLargeLights)
					Assert.Greater(_culler.LowResolutionLights, 0, "The scene should have inside or large lights.");

				if (maxLights < MaxLights)
				{
					Assert.Greater(_culler.Dropped, 0, "The maximum should cut the list.");
					Assert.AreEqual(maxLights, _culler.Visible);
				}
				else
				{
					Assert.AreEqual(0, _culler.Dropped);
					Assert.Greater(perPool[0], 0, "Static lights should be visible.");
					Assert.Greater(perPool[1], 0, "Dynamic lights should be visible.");
				}

				GpuRequirement.IgnoreWithoutGraphicsDevice();
				_culler.Upload();
				Assert.AreEqual(math.ceilpow2(math.max(_culler.Visible, 64)), _culler.Buffer.count, "Sized for the visible lights.");
				var uploaded = new uint[_culler.Visible];
				_culler.Buffer.GetData(uploaded, 0, 0, uploaded.Length);
				CollectionAssert.AreEqual(expected, uploaded);
			}
			finally
			{
				// Empty the store first: its TransformAccessArray holds these Transforms.
				_store.Clear();
				foreach (var go in transforms)
					Object.DestroyImmediate(go);
			}
		}

		/// <summary>
		/// CPU time of culling 65536 static point lights for one camera, with the scenes and light sizes of
		/// <c>SpotLightCullingTests.Benchmark_Culling65536Lights</c> (ranges 1 to 5, all around the camera or all in front
		/// of it), so the two compare directly: all worker threads, one thread, and the index upload.
		/// </summary>
		[Test]
		public void Benchmark_Culling65536Lights([Values(false, true)] bool allInFront, [Values(true, false)] bool lods,
			[Values(false, true)] bool splitLargeLights)
		{
			if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FULUMA_BENCHMARK")))
				Assert.Ignore("Set FULUMA_BENCHMARK=1 to run the benchmark.");

			const int count = 65536;
			var scene = (allInFront ? "all in front" : "all around") + (lods ? ", LODs" : ", no LODs (fast job)")
			            + (splitLargeLights ? ", large lights split off" : "");

			var random = new Random(4242);
			for (var i = 0; i < count; i++)
			{
				var range = (float)(1.0 + random.NextDouble() * 4.0);
				var position = allInFront
					? new float3((float)(random.NextDouble() * 40.0 - 20.0), (float)(random.NextDouble() * 20.0 - 10.0), (float)(10.0 + random.NextDouble() * 60.0))
					: new float3((float)(random.NextDouble() * 200.0 - 100.0), (float)(random.NextDouble() * 40.0 - 20.0), (float)(random.NextDouble() * 200.0 - 100.0));
				_store.AddPointLight(position, Point(range));
			}

			var largeScreenSize = splitLargeLights ? LightBufferScaling.DefaultLargeLightScreenSize : 0f;
			var camera = lods ? CullingCamera(largeScreenSize) : SingleLodCullingCamera(largeScreenSize);
			void CullAll() => Cull(camera);

			var samples = TimeMilliseconds(CullAll);
			TestContext.WriteLine($"BENCHMARK point culling {count} lights ({scene}), {SystemInfo.processorType}, " +
			                      $"{JobsUtility.JobWorkerCount} workers: {Percentiles(samples)}, visible {_culler.Visible} " +
			                      $"(inside {Indices(_culler.InsideDraw(LightTransformMode.Static)).Length}, outside {Outside(LightTransformMode.Static).Length}, " +
			                      $"large {Large(LightTransformMode.Static).Length}, low resolution {_culler.LowResolutionLights})");

			// Same work on one thread (jobs run on the main thread): the job's own cost, without scheduling noise.
			var workers = JobsUtility.JobWorkerCount;
			JobsUtility.JobWorkerCount = 0;
			try
			{
				samples = TimeMilliseconds(CullAll);
			}
			finally
			{
				JobsUtility.JobWorkerCount = workers;
			}

			TestContext.WriteLine($"BENCHMARK point culling {count} lights ({scene}), single thread: {Percentiles(samples)} " +
			                      $"({Median(samples) * 1e6 / count:F1} ns per light)");

			if (GpuRequirement.HasGraphicsDevice == false)
				return;

			samples = TimeMilliseconds(() =>
			{
				_culler.Complete(MaxLights);
				_culler.Upload();
			}, warmUp: 1);
			TestContext.WriteLine($"BENCHMARK point upload of {_culler.Visible} visible indices ({SystemInfo.graphicsDeviceType}): " +
			                      $"{Percentiles(samples)}");
		}

		/// <summary>
		/// CPU time of the class partition (<see cref="LightClassJob{TLight}"/>) on top of culling: 65536 static point lights,
		/// a third with a two-color profile and a third with a plain profile (with the table off), against the same culling
		/// without it. One thread, and all workers.
		/// </summary>
		[Test]
		public void Benchmark_Culling65536Lights_ProfilePartition([Values(false, true)] bool allInFront)
		{
			if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FULUMA_BENCHMARK")))
				Assert.Ignore("Set FULUMA_BENCHMARK=1 to run the benchmark.");

			const int count = 65536;
			var twoColor = ScriptableObject.CreateInstance<Saesentsessis.Fuluma.Rendering.Lookup.LightProfile>();
			var plain = ScriptableObject.CreateInstance<Saesentsessis.Fuluma.Rendering.Lookup.LightProfile>();
			var flags = new Unity.Collections.NativeArray<byte>(3, Unity.Collections.Allocator.Persistent);
			try
			{
				var random = new Random(4242);
				for (var i = 0; i < count; i++)
				{
					var range = (float)(1.0 + random.NextDouble() * 4.0);
					var position = allInFront
						? new float3((float)(random.NextDouble() * 40.0 - 20.0), (float)(random.NextDouble() * 20.0 - 10.0), (float)(10.0 + random.NextDouble() * 60.0))
						: new float3((float)(random.NextDouble() * 200.0 - 100.0), (float)(random.NextDouble() * 40.0 - 20.0), (float)(random.NextDouble() * 200.0 - 100.0));
					var light = _store.AddPointLight(position, Point(range));
					if (i % 3 == 1)
						_store.SetProfile(light, twoColor);
					else if (i % 3 == 2)
						_store.SetProfile(light, plain);
				}

				flags[_store.ProfileSlotOf(twoColor)] = LightClasses.PointTwoColor;
				flags[_store.ProfileSlotOf(plain)] = LightClasses.PointProfiled;

				var camera = CullingCamera();
				var scene = allInFront ? "all in front" : "all around";
				var workers = JobsUtility.JobWorkerCount;
				foreach (var partition in new[] { false, true })
				{
					void CullAll()
					{
						_culler.Schedule(_store, camera, _store.StaticPointLightCount, 0, profileFlags: partition ? flags : default);
						_culler.Complete(MaxLights);
					}

					var samples = TimeMilliseconds(CullAll);
					JobsUtility.JobWorkerCount = 0;
					List<double> single;
					try
					{
						single = TimeMilliseconds(CullAll);
					}
					finally
					{
						JobsUtility.JobWorkerCount = workers;
					}

					TestContext.WriteLine($"BENCHMARK point culling {count} lights ({scene}, LODs){(partition ? " + profile partition" : "")}: " +
					                      $"{workers} workers {Percentiles(samples)}; single thread {Percentiles(single)} " +
					                      $"({Median(single) * 1e6 / count:F1} ns per light), visible {_culler.Visible}");
				}
			}
			finally
			{
				flags.Dispose();
				_store.Clear();
				Object.DestroyImmediate(twoColor);
				Object.DestroyImmediate(plain);
			}
		}

		// ---------- Helpers ----------

		private void Cull(in PointLightCullingCamera camera, int maxLights = MaxLights)
		{
			_culler.Schedule(_store, camera, _store.StaticPointLightCount, 0);
			_culler.Complete(maxLights);
		}

		private PointLightCullingCamera CullingCamera(float largeLightScreenSize = 0f)
			=> PointLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix, _camera.transform.position,
				_camera.orthographic, _camera.nearClipPlane, _lodScreenSizes, _lodInflations, largeLightScreenSize);

		private PointLightCullingCamera SingleLodCullingCamera(float largeLightScreenSize = 0f)
			=> PointLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix, _camera.transform.position,
				_camera.orthographic, _camera.nearClipPlane, _lodScreenSizes.AsSpan(0, 1), _lodInflations.AsSpan(0, 1),
				largeLightScreenSize);

		private uint[] Indices(RangeInt range) => _culler.GetIndices(range).ToArray();

		/// <summary>
		/// Every outside-pass light of a pool, over every LOD (small ones only when large lights are split off).
		/// </summary>
		private uint[] Outside(LightTransformMode pool)
		{
			var result = new List<uint>();
			for (var lod = 0; lod < _culler.LodCount; lod++)
				result.AddRange(Indices(_culler.OutsideDraw(pool, lod)));
			return result.ToArray();
		}

		private uint[] Large(LightTransformMode pool)
		{
			var result = new List<uint>();
			for (var lod = 0; lod < _culler.LodCount; lod++)
				result.AddRange(Indices(_culler.LargeDraw(pool, lod)));
			return result.ToArray();
		}

		private IEnumerable<uint> All(LightTransformMode pool)
			=> Indices(_culler.InsideDraw(pool)).Concat(Outside(pool)).Concat(Large(pool));

		private (uint[] inside, uint[] outside, uint[] large) Snapshot()
			=> (Indices(_culler.InsideDraw(LightTransformMode.Static)), Outside(LightTransformMode.Static), Large(LightTransformMode.Static));
	}
}

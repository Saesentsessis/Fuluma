using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Culling;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;
using Random = System.Random;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Parts of CPU culling the culler tests pass by: the inside/outside rule for point lights against the near region,
	/// the full eight LODs with the large-light split, the near-fade padding, orthographic point lights, the clip class
	/// of every reference combination, the constant-buffer record and box table jobs on their own, and a culler reused
	/// for another camera. No graphics device needed.
	/// </summary>
	public class CullingEdgeTests
	{
		private const int MaxLights = 65536;

		// ---------- Helpers ----------

		private static PointLightData Point(float range) => new() { Color = new Color32(255, 255, 255, 255), Intensity = 1f, Range = range };

		private static Vector3 RandomDirection(Random random)
		{
			Vector3 v;
			do
			{
				v = new Vector3((float)(random.NextDouble() * 2.0 - 1.0), (float)(random.NextDouble() * 2.0 - 1.0), (float)(random.NextDouble() * 2.0 - 1.0));
			} while (v.sqrMagnitude < 0.01f || v.sqrMagnitude > 1f);

			return v.normalized;
		}

		private static Vector3 RandomPosition(Random random, float extent)
			=> new((float)(random.NextDouble() * 2.0 - 1.0) * extent, (float)(random.NextDouble() * 2.0 - 1.0) * extent, (float)(random.NextDouble() * 2.0 - 1.0) * extent);

		/// <summary>
		/// References that make the clip class <paramref name="clipClass"/>, with box indices derived from
		/// <paramref name="salt"/>.
		/// </summary>
		private static PackedClipBoxReferences ReferencesOfClass(int clipClass, int salt)
		{
			var references = PackedClipBoxReferences.Empty;
			var roles = clipClass switch
			{
				ClipClasses.NoBoxes => new ClipBoxRole[0],
				ClipClasses.OneBox => new[] { salt % 2 == 0 ? ClipBoxRole.Keep : ClipBoxRole.Subtract },
				ClipClasses.KeepMinusSubtract => salt % 2 == 0 ? new[] { ClipBoxRole.Keep, ClipBoxRole.Subtract } : new[] { ClipBoxRole.Subtract, ClipBoxRole.Keep },
				ClipClasses.TwoKeeps => new[] { ClipBoxRole.Keep, ClipBoxRole.Keep },
				ClipClasses.TwoSubtracts => new[] { ClipBoxRole.Subtract, ClipBoxRole.Subtract },
				_ => salt % 2 == 0 ? new[] { ClipBoxRole.Keep, ClipBoxRole.Subtract, ClipBoxRole.Keep } : new[] { ClipBoxRole.Keep, ClipBoxRole.Keep, ClipBoxRole.Subtract, ClipBoxRole.Subtract }
			};

			for (var i = 0; i < roles.Length; i++)
				references[i] = PackedClipBoxReferences.Encode(1 + (salt * 7 + i) % 1000, roles[i]);

			return references;
		}

		private readonly List<Object> _created = new();
		private LightStore _store;
		private GameObject _cameraObject;
		private Camera _camera;

		[SetUp]
		public void SetUp()
		{
			_store = ScriptableObject.CreateInstance<LightStore>();
			_cameraObject = new GameObject("Fuluma Culling Test Camera") { hideFlags = HideFlags.HideAndDontSave };
			_camera = _cameraObject.AddComponent<Camera>();
			_camera.enabled = false;
			_camera.aspect = 16f / 9f;
			_camera.fieldOfView = 60f;
			_camera.nearClipPlane = 0.3f;
			_camera.farClipPlane = 400f;
			_camera.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
		}

		[TearDown]
		public void TearDown()
		{
			// The store first: its TransformAccessArrays hold the Transforms created below.
			Object.DestroyImmediate(_store);
			Object.DestroyImmediate(_cameraObject);
			foreach (var obj in _created)
			{
				if (obj != null)
					Object.DestroyImmediate(obj);
			}

			_created.Clear();
		}

		// ---------- Point lights against the near region ----------

		/// <summary>
		/// An outside-pass point light is drawn by its proxy's front faces without the near-plane fade, so the proxy (the
		/// light's sphere scaled by the LOD's inflation) must stay clear of the near rectangle and, with a fade distance,
		/// of the frustum's slab from the near plane to near + fade. Random lights around random cameras, perspective and
		/// orthographic, the default asset's four LODs together (the LOD job) and each alone (the fast job); every light
		/// the culler puts in the outside pass is tested against sample points all over the region's faces. A control run
		/// with the padding taken away must find violations. Point twin of
		/// <c>SpotLightCullingTests.Culling_OutsideLights_NeverReachTheNearPlane</c>.
		/// <para>Guards holes in a point light where the near plane cuts its proxy, and the fade popping in at the
		/// switch to the inside pass.</para>
		/// </summary>
		[Test]
		public void PointCulling_OutsideLights_NeverReachTheNearPlane([Values(false, true)] bool orthographic,
			[Values(0f, 0.5f)] float fadeDistance)
		{
			const int seed = 271828;
			const int lightsPerRun = 600;
			var random = new Random(seed);

			var descriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
			var lods = PointLightProxyMeshBuilder.CreateLods(descriptor);
			Object.DestroyImmediate(lods.Mesh);
			Object.DestroyImmediate(descriptor);

			var culler = new PointLightCuller();
			var checkedOutside = 0;
			var insideCount = 0;
			var violations = 0;
			var controlViolations = 0;
			var firstViolation = "";

			// (field of view or orthographic size, aspect, near plane)
			var cameras = orthographic
				? new[] { (2f, 16f / 9f, 0.3f), (10f, 0.6f, 0.05f), (5f, 1f, 1f) }
				: new[] { (60f, 16f / 9f, 0.3f), (30f, 0.6f, 0.05f), (100f, 2.2f, 1f), (75f, 1f, 0.1f) };

			try
			{
				foreach (var (size, aspect, near) in cameras)
				{
					_camera.orthographic = orthographic;
					_camera.orthographicSize = size;
					_camera.fieldOfView = size;
					_camera.aspect = aspect;
					_camera.nearClipPlane = near;
					_camera.transform.SetPositionAndRotation(RandomPosition(random, 10f), Quaternion.LookRotation(RandomDirection(random), RandomDirection(random)));

					var region = SampleNearRegion(fadeDistance);
					var regionReach = 0f;
					foreach (var point in region)
						regionReach = math.max(regionReach, math.distance(point, _camera.transform.position));

					// -1: every LOD, picked by screen size (the LOD job); else that LOD alone (the fast job).
					for (var onlyLod = -1; onlyLod < lods.Count; onlyLod++)
					{
						var sizes = onlyLod < 0 ? lods.ScreenSizes : new[] { 0f };
						var inflations = onlyLod < 0 ? lods.Inflations : new[] { lods.Inflations[onlyLod] };

						var spheres = new List<float4>(lightsPerRun);
						for (var i = 0; i < lightsPerRun; i++)
						{
							var range = 0.3f + (float)random.NextDouble() * 5.7f;
							var reach = 1.3f * (range * inflations.Max() + 2f * regionReach);
							var position = (float3)_camera.transform.position + (float3)RandomDirection(random) * ((float)random.NextDouble() * reach);
							_store.AddPointLight(position, Point(range));
							spheres.Add(new float4(position, range));
						}

						int Reaching(in PointLightCullingCamera cullingCamera, bool count)
						{
							culler.Schedule(_store, cullingCamera, _store.StaticPointLightCount, 0);
							culler.Complete(MaxLights);
							var reaching = 0;
							for (var lod = 0; lod < culler.LodCount; lod++)
							{
								var inflation = inflations[lod];
								foreach (var index in culler.GetIndices(culler.OutsideDraw(LightTransformMode.Static, lod)))
								{
									var sphere = spheres[(int)index];
									var radius = sphere.w * inflation;

									// A sample of the region inside the proxy's sphere (shrunk by 1e-4 of its radius).
									var hit = false;
									var limit = radius * radius * (1f - 2e-4f);
									for (var p = 0; p < region.Length && hit == false; p++)
										hit = math.distancesq(region[p], sphere.xyz) < limit;

									if (count)
										checkedOutside++;

									if (hit == false)
										continue;

									reaching++;
									if (count && firstViolation.Length == 0)
										firstViolation = $"camera (size {size}, aspect {aspect}, near {near}) at {_camera.transform.position}, LOD " +
										                 $"{(onlyLod < 0 ? lod : onlyLod)}{(onlyLod < 0 ? "" : " alone")}: light at {sphere.xyz}, range {sphere.w}";
								}
							}

							return reaching;
						}

						var real = PointLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix, _camera.transform.position,
							orthographic, near, sizes, inflations, 0f, fadeDistance);
						violations += Reaching(real, count: true);
						Assert.AreEqual(onlyLod >= 0, culler.LastUsedFastJob, "Which job ran.");
						insideCount += culler.InsideDraw(LightTransformMode.Static).length;

						// Control: no near padding (perspective: a zero near plane; orthographic: a near plane far behind the
						// camera).
						var controlProjection = orthographic
							? Matrix4x4.Ortho(-size * aspect, size * aspect, -size, size, -1000f, 400f)
							: _camera.projectionMatrix;
						var control = PointLightCullingCamera.Create(_camera.worldToCameraMatrix, controlProjection, _camera.transform.position,
							orthographic, 0f, sizes, inflations);
						controlViolations += Reaching(control, count: false);

						_store.ClearPointLights();
					}
				}
			}
			finally
			{
				culler.Dispose();
			}

			TestContext.WriteLine($"POINT NEAR REGION seed {seed}, orthographic {orthographic}, fade {fadeDistance}: {checkedOutside} outside " +
			                      $"lights checked, {insideCount} inside, {violations} reach the region; without the padding {controlViolations} do");
			Assert.Greater(checkedOutside, 300, "The scenes should put many lights in the outside pass.");
			Assert.Greater(insideCount, 300, "The scenes should put many lights in the inside pass.");
			Assert.Greater(controlViolations, 20, "Without the near padding some outside proxies must reach the near region, or the check sees nothing.");
			Assert.AreEqual(0, violations, $"Seed {seed}: outside-pass point light proxies reach the near region (first: {firstViolation}).");
		}

		// ---------- Eight LODs with the large-light split ----------

		/// <summary>
		/// A descriptor may hold eight LODs, and with the large-light split (a LargeOnly light buffer) every LOD has a
		/// second bucket: seventeen buckets, the most the culling jobs' tables hold, with LODs 4 to 7 in the second SIMD
		/// lane of the thresholds. Lights are placed at chosen screen sizes all over the eight LODs' ranges; each must land
		/// in the bucket of the LOD its screen size means (the number of switch sizes it is below), large or not by the
		/// large-light size, computed here from the light's bounding sphere alone.
		/// <para>Guards the upper four LODs (the default descriptor has five) and the large buckets behind them: a light
		/// in the wrong bucket is drawn with another LOD's mesh and shape, or at the wrong resolution.</para>
		/// </summary>
		[Test]
		public void Culling_EightLodsWithLargeSplit_FillsEveryBucketCorrectly([Values(false, true)] bool pointLights)
		{
			const int seed = 8888;
			const float largeSize = 0.15f;
			var random = new Random(seed);
			var switchSizes = new[] { 0.5f, 0.35f, 0.25f, 0.18f, 0.12f, 0.08f, 0.04f, 0f };
			var tanHalfY = math.tan(math.radians(0.5f * _camera.fieldOfView));

			// The light's screen size and whether it is large, or lod -1 when the size is within 2% of a switch.
			(int lod, bool large) Expected(float screenSize)
			{
				var lod = 0;
				for (var i = 0; i < switchSizes.Length - 1; i++)
				{
					if (math.abs(screenSize / switchSizes[i] - 1f) < 0.02f)
						return (-1, false);

					if (screenSize < switchSizes[i])
						lod++;
				}

				return math.abs(screenSize / largeSize - 1f) < 0.02f ? (-1, false) : (lod, screenSize >= largeSize);
			}

			var expected = new List<(int lod, bool large)>();
			System.Func<LightTransformMode, int, RangeInt> outside, large;
			System.Func<RangeInt, NativeArray<uint>> indices;
			System.Func<RangeInt> inside;
			System.Action dispose;

			if (pointLights)
			{
				var descriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
				descriptor.SetLods(switchSizes.Select((size, i) => PointLightProxyDescriptor.Octahedron(size, math.max(0, 3 - i / 2))).ToArray());
				var lods = PointLightProxyMeshBuilder.CreateLods(descriptor);
				Object.DestroyImmediate(lods.Mesh);
				Object.DestroyImmediate(descriptor);
				CollectionAssert.AreEqual(switchSizes, lods.ScreenSizes);

				for (var i = 0; i < 600; i++)
				{
					var range = 0.5f + (float)random.NextDouble() * 4f;
					var screenSize = math.exp(math.lerp(math.log(0.02f), math.log(0.9f), (float)random.NextDouble()));
					var distance = range / (screenSize * tanHalfY);
					_store.AddPointLight(new float3(0f, 0f, distance), Point(range));
					expected.Add(Expected(screenSize));
				}

				var culler = new PointLightCuller();
				var camera = PointLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix, Vector3.zero, false,
					_camera.nearClipPlane, lods.ScreenSizes, lods.Inflations, largeSize);
				culler.Schedule(_store, camera, _store.StaticPointLightCount, 0);
				culler.Complete(MaxLights);
				Assert.AreEqual(8, culler.LodCount);
				Assert.IsTrue(culler.SplitsLargeLights);
				Assert.IsFalse(culler.LastUsedFastJob);
				outside = culler.OutsideDraw;
				large = culler.LargeDraw;
				inside = () => culler.InsideDraw(LightTransformMode.Static);
				indices = culler.GetIndices;
				dispose = culler.Dispose;
			}
			else
			{
				var descriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
				descriptor.SetLods(switchSizes.Select((size, i) => new SpotLightProxyDescriptor(size, 12 - i, 4)).ToArray());
				var lods = SpotLightProxyMeshBuilder.CreateLods(descriptor);
				Object.DestroyImmediate(lods.Mesh);
				Object.DestroyImmediate(descriptor);
				CollectionAssert.AreEqual(switchSizes, lods.ScreenSizes);

				for (var i = 0; i < 600; i++)
				{
					var data = SpotLightData.Default;
					data.Range = 0.5f + (float)random.NextDouble() * 4f;
					data.OuterAngleDegrees = 20f + (float)random.NextDouble() * 120f;
					data.InnerAngleDegrees = 10f;

					// Pointing sideways; placed so that its bounding sphere's centre is straight ahead at the distance that
					// gives the chosen screen size.
					var sphere = new SpotLightCullingData(float3.zero, new float3(1f, 0f, 0f), data.Range, data.Pack().CosOuter).BoundingSphere();
					var screenSize = math.exp(math.lerp(math.log(0.02f), math.log(0.9f), (float)random.NextDouble()));
					var distance = sphere.w / (screenSize * tanHalfY);
					_store.AddSpotLight(new Placement { Position = new Vector3(-sphere.x, 0f, distance), Rotation = Quaternion.LookRotation(Vector3.right) }, data);
					expected.Add(Expected(screenSize));
				}

				var culler = new SpotLightCuller();
				var camera = SpotLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix, Vector3.zero, false,
					_camera.nearClipPlane, lods.ScreenSizes, lods.Shapes, largeSize);
				culler.Schedule(_store, camera, _store.StaticSpotLightCount, 0);
				culler.Complete(MaxLights);
				Assert.AreEqual(8, culler.LodCount);
				Assert.IsTrue(culler.SplitsLargeLights);
				Assert.IsFalse(culler.LastUsedFastJob);
				outside = culler.OutsideDraw;
				large = culler.LargeDraw;
				inside = () => culler.InsideDraw(LightTransformMode.Static);
				indices = culler.GetIndices;
				dispose = culler.Dispose;
			}

			try
			{
				var bucketOf = new Dictionary<uint, (int lod, bool large)>();
				var smallPerLod = new int[8];
				var largePerLod = new int[8];
				for (var lod = 0; lod < 8; lod++)
				{
					foreach (var index in indices(outside(LightTransformMode.Static, lod)))
					{
						Assert.IsTrue(bucketOf.TryAdd(index, (lod, false)), $"Light {index} is in two buckets.");
						smallPerLod[lod]++;
					}

					foreach (var index in indices(large(LightTransformMode.Static, lod)))
					{
						Assert.IsTrue(bucketOf.TryAdd(index, (lod, true)), $"Light {index} is in two buckets.");
						largePerLod[lod]++;
					}
				}

				var insideLights = new HashSet<uint>(indices(inside()).ToArray());
				var wrong = 0;
				var firstWrong = "";
				var compared = 0;
				for (var i = 0; i < expected.Count; i++)
				{
					if (expected[i].lod < 0 || insideLights.Contains((uint)i))
						continue;

					compared++;
					if (bucketOf.TryGetValue((uint)i, out var bucket) && bucket == expected[i])
						continue;

					wrong++;
					if (firstWrong.Length == 0)
						firstWrong = $"light {i}: expected LOD {expected[i].lod} (large {expected[i].large}), " +
						             (bucketOf.ContainsKey((uint)i) ? $"got LOD {bucket.lod} (large {bucket.large})" : "not drawn");
				}

				TestContext.WriteLine($"EIGHT LODS {(pointLights ? "point" : "spot")}, seed {seed}: {compared} lights compared, " +
				                      $"{insideLights.Count} inside; small per LOD {string.Join("/", smallPerLod)}, large per LOD {string.Join("/", largePerLod)}");
				Assert.AreEqual(0, wrong, $"Seed {seed}: lights in the wrong bucket ({firstWrong}).");
				Assert.Greater(compared, 450, "Most lights should be compared.");
				for (var lod = 0; lod < 8; lod++)
					Assert.Greater(smallPerLod[lod] + largePerLod[lod], 0, $"LOD {lod} should be used.");

				// Large size 0.15: LODs 0 to 3 (0.18 and up) hold only large lights, LOD 4 (0.12 to 0.18) both, LODs 5 to 7 only small ones.
				for (var lod = 0; lod < 4; lod++)
					Assert.AreEqual(0, smallPerLod[lod], $"LOD {lod} holds only large lights.");
				Assert.Greater(smallPerLod[4], 0);
				Assert.Greater(largePerLod[4], 0);
				for (var lod = 5; lod < 8; lod++)
					Assert.AreEqual(0, largePerLod[lod], $"LOD {lod} holds only small lights.");
			}
			finally
			{
				dispose();
			}
		}

		// ---------- Near-fade padding ----------

		/// <summary>
		/// With the near-plane fade on, a light must already be in the inside pass (the only one that fades) when its
		/// proxy enters the fade zone, not only when it reaches the near plane: the culling camera's padding grows by the
		/// fade distance (times the frustum corner factor in perspective; the near plane moves by it in orthographic). A
		/// light on the view axis just beyond the plain padding is outside without a fade distance and inside with one;
		/// closer than the plain padding it is inside either way, beyond the padded reach outside either way. For spot
		/// and point lights, perspective and orthographic.
		/// <para>Guards the fade popping in at the switch between the passes (reported 2026-11-20): without the extra
		/// padding nothing else fails, the light just switches later, with part of its proxy already inside the fade
		/// zone.</para>
		/// </summary>
		[Test]
		public void Culling_NearFadeDistance_WidensTheInsideZone([Values(false, true)] bool pointLight, [Values(false, true)] bool orthographic)
		{
			const float fade = 1.5f;
			const float range = 3f;
			_camera.orthographic = orthographic;
			_camera.orthographicSize = 4f;

			var near = _camera.nearClipPlane;
			var tanY = math.tan(math.radians(0.5f * _camera.fieldOfView));
			var tanX = tanY * _camera.aspect;
			var cornerFactor = math.sqrt(1f + tanX * tanX + tanY * tanY);

			// How far the camera's reach grows with the fade, by the rule in the summary (5% margin as in the culler).
			float Padding(float fadeDistance) => orthographic ? near + fadeDistance : 1.05f * (near + fadeDistance) * cornerFactor;

			var spotLods = SpotLightProxyMeshBuilder.CreateLods(null);
			var pointLods = PointLightProxyMeshBuilder.CreateLods((PointLightProxyArrayDescriptor)null);
			Object.DestroyImmediate(spotLods.Mesh);
			Object.DestroyImmediate(pointLods.Mesh);

			var spot = SpotLightData.Default;
			spot.Range = range;
			spot.InnerAngleDegrees = 40f;
			spot.OuterAngleDegrees = 60f;
			var cosOuter = spot.Pack().CosOuter;

			// The proxy's reach from the light's position toward the camera: the inflated range (LOD 0).
			float proxyRadius;
			if (pointLight)
			{
				proxyRadius = range * pointLods.Inflations[0];
			}
			else
			{
				spotLods.Shapes[0].Evaluate(cosOuter, out _, out var inflation);
				proxyRadius = range * inflation;
			}

			LightVisibility Classify(float distance, float fadeDistance)
			{
				// On the view axis; a spot light points back at the camera, so the camera faces its cap.
				var position = new float3(0f, 0f, distance);
				if (pointLight)
				{
					var camera = PointLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix, Vector3.zero, orthographic,
						near, pointLods.ScreenSizes.AsSpan(0, 1), pointLods.Inflations.AsSpan(0, 1), 0f, fadeDistance);
					return PointLightCullingMath.Classify(new float4(position, range), camera, out _, out _);
				}

				var spotCamera = SpotLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix, Vector3.zero, orthographic,
					near, spotLods.ScreenSizes.AsSpan(0, 1), spotLods.Shapes.AsSpan(0, 1), 0f, fadeDistance);
				var light = new SpotLightCullingData(position, new float3(0f, 0f, -1f), range, cosOuter);
				return SpotLightCullingMath.Classify(light.BoundingSphere(), light, spotCamera, out _, out _);
			}

			var plainReach = proxyRadius + Padding(0f);
			var fadeReach = proxyRadius + Padding(fade);
			Assert.Greater(fadeReach - plainReach, 1f, "The fade should widen the zone noticeably.");

			var between = 0.5f * (plainReach + fadeReach);
			var label = $"{(pointLight ? "point" : "spot")} light, {(orthographic ? "orthographic" : "perspective")}, proxy radius {proxyRadius}, " +
			            $"reach {plainReach} without and {fadeReach} with the fade";

			Assert.AreEqual(LightVisibility.Outside, Classify(between, 0f), $"{label}: between the two, without a fade distance.");
			Assert.AreEqual(LightVisibility.Inside, Classify(between, fade), $"{label}: between the two, with the fade distance.");

			// Just inside the plain reach: inside either way. The culler's reach is at least the rule's.
			Assert.AreEqual(LightVisibility.Inside, Classify(plainReach - 0.05f, 0f), $"{label}: within the plain reach.");
			Assert.AreEqual(LightVisibility.Inside, Classify(plainReach - 0.05f, fade), $"{label}: within the plain reach, with the fade.");
			Assert.AreEqual(LightVisibility.Inside, Classify(fadeReach - 0.05f, fade), $"{label}: just within the padded reach.");

			// Well beyond the padded reach: outside either way (the padding isn't unbounded).
			Assert.AreEqual(LightVisibility.Outside, Classify(1.2f * fadeReach + 1f, fade), $"{label}: beyond the padded reach.");
			Assert.AreEqual(LightVisibility.Outside, Classify(1.2f * fadeReach + 1f, 0f), $"{label}: beyond both.");
		}

		// ---------- Orthographic point lights ----------

		/// <summary>
		/// An orthographic camera's rays are parallel, so a point light's proxy covers the same pixels from its front
		/// faces wherever the light is: it only needs the inside pass when the near plane may cut the proxy, whatever its
		/// sideways position, and its size on screen (hence its LOD) doesn't depend on its distance. Lights of four
		/// ranges at several depths and sideways offsets must be inside exactly when their inflated sphere reaches the
		/// near plane, and lights of one range must share one LOD at every depth. Point twin of
		/// <c>SpotLightCullingTests.Culling_Orthographic_OnlyLightsNearTheNearPlaneUseTheInsidePass</c> and the orthographic
		/// half of <c>Culling_PicksLodsByScreenSize</c>.
		/// <para>Guards point lights in orthographic views (top-down and isometric games) drawn with holes at the near
		/// plane, all pushed into the no-early-Z inside pass, or changing LOD with distance.</para>
		/// </summary>
		[Test]
		public void PointCulling_Orthographic_InsideOnlyAtTheNearPlane_AndLodsIgnoreDistance()
		{
			_camera.orthographic = true;
			_camera.orthographicSize = 20f;
			var near = _camera.nearClipPlane;

			var lods = PointLightProxyMeshBuilder.CreateLods((PointLightProxyArrayDescriptor)null);
			Object.DestroyImmediate(lods.Mesh);
			var culler = new PointLightCuller();

			try
			{
				// Ranges with clearly different sizes on screen: range / orthographic size = 0.5, 0.15, 0.05, 0.01.
				var ranges = new[] { 10f, 3f, 1f, 0.2f };
				var depths = new[] { 0.5f, 2f, 4f, 9f, 13f, 30f, 120f };
				var offsets = new[] { new Vector2(0f, 0f), new Vector2(12f, -6f), new Vector2(-25f, 15f) };

				var lights = new List<(float range, float depth)>();
				foreach (var range in ranges)
				foreach (var depth in depths)
				foreach (var offset in offsets)
				{
					_store.AddPointLight(new float3(offset.x, offset.y, depth), Point(range));
					lights.Add((range, depth));
				}

				var camera = PointLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix, Vector3.zero, true, near,
					lods.ScreenSizes, lods.Inflations);
				culler.Schedule(_store, camera, _store.StaticPointLightCount, 0);
				culler.Complete(MaxLights);
				Assert.AreEqual(lights.Count, culler.Visible, "Every light is in view.");

				var insideLights = new HashSet<uint>(culler.GetIndices(culler.InsideDraw(LightTransformMode.Static)).ToArray());
				var lodOfRange = new Dictionary<float, int>();
				for (var lod = 0; lod < culler.LodCount; lod++)
				{
					foreach (var index in culler.GetIndices(culler.OutsideDraw(LightTransformMode.Static, lod)))
					{
						var range = lights[(int)index].range;
						if (lodOfRange.TryGetValue(range, out var known))
							Assert.AreEqual(known, lod, $"Lights of range {range} use LOD {known} at one depth and LOD {lod} at another.");
						else
							lodOfRange[range] = lod;
					}
				}

				for (var i = 0; i < lights.Count; i++)
				{
					var (range, depth) = lights[i];

					// Skip lights whose inflated sphere ends within 5% of the near plane (any inflation of the LODs).
					var reachesNear = depth - near < range * lods.Inflations.Min();
					var clearOfNear = depth - near > range * lods.Inflations.Max() * 1.05f;
					if (reachesNear)
						Assert.IsTrue(insideLights.Contains((uint)i), $"Range {range} at depth {depth}: the near plane cuts the proxy, inside pass.");
					else if (clearOfNear)
						Assert.IsFalse(insideLights.Contains((uint)i), $"Range {range} at depth {depth}: clear of the near plane, outside pass.");
				}

				// Screen sizes 0.5 / 0.15 / 0.05 / 0.01 against the built-in switches 0.25 and 0.08.
				Assert.AreEqual(0, lodOfRange[10f]);
				Assert.AreEqual(1, lodOfRange[3f]);
				Assert.AreEqual(2, lodOfRange[1f]);
				Assert.AreEqual(2, lodOfRange[0.2f]);
				Assert.Greater(insideLights.Count, 3, "Some lights should be at the near plane.");
				Assert.Less(insideLights.Count, lights.Count / 2, "Most lights should be clear of it.");
			}
			finally
			{
				culler.Dispose();
			}
		}

		// ---------- Clip classes ----------

		/// <summary>
		/// The clip class picks a light's shader variant from its packed box references alone: no boxes, one box, a keep
		/// and a subtract (in either order), two keeps, two subtracts, or the general variant for three and four boxes.
		/// Every combination of roles for zero to four boxes must give its class, whatever the box indices are.
		/// <para>Guards a light drawn with a variant that doesn't fit its boxes: the pair variants read exactly two
		/// boxes with fixed roles, so a wrong class clips with the wrong boxes or the wrong sense.</para>
		/// </summary>
		[Test]
		public void ClipClass_OfEveryReferenceCombination()
		{
			var checkedCombinations = 0;
			for (var count = 0; count <= PackedClipBoxReferences.Count; count++)
			for (var roles = 0; roles < 1 << count; roles++)
			foreach (var firstIndex in new[] { 1, 2, 77, PackedClipBoxReferences.MaxBoxIndex - 3 })
			{
				var references = PackedClipBoxReferences.Empty;
				var subtracts = 0;
				for (var slot = 0; slot < count; slot++)
				{
					var subtract = (roles & (1 << slot)) != 0;
					subtracts += subtract ? 1 : 0;
					references[slot] = PackedClipBoxReferences.Encode(firstIndex + slot, subtract ? ClipBoxRole.Subtract : ClipBoxRole.Keep);
				}

				var expected = count switch
				{
					0 => ClipClasses.NoBoxes,
					1 => ClipClasses.OneBox,
					2 => subtracts == 0 ? ClipClasses.TwoKeeps : subtracts == 1 ? ClipClasses.KeepMinusSubtract : ClipClasses.TwoSubtracts,
					_ => ClipClasses.General
				};

				var actual = ClipClasses.Of(references);
				if (actual != expected)
					Assert.Fail($"{count} boxes with subtract bits {System.Convert.ToString(roles, 2)} from index {firstIndex}: class {actual}, expected {expected}.");

				checkedCombinations++;
			}

			Assert.AreEqual((1 + 2 + 4 + 8 + 16) * 4, checkedCombinations);
			Assert.AreEqual(6, ClipClasses.Count);
		}

		/// <summary>
		/// The partition job reorders each bucket's index list in place so the classes (clip class, then unprofiled before
		/// profiled) sit back to back in class order, and reports the size of each class's run. On a list with all twelve
		/// classes interleaved (and on an empty list, a one-light list and a list of one class) the result must hold exactly
		/// the lights it started with, each class in one run, the runs in class order with the reported counts; the lists of
		/// other buckets, right before and after it in the same array, must be untouched. Profile indices past the flags
		/// count as unprofiled.
		/// <para>Guards the in-place sort losing or duplicating a light, or running over into the next bucket's
		/// lights.</para>
		/// </summary>
		[Test]
		public void LightClassJob_SortsEachBucketInPlace_KeepingEveryIndex()
		{
			const int seed = 606;
			var random = new Random(seed);

			// Profile indices 0-4: 2 and 3 are profiled; 4 is past the flags.
			var profileFlags = new NativeArray<byte>(new byte[] { 0, 0, 1, 1 }, Allocator.TempJob);

			// 400 "lights" with random classes (clip class 5: three boxes) and profiles.
			var references = new NativeArray<PackedClipBoxReferences>(400, Allocator.TempJob);
			var lights = new NativeArray<PackedSpotLightData>(400, Allocator.TempJob);
			var keys = new int[references.Length];
			for (var i = 0; i < references.Length; i++)
			{
				var clipClass = random.Next(ClipClasses.Count);
				var profile = (ushort)random.Next(5);
				references[i] = ReferencesOfClass(clipClass, i);
				lights[i] = new PackedSpotLightData { Profile = profile };
				keys[i] = LightClasses.Key(clipClass, profile is 2 or 3);
				Assert.AreEqual(clipClass, ClipClasses.Of(references[i]));
			}

			// Four buckets in one index array: an empty one, one light, 250 lights of every class, 30 unprofiled lights without
			// boxes. Regions are larger than their counts, as in the culler; the rest holds a marker.
			const uint marker = 0xDEADBEEF;
			var regionStarts = new NativeArray<int>(new[] { 0, 10, 20, 300 }, Allocator.TempJob);
			var counters = new NativeArray<int>(new[] { 0, 1, 250, 30 }, Allocator.TempJob);
			var indices = new NativeArray<uint>(400, Allocator.TempJob);
			var classCounts = new NativeArray<LightClassCounts>(4, Allocator.TempJob);

			try
			{
				for (var i = 0; i < indices.Length; i++)
					indices[i] = marker;

				var bucketLights = new List<uint>[4];
				bucketLights[0] = new List<uint>();
				bucketLights[1] = new List<uint> { 7 };
				bucketLights[2] = new List<uint>();
				for (uint i = 100; i < 350; i++)
					bucketLights[2].Add(i);
				bucketLights[3] = new List<uint>();
				for (uint i = 0; bucketLights[3].Count < 30; i++)
				{
					if (keys[i] == 0)
						bucketLights[3].Add(i);
				}

				for (var bucket = 0; bucket < 4; bucket++)
				for (var i = 0; i < bucketLights[bucket].Count; i++)
					indices[regionStarts[bucket] + i] = bucketLights[bucket][i];

				new LightClassJob<PackedSpotLightData>
				{
					References = references,
					Lights = lights,
					ProfileFlags = profileFlags,
					ByClipClass = true,
					ByProfile = true,
					Indices = indices,
					Counters = counters,
					RegionStarts = regionStarts,
					ClassCounts = classCounts,
					SlotStart = 0
				}.Schedule(4, 1).Complete();

				for (var bucket = 0; bucket < 4; bucket++)
				{
					var start = regionStarts[bucket];
					var count = counters[bucket];
					var sorted = new List<uint>();
					for (var i = 0; i < count; i++)
						sorted.Add(indices[start + i]);

					CollectionAssert.AreEquivalent(bucketLights[bucket], sorted, $"Seed {seed}, bucket {bucket}: the lights after the sort.");
					Assert.AreEqual(count, classCounts[bucket].Before(LightClasses.Count), $"Seed {seed}, bucket {bucket}: runs in all.");

					// Class order, with the reported runs.
					var position = 0;
					for (var key = 0; key < LightClasses.Count; key++)
					{
						var run = classCounts[bucket][key];
						Assert.AreEqual(bucketLights[bucket].Count(light => keys[light] == key), run, $"Seed {seed}, bucket {bucket}: lights of class {key}.");
						for (var i = 0; i < run; i++, position++)
							Assert.AreEqual(key, keys[sorted[position]], $"Seed {seed}, bucket {bucket}: position {position} isn't of class {key}.");
					}

					Assert.AreEqual(count, position);
				}

				// Nothing outside the lists was written.
				var regionEnds = new[] { 10, 20, 300, 400 };
				for (var bucket = 0; bucket < 4; bucket++)
				for (var i = regionStarts[bucket] + counters[bucket]; i < regionEnds[bucket]; i++)
				{
					if (indices[i] != marker)
						Assert.Fail($"Seed {seed}: the sort wrote at {i}, beyond bucket {bucket}'s list.");
				}
			}
			finally
			{
				profileFlags.Dispose();
				references.Dispose();
				lights.Dispose();
				regionStarts.Dispose();
				counters.Dispose();
				indices.Dispose();
				classCounts.Dispose();
			}
		}

		/// <summary>
		/// When the visible-light maximum cuts a bucket short, its class runs are cut too: the first classes are kept
		/// whole, the class at the cut partly, the rest not at all, and the kept runs never add up to more than was kept.
		/// <para>Guards draws reaching past the kept lights of a bucket into the next bucket's.</para>
		/// </summary>
		[Test]
		public void LightClassCounts_Trimmed_KeepsClassOrder()
		{
			var counts = default(LightClassCounts);
			var runs = new int[LightClasses.Count];
			new[] { 3, 0, 2, 1, 4, 0, 1, 0, 5, 0, 0, 2 }.CopyTo(runs, 0);
			for (var key = 0; key < LightClasses.Count; key++)
				counts[key] = runs[key];

			Assert.AreEqual(18, counts.Before(LightClasses.Count));

			void AssertTrimmed(int kept, params int[] expected)
			{
				var trimmed = counts.Trimmed(kept);
				for (var key = 0; key < LightClasses.Count; key++)
					Assert.AreEqual(key < expected.Length ? expected[key] : 0, trimmed[key], $"Kept {kept}, class {key}.");

				Assert.LessOrEqual(trimmed.Before(LightClasses.Count), kept);
			}

			AssertTrimmed(0);
			AssertTrimmed(2, 2);
			AssertTrimmed(3, 3);
			AssertTrimmed(7, 3, 0, 2, 1, 1);
			AssertTrimmed(10, 3, 0, 2, 1, 4);
			AssertTrimmed(18, runs);
			AssertTrimmed(40, runs);

			// A region nothing ordered: every light in one class.
			var all = LightClassCounts.AllIn(LightClasses.Key(ClipClasses.General, false), 9);
			Assert.AreEqual(9, all[LightClasses.Key(ClipClasses.General, false)]);
			Assert.AreEqual(0, all.Before(LightClasses.Key(ClipClasses.General, false)));

			// Indices outside the classes read 0 and ignore writes.
			counts[-1] = 7;
			counts[LightClasses.Count] = 7;
			Assert.AreEqual(0, counts[-1]);
			Assert.AreEqual(0, counts[LightClasses.Count]);
		}

		// ---------- Constant-buffer records ----------

		/// <summary>
		/// On the constant-buffer path each visible spot light becomes two rows of a records buffer (transform, light), or
		/// three with its box references when it has boxes; a bucket's lights without boxes come first. The gather job
		/// fills the rows in parallel batches of 256 from the compact index list and the per-bucket layout. With 900
		/// lights over six buckets of two pools (so batches cross bucket and pool boundaries), every light's rows must be
		/// where <c>SpotLightRecords.RowInSlot</c> says and hold that light's own transform, data and references.
		/// <para>Guards lights drawn with another light's record on OpenGL ES 3 and WebGL 2: the render tests of this
		/// path draw a handful of lights, well within one batch and mostly one bucket.</para>
		/// </summary>
		[Test]
		public void SpotRecordGather_PutsEachLightsRowsWhereTheLayoutSays()
		{
			const int seed = 4711;
			var random = new Random(seed);
			var box = _store.AddClipBox(new Placement { Rotation = Quaternion.identity }, ClipBoxData.Default);
			var other = _store.AddClipBox(new Placement { Rotation = Quaternion.identity }, ClipBoxData.Default);

			// 600 static and 300 dynamic lights; every third one has boxes. The range identifies the light.
			var hasBoxes = new[] { new List<bool>(), new List<bool>() };
			for (var i = 0; i < 900; i++)
			{
				var dynamic = i >= 600;
				var data = SpotLightData.Default;
				data.Range = 1f + i;
				var handle = dynamic
					? _store.AddSpotLight(NewTransform(new Vector3(i, 1f, 2f)), data)
					: _store.AddSpotLight(new Placement { Position = new Vector3(i, 1f, 2f), Rotation = Quaternion.Euler(i, 2f * i, 0f) }, data);

				var boxed = i % 3 == 0;
				if (boxed)
					Assert.IsTrue(_store.SetClipBoxes(handle, new[] { ClipBoxReference.Keep(i % 2 == 0 ? box : other), ClipBoxReference.Subtract(i % 2 == 0 ? other : box) }));

				hasBoxes[dynamic ? 1 : 0].Add(boxed);
			}

			// Three buckets per pool; each takes a random share of its pool's lights, plain ones first.
			const int slotsPerPool = 3;
			var slots = new NativeArray<int4>(2 * slotsPerPool, Allocator.TempJob);
			var compact = new List<uint>();
			var rows = 0;
			var layout = new List<(int start, int count, int rowStart, int plain, bool dynamic)>();

			for (var pool = 0; pool < 2; pool++)
			{
				var poolCount = hasBoxes[pool].Count;
				var order = Enumerable.Range(0, poolCount).OrderBy(_ => random.Next()).ToList();
				var taken = 0;
				for (var bucket = 0; bucket < slotsPerPool; bucket++)
				{
					// The middle bucket of the dynamic pool stays empty.
					var count = pool == 1 && bucket == 1 ? 0 : bucket == slotsPerPool - 1 ? poolCount - taken : random.Next(poolCount / 4, poolCount / 3);
					var members = order.GetRange(taken, count);
					taken += count;

					var plain = members.Where(index => hasBoxes[pool][index] == false).ToList();
					var boxed = members.Where(index => hasBoxes[pool][index]).ToList();
					var slot = pool * slotsPerPool + bucket;
					slots[slot] = new int4(compact.Count, count, rows, plain.Count);
					layout.Add((compact.Count, count, rows, plain.Count, pool == 1));

					compact.AddRange(plain.Select(index => (uint)index));
					compact.AddRange(boxed.Select(index => (uint)index));
					rows += plain.Count * SpotLightRecords.PlainRows + boxed.Count * SpotLightRecords.ClipRows;
				}
			}

			Assert.AreEqual(900, compact.Count);
			var indices = new NativeArray<uint>(compact.ToArray(), Allocator.TempJob);
			var records = new NativeArray<uint4>(rows, Allocator.TempJob);

			try
			{
				for (var i = 0; i < records.Length; i++)
					records[i] = new uint4(0xDEADBEEF);

				new SpotLightRecordGatherJob
				{
					Indices = indices,
					Slots = slots,
					SlotsPerPool = slotsPerPool,
					StaticTransforms = _store.GetSpotLightTransforms(LightTransformMode.Static).Reinterpret<uint4>(PackedTransformData.Size),
					StaticLights = _store.GetSpotLights(LightTransformMode.Static).Reinterpret<uint4>(PackedSpotLightData.Size),
					StaticReferences = _store.GetSpotLightClipBoxReferences(LightTransformMode.Static).Reinterpret<uint2>(PackedClipBoxReferences.Size),
					DynamicTransforms = _store.GetSpotLightTransforms(LightTransformMode.Dynamic).Reinterpret<uint4>(PackedTransformData.Size),
					DynamicLights = _store.GetSpotLights(LightTransformMode.Dynamic).Reinterpret<uint4>(PackedSpotLightData.Size),
					DynamicReferences = _store.GetSpotLightClipBoxReferences(LightTransformMode.Dynamic).Reinterpret<uint2>(PackedClipBoxReferences.Size),
					Records = records
				}.ScheduleBatch(compact.Count, SpotLightRecordGatherJob.BatchSize).Complete();

				var wrong = 0;
				var first = "";
				var written = new bool[rows];
				foreach (var (start, count, rowStart, plain, dynamic) in layout)
				{
					var mode = dynamic ? LightTransformMode.Dynamic : LightTransformMode.Static;
					var transforms = _store.GetSpotLightTransforms(mode).Reinterpret<uint4>(PackedTransformData.Size);
					var lights = _store.GetSpotLights(mode).Reinterpret<uint4>(PackedSpotLightData.Size);
					var references = _store.GetSpotLightClipBoxReferences(mode);

					for (var local = 0; local < count; local++)
					{
						var index = (int)compact[start + local];
						var row = rowStart + SpotLightRecords.RowInSlot(local, plain);
						var ok = records[row].Equals(transforms[index]) && records[row + 1].Equals(lights[index]);
						written[row] = written[row + 1] = true;

						if (local >= plain)
						{
							ok &= records[row + 2].Equals(new uint4(references[index].Slots01, references[index].Slots23, 0u, 0u));
							ok &= references[index].UsedCount == 2;
							written[row + 2] = true;
						}

						if (ok)
							continue;

						wrong++;
						if (first.Length == 0)
							first = $"{mode} light {index} at compact index {start + local} (row {row})";
					}
				}

				Assert.AreEqual(0, wrong, $"Seed {seed}: lights whose rows aren't their own (first: {first}).");
				Assert.IsTrue(written.All(row => row), "The layout covers every row exactly.");
				for (var i = 0; i < records.Length; i++)
				{
					if (records[i].x == 0xDEADBEEF && records[i].y == 0xDEADBEEF)
						Assert.Fail($"Row {i} was never written.");
				}
			}
			finally
			{
				slots.Dispose();
				indices.Dispose();
				records.Dispose();
			}
		}

		/// <summary>
		/// The point light version: two rows per light for every light (transform; data with the box references in its
		/// last two words), light i of the compact list at row 2 i. 700 lights over four buckets of two pools.
		/// <para>Guards point lights drawn with another light's record on the constant-buffer path.</para>
		/// </summary>
		[Test]
		public void PointRecordGather_PutsEachLightsRowsAtTwiceItsCompactIndex()
		{
			const int seed = 1147;
			var random = new Random(seed);
			var box = _store.AddClipBox(new Placement { Rotation = Quaternion.identity }, ClipBoxData.Default);

			var counts = new[] { 450, 250 };
			for (var i = 0; i < 700; i++)
			{
				var handle = i < 450
					? _store.AddPointLight(new float3(i, 1f, 2f), Point(1f + i))
					: _store.AddPointLight(NewTransform(new Vector3(i, 1f, 2f)), Point(1f + i));
				if (i % 4 == 0)
					Assert.IsTrue(_store.SetClipBoxes(handle, new[] { ClipBoxReference.Subtract(box) }));
			}

			const int slotsPerPool = 2;
			var slots = new NativeArray<int2>(2 * slotsPerPool, Allocator.TempJob);
			var compact = new List<(uint index, bool dynamic)>();
			for (var pool = 0; pool < 2; pool++)
			{
				var order = Enumerable.Range(0, counts[pool]).OrderBy(_ => random.Next()).ToList();
				var firstCount = random.Next(counts[pool] / 3, counts[pool] / 2);
				slots[pool * slotsPerPool] = new int2(compact.Count, firstCount);
				compact.AddRange(order.GetRange(0, firstCount).Select(index => ((uint)index, pool == 1)));
				slots[pool * slotsPerPool + 1] = new int2(compact.Count, counts[pool] - firstCount);
				compact.AddRange(order.GetRange(firstCount, counts[pool] - firstCount).Select(index => ((uint)index, pool == 1)));
			}

			var indices = new NativeArray<uint>(compact.Select(entry => entry.index).ToArray(), Allocator.TempJob);
			var records = new NativeArray<uint4>(compact.Count * PointLightRecords.Rows, Allocator.TempJob);

			try
			{
				new PointLightRecordGatherJob
				{
					Indices = indices,
					Slots = slots,
					SlotsPerPool = slotsPerPool,
					StaticTransforms = _store.GetPointLightTransforms(LightTransformMode.Static).Reinterpret<uint4>(PackedPointTransformData.Size),
					StaticLights = _store.GetPointLights(LightTransformMode.Static).Reinterpret<uint4>(PackedPointLightData.Size),
					StaticReferences = _store.GetPointLightClipBoxReferences(LightTransformMode.Static).Reinterpret<uint2>(PackedClipBoxReferences.Size),
					DynamicTransforms = _store.GetPointLightTransforms(LightTransformMode.Dynamic).Reinterpret<uint4>(PackedPointTransformData.Size),
					DynamicLights = _store.GetPointLights(LightTransformMode.Dynamic).Reinterpret<uint4>(PackedPointLightData.Size),
					DynamicReferences = _store.GetPointLightClipBoxReferences(LightTransformMode.Dynamic).Reinterpret<uint2>(PackedClipBoxReferences.Size),
					Records = records
				}.ScheduleBatch(compact.Count, PointLightRecordGatherJob.BatchSize).Complete();

				var wrong = 0;
				var first = "";
				var withBoxes = 0;
				for (var i = 0; i < compact.Count; i++)
				{
					var mode = compact[i].dynamic ? LightTransformMode.Dynamic : LightTransformMode.Static;
					var index = (int)compact[i].index;
					var transform = _store.GetPointLightTransforms(mode).Reinterpret<uint4>(PackedPointTransformData.Size)[index];
					var light = _store.GetPointLights(mode).Reinterpret<uint4>(PackedPointLightData.Size)[index];
					var references = _store.GetPointLightClipBoxReferences(mode)[index];
					withBoxes += references.UsedCount > 0 ? 1 : 0;

					var row = PointLightRecords.Row(i);
					Assert.AreEqual(PointLightRecords.Rows * i, row);
					if (records[row].Equals(transform)
					    && records[row + PointLightRecords.DataRow].Equals(new uint4(light.xy, references.Slots01, references.Slots23)))
						continue;

					wrong++;
					if (first.Length == 0)
						first = $"{mode} light {index} at compact index {i}";
				}

				Assert.AreEqual(0, wrong, $"Seed {seed}: lights whose rows aren't their own (first: {first}).");
				Assert.AreEqual(175, withBoxes, "Every fourth light has a box.");
			}
			finally
			{
				slots.Dispose();
				indices.Dispose();
				records.Dispose();
			}
		}

		/// <summary>
		/// A constant-buffer window holds a limited number of clip boxes, so each camera gets a table of just the boxes
		/// its visible lights use, and the lights' references are rewritten to table indices. A box shared by several
		/// lights takes one entry; once the table is full, a light whose boxes aren't all in it is skipped (drawn with no
		/// range, references cleared) while later lights whose boxes are already in the table still draw; roles survive
		/// the rewrite; the statistics say how many lights were skipped and how many boxes were used and needed. For the
		/// spot and the point table job, on hand-made records.
		/// <para>Guards lights clipped by the wrong box (a wrong table index), a light with half its boxes (drawn
		/// unclipped through a wall), and every boxed light vanishing once one box doesn't fit. The render tests of this
		/// path check one overflow picture.</para>
		/// </summary>
		[Test]
		public void ClipBoxTable_SharesBoxes_AndSkipsOnlyLightsThatDontFit([Values(false, true)] bool pointLights)
		{
			// Three real boxes plus the empty box in table box 0.
			const int capacity = 4;
			const int storeBoxCount = 7;

			// Store boxes: three rows each, recognizable; store box 0 is the store's empty box (zeros).
			var storeBoxes = new NativeArray<uint4>(storeBoxCount * 3, Allocator.TempJob);
			for (var b = 1; b < storeBoxCount; b++)
			for (var r = 0; r < 3; r++)
				storeBoxes[b * 3 + r] = new uint4((uint)(1000 + b * 10 + r), 1u, 2u, 3u);

			// Box n below is store box n + 1 and, once in the table, table box n + 1 (the first-use order is 1, 2, 3).
			static PackedClipBoxReferences References(params (int box, ClipBoxRole role)[] boxes)
			{
				var references = PackedClipBoxReferences.Empty;
				for (var i = 0; i < boxes.Length; i++)
					references[i] = boxes[i].box == 99 ? (ushort)99 : PackedClipBoxReferences.Encode(boxes[i].box + 1, boxes[i].role);
				return references;
			}

			// The lights with boxes, in draw order, and what must become of them.
			var lights = new[]
			{
				References((0, ClipBoxRole.Keep), (1, ClipBoxRole.Subtract)), // table 0 and 1
				References((1, ClipBoxRole.Keep)), // shares table 1
				References((2, ClipBoxRole.Keep), (3, ClipBoxRole.Subtract)), // box 2 takes the last entry, box 3 doesn't fit: skipped
				References((2, ClipBoxRole.Subtract)), // table 2: still drawn
				References((3, ClipBoxRole.Keep)), // doesn't fit: skipped
				References((0, ClipBoxRole.Subtract), (2, ClipBoxRole.Keep), (1, ClipBoxRole.Keep)), // all in the table
				References((99, ClipBoxRole.Keep)), // an index beyond the store's boxes: dropped, the light draws
				References((4, ClipBoxRole.Keep), (0, ClipBoxRole.Keep)) // box 4 doesn't fit: skipped
			};
			var skipped = new[] { false, false, true, false, true, false, false, true };
			var expected = new[]
			{
				References((0, ClipBoxRole.Keep), (1, ClipBoxRole.Subtract)),
				References((1, ClipBoxRole.Keep)),
				PackedClipBoxReferences.Empty,
				References((2, ClipBoxRole.Subtract)),
				PackedClipBoxReferences.Empty,
				References((0, ClipBoxRole.Subtract), (2, ClipBoxRole.Keep), (1, ClipBoxRole.Keep)),
				PackedClipBoxReferences.Empty,
				PackedClipBoxReferences.Empty
			};

			// Two lights without boxes come first.
			const int plain = 2;
			var lightCount = plain + lights.Length;
			var rowsPerPlain = pointLights ? PointLightRecords.Rows : SpotLightRecords.PlainRows;
			var rowsPerBoxed = pointLights ? PointLightRecords.Rows : SpotLightRecords.ClipRows;
			var records = new NativeArray<uint4>(plain * rowsPerPlain + lights.Length * rowsPerBoxed, Allocator.TempJob);
			var remap = new NativeArray<int>(storeBoxCount, Allocator.TempJob);
			var table = new NativeArray<uint4>(capacity * 3, Allocator.TempJob);
			var stats = new NativeArray<int>(3, Allocator.TempJob);
			var slots = new NativeArray<int4>(1, Allocator.TempJob);

			// The range of light i is 10 + i; in a spot record it is the light row's second word, in a point record the
			// transform row's fourth.
			int Row(int light) => pointLights
				? PointLightRecords.Row(light)
				: SpotLightRecords.RowInSlot(light, plain);

			try
			{
				for (var i = 0; i < lightCount; i++)
				{
					var row = Row(i);
					var range = math.asuint(10f + i);
					var references = i < plain ? PackedClipBoxReferences.Empty : lights[i - plain];

					if (pointLights)
					{
						records[row] = new uint4(1u, 2u, 3u, range);
						records[row + PointLightRecords.DataRow] = new uint4(7u, 8u, references.Slots01, references.Slots23);
					}
					else
					{
						records[row] = new uint4(1u, 2u, 3u, 4u);
						records[row + 1] = new uint4(7u, range, 8u, 9u);
						if (i >= plain)
							records[row + 2] = new uint4(references.Slots01, references.Slots23, 0u, 0u);
					}
				}

				if (pointLights)
				{
					new PointLightClipBoxTableJob
					{
						LightCount = lightCount,
						StoreBoxes = storeBoxes,
						Capacity = capacity,
						Records = records,
						Remap = remap,
						Table = table,
						Stats = stats
					}.Run();
				}
				else
				{
					slots[0] = new int4(0, lightCount, 0, plain);
					new SpotLightClipBoxTableJob
					{
						Slots = slots,
						StoreBoxes = storeBoxes,
						Capacity = capacity,
						Records = records,
						Remap = remap,
						Table = table,
						Stats = stats
					}.Run();
				}

				// The table: the empty box, then store boxes 1, 2 and 3 in the order they were first used.
				for (var r = 0; r < 3; r++)
					Assert.AreEqual(uint4.zero, table[r], $"Table entry 0 (the empty box), row {r}.");
				for (var entry = 1; entry < capacity; entry++)
				for (var r = 0; r < 3; r++)
					Assert.AreEqual(storeBoxes[entry * 3 + r], table[entry * 3 + r], $"Table entry {entry}, row {r}.");

				Assert.AreEqual(4, stats[SpotLightClipBoxTableJob.UsedBoxesStat], "Boxes in the table, the empty box included.");
				Assert.AreEqual(5, stats[SpotLightClipBoxTableJob.NeededBoxesStat], "Boxes the visible lights use (1 to 5).");
				Assert.AreEqual(3, stats[SpotLightClipBoxTableJob.SkippedLightsStat], "Lights skipped.");
				Assert.AreEqual(SpotLightClipBoxTableJob.UsedBoxesStat, PointLightClipBoxTableJob.UsedBoxesStat, "Both jobs report alike.");
				Assert.AreEqual(SpotLightClipBoxTableJob.NeededBoxesStat, PointLightClipBoxTableJob.NeededBoxesStat);
				Assert.AreEqual(SpotLightClipBoxTableJob.SkippedLightsStat, PointLightClipBoxTableJob.SkippedLightsStat);

				for (var i = 0; i < lightCount; i++)
				{
					var row = Row(i);
					var isSkipped = i >= plain && skipped[i - plain];
					var range = pointLights ? records[row].w : records[row + 1].y;
					Assert.AreEqual(isSkipped ? 0u : math.asuint(10f + i), range, $"Light {i}: {(isSkipped ? "skipped lights get no range" : "drawn lights keep their range")}.");

					if (i < plain)
						continue;

					var words = pointLights ? records[row + PointLightRecords.DataRow].zw : records[row + 2].xy;
					Assert.AreEqual(new uint2(expected[i - plain].Slots01, expected[i - plain].Slots23), words, $"Light {i}: its references as table indices.");

					// The rest of the record is untouched.
					if (pointLights)
						Assert.AreEqual(new uint2(7u, 8u), records[row + 1].xy, $"Light {i}: light data.");
					else
						Assert.AreEqual(new uint3(7u, 8u, 9u), records[row + 1].xzw, $"Light {i}: light data.");
				}
			}
			finally
			{
				storeBoxes.Dispose();
				records.Dispose();
				remap.Dispose();
				table.Dispose();
				stats.Dispose();
				slots.Dispose();
			}
		}

		// ---------- A culler used again ----------

		/// <summary>
		/// One culler serves every camera of its pass, one after the other, keeping its arrays. After culling a large
		/// scene with all LODs, the large-light split and the clip-class partition, the same culler culls a small scene
		/// for another camera with one LOD and neither: its results must be those of a culler that never saw the first
		/// scene, and the same again the other way round. For spot and point lights.
		/// <para>Guards one camera's counts, class runs or bucket layout leaking into the next camera's draws (a Scene
		/// view next to a Game view, a reflection camera).</para>
		/// </summary>
		[Test]
		public void Culler_UsedForAnotherCameraLodCountAndSplit_HasNoStaleState([Values(false, true)] bool pointLights)
		{
			const int seed = 2468;
			var random = new Random(seed);
			var box = _store.AddClipBox(new Placement { Rotation = Quaternion.identity }, ClipBoxData.Default);

			for (var i = 0; i < 1500; i++)
			{
				var position = RandomPosition(random, 60f);
				LightHandle handle;
				if (pointLights)
				{
					handle = i % 4 == 0 ? _store.AddPointLight(NewTransform(position), Point(0.5f + (float)random.NextDouble() * 6f))
						: _store.AddPointLight((float3)position, Point(0.5f + (float)random.NextDouble() * 6f));
				}
				else
				{
					var data = SpotLightData.Default;
					data.Range = 0.5f + (float)random.NextDouble() * 6f;
					data.OuterAngleDegrees = 10f + (float)random.NextDouble() * 150f;
					var rotation = Quaternion.LookRotation(RandomDirection(random));
					handle = i % 4 == 0 ? _store.AddSpotLight(NewTransform(position, rotation), data)
						: _store.AddSpotLight(new Placement { Position = position, Rotation = rotation }, data);
				}

				if (i % 3 == 0)
					_store.SetClipBoxes(handle, new[] { ClipBoxReference.Keep(box) });
			}

			var spotLods = SpotLightProxyMeshBuilder.CreateLods(null);
			var pointLods = PointLightProxyMeshBuilder.CreateLods((PointLightProxyArrayDescriptor)null);
			Object.DestroyImmediate(spotLods.Mesh);
			Object.DestroyImmediate(pointLods.Mesh);

			// What one culling gives, as text: every bucket's sorted lights and class counts, and the totals.
			string Cull(System.IDisposable culler, bool big)
			{
				// Big: this camera, every LOD, the split, the partition, every light. Small: a narrow camera elsewhere, one
				// LOD, no split, no partition, and only the first 200 static lights (as when the mirror holds fewer).
				_camera.fieldOfView = big ? 70f : 25f;
				_camera.transform.SetPositionAndRotation(big ? Vector3.zero : new Vector3(20f, 5f, -30f),
					big ? Quaternion.identity : Quaternion.LookRotation(new Vector3(-0.4f, -0.1f, 1f)));
				var lodCount = big ? 3 : 1;
				var largeSize = big ? 0.15f : 0f;
				var maxLights = big ? MaxLights : 150;

				var text = new System.Text.StringBuilder();
				void Bucket<TClasses>(string name, NativeArray<uint> indices, TClasses classes)
				{
					var sorted = indices.ToArray();
					System.Array.Sort(sorted);
					text.Append(name).Append(' ').Append(sorted.Length).Append(' ').Append(classes).Append(':').Append(string.Join(",", sorted)).Append('\n');
				}

				if (culler is PointLightCuller point)
				{
					var camera = PointLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix, _camera.transform.position, false,
						_camera.nearClipPlane, pointLods.ScreenSizes.AsSpan(0, lodCount), pointLods.Inflations.AsSpan(0, lodCount), largeSize);
					point.Schedule(_store, camera, big ? _store.StaticPointLightCount : 200, big ? _store.DynamicPointLightCount : 0, partitionByClipClass: big);
					point.Complete(maxLights);

					foreach (var pool in new[] { LightTransformMode.Static, LightTransformMode.Dynamic })
					{
						Bucket($"{pool} inside", point.GetIndices(point.InsideDraw(pool, out var classes)), classes);
						for (var lod = 0; lod < 3; lod++)
						{
							Bucket($"{pool} lod{lod}", point.GetIndices(point.OutsideDraw(pool, lod, out classes)), classes);
							Bucket($"{pool} large{lod}", point.GetIndices(point.LargeDraw(pool, lod, out classes)), classes);
						}
					}

					text.Append($"visible {point.Visible} dropped {point.Dropped} low {point.LowResolutionLights} lods {point.LodCount} split {point.SplitsLargeLights} " +
					            $"partitioned {point.PartitionedByClipClass} fast {point.LastUsedFastJob}");
				}
				else
				{
					var spot = (SpotLightCuller)culler;
					var camera = SpotLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix, _camera.transform.position, false,
						_camera.nearClipPlane, spotLods.ScreenSizes.AsSpan(0, lodCount), spotLods.Shapes.AsSpan(0, lodCount), largeSize);
					spot.Schedule(_store, camera, big ? _store.StaticSpotLightCount : 200, big ? _store.DynamicSpotLightCount : 0, partitionByClipClass: big);
					spot.Complete(maxLights);

					foreach (var pool in new[] { LightTransformMode.Static, LightTransformMode.Dynamic })
					{
						Bucket($"{pool} inside", spot.GetIndices(spot.InsideDraw(pool, out var classes)), classes);
						for (var lod = 0; lod < 3; lod++)
						{
							Bucket($"{pool} lod{lod}", spot.GetIndices(spot.OutsideDraw(pool, lod, out classes)), classes);
							Bucket($"{pool} large{lod}", spot.GetIndices(spot.LargeDraw(pool, lod, out classes)), classes);
						}
					}

					text.Append($"visible {spot.Visible} dropped {spot.Dropped} low {spot.LowResolutionLights} lods {spot.LodCount} split {spot.SplitsLargeLights} " +
					            $"partitioned {spot.PartitionedByClipClass} fast {spot.LastUsedFastJob}");
				}

				return text.ToString();
			}

			System.IDisposable NewCuller() => pointLights ? new PointLightCuller() : new SpotLightCuller();

			var reused = NewCuller();
			var freshSmall = NewCuller();
			var freshBig = NewCuller();
			try
			{
				var bigFirst = Cull(reused, big: true);
				var smallAfterBig = Cull(reused, big: false);
				var bigAfterSmall = Cull(reused, big: true);
				var smallAlone = Cull(freshSmall, big: false);
				var bigAlone = Cull(freshBig, big: true);

				TestContext.WriteLine($"REUSED CULLER {(pointLights ? "point" : "spot")}: big: {bigAlone.Split('\n').Last()}; small: {smallAlone.Split('\n').Last()}");
				StringAssert.Contains("dropped 0", bigAlone, "The big culling keeps every visible light.");
				StringAssert.Contains("split True", bigAlone);
				StringAssert.Contains("fast True", smallAlone);
				Assert.AreNotEqual(bigAlone, smallAlone);

				Assert.AreEqual(smallAlone, smallAfterBig, $"Seed {seed}: the small culling after a big one differs from a new culler's.");
				Assert.AreEqual(bigAlone, bigFirst);
				Assert.AreEqual(bigAlone, bigAfterSmall, $"Seed {seed}: the big culling after a small one differs from a new culler's.");
			}
			finally
			{
				reused.Dispose();
				freshSmall.Dispose();
				freshBig.Dispose();
			}
		}

		/// <summary>
		/// The pass culls as many lights as the GPU mirror last uploaded, which can be more than the store holds by then
		/// (lights removed since the upload) or name a store that was released: the culler must take the smaller number,
		/// cull nothing for a released store, and not throw.
		/// <para>Guards a culling job reading past the store's lists after lights were removed between the upload and
		/// the cameras' culling (a job-safety exception in the Editor, garbage lights in a player).</para>
		/// </summary>
		[Test]
		public void Culling_CountsLargerThanTheStore_AreClamped()
		{
			var spotLods = SpotLightProxyMeshBuilder.CreateLods(null);
			var pointLods = PointLightProxyMeshBuilder.CreateLods((PointLightProxyArrayDescriptor)null);
			Object.DestroyImmediate(spotLods.Mesh);
			Object.DestroyImmediate(pointLods.Mesh);
			var spotCamera = SpotLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix, Vector3.zero, false,
				_camera.nearClipPlane, spotLods.ScreenSizes, spotLods.Shapes);
			var pointCamera = PointLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix, Vector3.zero, false,
				_camera.nearClipPlane, pointLods.ScreenSizes, pointLods.Inflations);

			var spotCuller = new SpotLightCuller();
			var pointCuller = new PointLightCuller();
			try
			{
				// A store that never held anything.
				spotCuller.Schedule(_store, spotCamera, 500, 500);
				spotCuller.Complete(MaxLights);
				pointCuller.Schedule(_store, pointCamera, 500, 500);
				pointCuller.Complete(MaxLights);
				Assert.AreEqual(0, spotCuller.Visible);
				Assert.AreEqual(0, pointCuller.Visible);

				// Ten lights of each kind straight ahead; the caller claims 500.
				for (var i = 0; i < 10; i++)
				{
					_store.AddSpotLight(new Placement { Position = new Vector3(0f, 0f, 10f + i), Rotation = Quaternion.LookRotation(Vector3.right) }, SpotLightData.Default);
					_store.AddSpotLight(NewTransform(new Vector3(1f, 0f, 10f + i), Quaternion.LookRotation(Vector3.right)), SpotLightData.Default);
					_store.AddPointLight(new float3(0f, 1f, 10f + i), Point(1f));
					_store.AddPointLight(NewTransform(new Vector3(1f, 1f, 10f + i)), Point(1f));
				}

				spotCuller.Schedule(_store, spotCamera, 500, 500, partitionByClipClass: true);
				spotCuller.Complete(MaxLights);
				pointCuller.Schedule(_store, pointCamera, 500, 500, partitionByClipClass: true);
				pointCuller.Complete(MaxLights);
				Assert.AreEqual(20, spotCuller.Visible);
				Assert.AreEqual(20, pointCuller.Visible);

				// Fewer than the store holds: only those.
				spotCuller.Schedule(_store, spotCamera, 4, 0);
				spotCuller.Complete(MaxLights);
				pointCuller.Schedule(_store, pointCamera, 0, 3);
				pointCuller.Complete(MaxLights);
				Assert.AreEqual(4, spotCuller.Visible);
				Assert.AreEqual(3, pointCuller.Visible);

				// Released.
				_store.Clear();
				Saesentsessis.Fuluma.Core.Lifecycle.FulumaLifecycle.OnLeavingMode();
				Assert.IsFalse(_store.IsAllocated);
				spotCuller.Schedule(_store, spotCamera, 500, 500, partitionByClipClass: true);
				spotCuller.Complete(MaxLights);
				pointCuller.Schedule(_store, pointCamera, 500, 500, partitionByClipClass: true);
				pointCuller.Complete(MaxLights);
				Assert.AreEqual(0, spotCuller.Visible);
				Assert.AreEqual(0, pointCuller.Visible);
			}
			finally
			{
				spotCuller.Dispose();
				pointCuller.Dispose();
			}
		}

		/// <summary>
		/// Points all over the faces of the region no outside-pass proxy may enter: 21 x 21 on the near rectangle, and
		/// with a fade distance the same on the rectangle at near + fade and 21 x 5 on each of the four sides between them.
		/// </summary>
		private float3[] SampleNearRegion(float fadeDistance)
		{
			const int steps = 20;
			var points = new List<float3>();
			var near = _camera.nearClipPlane;

			void Rectangle(float depth)
			{
				for (var y = 0; y <= steps; y++)
				for (var x = 0; x <= steps; x++)
					points.Add(_camera.ViewportToWorldPoint(new Vector3(x / (float)steps, y / (float)steps, depth)));
			}

			Rectangle(near);
			if (fadeDistance <= 0f)
				return points.ToArray();

			Rectangle(near + fadeDistance);
			for (var d = 1; d < 4; d++)
			{
				var depth = near + fadeDistance * d / 4f;
				for (var i = 0; i <= steps; i++)
				{
					var t = i / (float)steps;
					points.Add(_camera.ViewportToWorldPoint(new Vector3(t, 0f, depth)));
					points.Add(_camera.ViewportToWorldPoint(new Vector3(t, 1f, depth)));
					points.Add(_camera.ViewportToWorldPoint(new Vector3(0f, t, depth)));
					points.Add(_camera.ViewportToWorldPoint(new Vector3(1f, t, depth)));
				}
			}

			return points.ToArray();
		}

		private Transform NewTransform(Vector3 position) => NewTransform(position, Quaternion.identity);

		private Transform NewTransform(Vector3 position, Quaternion rotation)
		{
			var go = new GameObject("Fuluma Culling Test Light") { hideFlags = HideFlags.HideAndDontSave };
			go.transform.SetPositionAndRotation(position, rotation);
			_created.Add(go);
			return go.transform;
		}
	}
}

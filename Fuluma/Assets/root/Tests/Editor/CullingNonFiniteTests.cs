using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Culling;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.TestTools;
using Random = System.Random;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// CPU culling of stores that hold lights with NaN or infinite positions, rotations or ranges. No graphics device
	/// needed.
	/// </summary>
	public class CullingNonFiniteTests
	{
		private const int MaxLights = 65536;
		private const int Seed = 161803;
		private const int LightCount = 3000;

		private LightStore _mixed;
		private LightStore _finiteOnly;
		private GameObject _cameraObject;
		private Camera _camera;

		[SetUp]
		public void SetUp()
		{
			_mixed = ScriptableObject.CreateInstance<LightStore>();
			_finiteOnly = ScriptableObject.CreateInstance<LightStore>();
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
			Object.DestroyImmediate(_mixed);
			Object.DestroyImmediate(_finiteOnly);
			Object.DestroyImmediate(_cameraObject);
		}

		private static float NonFinite(int kind) => (kind % 3) switch
		{
			0 => float.NaN,
			1 => float.PositiveInfinity,
			_ => float.NegativeInfinity
		};

		/// <summary>
		/// The culling jobs are branch-free and compiled with fast float math, which lets the compiler assume no value is
		/// NaN or infinite; their appends write every bucket and advance one counter by a comparison's result. A light
		/// with a NaN or infinite position, rotation or range (a bad Transform, a division by zero in game code) must not
		/// disturb the others: every bucket holds distinct indices inside the store, and each finite light lands in the
		/// bucket it gets in a store without the bad lights. One store in eight lights is bad, of every kind, among
		/// lights spread around the camera; with LODs and the large-light split (the LOD job) and with one LOD (the fast
		/// job).
		/// <para>Guards one broken light making others vanish, draw twice or draw with another light's data: finding 4
		/// of the test review (NaN with fast float math and uninitialized stack lists).</para>
		/// </summary>
		[Test]
		public void Culling_WithNonFiniteLights_KeepsTheOtherLightsBucketsIntact([Values(false, true)] bool pointLights,
			[Values(false, true)] bool oneLod)
		{
			var random = new Random(Seed);
			var finiteIndexOf = new int[LightCount];
			var finiteCount = 0;
			var badCount = 0;

			float Next(float from, float to) => from + (to - from) * (float)random.NextDouble();

			for (var i = 0; i < LightCount; i++)
			{
				var position = new Vector3(Next(-40f, 40f), Next(-25f, 25f), Next(-20f, 120f));
				var rotation = Quaternion.Euler(Next(0f, 360f), Next(0f, 360f), 0f);
				var range = Next(0.5f, 12f);
				if (i % 50 == 0)
					position = new Vector3(Next(-0.5f, 0.5f), Next(-0.5f, 0.5f), Next(-0.5f, 2f)); // around the camera: the inside pass

				var bad = i % 8 == 3;
				var badPosition = position;
				var badRotation = rotation;
				var badRange = range;
				if (bad)
				{
					var kind = badCount++;
					var value = NonFinite(kind);
					switch (kind / 3 % 4)
					{
						case 0: badPosition = new Vector3(value, position.y, position.z); break;
						case 1: badPosition = new Vector3(value, value, value); break;
						case 2: badRange = value; break;
						default: badRotation = new Quaternion(value, 0f, 0f, 1f); break;
					}
				}

				if (pointLights)
				{
					var data = PointLightData.Default;
					data.Range = bad ? badRange : range;
					_mixed.AddPointLight((float3)(bad ? badPosition : position), data);
					if (bad == false)
					{
						data.Range = range;
						_finiteOnly.AddPointLight((float3)position, data);
					}
				}
				else
				{
					var data = SpotLightData.Default;
					data.Range = bad ? badRange : range;
					data.OuterAngleDegrees = Next(10f, 170f);
					data.InnerAngleDegrees = data.OuterAngleDegrees * 0.5f;
					_mixed.AddSpotLight(new Placement { Position = bad ? badPosition : position, Rotation = bad ? badRotation : rotation }, data);
					if (bad == false)
					{
						data.Range = range;
						_finiteOnly.AddSpotLight(new Placement { Position = position, Rotation = rotation }, data);
					}
				}

				finiteIndexOf[i] = bad ? -1 : finiteCount++;
			}

			// Bucket of each light of the finite-only store, then the mixed store against it.
			List<(string bucket, uint[] indices)> Cull(LightStore store)
			{
				var buckets = new List<(string, uint[])>();
				if (pointLights)
				{
					var descriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
					if (oneLod)
						descriptor.SetLods(new[] { PointLightProxyDescriptor.Octahedron(0f, 2) });
					var lods = PointLightProxyMeshBuilder.CreateLods(descriptor);
					Object.DestroyImmediate(lods.Mesh);
					Object.DestroyImmediate(descriptor);
					var camera = PointLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix, Vector3.zero, false,
						_camera.nearClipPlane, lods.ScreenSizes, lods.Inflations, largeLightScreenSize: 0.15f, nearFadeDistance: 0.5f);
					var culler = new PointLightCuller();
					try
					{
						culler.Schedule(store, camera, store.StaticPointLightCount, 0);
						culler.Complete(MaxLights);
						Assert.AreEqual(oneLod, culler.LastUsedFastJob);
						buckets.Add(("inside", culler.GetIndices(culler.InsideDraw(LightTransformMode.Static)).ToArray()));
						for (var lod = 0; lod < culler.LodCount; lod++)
						{
							buckets.Add(($"outside LOD {lod}", culler.GetIndices(culler.OutsideDraw(LightTransformMode.Static, lod)).ToArray()));
							buckets.Add(($"large LOD {lod}", culler.GetIndices(culler.LargeDraw(LightTransformMode.Static, lod)).ToArray()));
						}
					}
					finally
					{
						culler.Dispose();
					}
				}
				else
				{
					var descriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
					if (oneLod)
						descriptor.SetLods(new[] { new SpotLightProxyDescriptor(0f, 12, 9, 7, 4) });
					var lods = SpotLightProxyMeshBuilder.CreateLods(descriptor);
					Object.DestroyImmediate(lods.Mesh);
					Object.DestroyImmediate(descriptor);
					var camera = SpotLightCullingCamera.Create(_camera.worldToCameraMatrix, _camera.projectionMatrix, Vector3.zero, false,
						_camera.nearClipPlane, lods.ScreenSizes, lods.Shapes, largeLightScreenSize: 0.15f, nearFadeDistance: 0.5f);
					var culler = new SpotLightCuller();
					try
					{
						culler.Schedule(store, camera, store.StaticSpotLightCount, 0);
						culler.Complete(MaxLights);
						Assert.AreEqual(oneLod, culler.LastUsedFastJob);
						buckets.Add(("inside", culler.GetIndices(culler.InsideDraw(LightTransformMode.Static)).ToArray()));
						for (var lod = 0; lod < culler.LodCount; lod++)
						{
							buckets.Add(($"outside LOD {lod}", culler.GetIndices(culler.OutsideDraw(LightTransformMode.Static, lod)).ToArray()));
							buckets.Add(($"large LOD {lod}", culler.GetIndices(culler.LargeDraw(LightTransformMode.Static, lod)).ToArray()));
						}
					}
					finally
					{
						culler.Dispose();
					}
				}

				return buckets;
			}

			var expected = Cull(_finiteOnly);
			var actual = Cull(_mixed);
			Assert.AreEqual(expected.Count, actual.Count);

			var expectedBucket = new int[finiteCount];
			for (var i = 0; i < finiteCount; i++)
				expectedBucket[i] = -1;
			var expectedVisible = 0;
			for (var b = 0; b < expected.Count; b++)
			{
				foreach (var index in expected[b].indices)
				{
					expectedBucket[index] = b;
					expectedVisible++;
				}
			}

			Assert.Greater(expectedVisible, LightCount / 10, "The test scene should have many visible lights.");
			Assert.Greater(expected[0].indices.Length, 5, "The test scene should have lights around the camera.");

			var seen = new bool[LightCount];
			var problems = new List<string>();
			var problemCount = 0;
			var finiteVisible = 0;
			var badVisible = 0;

			void Problem(string text)
			{
				problemCount++;
				if (problems.Count < 8)
					problems.Add(text);
			}

			for (var b = 0; b < actual.Count; b++)
			{
				foreach (var index in actual[b].indices)
				{
					if (index >= LightCount)
					{
						Problem($"{actual[b].bucket} holds index {index}, past the store's {LightCount} lights");
						continue;
					}

					if (seen[index])
						Problem($"light {index} is in two buckets (again in {actual[b].bucket})");
					seen[index] = true;

					var finite = finiteIndexOf[index];
					if (finite < 0)
					{
						badVisible++;
						continue;
					}

					finiteVisible++;
					if (expectedBucket[finite] != b)
					{
						Problem($"finite light {index} is in {actual[b].bucket}, without the bad lights it is " +
						        (expectedBucket[finite] < 0 ? "culled" : $"in {expected[expectedBucket[finite]].bucket}"));
					}
				}
			}

			if (finiteVisible != expectedVisible)
				Problem($"{finiteVisible} finite lights are visible, without the bad lights {expectedVisible}");

			TestContext.WriteLine($"NON-FINITE {(pointLights ? "point" : "spot")} {(oneLod ? "fast job" : "LOD job")}: {badCount} bad lights of " +
			                      $"{LightCount}, {badVisible} of them counted visible; {finiteVisible} finite lights visible (expected {expectedVisible})");
			Assert.AreEqual(0, problemCount, $"Seed {Seed}: {problemCount} problem(s), first {problems.Count}:\n  " + string.Join("\n  ", problems));
			LogAssert.NoUnexpectedReceived();
		}
	}
}

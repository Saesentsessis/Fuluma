using System;
using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Culling;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// A light pass reuses its last culling while the camera, its matrices, the store's generation and the pass's culling
	/// settings are unchanged (<c>CullingReuseKey</c>), and culls again as soon as any of them changes. Three frames per
	/// test; the change, if any, comes before the second.
	/// </summary>
	public class CullingReuseTests
	{
		private const int Frames = 3;

		private static readonly Vector3 LightPosition = new(-3f, 0f, 6f);
		private static readonly Quaternion LightRotation = Quaternion.LookRotation(Vector3.right);

		/// <summary>
		/// One spot light seen from the side, <see cref="Frames"/> frames: <paramref name="change"/> before the second,
		/// <paramref name="secondChange"/> before the third.
		/// </summary>
		private static (bool[] reused, LightContribution[] frames) RenderSpot(Action<RenderScene> setup = null,
			Action<RenderScene, IReadOnlyList<LightHandle>> change = null, Action<RenderScene, IReadOnlyList<LightHandle>> secondChange = null)
		{
			var reused = new bool[Frames];
			using var scene = new RenderScene();
			scene.SetCamera(Vector3.zero, Vector3.forward);
			setup?.Invoke(scene);
			scene.AddLight(LightPosition, LightRotation);
			var frames = scene.RenderFrames(Frames, (frame, lights) =>
			{
				if (frame == 1)
					change?.Invoke(scene, lights);
				else if (frame == 2)
					secondChange?.Invoke(scene, lights);
			}, frame => reused[frame] = scene.Feature.SpotLightRenderPass.LastCullingReused);

			return (reused, frames);
		}

		private static float Total(LightContribution glow)
		{
			var total = 0f;
			for (var y = 0; y < glow.Size; y++)
			for (var x = 0; x < glow.Size; x++)
				total += TestImages.Luminance(glow.Pixel(x, y));
			return total;
		}

		private static void AssertSamePicture(LightContribution expected, LightContribution actual)
		{
			var worst = 0f;
			for (var y = 0; y < expected.Size; y++)
			for (var x = 0; x < expected.Size; x++)
				worst = math.max(worst, math.abs(TestImages.Luminance(actual.Pixel(x, y)) - TestImages.Luminance(expected.Pixel(x, y))));

			Assert.Less(worst, 1e-5f, "A reused culling draws what the culling it reuses drew.");
		}

		[Test]
		public void UnchangedFrames_ReuseTheCulling_AndDrawTheSamePicture()
		{
			var (reused, frames) = RenderSpot();

			CollectionAssert.AreEqual(new[] { false, true, true }, reused, "The first frame culls, the next ones reuse it.");
			Assert.Greater(TestImages.Luminance(frames[0].Center), 1e-4f, "The light glows.");
			AssertSamePicture(frames[0], frames[2]);
		}

		[Test]
		public void LightDataChange_CullsAgain()
		{
			var data = RenderScene.DefaultTestLight();
			data.Intensity *= 2f;
			var (reused, frames) = RenderSpot(change: (scene, lights) => Assert.IsTrue(scene.Feature.Store.SetSpotLight(lights[0], data)));

			CollectionAssert.AreEqual(new[] { false, false, true }, reused);
			Assert.AreEqual(2f, TestImages.Luminance(frames[1].Center) / TestImages.Luminance(frames[0].Center), 0.01f,
				"The new intensity draws.");
		}

		[Test]
		public void CameraMove_CullsAgain()
		{
			var (reused, _) = RenderSpot(change: (scene, _) => scene.SetCamera(new Vector3(0.001f, 0f, 0f), Vector3.forward));

			CollectionAssert.AreEqual(new[] { false, false, true }, reused, "The smallest move culls again.");
		}

		[Test]
		public void AddedAndRemovedLights_CullAgain()
		{
			var added = LightHandle.Null;
			LightStore store = null;
			try
			{
				var (reused, frames) = RenderSpot(change: (scene, _) =>
				{
					store = scene.Feature.Store;
					added = store.AddSpotLight(new Placement { Position = LightPosition + Vector3.up * 0.5f, Rotation = LightRotation },
						RenderScene.DefaultTestLight());
				}, secondChange: (scene, _) => Assert.IsTrue(scene.Feature.Store.Remove(added)));

				CollectionAssert.AreEqual(new[] { false, false, false }, reused, "An add and a remove each cull again.");
				Assert.Greater(Total(frames[1]), Total(frames[0]) * 1.2f, "The added light draws.");
				Assert.AreEqual(Total(frames[0]), Total(frames[2]), Total(frames[0]) * 1e-3f, "The removed light is gone.");
			}
			finally
			{
				if (store != null && store.Contains(added))
					store.Remove(added);
			}
		}

		[Test]
		public void ClipBoxChange_CullsAgain()
		{
			var box = ClipBoxHandle.Null;
			LightStore store = null;
			try
			{
				var (reused, frames) = RenderSpot(setup: scene => scene.UseClipBoxes(true), change: (scene, lights) =>
				{
					store = scene.Feature.Store;
					// A keep box around the light's apex only: most of the beam is cut away.
					box = store.AddClipBox(new Placement { Position = LightPosition, Rotation = Quaternion.identity },
						ClipBoxData.Default);
					Assert.IsTrue(store.SetClipBoxes(lights[0], new[] { new ClipBoxReference(box, ClipBoxRole.Keep) }));
				});

				CollectionAssert.AreEqual(new[] { false, false, true }, reused);
				Assert.Less(Total(frames[1]), Total(frames[0]) * 0.8f, "The box cuts the beam.");
			}
			finally
			{
				if (store != null && store.Contains(box))
					store.Remove(box);
			}
		}

		[Test]
		public void DynamicLights_NeverReuse()
		{
			var (reused, _) = RenderSpot(setup: scene => scene.UseDynamicLights(true));

			CollectionAssert.AreEqual(new[] { false, false, false }, reused, "Dynamic transforms sync every frame.");
		}

		[Test]
		public void PassSettingChanges_CullAgain()
		{
			var (fadeReused, _) = RenderSpot(change: (scene, _) => scene.UseNearPlaneFade(true, 0.5f));
			CollectionAssert.AreEqual(new[] { false, false, true }, fadeReused, "The near-plane fade pads culling.");

			var (capReused, capFrames) = RenderSpot(change: (scene, _) => scene.Feature.SpotLightRenderPass.MaxVisibleLights = 0);
			CollectionAssert.AreEqual(new[] { false, false, true }, capReused, "The visible-light cap.");
			Assert.Less(TestImages.Luminance(capFrames[1].Center), 1e-5f, "No light may draw.");
		}

		[Test]
		public void ConstantBuffers_ReuseTheCulling_AndDrawTheSamePicture()
		{
			var (reused, frames) = RenderSpot(setup: scene => scene.UseGpuBufferType(GpuBufferType.Constant));

			CollectionAssert.AreEqual(new[] { false, true, true }, reused);
			AssertSamePicture(frames[0], frames[2]);
		}

		[Test]
		public void PointLights_ReuseTheCulling_UntilTheirDataChanges()
		{
			var data = RenderScene.DefaultTestPointLight();
			data.Intensity *= 2f;
			var reused = new List<bool>();
			using var scene = new RenderScene();
			scene.SetCamera(Vector3.zero, Vector3.forward);
			scene.AddPointLight(new Vector3(0f, 0f, 3f));
			var frames = scene.RenderFrames(4, (frame, lights) =>
			{
				if (frame == 2)
					Assert.IsTrue(scene.Feature.Store.SetPointLight(lights[0], data));
			}, _ => reused.Add(scene.Feature.PointLightRenderPass.LastCullingReused));

			CollectionAssert.AreEqual(new[] { false, true, false, true }, reused);
			AssertSamePicture(frames[0], frames[1]);
			Assert.AreEqual(2f, TestImages.Luminance(frames[2].Center) / TestImages.Luminance(frames[1].Center), 0.01f);
		}

		/// <summary>
		/// The key compares byte for byte: equal inputs give equal keys, and a change to any one field makes them differ.
		/// </summary>
		[Test]
		public void Key_EqualForEqualInputs_DifferentForAnyField()
		{
			var camera = new GameObject("Fuluma Test Camera").AddComponent<Camera>();
			try
			{
				CullingReuseKey Make() => new()
				{
					View = Matrix4x4.TRS(new Vector3(1f, 2f, 3f), Quaternion.Euler(10f, 20f, 30f), Vector3.one),
					Projection = Matrix4x4.Perspective(60f, 1.5f, 0.3f, 100f),
					Camera = CullingReuseKey.IdOf(camera),
					StoreGeneration = 7,
					StoreEpoch = 3,
					LargeLightScreenSize = 0.15f,
					NearFadeCullingDistance = 0.8f,
					MaxVisibleLights = 65536,
					ConstantWindowBytes = 16384,
					PassVersion = 2,
					PartitionByClipClass = true,
					ConstantBuffers = true,
					ClipBoxesActive = true
				};

				var key = Make();
				Assert.IsTrue(key.Equals(Make()), "Equal inputs.");

				var changes = new (string field, Action<CullingReuseKey[]> change)[]
				{
					("View", k => k[0].View.m03 += 1e-6f),
					("Projection", k => k[0].Projection.m00 *= 1.0000001f),
					("StoreGeneration", k => k[0].StoreGeneration++),
					("StoreEpoch", k => k[0].StoreEpoch++),
					("LargeLightScreenSize", k => k[0].LargeLightScreenSize = 0.2f),
					("NearFadeCullingDistance", k => k[0].NearFadeCullingDistance = 0f),
					("MaxVisibleLights", k => k[0].MaxVisibleLights--),
					("ConstantWindowBytes", k => k[0].ConstantWindowBytes = 65536),
					("PassVersion", k => k[0].PassVersion++),
					("PartitionByClipClass", k => k[0].PartitionByClipClass = false),
					("ConstantBuffers", k => k[0].ConstantBuffers = false),
					("ClipBoxesActive", k => k[0].ClipBoxesActive = false)
				};

				foreach (var (field, change) in changes)
				{
					var changed = new[] { Make() };
					change(changed);
					Assert.IsFalse(key.Equals(changed[0]), $"A different {field}.");
				}

				var other = new GameObject("Fuluma Test Camera 2").AddComponent<Camera>();
				try
				{
					var otherCamera = Make();
					otherCamera.Camera = CullingReuseKey.IdOf(other);
					Assert.IsFalse(key.Equals(otherCamera), "Another camera.");
				}
				finally
				{
					Object.DestroyImmediate(other.gameObject);
				}
			}
			finally
			{
				Object.DestroyImmediate(camera.gameObject);
			}
		}
	}
}

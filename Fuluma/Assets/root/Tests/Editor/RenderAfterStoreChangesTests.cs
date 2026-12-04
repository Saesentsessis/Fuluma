using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Buffers;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Unity.Mathematics;
using UnityEngine;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Pictures of a scene whose lights and clip boxes changed between frames, against the same final scene built from
	/// nothing. Needs a graphics device.
	/// </summary>
	public class RenderAfterStoreChangesTests
	{
		private const int Size = 96;

		/// <summary>
		/// Largest difference allowed between the two pictures, as a fraction of the total glow. Both draw the same lights
		/// with the same shader variants; only the order of the lights in the buffers (hence of the additive draws)
		/// differs, which rounds differently in the 16-bit float target. Measured on 2026-12-01 (RTX 3060, D3D12):
		/// 0.0004% of the glow in every case (the "STORE CHANGES" log lines); the limit is 25 times that.
		/// </summary>
		private const double SamePictureTolerance = 1e-4;

		// ---------- The scene ----------

		/// <summary>
		/// Six spot lights and five point lights in front of the camera (static and dynamic), three clip boxes (one
		/// dynamic).
		/// </summary>
		private static void BuildInitialScene(List<TestLight> lights, List<TestBox> boxes)
		{
			var room = new TestBox(false, new Vector3(-1f, 0f, 7f), new Vector3(8f, 6f, 6f));
			var pillar = new TestBox(true, new Vector3(0f, 0f, 8f), new Vector3(1f, 8f, 3f));
			var annex = new TestBox(false, new Vector3(2.5f, 0f, 9f), new Vector3(3f, 3f, 3f));
			boxes.Add(room);
			boxes.Add(pillar);
			boxes.Add(annex);

			lights.Add(TestLight.Spot(false, new Vector3(-3f, 0f, 6f), Vector3.right, 8f).With(room, ClipBoxRole.Keep));
			lights.Add(TestLight.Spot(false, new Vector3(3f, -1.5f, 7f), new Vector3(-1f, 0.6f, 0f), 8f).With(annex, ClipBoxRole.Keep));
			lights.Add(TestLight.Spot(false, new Vector3(0f, 2.5f, 9f), Vector3.down, 6f).With(room, ClipBoxRole.Keep).With(pillar, ClipBoxRole.Subtract));
			lights.Add(TestLight.Spot(true, new Vector3(-2f, -2f, 8f), new Vector3(1f, 1f, 0f), 6f));
			lights.Add(TestLight.Spot(true, new Vector3(2f, 2f, 10f), new Vector3(-1f, -0.5f, 0.2f), 7f).With(pillar, ClipBoxRole.Subtract));
			lights.Add(TestLight.Spot(false, new Vector3(4f, 0f, 12f), Vector3.left, 8f));

			lights.Add(TestLight.Point(false, new Vector3(-1.5f, 1f, 7f), 3f).With(room, ClipBoxRole.Keep));
			lights.Add(TestLight.Point(false, new Vector3(1.5f, -1f, 8f), 2.5f));
			lights.Add(TestLight.Point(true, new Vector3(0f, 0f, 11f), 3f));
			lights.Add(TestLight.Point(true, new Vector3(-3f, 2f, 10f), 2f).With(pillar, ClipBoxRole.Subtract));
			lights.Add(TestLight.Point(false, new Vector3(3f, 2f, 9f), 2f));
		}

		/// <summary>
		/// Changes the store and the description together: the description ends up as the final scene.
		/// </summary>
		private static void ChangeScene(LightStore store, List<TestLight> lights, List<TestBox> boxes)
		{
			var room = boxes[0];
			var pillar = boxes[1];
			var annex = boxes[2];

			// Removals from the middle of each pool: the last light of the pool is swapped into the gap.
			Remove(store, lights, lights[0]); // static spot, first of four
			Remove(store, lights, lights[2]); // dynamic spot, first of two (was index 3)
			Remove(store, lights, lights[4]); // static point, first of three (was index 6)
			Remove(store, lights, lights[5]); // dynamic point, first of two (was index 8)

			// Additions of every kind.
			Add(store, lights, TestLight.Spot(false, new Vector3(-1f, -2.5f, 8f), Vector3.up, 6f).With(annex, ClipBoxRole.Keep));
			Add(store, lights, TestLight.Point(true, new Vector3(2f, 0f, 6f), 2.5f));
			Add(store, lights, TestLight.Point(false, new Vector3(-3f, -1f, 9f), 2f).With(pillar, ClipBoxRole.Subtract));
			Add(store, lights, TestLight.Spot(true, new Vector3(-3.5f, 1f, 11f), new Vector3(1f, -0.3f, -0.2f), 6f));

			// Data changes.
			var spot = lights[0];
			spot.Data.Spot.Range = 5f;
			spot.Data.Spot.Intensity = 2f;
			spot.Data.Spot.Color = new Color32(255, 160, 80, 255);
			Assert.IsTrue(store.SetSpotLight(spot.Handle, spot.Data.Spot));

			var point = lights[4];
			Assert.IsTrue(point.IsPoint && point.Dynamic == false, "The description's order changed: light 4 should be a static point light.");
			point.Data.Point.Range = 4f;
			Assert.IsTrue(store.SetPointLight(point.Handle, point.Data.Point));

			// Moves: a static light through the store, a dynamic one through its Transform.
			var moved = lights[1];
			Assert.IsTrue(moved.IsPoint == false && moved.Dynamic == false, "The description's order changed: light 1 should be a static spot light.");
			moved.Position = new Vector3(0.5f, 2.5f, 8f);
			Assert.IsTrue(store.SetSpotLightPlacement(moved.Handle, new Placement { Position = moved.Position, Rotation = moved.Rotation }));

			var follower = lights[2];
			Assert.IsTrue(follower.Dynamic, "The description's order changed: light 2 should be dynamic.");
			follower.Position = new Vector3(2.5f, 1.5f, 9f);
			follower.Object.transform.position = follower.Position;

			// Clip boxes: a referenced box removed, a new one added and used, one reshaped and moved through its
			// Transform, one moved through the store.
			Assert.IsTrue(store.Remove(room.Handle));
			room.Removed = true;
			foreach (var light in lights)
				light.Boxes.RemoveAll(entry => entry.box == room);

			var hall = new TestBox(false, new Vector3(0f, 0f, 8f), new Vector3(5f, 5f, 5f));
			boxes.Add(hall);
			AddBox(store, hall);
			moved.Boxes.Clear();
			moved.With(hall, ClipBoxRole.Keep).With(pillar, ClipBoxRole.Subtract);
			Assert.IsTrue(store.SetClipBoxes(moved.Handle, References(moved)));

			pillar.Size = new Vector3(2f, 8f, 3f);
			pillar.Center = new Vector3(0.5f, 0f, 8f);
			Assert.IsTrue(store.SetClipBoxShape(pillar.Handle, new ClipBoxData { Size = pillar.Size }));
			pillar.Object.transform.position = pillar.Center;

			annex.Center = new Vector3(2f, 0.5f, 9f);
			Assert.IsTrue(store.SetClipBoxPlacement(annex.Handle, (float4x4)Matrix4x4.Translate(annex.Center)));
		}

		// ---------- Store helpers ----------

		private static void AddToStore(LightStore store, List<TestLight> lights, List<TestBox> boxes)
		{
			foreach (var box in boxes)
			{
				if (box.Removed == false)
					AddBox(store, box);
			}

			foreach (var light in lights)
				AddLight(store, light);
		}

		private static void AddBox(LightStore store, TestBox box)
		{
			var shape = new ClipBoxData { Size = box.Size };
			if (box.Dynamic)
			{
				box.Object = new GameObject("Fuluma Test Clip Box") { hideFlags = HideFlags.HideAndDontSave };
				box.Object.transform.position = box.Center;
				box.Handle = store.AddClipBox(box.Object.transform, shape);
			}
			else
			{
				box.Handle = store.AddClipBox((float4x4)Matrix4x4.Translate(box.Center), shape);
			}
		}

		private static void Add(LightStore store, List<TestLight> lights, TestLight light)
		{
			lights.Add(light);
			AddLight(store, light);
		}

		private static void AddLight(LightStore store, TestLight light)
		{
			if (light.Dynamic)
			{
				light.Object = new GameObject("Fuluma Test Light") { hideFlags = HideFlags.HideAndDontSave };
				light.Object.transform.SetPositionAndRotation(light.Position, light.Rotation);
			}

			if (light.IsPoint)
			{
				light.Handle = light.Dynamic
					? store.AddPointLight(light.Object.transform, light.Data.Point)
					: store.AddPointLight((float3)light.Position, light.Data.Point);
			}
			else
			{
				light.Handle = light.Dynamic
					? store.AddSpotLight(light.Object.transform, light.Data.Spot)
					: store.AddSpotLight(new Placement { Position = light.Position, Rotation = light.Rotation }, light.Data.Spot);
			}

			if (light.Boxes.Count > 0)
				Assert.IsTrue(store.SetClipBoxes(light.Handle, References(light)), "Clip boxes of a test light.");
		}

		private static ClipBoxReference[] References(TestLight light)
		{
			var references = new ClipBoxReference[light.Boxes.Count];
			for (var i = 0; i < references.Length; i++)
				references[i] = new ClipBoxReference(light.Boxes[i].box.Handle, light.Boxes[i].role);

			return references;
		}

		private static void Remove(LightStore store, List<TestLight> lights, TestLight light)
		{
			Assert.IsTrue(store.Remove(light.Handle), "Removing a test light.");
			lights.Remove(light);
			if (light.Object != null)
				Object.DestroyImmediate(light.Object);
		}

		/// <summary>
		/// Takes every light out of the store (the description keeps them); safe to call twice.
		/// </summary>
		private static void RemoveLights(LightStore store, List<TestLight> lights)
		{
			foreach (var light in lights)
			{
				store.Remove(light.Handle);
				light.Handle = LightHandle.Null;

				if (light.Object != null)
					Object.DestroyImmediate(light.Object);

				light.Object = null;
			}
		}

		/// <summary>
		/// Takes every box out of the store (the description keeps them); safe to call twice.
		/// </summary>
		private static void RemoveBoxes(LightStore store, List<TestBox> boxes)
		{
			foreach (var box in boxes)
			{
				store.Remove(box.Handle);
				box.Handle = ClipBoxHandle.Null;

				if (box.Object != null)
					Object.DestroyImmediate(box.Object);

				box.Object = null;
			}
		}

		/// <summary>
		/// A scene is rendered, then lights of both types and pools are removed from the middle of their pools (the last
		/// light is swapped into the gap), added, changed and moved, a referenced clip box is removed, another added,
		/// reshaped and moved; the next frames must show exactly what a scene built from nothing with the final lights
		/// and boxes shows (new passes and a new GPU mirror: nothing carried over). Checked on the first frame after the
		/// changes and on the third (the dynamic transforms' ring has gone round), with structured and constant buffers.
		/// <para>End-to-end guard for everything between the store and the picture when a scene changes at runtime: dirty
		/// ranges, swap-back removal, the per-light box references and their deferred cleanup, the transform ring and the
		/// constant-buffer records. A slip in any of them draws a light with stale or another light's data, with no
		/// error anywhere. The other render tests add every light to an empty store right before drawing.</para>
		/// </summary>
		[Test]
		public void Render_AfterLightsAndBoxesChange_MatchesAFreshScene(
			[Values(GpuBufferType.PreferStructured, GpuBufferType.Constant)] GpuBufferType bufferType,
			[Values(1, 3)] int frameAfterTheChanges)
		{
			using var scene = new RenderScene(size: Size);
			scene.UseGpuBufferType(bufferType);
			var store = scene.Feature.Store;

			var boxes = new List<TestBox>();
			var lights = new List<TestLight>();
			BuildInitialScene(lights, boxes);

			try
			{
				// A few frames with the initial scene (the lights stay in the store for both renders of each call).
				AddToStore(store, lights, boxes);
				scene.RenderLightContribution();
				scene.RenderLightContribution();
				var mirrors = LightGpuMirror.MirrorCount;

				ChangeScene(store, lights, boxes);

				for (var frame = 1; frame < frameAfterTheChanges; frame++)
					scene.RenderLightContribution();

				// The measured frame: the lights leave the store after the lit render, so the second render is the background.
				var afterChanges = scene.RenderLightContribution(() => RemoveLights(store, lights));
				Assert.AreEqual(0, afterChanges.BadPixelCount, "NaN, infinite or negative pixels after the changes.");

				// The same final scene from nothing: an empty store, new passes, a new mirror.
				RemoveBoxes(store, boxes);
				scene.Feature.Create();
				Assert.AreEqual(mirrors, LightGpuMirror.MirrorCount, "The recreated passes should have replaced the mirror, not added one.");
				AddToStore(store, lights, boxes);
				var fresh = scene.RenderLightContribution(() => RemoveLights(store, lights));
				RemoveBoxes(store, boxes);

				// And the initial scene, to show the changes are visible at all.
				var initialBoxes = new List<TestBox>();
				var initialLights = new List<TestLight>();
				BuildInitialScene(initialLights, initialBoxes);
				LightContribution initial;
				try
				{
					AddToStore(store, initialLights, initialBoxes);
					initial = scene.RenderLightContribution(() => RemoveLights(store, initialLights));
				}
				finally
				{
					RemoveLights(store, initialLights);
					RemoveBoxes(store, initialBoxes);
				}

				var difference = PictureComparison.RelativeDifference(fresh, afterChanges);
				var change = PictureComparison.RelativeDifference(initial, fresh);
				TestContext.WriteLine($"STORE CHANGES {bufferType}, frame {frameAfterTheChanges}: differs from the fresh scene by " +
				                      $"{difference:P4} of the glow ({PictureComparison.TotalGlow(fresh):F1}); the changes themselves moved {change:P1}");

				Assert.Greater(PictureComparison.TotalGlow(fresh), 1.0, "The test scene should glow.");
				Assert.Greater(change, 0.05, "The changes should be visible, or the comparison shows nothing.");
				Assert.Less(difference, SamePictureTolerance,
					"The picture after the store changed differs from the same scene built from nothing.");
			}
			finally
			{
				RemoveLights(store, lights);
				RemoveBoxes(store, boxes);
			}
		}

		// ---------- Description ----------

		/// <summary>
		/// A test light: what it is, and where it is in the store while it is there.
		/// </summary>
		private sealed class TestLight
		{
			public static TestLight Spot(bool dynamic, Vector3 position, Vector3 direction, float range)
			{
				var data = RenderScene.DefaultTestLight();
				data.Range = range;
				return new TestLight { Dynamic = dynamic, Position = position, Rotation = Quaternion.LookRotation(direction), Data = data };
			}

			public static TestLight Point(bool dynamic, Vector3 position, float range)
			{
				var data = RenderScene.DefaultTestPointLight();
				data.Range = range;
				return new TestLight { IsPoint = true, Dynamic = dynamic, Position = position, Data = data };
			}

			public readonly List<(TestBox box, ClipBoxRole role)> Boxes = new();
			public bool IsPoint;
			public bool Dynamic;
			public Vector3 Position;
			public Quaternion Rotation = Quaternion.identity;
			/// <summary>
			/// The light's data, of its type (the point flag).
			/// </summary>
			public UnionLightData Data;

			public LightHandle Handle;
			public GameObject Object;

			public TestLight With(TestBox box, ClipBoxRole role)
			{
				Boxes.Add((box, role));
				return this;
			}
		}

		/// <summary>
		/// A test clip box (axis-aligned, around its center).
		/// </summary>
		private sealed class TestBox
		{
			public readonly bool Dynamic;
			public Vector3 Center;
			public Vector3 Size;
			public bool Removed;
			public ClipBoxHandle Handle;
			public GameObject Object;

			public TestBox(bool dynamic, Vector3 center, Vector3 size)
			{
				Dynamic = dynamic;
				Center = center;
				Size = size;
			}
		}
	}
}

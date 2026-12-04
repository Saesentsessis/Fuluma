using System;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Store profiles as the light passes draw them (the audit of 2026-12-04, <c>docs/dev/LightProfilesInStoreAudit.md</c>):
	/// a freed slot taken by another profile, culling reuse after a profile change, one store whose two light types use
	/// profiles differently, two features drawing one store with different profile bits, a profile bit toggled between the
	/// settle and a camera, a point profile past the remap's first row.
	/// </summary>
	public class LightProfileRenderTests
	{
		private const int Size = 48;

		private static readonly Vector3 SpotPosition = new(-3f, 0f, 6f);
		private static readonly Quaternion SpotRotation = Quaternion.LookRotation(Vector3.right);
		private static readonly Vector3 PointPosition = new(0.5f, -0.3f, 6f);

		private static double Total(LightContribution glow)
		{
			var total = 0.0;
			for (var y = 0; y < glow.Size; y++)
			for (var x = 0; x < glow.Size; x++)
				total += TestImages.Luminance(glow.Pixel(x, y));

			return total;
		}

		private static T Profile<T>(float anisotropy, bool twoColor = false) where T : LightProfile
		{
			var profile = ScriptableObject.CreateInstance<T>();
			profile.Anisotropy = anisotropy;
			if (twoColor)
			{
				profile.ColorMode = LightProfileColorMode.TwoColorGradient;
				profile.CoreColor = new Color(1f, 0.4f, 0.1f);
				profile.EdgeColor = new Color(0.1f, 0.4f, 1f);
			}

			return profile;
		}

		private static void Destroy(params Object[] objects)
		{
			foreach (var target in objects)
			{
				if (target != null)
					Object.DestroyImmediate(target);
			}
		}

		[SetUp]
		public void SetUp() => GpuRequirement.IgnoreUnlessFakeLightsDraw();

		/// <summary>
		/// A slot freed at an upload and taken by another profile: the light draws the new profile (what a fresh scene draws
		/// with it), never the old one's slice.
		/// </summary>
		[TestCase(FakeLightType.Spot)]
		[TestCase(FakeLightType.Point)]
		public void Render_FreedSlotTakenByAnotherProfile_DrawsTheNewProfile(FakeLightType type)
		{
			var first = Profile<LightProfile>(0.8f);
			var second = Profile<LightProfile>(0f);
			try
			{
				var reference = Reference(type, second);
				Assert.Greater(reference, 0.0);

				using var scene = new RenderScene(size: Size);
				scene.SetCamera(Vector3.zero, Vector3.forward);
				scene.UseProfileFeatures(true, true, true, true);
				AddLight(scene, type);
				var store = scene.Feature.Store;

				Use(scene, type, first);
				var firstSlot = 0;
				var drawnFirst = scene.RenderLightContribution(() => firstSlot = store.ProfileSlotOf(first));

				// The render without the lights freed the slot; the second profile takes it.
				Use(scene, type, second);
				var secondSlot = 0;
				var drawnSecond = scene.RenderLightContribution(() => secondSlot = store.ProfileSlotOf(second));
				Assert.AreEqual(firstSlot, secondSlot, "The freed slot was taken again.");

				Assert.AreEqual(reference, Total(drawnSecond), reference * 1e-4, "What a fresh scene draws with it.");
				Assert.Greater(math.abs(Total(drawnFirst) - Total(drawnSecond)), reference * 1e-3, "Not the first profile.");
			}
			finally
			{
				Destroy(first, second);
			}

			static double Reference(FakeLightType type, LightProfile profile)
			{
				using var scene = new RenderScene(size: Size);
				scene.SetCamera(Vector3.zero, Vector3.forward);
				scene.UseProfileFeatures(true, true, true, true);
				AddLight(scene, type);
				Use(scene, type, profile);
				return Total(scene.RenderLightContribution());
			}
		}

		/// <summary>
		/// Culling reuse: a profile set on a light of an unmoved camera culls again, and so does a profile recolored from
		/// monochrome to two-color (a class change without a store change).
		/// </summary>
		[Test]
		public void SetProfileOrRecolor_OnAnUnmovedCamera_CullsAgain()
		{
			var profile = Profile<SpotLightProfile>(0.5f);
			try
			{
				var reused = new bool[4];
				using var scene = new RenderScene(size: Size);
				scene.SetCamera(Vector3.zero, Vector3.forward);
				scene.UseProfileFeatures(true, true, true, true);
				scene.AddLight(SpotPosition, SpotRotation);
				scene.RenderFrames(reused.Length, (frame, lights) =>
				{
					if (frame == 1)
						Assert.IsTrue(scene.Feature.Store.SetProfile(lights[0], profile));
					else if (frame == 3)
						profile.ColorMode = LightProfileColorMode.TwoColorGradient;
				}, frame => reused[frame] = scene.Feature.SpotLightRenderPass.LastCullingReused);

				CollectionAssert.AreEqual(new[] { false, false, true, false }, reused,
					"Culled again after SetProfile, reused, culled again after the recolor.");
			}
			finally
			{
				Destroy(profile);
			}
		}

		/// <summary>
		/// One store, both light types: a two-color profile only spot lights use doesn't add point light classes
		/// (finding 3), and the spot pass does no row work for an edit of a profile only point lights use, and rewrites only
		/// the colors of its own profile's row when they change (finding 2).
		/// </summary>
		[Test]
		public void Render_ProfilesOfOneLightType_DontCostTheOther()
		{
			var spotProfile = Profile<SpotLightProfile>(0.5f, twoColor: true);
			var pointProfile = Profile<LightProfile>(0.7f);
			try
			{
				using var scene = new RenderScene(size: Size);
				scene.SetCamera(Vector3.zero, Vector3.forward);
				scene.UseProfileFeatures(true, true, true, true);
				scene.UseSpotLightProfiles(spotProfile);
				scene.AddLight(SpotPosition, SpotRotation, RenderScene.DefaultTestLight(), 1);
				scene.AddPointLight(PointPosition);

				var frames = scene.RenderFrames(1, afterFrame: _ =>
				{
					var point = scene.Feature.PointLightRenderPass;
					Assert.AreEqual(1, point.DrawnProfileFlags, "No colored point class for a spot-only profile.");
					Assert.IsFalse(point.LastCullingPartitionedByProfile);
				});
				Assert.Greater(Total(frames[0]), 0.0);

				// The point light takes a profile of its own: the spot pass fits only its own profile's row.
				scene.UsePointLightProfiles(pointProfile);
				scene.AddPointLight(PointPosition + Vector3.up, RenderScene.DefaultTestPointLight(), 1);
				var fits = 0;
				var colorWrites = 0;
				scene.RenderFrames(4, (frame, _) =>
				{
					if (frame == 2)
						pointProfile.CoreColor = new Color(0.5f, 0.5f, 1f);
					else if (frame == 3)
						spotProfile.CoreColor = new Color(0.2f, 1f, 0.2f);
				}, frame =>
				{
					var spot = scene.Feature.SpotLightRenderPass;
					Assert.IsTrue(spot.ProfilesDrawing);
					if (frame == 1)
					{
						fits = spot.ProfileRowFits;
						colorWrites = spot.ProfileRowColorWrites;
					}
					else if (frame == 2)
					{
						Assert.AreEqual(fits, spot.ProfileRowFits, "A point-only profile's edit refits no spot row.");
						Assert.AreEqual(colorWrites, spot.ProfileRowColorWrites, "Nor rewrites its colors.");
					}
					else if (frame == 3)
					{
						Assert.AreEqual(fits, spot.ProfileRowFits, "A color change refits nothing.");
						Assert.AreEqual(colorWrites + 1, spot.ProfileRowColorWrites, "It rewrites the one row's colors.");
					}
				});
				Assert.Greater(fits, 0, "The spot light's profile's row was fitted.");
			}
			finally
			{
				Destroy(spotProfile, pointProfile);
			}
		}

		/// <summary>
		/// Two features drawing one store, one with the profile fidelity features and one without: each draws its own
		/// classes (profiled and two-color for the first, unprofiled for the second).
		/// </summary>
		[Test]
		public void Render_TwoFeaturesWithDifferentProfileBits_EachDrawsItsOwnClasses()
		{
			var spotProfile = Profile<SpotLightProfile>(0.5f, twoColor: true);
			var pointProfile = Profile<LightProfile>(0.5f, twoColor: true);
			try
			{
				using var scene = new RenderScene(size: Size);
				scene.SetCamera(Vector3.zero, Vector3.forward);
				scene.UseProfileFeatures(true, true, true, true);
				scene.UseSpotLightProfiles(spotProfile);
				scene.UsePointLightProfiles(pointProfile);
				scene.AddLight(SpotPosition, SpotRotation, RenderScene.DefaultTestLight(), 1);
				scene.AddPointLight(PointPosition, RenderScene.DefaultTestPointLight(), 1);

				var second = scene.AddSecondFeature(scene.Feature.Store);
				second.UseSpotLightProfiles = false;
				second.UsePointLightProfiles = false;

				var frames = scene.RenderFrames(2, afterFrame: frame =>
				{
					if (frame == 0)
						return;

					Assert.IsTrue(scene.Feature.SpotLightRenderPass.ProfilesDrawing);
					Assert.IsTrue(scene.Feature.SpotLightRenderPass.LastCullingPartitionedByProfile, "Profiled spot classes.");
					Assert.IsTrue(scene.Feature.PointLightRenderPass.LastCullingPartitionedByProfile, "A colored point class.");
					Assert.AreEqual(2, scene.Feature.PointLightRenderPass.DrawnProfileFlags);
					Assert.IsFalse(second.SpotLightRenderPass.LastCullingPartitionedByProfile, "Unprofiled only.");
					Assert.IsFalse(second.PointLightRenderPass.LastCullingPartitionedByProfile);
					Assert.AreEqual(1, second.PointLightRenderPass.DrawnProfileFlags);
				});
				Assert.Greater(Total(frames[1]), 0.0);
				Assert.AreEqual(0, frames[1].BadPixelCount);
			}
			finally
			{
				Destroy(spotProfile, pointProfile);
			}
		}

		/// <summary>
		/// Finding 11: a profile fidelity feature toggled between the frame's settle and a camera keeps the lights drawing
		/// with the class they had until the slice they now want exists (no blink), for each bit and both light types.
		/// </summary>
		[TestCase(FakeLightType.Spot)]
		[TestCase(FakeLightType.Point)]
		public void Render_ProfileBitToggledBetweenSettleAndCamera_NoBlink(FakeLightType type)
		{
			var profile = type == FakeLightType.Spot ? Profile<SpotLightProfile>(0.6f, twoColor: true) : Profile<LightProfile>(0.6f, twoColor: true);
			try
			{
				using var scene = new RenderScene(size: Size);
				scene.SetCamera(Vector3.zero, Vector3.forward);
				scene.UseProfileFeatures(true, true, true, true);
				AddLight(scene, type);
				Use(scene, type, profile);

				// Frame by frame (the toggle before 1, 3, 5, 7, when the camera starts): colors off, profiles off, profiles
				// on, colors on. Each toggle's frame draws; colors off (whose monochrome slice was never asked for) draws what
				// the frame before it drew, the others may switch at once (their slices are kept from earlier frames, and
				// unprofiled lights need none of a profile's).
				var feature = scene.Feature;
				Action[] toggles =
				{
					() => SetColors(feature, type, false),
					() => SetProfiles(feature, type, false),
					() => SetProfiles(feature, type, true),
					() => SetColors(feature, type, true)
				};

				var frames = scene.RenderFrames(2 * toggles.Length + 1, (frame, _) =>
				{
					if (frame % 2 == 1)
						scene.OnNextCamera(toggles[frame / 2]);
				});

				for (var toggle = 0; toggle < toggles.Length; toggle++)
				{
					var before = Total(frames[2 * toggle]);
					var during = Total(frames[2 * toggle + 1]);
					Assert.Greater(before, 0.0, $"Frame {2 * toggle} draws.");
					Assert.Greater(during, before * 0.2, $"Toggle {toggle}: the frame of the toggle draws (no blink).");
					if (toggle == 0)
						Assert.AreEqual(before, during, before * 1e-3, "Colors off: two-color until the monochrome slice exists.");

					Assert.AreEqual(0, frames[2 * toggle + 1].BadPixelCount);
				}

				Assert.Greater(Total(frames[^1]), 0.0);
			}
			finally
			{
				Destroy(profile);
			}

			static void SetColors(Rendering.URP.FulumaRenderFeature feature, FakeLightType type, bool on)
			{
				if (type == FakeLightType.Spot)
					feature.UseSpotLightProfileColors = on;
				else
					feature.UsePointLightProfileColors = on;
			}

			static void SetProfiles(Rendering.URP.FulumaRenderFeature feature, FakeLightType type, bool on)
			{
				if (type == FakeLightType.Spot)
					feature.UseSpotLightProfiles = on;
				else
					feature.UsePointLightProfiles = on;
			}
		}

		/// <summary>
		/// Finding 5: a two-color point profile on a slot past the remap's first row of 256 (taken after 299 others, by spot
		/// lights whose profiles this scene doesn't draw) draws as on a low slot: the remap and the colors are laid out in
		/// rows of 256 slots.
		/// </summary>
		[Test]
		public void Render_PointProfile_PastTheRemapsFirstRow_DrawsAsOnALowSlot()
		{
			var profile = Profile<LightProfile>(0.4f, twoColor: true);
			var others = new LightProfile[299];
			for (var i = 0; i < others.Length; i++)
				others[i] = ScriptableObject.CreateInstance<LightProfile>();

			try
			{
				var low = Render(false);
				Assert.Greater(low, 0.0);
				Assert.AreEqual(low, Render(true), low * 1e-6);
			}
			finally
			{
				Destroy(profile);
				Destroy(others);
			}

			double Render(bool highSlot)
			{
				using var scene = new RenderScene(size: Size);
				scene.SetCamera(Vector3.zero, Vector3.forward);
				scene.UseProfileFeatures(false, false, true, true);
				scene.UsePointLightProfiles(profile);
				var store = scene.Feature.Store;
				var behind = new System.Collections.Generic.List<LightHandle>();
				if (highSlot)
				{
					foreach (var other in others)
					{
						var light = store.AddSpotLight(new Placement { Position = new float3(0f, 0f, -20f), Rotation = quaternion.identity },
							RenderScene.DefaultTestLight());
						Assert.IsTrue(store.SetProfile(light, other));
						behind.Add(light);
					}
				}

				scene.AddPointLight(PointPosition, RenderScene.DefaultTestPointLight(), 1);
				var slot = 0;
				var glow = scene.RenderLightContribution(() =>
				{
					slot = store.ProfileSlotOf(profile);
					Assert.GreaterOrEqual(scene.Feature.PointLightRenderPass.ColoredSliceOfProfile(slot), 0);
				});

				foreach (var light in behind)
					store.Remove(light);

				if (highSlot)
					Assert.Greater(slot, 256, "The profile's slot.");

				Assert.AreEqual(0, glow.BadPixelCount);
				return Total(glow);
			}
		}

		private static void AddLight(RenderScene scene, FakeLightType type)
		{
			if (type == FakeLightType.Spot)
				scene.AddLight(SpotPosition, SpotRotation, RenderScene.DefaultTestLight(), 1);
			else
				scene.AddPointLight(PointPosition, RenderScene.DefaultTestPointLight(), 1);
		}

		private static void Use(RenderScene scene, FakeLightType type, LightProfile profile)
		{
			if (type == FakeLightType.Spot)
				scene.UseSpotLightProfiles(profile);
			else
				scene.UsePointLightProfiles(profile);
		}
	}
}

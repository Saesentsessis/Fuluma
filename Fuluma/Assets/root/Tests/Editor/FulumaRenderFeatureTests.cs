using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// <see cref="FulumaRenderFeature"/>'s settings, rendered through the project's URP asset. Needs a graphics device.
	/// </summary>
	public class FulumaRenderFeatureTests
	{
		private const int Size = 64;

		/// <summary>
		/// Largest difference allowed between the picture after an in-place change and the picture of a freshly created
		/// feature, as a fraction of the picture's total glow. The same lights are drawn by the same shader variants
		/// into the same targets; the only thing that may differ is the order of the additive draws, hence one rounding
		/// step of a 16-bit float per pixel at most. Measured on 2026-12-01 (RTX 3060, D3D12): no difference at all for
		/// every setting (below 0.00005% of the glow; the test's "IN PLACE" log lines).
		/// </summary>
		private const double SamePictureTolerance = 1e-5;

		/// <summary>
		/// How much of the glow a setting has to move for the comparison to mean something: a thousand times the
		/// tolerance above.
		/// </summary>
		private const double MinimumChange = 1e-2;

		/// <summary>
		/// The settings <see cref="FulumaRenderFeature"/> applies to its existing passes instead of recreating them.
		/// </summary>
		public enum InPlaceSetting
		{
			LightIntensity,
			UseClipBoxes,
			ClipBoxPieceLimit,
			UseNearPlaneFade,
			NearPlaneFadeDistance,
			UseWideConePrecision,
			ScatteringPhase,
			ScatteringAnisotropy,
			DistanceFalloff,
			LampGlare,
			LightBufferScale,
			LightBufferTiming,
			MaxSpotLights,
			MaxPointLights,
			RenderPassEvent,
			CameraLayers
		}

		/// <summary>
		/// Whether the scene must look different after the change (so the comparison with a fresh feature isn't between
		/// two pictures the setting never touched). The others may leave this scene's picture as it was.
		/// </summary>
		private static bool ChangesThePicture(InPlaceSetting setting) => setting switch
		{
			InPlaceSetting.ClipBoxPieceLimit => false,
			InPlaceSetting.UseWideConePrecision => false,
			InPlaceSetting.LightBufferTiming => false,
			InPlaceSetting.RenderPassEvent => false,
			_ => true
		};

		/// <summary>
		/// Some setters change the feature's passes in place instead of recreating them: they write the holder materials
		/// and rely on a version counter to re-sync every material copy (per pool, clip class, quality and resolution),
		/// on the culling camera picking up the new near-fade distance, and on the point pass switching its Fast LODs
		/// between variants when the phase changes. The scene draws through all of those: spot and point lights, static
		/// and dynamic, with clip boxes, an Accurate and a Fast LOD, small lights at full resolution and large ones through
		/// the light buffer. It is rendered so every material copy exists, the setting is changed through its property,
		/// and the next picture must be the one a feature created with that value draws (<c>Create()</c> rebuilds the
		/// passes from the serialized settings).
		/// <para>Guards a setting that changes in the Inspector or from code but not on screen until something else
		/// recreates the pass: a stale material copy, culling distance or draw quality.</para>
		/// </summary>
		[Test]
		public void Feature_InPlaceSetters_RenderLikeAFreshlyCreatedFeature([Values] InPlaceSetting setting,
			[Values(false, true)] bool dynamicLights)
		{
			var spotDescriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			spotDescriptor.SetLods(new[]
			{
				new SpotLightProxyDescriptor(0.2f, LightQuality.Accurate, 16, 12, 9, 7, 4),
				new SpotLightProxyDescriptor(0f, LightQuality.Fast, 10, 7, 4)
			});
			var pointDescriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
			pointDescriptor.SetLods(new[]
			{
				PointLightProxyDescriptor.Octahedron(0.2f, 3),
				PointLightProxyDescriptor.Octahedron(0f, 1, LightQuality.Fast)
			});

			var scene = new RenderScene(size: Size);
			var feature = scene.Feature;
			var previousMaxSpotLights = feature.MaxSpotLights;
			var previousMaxPointLights = feature.MaxPointLights;
			var previousEvent = feature.RenderPassEvent;
			var previousLayers = feature.CameraLayers;

			try
			{
				BuildScene(scene, spotDescriptor, pointDescriptor, dynamicLights);
				Prepare(scene, setting);

				// Twice: the light buffer's passes follow the camera's previous culling.
				scene.RenderLightContribution();
				var before = scene.RenderLightContribution();
				Assert.Greater(PictureComparison.TotalGlow(before), 1.0, "The test scene should glow.");

				var spotPass = feature.SpotLightRenderPass;
				var pointPass = feature.PointLightRenderPass;
				var lightBufferPass = feature.LightBufferPass;
				Assert.IsNotNull(lightBufferPass, "The scene draws through the light buffer.");

				Apply(feature, setting);
				Assert.AreSame(spotPass, feature.SpotLightRenderPass, $"{setting} should keep the spot pass.");
				Assert.AreSame(pointPass, feature.PointLightRenderPass, $"{setting} should keep the point pass.");
				Assert.AreSame(lightBufferPass, feature.LightBufferPass, $"{setting} should keep the light buffer pass.");

				scene.RenderLightContribution();
				var inPlace = scene.RenderLightContribution();

				feature.Create();
				Assert.AreNotSame(spotPass, feature.SpotLightRenderPass, "Create() makes new passes.");

				scene.RenderLightContribution();
				var fresh = scene.RenderLightContribution();

				var difference = PictureComparison.RelativeDifference(fresh, inPlace);
				var change = PictureComparison.RelativeDifference(before, inPlace);
				TestContext.WriteLine($"IN PLACE {setting} (dynamic {dynamicLights}): differs from a fresh feature by {difference:P4} of " +
				                      $"the glow ({PictureComparison.TotalGlow(fresh):F1}); the change itself moved {change:P2}");

				Assert.AreEqual(0, inPlace.BadPixelCount, "NaN, infinite or negative pixels after the in-place change.");
				Assert.Less(difference, SamePictureTolerance,
					$"After setting {setting} in place the picture differs from a freshly created feature's.");
				if (ChangesThePicture(setting))
					Assert.Greater(change, MinimumChange, $"Setting {setting} should change this scene's picture, or the comparison shows nothing.");
			}
			finally
			{
				feature.MaxSpotLights = previousMaxSpotLights;
				feature.MaxPointLights = previousMaxPointLights;
				feature.RenderPassEvent = previousEvent;
				feature.CameraLayers = previousLayers;
				scene.Dispose();
				Object.DestroyImmediate(spotDescriptor);
				Object.DestroyImmediate(pointDescriptor);
			}
		}

		/// <summary>
		/// Lights of both types near (large, Accurate LOD), far (small, Fast LOD) and around the camera (inside pass), some
		/// with clip boxes; half-resolution light buffer for the large ones only.
		/// </summary>
		private static void BuildScene(RenderScene scene, SpotLightProxyArrayDescriptor spotDescriptor,
			PointLightProxyArrayDescriptor pointDescriptor, bool dynamicLights)
		{
			scene.UseProxyDescriptor(spotDescriptor);
			scene.UsePointLightDescriptor(pointDescriptor);
			scene.UseLightBufferScale(0.5f);
			scene.UseLightBufferLights(LightBufferLights.LargeOnly);
			scene.UseDynamicLights(dynamicLights);

			// A room that ends well before the lights in it do, and a slab cut out of it.
			var room = scene.AddClipBox(Matrix4x4.Translate(new Vector3(-2f, 0f, 6f)), new ClipBoxData { Size = new Vector3(4f, 3f, 4f) });
			var pillar = scene.AddClipBox(Matrix4x4.Translate(new Vector3(-2f, 0f, 6f)), new ClipBoxData { Size = new Vector3(0.8f, 6f, 6f) });

			// Spot lights: near with a room and a pillar cut out, near without boxes, far, and one around the camera.
			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right), RenderScene.DefaultTestLight(),
				ClipBoxReference.Keep(room), ClipBoxReference.Subtract(pillar));
			scene.AddLight(new Vector3(3f, -1.5f, 7f), Quaternion.LookRotation(new Vector3(-1f, 0.6f, 0f)));

			var far = RenderScene.DefaultTestLight();
			far.Range = 3f;
			far.Intensity *= 20f;
			scene.AddLight(new Vector3(2f, 2f, 26f), Quaternion.LookRotation(new Vector3(-0.3f, -1f, 0.2f)), far);

			var around = RenderScene.DefaultTestLight();
			around.Range = 5f;
			scene.AddLight(new Vector3(0.3f, -0.2f, -0.6f), Quaternion.LookRotation(new Vector3(0.1f, 0.1f, 1f)), around);

			// Point lights: near in the room, far, and one around the camera.
			scene.AddPointLight(new Vector3(-2f, 1f, 6.5f), RenderScene.DefaultTestPointLight(), ClipBoxReference.Keep(room));

			var farPoint = RenderScene.DefaultTestPointLight();
			farPoint.Range = 2f;
			farPoint.Intensity = 20f;
			scene.AddPointLight(new Vector3(-4f, -2f, 24f), farPoint);

			var aroundPoint = RenderScene.DefaultTestPointLight();
			aroundPoint.Range = 3f;
			scene.AddPointLight(new Vector3(0.5f, 0.3f, 1f), aroundPoint);

			// Small lights right at the camera: their proxies end inside the near-plane fade's zone, so the fade dims them
			// (the lights above reach far beyond it). Dim, because a light at the camera covers the whole picture.
			var atCameraPoint = RenderScene.DefaultTestPointLight();
			atCameraPoint.Range = 0.5f;
			atCameraPoint.Intensity = 0.3f;
			scene.AddPointLight(new Vector3(0f, 0f, 0.1f), atCameraPoint);

			var atCamera = RenderScene.DefaultTestLight();
			atCamera.Range = 0.6f;
			atCamera.Intensity *= 0.3f;
			scene.AddLight(new Vector3(0f, 0f, -0.1f), Quaternion.LookRotation(Vector3.forward), atCamera);

			// Both pools in every run.
			if (dynamicLights == false)
				scene.AddDynamicPointLight(new Vector3(2.5f, 2f, 8f), RenderScene.DefaultTestPointLight());
		}

		/// <summary>
		/// What a setting needs in place before it is changed, set through the scene so it is restored afterwards.
		/// </summary>
		private static void Prepare(RenderScene scene, InPlaceSetting setting)
		{
			switch (setting)
			{
				case InPlaceSetting.NearPlaneFadeDistance:
					scene.UseNearPlaneFade(true, 0.5f);
					break;

				case InPlaceSetting.ScatteringAnisotropy:
					scene.UseScattering(ScatteringPhase.HenyeyGreenstein, 0.3f, DistanceFalloff.RangeScaled, LampGlare.None);
					break;
			}
		}

		private static void Apply(FulumaRenderFeature feature, InPlaceSetting setting)
		{
			switch (setting)
			{
				case InPlaceSetting.LightIntensity: feature.LightIntensity = 2.5f; break;
				case InPlaceSetting.UseClipBoxes: feature.UseClipBoxes = false; break;
				case InPlaceSetting.ClipBoxPieceLimit: feature.ClipBoxPieceLimit = FulumaSpotLightRenderPass.MaxClipBoxPieces; break;
				case InPlaceSetting.UseNearPlaneFade: feature.UseNearPlaneFade = true; break;
				case InPlaceSetting.NearPlaneFadeDistance: feature.NearPlaneFadeDistance = 3f; break;
				case InPlaceSetting.UseWideConePrecision: feature.UseWideConePrecision = true; break;
				case InPlaceSetting.ScatteringPhase: feature.ScatteringPhase = ScatteringPhase.HenyeyGreenstein; break;
				case InPlaceSetting.ScatteringAnisotropy: feature.ScatteringAnisotropy = 0.8f; break;
				case InPlaceSetting.DistanceFalloff: feature.DistanceFalloff = DistanceFalloff.Unity; break;
				case InPlaceSetting.LampGlare: feature.LampGlare = LampGlare.Point; break;
				case InPlaceSetting.LightBufferScale: feature.LightBufferScale = 0.25f; break;
				case InPlaceSetting.LightBufferTiming: feature.LightBufferTiming = LightBufferTiming.BeforeOpaques; break;
				case InPlaceSetting.MaxSpotLights: feature.MaxSpotLights = 1; break;
				case InPlaceSetting.MaxPointLights: feature.MaxPointLights = 1; break;
				case InPlaceSetting.RenderPassEvent: feature.RenderPassEvent = RenderPassEvent.AfterRenderingTransparents; break;
				case InPlaceSetting.CameraLayers: feature.CameraLayers = 0; break;
				default: throw new System.ArgumentOutOfRangeException(nameof(setting), setting, null);
			}
		}
	}
}

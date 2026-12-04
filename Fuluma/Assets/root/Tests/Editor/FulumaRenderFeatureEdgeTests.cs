using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Profiling;
using Saesentsessis.Fuluma.Rendering.Buffers;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Saesentsessis.Rendering.Capabilities;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.TestTools;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// <see cref="FulumaRenderFeature"/> beyond its in-place setters: the setters that rebuild the passes, the override
	/// store, settings out of range, cameras the feature must skip, an edit from the Inspector, and the feature switched
	/// off. Rendered through the project's URP asset; needs a graphics device unless noted.
	/// </summary>
	public class FulumaRenderFeatureEdgeTests
	{
		private const int Size = 64;

		/// <summary>
		/// Largest difference between two pictures of the same scene drawn by the same passes' twins, as a fraction of the
		/// glow: the limit of <c>FulumaRenderFeatureTests</c> for the same comparison (measured: no difference at all).
		/// </summary>
		private const double SamePictureTolerance = 1e-5;

		private static readonly string[] FulumaShaders =
		{
			"Hidden/Fuluma/Analytical/SpotLight", "Hidden/Fuluma/Analytical/PointLight", "Hidden/Fuluma/LightBuffer"
		};

		/// <summary>
		/// Materials with one of Fuluma's shaders and proxy meshes alive right now (the passes hide them from the scene,
		/// so they only go away when a pass destroys them).
		/// </summary>
		private static (int materials, int meshes) CountPassObjects(FulumaRenderFeature feature)
		{
			var materials = 0;
			foreach (var material in Resources.FindObjectsOfTypeAll<Material>())
			{
				if (material.shader != null && System.Array.IndexOf(FulumaShaders, material.shader.name) >= 0)
					materials++;
			}

			var spotName = feature.SpotLightRenderPass.ProxyMesh.name;
			var pointName = feature.PointLightRenderPass.ProxyMesh.name;
			var meshes = 0;
			foreach (var mesh in Resources.FindObjectsOfTypeAll<Mesh>())
			{
				if (mesh.name == spotName || mesh.name == pointName)
					meshes++;
			}

			return (materials, meshes);
		}

		/// <param name="withClipBoxes">Off when the test changes the store: a box handle belongs to the store it was
		/// added to.</param>
		private static void AddLights(RenderScene scene, bool withClipBoxes)
		{
			if (withClipBoxes)
			{
				var room = scene.AddClipBox(Matrix4x4.Translate(new Vector3(-2f, 0f, 6f)), new ClipBoxData { Size = new Vector3(4f, 3f, 4f) });
				scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right), RenderScene.DefaultTestLight(), ClipBoxReference.Keep(room));
				scene.AddPointLight(new Vector3(-2f, 1f, 6.5f), RenderScene.DefaultTestPointLight(), ClipBoxReference.Subtract(room));
			}
			else
			{
				scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
				scene.AddPointLight(new Vector3(-2f, 1f, 6.5f));
			}

			scene.AddLight(new Vector3(3f, -1.5f, 7f), Quaternion.LookRotation(new Vector3(-1f, 0.6f, 0f)));
			scene.AddPointLight(new Vector3(1.5f, 1.5f, 5f));
			scene.AddDynamicPointLight(new Vector3(2.5f, 2f, 8f), RenderScene.DefaultTestPointLight());
		}

		/// <summary>
		/// Runs what waits for the next Editor update (<see cref="EditorApplication.delayCall"/>) now, as that update would.
		/// </summary>
		private static void RunDelayCalls()
		{
			var calls = EditorApplication.delayCall;
			EditorApplication.delayCall = null;
			calls?.Invoke();
		}

		// ---------- Setters that rebuild the passes ----------

		/// <summary>
		/// Most settings can't be applied to a living pass: their setters call <c>Create()</c>, which builds new passes
		/// and disposes the old ones. For each such setter: the passes are new objects and usable, and after setting the
		/// value and setting it back (rendering in between, so every material copy and buffer exists) the number of GPU
		/// mirrors, of materials with Fuluma's shaders and of proxy meshes is what it was, and the picture is the first
		/// picture again.
		/// <para>Guards leaks on every settings change (hidden materials and meshes pile up in the Editor while someone
		/// tunes the feature; a leaked mirror keeps uploading a store nobody draws), and a setting that doesn't come back
		/// to the same picture.</para>
		/// </summary>
		[Test]
		public void Feature_RecreatingSetters_ReplaceThePasses_WithoutLeaks([Values] RecreatingSetting setting)
		{
			GpuRequirement.IgnoreUnlessFakeLightsDraw();
			var spotDescriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			var pointDescriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
			var otherStore = ScriptableObject.CreateInstance<LightStore>();
			var scene = new RenderScene(size: Size);
			var feature = scene.Feature;

			var previousSpotDescriptor = feature.SpotLightDescriptor;
			var previousPointDescriptor = feature.PointLightDescriptor;
			var previousSpotLods = feature.UseSpotLightLods;
			var previousPointLods = feature.UsePointLightLods;
			var previousSceneDepth = feature.UseSceneDepth;
			var previousScale = feature.LightBufferScale;
			var previousUpsample = feature.LightBufferUpsample;
			var previousLights = feature.LightBufferLights;
			var previousLargeSize = feature.LargeLightScreenSize;
			var previousStore = feature.OverrideStore;
			var previousBufferType = feature.GpuBufferType;

			try
			{
				// A light buffer, so its pass exists and is replaced too (and the buffer's own settings matter).
				scene.UseLightBufferScale(0.5f);
				AddLights(scene, withClipBoxes: setting != RecreatingSetting.OverrideStore);

				scene.RenderLightContribution();
				var first = scene.RenderLightContribution();
				Assert.Greater(PictureComparison.TotalGlow(first), 1.0, "The test scene should glow.");

				var mirrors = LightGpuMirror.MirrorCount;
				var objects = CountPassObjects(feature);
				var spotPass = feature.SpotLightRenderPass;
				var pointPass = feature.PointLightRenderPass;
				var lightBufferPass = feature.LightBufferPass;

				var otherBufferType = GpuBufferTypes.Resolve(GpuBufferType.Constant, GpuCapabilities.Current) == GpuBufferStorage.Constant
				                      && feature.ActiveGpuBufferType != GpuBufferStorage.Constant
					? GpuBufferType.Constant
					: GpuBufferType.PreferStructured;

				void Set(bool apply)
				{
					switch (setting)
					{
						case RecreatingSetting.Create: feature.Create(); break;
						case RecreatingSetting.SpotLightDescriptor: feature.SpotLightDescriptor = apply ? spotDescriptor : previousSpotDescriptor; break;
						case RecreatingSetting.PointLightDescriptor: feature.PointLightDescriptor = apply ? pointDescriptor : previousPointDescriptor; break;
						case RecreatingSetting.UseSpotLightLods: feature.UseSpotLightLods = apply ? previousSpotLods == false : previousSpotLods; break;
						case RecreatingSetting.UsePointLightLods: feature.UsePointLightLods = apply ? previousPointLods == false : previousPointLods; break;
						case RecreatingSetting.UseSceneDepth: feature.UseSceneDepth = apply == false; break;
						case RecreatingSetting.LightBufferScale: feature.LightBufferScale = apply ? 1f : 0.5f; break;
						case RecreatingSetting.LightBufferUpsample:
							feature.LightBufferUpsample = apply ? LightBufferUpsample.Bilinear : LightBufferUpsample.DepthAware;
							break;
						case RecreatingSetting.LightBufferLights: feature.LightBufferLights = apply ? LightBufferLights.LargeOnly : LightBufferLights.All; break;
						case RecreatingSetting.LargeLightScreenSize: feature.LargeLightScreenSize = apply ? 0.4f : previousLargeSize; break;
						case RecreatingSetting.OverrideStore: feature.OverrideStore = apply ? otherStore : previousStore; break;
						case RecreatingSetting.GpuBufferType: feature.GpuBufferType = apply ? otherBufferType : previousBufferType; break;
						default: throw new System.ArgumentOutOfRangeException(nameof(setting), setting, null);
					}
				}

				// The scene's own defaults for the settings toggled below.
				if (setting == RecreatingSetting.LightBufferUpsample)
					feature.LightBufferUpsample = LightBufferUpsample.DepthAware;
				if (setting == RecreatingSetting.LightBufferLights)
					feature.LightBufferLights = LightBufferLights.All;
				if (setting is RecreatingSetting.LightBufferUpsample or RecreatingSetting.LightBufferLights)
				{
					scene.RenderLightContribution();
					first = scene.RenderLightContribution();
					mirrors = LightGpuMirror.MirrorCount;
					objects = CountPassObjects(feature);
					spotPass = feature.SpotLightRenderPass;
					pointPass = feature.PointLightRenderPass;
					lightBufferPass = feature.LightBufferPass;
				}

				var skip = setting == RecreatingSetting.GpuBufferType && otherBufferType == previousBufferType;
				if (skip)
					Assert.Ignore("This device and renderer setting leave no other GPU buffer type to switch to.");

				Set(apply: true);
				Assert.AreNotSame(spotPass, feature.SpotLightRenderPass, $"{setting} should rebuild the spot pass.");
				Assert.AreNotSame(pointPass, feature.PointLightRenderPass, $"{setting} should rebuild the point pass.");
				Assert.IsTrue(feature.SpotLightRenderPass.IsCreated && feature.PointLightRenderPass.IsCreated, "The new passes are usable.");
				if (setting != RecreatingSetting.LightBufferScale)
					Assert.AreNotSame(lightBufferPass, feature.LightBufferPass, $"{setting} should rebuild the light buffer pass.");
				else
					Assert.IsNull(feature.LightBufferPass, "Full resolution: no light buffer pass.");

				var mirrorsAfterSetter = LightGpuMirror.MirrorCount;

				scene.RenderLightContribution();
				var changed = scene.RenderLightContribution();
				TestContext.WriteLine($"MIRRORS {setting}: before {mirrors}, right after the setter {mirrorsAfterSetter}, " +
				                      $"after the next frames {LightGpuMirror.MirrorCount}: {LightGpuMirror.DescribeMirrorsForTests()}");
				Assert.AreEqual(mirrors, LightGpuMirror.MirrorCount,
					"After the next frames the old passes' mirror is gone; the new ones hold one. Passes still holding a mirror:" +
					LightGpuMirror.DescribeTracedHoldersForTests());
				Assert.AreEqual(mirrors, mirrorsAfterSetter, "The old passes released their mirror; the new ones hold one.");
				Assert.AreEqual(0, changed.BadPixelCount, $"After {setting}: NaN, infinite or negative pixels.");
				Assert.Greater(PictureComparison.TotalGlow(changed), 1.0, $"After {setting}: the lights are still drawn.");

				Set(apply: false);
				scene.RenderLightContribution();
				var back = scene.RenderLightContribution();

				Assert.AreEqual(mirrors, LightGpuMirror.MirrorCount, "Mirrors after setting the value back.");
				Assert.AreEqual(objects, CountPassObjects(feature), "Materials with Fuluma's shaders and proxy meshes after setting the value back.");

				var difference = PictureComparison.RelativeDifference(first, back);
				TestContext.WriteLine($"RECREATING {setting}: picture differs by {difference:P4} after setting the value back; with the other " +
				                      $"value it moved {PictureComparison.RelativeDifference(first, changed):P2}");
				Assert.Less(difference, SamePictureTolerance, $"The picture after setting {setting} back.");
			}
			finally
			{
				feature.SpotLightDescriptor = previousSpotDescriptor;
				feature.PointLightDescriptor = previousPointDescriptor;
				feature.UseSpotLightLods = previousSpotLods;
				feature.UsePointLightLods = previousPointLods;
				feature.UseSceneDepth = previousSceneDepth;
				feature.LightBufferUpsample = previousUpsample;
				feature.LightBufferLights = previousLights;
				feature.LargeLightScreenSize = previousLargeSize;
				feature.OverrideStore = previousStore;
				feature.GpuBufferType = previousBufferType;
				scene.Dispose();
				feature.LightBufferScale = previousScale;
				Object.DestroyImmediate(spotDescriptor);
				Object.DestroyImmediate(pointDescriptor);
				Object.DestroyImmediate(otherStore);
			}
		}

		/// <summary>
		/// Several setters that recreate the passes, one after another, rebuild them once, at the start of the next frame's
		/// rendering: until then the old passes stay (nothing is built or destroyed per setter), and that frame draws with the
		/// new settings, leaving one set of passes behind.
		/// <para>Guards a script that changes ten settings in a row paying for ten complete rebuilds (materials, proxy meshes,
		/// culling buffers each), and a pending rebuild that never happens.</para>
		/// </summary>
		[Test]
		public void Feature_SeveralRecreatingSetters_RebuildOnce_AtTheNextFrame()
		{
			GpuRequirement.IgnoreUnlessFakeLightsDraw();
			var spotDescriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			var pointDescriptor = ScriptableObject.CreateInstance<PointLightProxyArrayDescriptor>();
			var scene = new RenderScene(size: Size);
			var feature = scene.Feature;

			var previousSpotDescriptor = feature.SpotLightDescriptor;
			var previousPointDescriptor = feature.PointLightDescriptor;
			var previousSpotLods = feature.UseSpotLightLods;
			var previousPointLods = feature.UsePointLightLods;
			var previousLargeSize = feature.LargeLightScreenSize;
			var previousScale = feature.LightBufferScale;

			try
			{
				scene.UseLightBufferScale(0.5f);
				AddLights(scene, withClipBoxes: true);
				scene.RenderLightContribution();

				var spotPass = feature.SpotLightRenderPass;
				var pointPass = feature.PointLightRenderPass;
				var lightBufferPass = feature.LightBufferPass;

				feature.SpotLightDescriptor = spotDescriptor;
				feature.PointLightDescriptor = pointDescriptor;
				feature.UseSpotLightLods = previousSpotLods == false;
				feature.UsePointLightLods = previousPointLods == false;
				feature.LargeLightScreenSize = 0.4f;

				Assert.IsTrue(feature.RecreatePending, "The setters wait for the next frame.");
				Assert.IsTrue(spotPass.IsCreated && pointPass.IsCreated, "The old passes stay until then.");

				var picture = scene.RenderLightContribution();
				Assert.IsFalse(feature.RecreatePending, "The frame's start rebuilt the passes.");
				Assert.IsFalse(spotPass.IsCreated || pointPass.IsCreated, "The old passes are disposed.");
				Assert.AreNotSame(spotPass, feature.SpotLightRenderPass);
				Assert.AreNotSame(pointPass, feature.PointLightRenderPass);
				Assert.AreNotSame(lightBufferPass, feature.LightBufferPass);
				Assert.Greater(PictureComparison.TotalGlow(picture), 1.0, "The frame draws with the new passes.");

				// One set of passes alive: as many objects as a fresh rebuild leaves after drawing a frame (the passes make
				// material copies when they first draw).
				var objects = CountPassObjects(feature);
				feature.Create();
				scene.RenderLightContribution();
				Assert.AreEqual(objects, CountPassObjects(feature), "Objects of intermediate rebuilds left behind.");
			}
			finally
			{
				feature.SpotLightDescriptor = previousSpotDescriptor;
				feature.PointLightDescriptor = previousPointDescriptor;
				feature.UseSpotLightLods = previousSpotLods;
				feature.UsePointLightLods = previousPointLods;
				feature.LargeLightScreenSize = previousLargeSize;
				scene.Dispose();
				feature.LightBufferScale = previousScale;
				Object.DestroyImmediate(spotDescriptor);
				Object.DestroyImmediate(pointDescriptor);
			}
		}

		/// <summary>
		/// Reading the passes before the next frame (the pass accessors, <see cref="FulumaRenderFeature.ActiveGpuBufferType"/>)
		/// runs the pending rebuild at once, so nothing ever sees passes built from the old settings.
		/// </summary>
		[Test]
		public void Feature_PendingRebuild_RunsWhenThePassesAreRead()
		{
			GpuRequirement.IgnoreUnlessFakeLightsDraw();
			var scene = new RenderScene(size: Size);
			var feature = scene.Feature;
			var previousSpotLods = feature.UseSpotLightLods;

			try
			{
				AddLights(scene, withClipBoxes: false);
				scene.RenderLightContribution();
				var spotPass = feature.SpotLightRenderPass;

				feature.UseSpotLightLods = previousSpotLods == false;
				Assert.IsTrue(feature.RecreatePending);
				Assert.AreNotEqual(GpuBufferStorage.None, feature.ActiveGpuBufferType);
				Assert.IsFalse(feature.RecreatePending, "Reading the buffer type rebuilt the passes.");
				Assert.IsFalse(spotPass.IsCreated, "The old spot pass is disposed.");
				Assert.IsTrue(feature.SpotLightRenderPass.IsCreated);
			}
			finally
			{
				feature.UseSpotLightLods = previousSpotLods;
				scene.Dispose();
			}
		}

		/// <summary>
		/// The feature draws one store: its Override Store, or the default store when that is empty. Changing the override
		/// from code must switch the passes to the new store at once (lights in the old store are no longer drawn, lights
		/// in the new one are) without leaving a GPU mirror of the old store behind, and switching back must restore the
		/// first picture.
		/// <para>Guards a renderer that keeps drawing (and uploading) the store it was created with after its Override
		/// Store changed.</para>
		/// </summary>
		[Test]
		public void Feature_ChangingOverrideStore_DrawsTheNewStore_AndReleasesTheOldMirror()
		{
			GpuRequirement.IgnoreUnlessFakeLightsDraw();
			var otherStore = ScriptableObject.CreateInstance<LightStore>();
			var scene = new RenderScene(size: Size);
			var feature = scene.Feature;
			var previousStore = feature.OverrideStore;
			var oldStore = feature.Store;
			var strayLight = LightHandle.Null;

			try
			{
				scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
				scene.AddPointLight(new Vector3(1.5f, 1f, 5f));

				var inOldStore = scene.RenderLightContribution();
				Assert.Greater(PictureComparison.TotalGlow(inOldStore), 1.0);
				var mirrors = LightGpuMirror.MirrorCount;

				feature.OverrideStore = otherStore;
				Assert.AreSame(otherStore, feature.Store);
				Assert.AreSame(otherStore, feature.SpotLightRenderPass.Store, "The spot pass draws the new store.");
				Assert.AreSame(otherStore, feature.PointLightRenderPass.Store, "The point pass draws the new store.");
				Assert.AreEqual(mirrors, LightGpuMirror.MirrorCount, "One mirror replaced the other.");

				// A light left in the old store, in view: the passes must not cull or draw it. (The picture can't tell:
				// it is the difference of a render with the scene's lights and one without, and this light is in both.)
				strayLight = oldStore.AddPointLight(new Unity.Mathematics.float3(0f, 0f, 5f), RenderScene.DefaultTestPointLight());

				var visiblePoints = -1;
				var inNewStore = scene.RenderLightContribution(() => visiblePoints = FulumaProfiling.LastVisiblePointLights);
				Assert.AreEqual(1, visiblePoints, "Only the new store's point light is drawn, not the one left in the old store.");
				var difference = PictureComparison.RelativeDifference(inOldStore, inNewStore);
				TestContext.WriteLine($"OVERRIDE STORE the same lights through the new store differ by {difference:P4}");
				Assert.Less(difference, SamePictureTolerance, "The same lights in the new store: the same picture.");

				// Back: the stray light is in the drawn store again.
				feature.OverrideStore = previousStore;
				Assert.AreSame(oldStore, feature.Store);
				Assert.AreEqual(mirrors, LightGpuMirror.MirrorCount);
				scene.RenderLightContribution(() => visiblePoints = FulumaProfiling.LastVisiblePointLights);
				Assert.AreEqual(2, visiblePoints, "Back on the first store, its extra light is drawn too.");

				Assert.IsTrue(oldStore.Remove(strayLight));
				strayLight = LightHandle.Null;
				var back = scene.RenderLightContribution();
				Assert.Less(PictureComparison.RelativeDifference(inOldStore, back), SamePictureTolerance, "The first picture again.");
			}
			finally
			{
				if (strayLight.IsNull == false)
					oldStore.Remove(strayLight);

				feature.OverrideStore = previousStore;
				scene.Dispose();
				Object.DestroyImmediate(otherStore);
			}
		}

		// ---------- Settings out of range ----------

		/// <summary>
		/// <c>Create()</c> brings every serialized setting back into its range, so an asset edited by hand, written by an
		/// older version or corrupted can't hand a NaN, a negative count or an unknown enum value to the passes. The
		/// existing test covers eleven fields; this one covers the rest: the render pass event, the scattering model,
		/// the point light settings, the three buffer sizes, the upsample mode, and non-finite values of the floats.
		/// No graphics device needed.
		/// <para>Guards a renderer asset with one bad value breaking the feature (an exception in <c>Create()</c>, or
		/// NaN constants in every shader).</para>
		/// </summary>
		[Test]
		public void Feature_Create_BringsTheOtherInvalidSettingsBackIntoRange()
		{
			var feature = ScriptableObject.CreateInstance<FulumaRenderFeature>();
			try
			{
				var serialized = new SerializedObject(feature);
				serialized.FindProperty("event").intValue = 100000;
				serialized.FindProperty("scatteringPhase").intValue = 9;
				serialized.FindProperty("scatteringAnisotropy").floatValue = float.NaN;
				serialized.FindProperty("distanceFalloff").intValue = -3;
				serialized.FindProperty("lampGlare").intValue = 77;
				serialized.FindProperty("nearPlaneFadeDistance").floatValue = float.NaN;
				serialized.FindProperty("dynamicBufferCount").intValue = -2;
				serialized.FindProperty("maxPointLights").intValue = 0;
				serialized.FindProperty("spotLightBufferSize").intValue = -100;
				serialized.FindProperty("pointLightBufferSize").intValue = 0;
				serialized.FindProperty("clipBoxBufferSize").intValue = -1;
				serialized.FindProperty("clipBoxPieceLimit").intValue = 99;
				serialized.FindProperty("lightBufferScale").floatValue = float.NaN;
				serialized.FindProperty("largeLightScreenSize").floatValue = float.NaN;
				serialized.FindProperty("lightBufferUpsample").intValue = 12;
				serialized.FindProperty("lightIntensity").floatValue = float.PositiveInfinity;
				serialized.ApplyModifiedPropertiesWithoutUndo();

				feature.Create();

				Assert.AreEqual(RenderPassEvent.AfterRendering, feature.RenderPassEvent, "The event is clamped to the last one.");
				Assert.AreEqual(ScatteringPhase.Isotropic, feature.ScatteringPhase);
				Assert.IsTrue(feature.ScatteringAnisotropy >= 0f && feature.ScatteringAnisotropy <= 0.95f, $"Anisotropy {feature.ScatteringAnisotropy}.");
				Assert.AreEqual(DistanceFalloff.RangeScaled, feature.DistanceFalloff);
				Assert.AreEqual(LampGlare.None, feature.LampGlare);
				Assert.IsTrue(feature.NearPlaneFadeDistance >= 0.001f && float.IsInfinity(feature.NearPlaneFadeDistance) == false,
					$"Near plane fade distance {feature.NearPlaneFadeDistance}.");
				Assert.AreEqual(LightGpuMirror.MinimumRingLength, feature.DynamicBufferCount);
				Assert.AreEqual(1, feature.MaxPointLights);
				Assert.AreEqual(1, feature.SpotLightBufferSize);
				Assert.AreEqual(1, feature.PointLightBufferSize);
				Assert.AreEqual(1, feature.ClipBoxBufferSize);
				Assert.AreEqual(FulumaSpotLightRenderPass.MaxClipBoxPieces, feature.ClipBoxPieceLimit);
				Assert.AreEqual(LightBufferScaling.Full, feature.LightBufferScale, "A NaN scale means full resolution.");
				Assert.IsTrue(feature.LargeLightScreenSize >= LightBufferScaling.MinLargeLightScreenSize && feature.LargeLightScreenSize <= 1f,
					$"Large light screen size {feature.LargeLightScreenSize}.");
				Assert.AreEqual(LightBufferUpsample.DepthAware, feature.LightBufferUpsample);
				Assert.IsTrue(feature.LightIntensity >= 0f && float.IsInfinity(feature.LightIntensity) == false && float.IsNaN(feature.LightIntensity) == false,
					$"Light intensity {feature.LightIntensity}.");

				// A negative event too.
				serialized.Update();
				serialized.FindProperty("event").intValue = -50;
				serialized.ApplyModifiedPropertiesWithoutUndo();
				feature.Create();
				Assert.AreEqual(RenderPassEvent.BeforeRendering, feature.RenderPassEvent, "The event is clamped to the first one.");
			}
			finally
			{
				feature.Dispose();
				Object.DestroyImmediate(feature);
			}
		}

		/// <summary>
		/// The public setters take values from game code, where a NaN or an out-of-range number is one bug away. Whatever
		/// is passed, the property read back must be a value <c>Create()</c> would accept as it is: finite, inside the
		/// setting's range, a defined enum value. Every problem is listed, not only the first. No graphics device needed.
		/// <para>Guards a bad value from code sitting in the feature (and in the shaders' constants) until something
		/// happens to call <c>Create()</c>: the serialized settings are sanitized there, the setters each on their
		/// own.</para>
		/// </summary>
		[Test]
		public void Feature_Setters_KeepEveryValueInsideItsRange()
		{
			var feature = ScriptableObject.CreateInstance<FulumaRenderFeature>();
			var problems = new List<string>();

			void Check(bool ok, string what)
			{
				if (ok == false)
					problems.Add(what);
			}

			static bool Finite(float value) => float.IsNaN(value) == false && float.IsInfinity(value) == false;

			try
			{
				foreach (var value in new[] { -3f, float.NaN, float.PositiveInfinity, float.NegativeInfinity, 5f })
				{
					feature.LightIntensity = value;
					Check(Finite(feature.LightIntensity) && feature.LightIntensity >= 0f, $"LightIntensity = {value} reads back {feature.LightIntensity}");

					feature.NearPlaneFadeDistance = value;
					Check(Finite(feature.NearPlaneFadeDistance) && feature.NearPlaneFadeDistance >= 0.001f,
						$"NearPlaneFadeDistance = {value} reads back {feature.NearPlaneFadeDistance}");

					feature.ScatteringAnisotropy = value;
					Check(feature.ScatteringAnisotropy >= 0f && feature.ScatteringAnisotropy <= 0.95f,
						$"ScatteringAnisotropy = {value} reads back {feature.ScatteringAnisotropy}");

					feature.LightBufferScale = value;
					Check(feature.LightBufferScale >= LightBufferScaling.Min && feature.LightBufferScale <= LightBufferScaling.Full,
						$"LightBufferScale = {value} reads back {feature.LightBufferScale}");

					feature.LargeLightScreenSize = value;
					Check(feature.LargeLightScreenSize >= LightBufferScaling.MinLargeLightScreenSize && feature.LargeLightScreenSize <= 1f,
						$"LargeLightScreenSize = {value} reads back {feature.LargeLightScreenSize}");
				}

				foreach (var value in new[] { int.MinValue, -1, 0, 99, int.MaxValue })
				{
					feature.ClipBoxPieceLimit = value;
					Check(feature.ClipBoxPieceLimit >= FulumaSpotLightRenderPass.MinClipBoxPieces && feature.ClipBoxPieceLimit <= FulumaSpotLightRenderPass.MaxClipBoxPieces,
						$"ClipBoxPieceLimit = {value} reads back {feature.ClipBoxPieceLimit}");

					feature.MaxSpotLights = value;
					Check(feature.MaxSpotLights >= 1, $"MaxSpotLights = {value} reads back {feature.MaxSpotLights}");

					feature.MaxPointLights = value;
					Check(feature.MaxPointLights >= 1, $"MaxPointLights = {value} reads back {feature.MaxPointLights}");
				}

				foreach (var value in new[] { -1, 42 })
				{
					feature.ScatteringPhase = (ScatteringPhase)value;
					Check(System.Enum.IsDefined(typeof(ScatteringPhase), feature.ScatteringPhase), $"ScatteringPhase = {value} reads back {(int)feature.ScatteringPhase}");

					feature.DistanceFalloff = (DistanceFalloff)value;
					Check(System.Enum.IsDefined(typeof(DistanceFalloff), feature.DistanceFalloff), $"DistanceFalloff = {value} reads back {(int)feature.DistanceFalloff}");

					feature.LampGlare = (LampGlare)value;
					Check(System.Enum.IsDefined(typeof(LampGlare), feature.LampGlare), $"LampGlare = {value} reads back {(int)feature.LampGlare}");

					feature.LightBufferTiming = (LightBufferTiming)value;
					Check(System.Enum.IsDefined(typeof(LightBufferTiming), feature.LightBufferTiming), $"LightBufferTiming = {value} reads back {(int)feature.LightBufferTiming}");

					feature.LightBufferUpsample = (LightBufferUpsample)value;
					Check(System.Enum.IsDefined(typeof(LightBufferUpsample), feature.LightBufferUpsample), $"LightBufferUpsample = {value} reads back {(int)feature.LightBufferUpsample}");

					feature.LightBufferLights = (LightBufferLights)value;
					Check(System.Enum.IsDefined(typeof(LightBufferLights), feature.LightBufferLights), $"LightBufferLights = {value} reads back {(int)feature.LightBufferLights}");

					feature.GpuBufferType = (GpuBufferType)value;
					Check(System.Enum.IsDefined(typeof(GpuBufferType), feature.GpuBufferType), $"GpuBufferType = {value} reads back {(int)feature.GpuBufferType}");
				}

				feature.FidelityFeatures = (FidelityFeatures)(-1);
				Check((feature.FidelityFeatures & ~FulumaRenderFeature.AllFidelityFeatures) == 0, $"FidelityFeatures = -1 reads back {(int)feature.FidelityFeatures}");

				Assert.IsEmpty(problems, $"{problems.Count} setter(s) keep a value Create() would have corrected:\n  " + string.Join("\n  ", problems));
			}
			finally
			{
				feature.Dispose();
				Object.DestroyImmediate(feature);
			}
		}

		// ---------- Missing shaders ----------

		/// <summary>
		/// A player build can lack one of the light shaders (stripped, or the field emptied by hand; the Editor refills
		/// empty fields, which <c>KeepEmptyShadersForTests</c> turns off here). Without the spot light shader the spot
		/// pass logs an error and stays uncreated, while the point pass must go on drawing: point lights render exactly
		/// as they do with both shaders, spot lights add nothing, and <c>ActiveGpuBufferType</c> reports the buffer type
		/// the point pass draws with instead of None. With neither shader nothing is drawn and the type is None.
		/// <para>Guards one missing shader taking the other light type down with it, and code that reads
		/// <c>ActiveGpuBufferType == None</c> as "this device can't draw fake lights" while point lights are on screen
		/// (finding 1 of the test review).</para>
		/// </summary>
		[Test]
		public void Feature_WithoutTheSpotLightShader_StillDrawsPointLights_AndReportsTheirBufferType()
		{
			GpuRequirement.IgnoreUnlessFakeLightsDraw();

			LightContribution pointsOnly;
			using (var reference = new RenderScene(size: Size))
			{
				reference.AddPointLight(new Vector3(1.5f, 1f, 5f));
				reference.AddDynamicPointLight(new Vector3(-1f, 0.5f, 6f), RenderScene.DefaultTestPointLight());
				pointsOnly = reference.RenderLightContribution();
			}

			Assert.Greater(PictureComparison.TotalGlow(pointsOnly), 1.0, "The point lights should glow.");

			var scene = new RenderScene(size: Size);
			var feature = scene.Feature;
			var previousSpotShader = feature.SpotLightShader;
			var previousPointShader = feature.PointLightShader;
			var expectedType = feature.ActiveGpuBufferType;
			Assert.AreNotEqual(GpuBufferStorage.None, expectedType);

			try
			{
				scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
				scene.AddPointLight(new Vector3(1.5f, 1f, 5f));
				scene.AddDynamicPointLight(new Vector3(-1f, 0.5f, 6f), RenderScene.DefaultTestPointLight());

				feature.KeepEmptyShadersForTests = true;
				LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("need a spot light shader"));
				feature.SpotLightShader = null;

				Assert.IsNull(feature.SpotLightShader, "The empty field stays empty.");
				Assert.IsFalse(feature.SpotLightRenderPass != null && feature.SpotLightRenderPass.IsCreated, "No usable spot pass.");
				Assert.IsTrue(feature.PointLightRenderPass.IsCreated, "The point pass is unaffected.");
				Assert.AreEqual(expectedType, feature.ActiveGpuBufferType, "The buffer type the point pass draws with.");
				Assert.AreEqual(GpuBufferTypes.Resolve(feature.GpuBufferType, GpuCapabilities.Current), feature.ActiveGpuBufferType);

				var glow = scene.RenderLightContribution();
				Assert.AreEqual(0, glow.BadPixelCount);
				var difference = PictureComparison.RelativeDifference(pointsOnly, glow);
				TestContext.WriteLine($"NO SPOT SHADER the point lights differ by {difference:P4} from a feature with both shaders");
				Assert.Less(difference, SamePictureTolerance, "Point lights draw as usual; the spot light adds nothing.");

				// Neither shader.
				LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("need a spot light shader"));
				LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("need a point light shader"));
				feature.PointLightShader = null;
				Assert.AreEqual(GpuBufferStorage.None, feature.ActiveGpuBufferType, "No light pass at all: None.");
				var nothing = scene.RenderLightContribution();
				Assert.AreEqual(0.0, PictureComparison.TotalGlow(nothing), "Without shaders nothing is drawn.");
				LogAssert.NoUnexpectedReceived();
			}
			finally
			{
				// The Editor's defaults again: empty fields are refilled by Create().
				feature.KeepEmptyShadersForTests = false;
				LogAssert.ignoreFailingMessages = true;
				feature.PointLightShader = previousPointShader;
				feature.SpotLightShader = previousSpotShader;
				feature.Create();
				LogAssert.ignoreFailingMessages = false;
				scene.Dispose();
				EditorUtility.ClearDirty(feature);
			}

			Assert.AreEqual(expectedType, feature.ActiveGpuBufferType, "Back to both passes.");
			Assert.IsTrue(feature.SpotLightRenderPass.IsCreated && feature.PointLightRenderPass.IsCreated);
		}

		// ---------- Cameras the feature skips ----------

		/// <summary>
		/// The feature draws for game, Scene view and reflection cameras, not for preview cameras (material and prefab
		/// previews, where the scene's lights mean nothing) nor for cameras that render depth only (their target has no
		/// color to add light to). While the scene's lights are in the store, a preview camera and a depth-only camera
		/// render: neither may run the light passes (the last-camera statistics stay untouched, the preview's picture
		/// stays black), while an ordinary camera next to them does.
		/// <para>Guards fake lights glowing in every material preview, and an exception or a wasted pass on shadow-like
		/// depth cameras.</para>
		/// </summary>
		[Test]
		public void Feature_SkipsPreviewAndDepthOnlyCameras()
		{
			GpuRequirement.IgnoreUnlessFakeLightsDraw();
			using var scene = new RenderScene(size: Size);
			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
			scene.AddPointLight(new Vector3(1.5f, 1f, 5f));

			var colorTarget = new RenderTexture(Size, Size, 24, RenderTextureFormat.ARGBHalf);
			var depthTarget = new RenderTexture(Size, Size, 24, RenderTextureFormat.Depth);
			var go = new GameObject("Fuluma Extra Test Camera") { hideFlags = HideFlags.HideAndDontSave };

			try
			{
				var camera = go.AddComponent<Camera>();
				camera.enabled = false;
				camera.clearFlags = CameraClearFlags.SolidColor;
				camera.backgroundColor = Color.black;
				camera.allowHDR = true;
				go.AddComponent<UniversalAdditionalCameraData>();

				const int untouched = -7;
				(int spot, int point) RenderAs(CameraType type, RenderTexture target)
				{
					camera.cameraType = type;
					camera.targetTexture = target;
					FulumaProfiling.LastVisibleSpotLights = untouched;
					FulumaProfiling.LastVisiblePointLights = untouched;
					LightGpuMirror.ForgetFrameGuardsForTests();
					camera.Render();
					return (FulumaProfiling.LastVisibleSpotLights, FulumaProfiling.LastVisiblePointLights);
				}

				double TotalOf(RenderTexture target)
				{
					var previous = RenderTexture.active;
					RenderTexture.active = target;
					var readback = new Texture2D(Size, Size, TextureFormat.RGBAHalf, false, linear: true);
					readback.ReadPixels(new Rect(0, 0, Size, Size), 0, 0);
					readback.Apply();
					RenderTexture.active = previous;

					var total = 0.0;
					foreach (var pixel in readback.GetPixels())
						total += pixel.r + pixel.g + pixel.b;

					Object.DestroyImmediate(readback);
					return total;
				}

				(int spot, int point) game = default, preview = default, depthOnly = default;
				double gameGlow = 0, previewGlow = 0;

				// While the lights are in the store.
				scene.RenderLightContribution(() =>
				{
					game = RenderAs(CameraType.Game, colorTarget);
					gameGlow = TotalOf(colorTarget);
					preview = RenderAs(CameraType.Preview, colorTarget);
					previewGlow = TotalOf(colorTarget);
					depthOnly = RenderAs(CameraType.Game, depthTarget);
				});

				Assert.AreEqual((1, 1), game, "An ordinary camera draws both lights (and the check sees it).");
				Assert.Greater(gameGlow, 1.0, "An ordinary camera's picture glows.");
				Assert.AreEqual((untouched, untouched), preview, "A preview camera doesn't run the light passes.");
				Assert.AreEqual(0.0, previewGlow, "A preview camera's picture has no glow.");
				Assert.AreEqual((untouched, untouched), depthOnly, "A depth-only camera doesn't run the light passes.");
				LogAssert.NoUnexpectedReceived();
			}
			finally
			{
				Object.DestroyImmediate(go);
				colorTarget.Release();
				depthTarget.Release();
				Object.DestroyImmediate(colorTarget);
				Object.DestroyImmediate(depthTarget);
				FulumaProfiling.ResetStatistics();
			}
		}

		// ---------- Inspector edits, switching off ----------

		/// <summary>
		/// A setting changed in the feature's Inspector goes through <c>OnValidate</c>, which rebuilds the passes; the
		/// replaced passes own meshes and materials that Unity refuses to destroy inside <c>OnValidate</c> (it logs an
		/// error), so their disposal waits for the next Editor update. Editing the light intensity the Inspector's way
		/// must log nothing, rebuild the passes, and draw with the new value at once.
		/// <para>Guards an error in the Console on every Inspector edit of the feature, and an edit that only shows
		/// after something else recreates the renderer.</para>
		/// </summary>
		[Test]
		public void Feature_InspectorEdit_RecreatesWithoutTheOnValidateDestroyError()
		{
			GpuRequirement.IgnoreUnlessFakeLightsDraw();
			using var scene = new RenderScene(size: Size);
			var feature = scene.Feature;
			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
			scene.AddPointLight(new Vector3(1.5f, 1f, 5f));

			var before = scene.RenderLightContribution();
			var spotPass = feature.SpotLightRenderPass;
			var pointPass = feature.PointLightRenderPass;
			var previousIntensity = feature.LightIntensity;

			void Edit(float intensity)
			{
				var serialized = new SerializedObject(feature);
				serialized.FindProperty("lightIntensity").floatValue = intensity;
				serialized.ApplyModifiedPropertiesWithoutUndo();
			}

			try
			{
				Edit(3f * previousIntensity);
				Assert.AreEqual(3f * previousIntensity, feature.LightIntensity);
				Assert.AreNotSame(spotPass, feature.SpotLightRenderPass, "The Inspector edit rebuilt the spot pass.");
				Assert.AreNotSame(pointPass, feature.PointLightRenderPass, "The Inspector edit rebuilt the point pass.");

				var after = scene.RenderLightContribution();
				var ratio = PictureComparison.TotalGlow(after) / PictureComparison.TotalGlow(before);
				Assert.AreEqual(3.0, ratio, 1e-3, "Three times the intensity, three times the glow, in the first render after the edit.");
				LogAssert.NoUnexpectedReceived();
			}
			finally
			{
				// Back, the same way, and nothing left to save in the renderer asset.
				Edit(previousIntensity);
				EditorUtility.ClearDirty(feature);

				// The replaced passes wait for the next Editor update, which a fast test run may not reach before the next
				// test: run it now, so no later test finds them still holding a mirror.
				RunDelayCalls();
			}
		}

		/// <summary>
		/// A feature switched off in the renderer (its checkbox, <c>SetActive(false)</c>) draws nothing and comes back
		/// unchanged; a fidelity mask set to the value it already has, or to one that differs only in bits that mean
		/// nothing, keeps the passes (no rebuild for nothing).
		/// <para>Guards lights still drawn by a disabled feature, and every write of an unchanged mask rebuilding the
		/// renderer's passes (scripts that set the mask every frame).</para>
		/// </summary>
		[Test]
		public void Feature_Deactivated_DrawsNothing_AndAnUnchangedFidelityMaskKeepsThePasses()
		{
			GpuRequirement.IgnoreUnlessFakeLightsDraw();
			using var scene = new RenderScene(size: Size);
			var feature = scene.Feature;
			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
			scene.AddPointLight(new Vector3(1.5f, 1f, 5f));

			var on = scene.RenderLightContribution();
			Assert.Greater(PictureComparison.TotalGlow(on), 1.0);

			try
			{
				feature.SetActive(false);
				var off = scene.RenderLightContribution();
				Assert.AreEqual(0.0, PictureComparison.TotalGlow(off), "A deactivated feature draws nothing.");
			}
			finally
			{
				feature.SetActive(true);
			}

			var again = scene.RenderLightContribution();
			Assert.Less(PictureComparison.RelativeDifference(on, again), SamePictureTolerance, "Active again: the same picture.");

			var spotPass = feature.SpotLightRenderPass;
			var pointPass = feature.PointLightRenderPass;
			var mask = feature.FidelityFeatures;

			feature.FidelityFeatures = mask;
			Assert.AreSame(spotPass, feature.SpotLightRenderPass, "The same mask keeps the passes.");

			feature.UseSceneDepth = feature.UseSceneDepth;
			feature.UseSpotLightLods = feature.UseSpotLightLods;
			feature.UsePointLightLods = feature.UsePointLightLods;
			Assert.AreSame(spotPass, feature.SpotLightRenderPass, "Each switch set to what it is keeps the passes.");
			Assert.AreSame(pointPass, feature.PointLightRenderPass);

			try
			{
				feature.FidelityFeatures = mask | (FidelityFeatures)(1 << 30);
				Assert.AreSame(spotPass, feature.SpotLightRenderPass, "A bit that means nothing keeps the passes.");
				Assert.Less(PictureComparison.RelativeDifference(on, scene.RenderLightContribution()), SamePictureTolerance);
			}
			finally
			{
				feature.FidelityFeatures = mask;
			}
		}

		/// <summary>
		/// The setters that rebuild the feature's passes.
		/// </summary>
		public enum RecreatingSetting
		{
			Create,
			SpotLightDescriptor,
			PointLightDescriptor,
			UseSpotLightLods,
			UsePointLightLods,
			UseSceneDepth,
			LightBufferScale,
			LightBufferUpsample,
			LightBufferLights,
			LargeLightScreenSize,
			OverrideStore,
			GpuBufferType
		}
	}
}

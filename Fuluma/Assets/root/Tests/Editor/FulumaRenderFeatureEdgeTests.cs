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
			var previousScale = feature.LightBufferScale;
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
						case RecreatingSetting.LightBufferScale: feature.LightBufferScale = apply ? 1f : 0.5f; break;
						case RecreatingSetting.OverrideStore: feature.OverrideStore = apply ? otherStore : previousStore; break;
						case RecreatingSetting.GpuBufferType: feature.GpuBufferType = apply ? otherBufferType : previousBufferType; break;
						default: throw new System.ArgumentOutOfRangeException(nameof(setting), setting, null);
					}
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
		/// The light buffer's upsample, lights and large-light size apply to the living passes: the passes stay, and the next
		/// frame draws what passes rebuilt with the new value draw. Lights and large-light size move lights between the
		/// buffer and full resolution, so their picture must also change (upsample changes nothing in this scene without
		/// depth edges).
		/// <para>Guards an in-place change the passes ignore or apply only partly (the full-resolution draws keeping the old
		/// depth source, culling keeping the old threshold), which a rebuild used to hide.</para>
		/// </summary>
		[Test]
		public void Feature_LightBufferSetters_KeepThePasses_AndDrawLikeARebuild([Values] InPlaceLightBufferSetting setting)
		{
			GpuRequirement.IgnoreUnlessFakeLightsDraw();
			var scene = new RenderScene(size: Size);
			var feature = scene.Feature;

			try
			{
				scene.UseLightBufferScale(0.5f);
				scene.UseLightBufferUpsample(LightBufferUpsample.DepthAware);
				scene.UseLightBufferLights(setting == InPlaceLightBufferSetting.LightBufferLights ? LightBufferLights.All : LightBufferLights.LargeOnly,
					largeScreenSize: 1f);
				AddLights(scene, withClipBoxes: true);

				scene.RenderLightContribution();
				var first = scene.RenderLightContribution();
				var spotPass = feature.SpotLightRenderPass;
				var pointPass = feature.PointLightRenderPass;
				var lightBufferPass = feature.LightBufferPass;

				switch (setting)
				{
					case InPlaceLightBufferSetting.LightBufferUpsample: feature.LightBufferUpsample = LightBufferUpsample.Bilinear; break;
					case InPlaceLightBufferSetting.LightBufferLights: feature.LightBufferLights = LightBufferLights.LargeOnly; break;
					case InPlaceLightBufferSetting.LargeLightScreenSize: feature.LargeLightScreenSize = LightBufferScaling.MinLargeLightScreenSize; break;
					default: throw new System.ArgumentOutOfRangeException(nameof(setting), setting, null);
				}

				Assert.IsFalse(feature.RecreatePending, $"{setting} applies in place.");
				scene.RenderLightContribution();
				var inPlace = scene.RenderLightContribution();
				Assert.AreSame(spotPass, feature.SpotLightRenderPass, $"{setting} keeps the spot pass.");
				Assert.AreSame(pointPass, feature.PointLightRenderPass, $"{setting} keeps the point pass.");
				Assert.AreSame(lightBufferPass, feature.LightBufferPass, $"{setting} keeps the light buffer pass.");

				feature.Create();
				scene.RenderLightContribution();
				var rebuilt = scene.RenderLightContribution();

				var difference = PictureComparison.RelativeDifference(rebuilt, inPlace);
				var moved = PictureComparison.RelativeDifference(first, inPlace);
				TestContext.WriteLine($"IN PLACE {setting}: differs from a rebuild by {difference:P4}; the new value moved the picture {moved:P2}");
				Assert.AreEqual(0, inPlace.BadPixelCount, $"After {setting}: NaN, infinite or negative pixels.");
				Assert.Less(difference, SamePictureTolerance, $"{setting} in place draws what a rebuild draws.");
				if (setting != InPlaceLightBufferSetting.LightBufferUpsample)
					Assert.Greater(moved, SamePictureTolerance, $"{setting}'s new value moves lights between the buffer and full resolution.");
			}
			finally
			{
				scene.Dispose();
			}
		}

		/// <summary>
		/// A rebuild takes the replaced passes' proxy meshes when they were built from the same source: the built-in LODs
		/// again, or the same descriptor asset (by its id) with the same contents, at the same LOD count. Anything else
		/// builds a new mesh: built-in to an asset, one asset to another, an edited asset, back to built-in. The LOD flag
		/// builds nothing (the mesh holds every LOD; the flag picks how many are drawn).
		/// A handed-over mesh outlives the pass that built it.
		/// <para>Guards every rebuild paying for the spot proxy fit (most of a rebuild's time), and a reused mesh that no
		/// longer matches its descriptor.</para>
		/// </summary>
		[Test]
		public void Feature_Rebuild_ReusesTheProxyMeshes_OnlyWhileTheirSourceIsUnchanged()
		{
			GpuRequirement.IgnoreUnlessFakeLightsDraw();
			var first = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			var second = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			var scene = new RenderScene(size: Size);
			var feature = scene.Feature;
			var previousDescriptor = feature.SpotLightDescriptor;
			var previousLods = feature.UseSpotLightLods;

			try
			{
				feature.SpotLightDescriptor = null;
				AddLights(scene, withClipBoxes: false);
				scene.RenderLightContribution();

				Mesh Spot() => feature.SpotLightRenderPass.ProxyMesh;
				Mesh Point() => feature.PointLightRenderPass.ProxyMesh;

				var builtIn = Spot();
				var point = Point();
				var oldPass = feature.SpotLightRenderPass;
				feature.Create();
				Assert.AreNotSame(oldPass, feature.SpotLightRenderPass, "Create builds new passes.");
				Assert.AreSame(builtIn, Spot(), "Built-in LODs again: the same spot mesh.");
				Assert.AreSame(point, Point(), "The point pass's source didn't change: the same point mesh.");
				Assert.IsNull(oldPass.ProxyMesh, "The replaced pass handed its mesh over.");

				var picture = scene.RenderLightContribution();
				Assert.IsTrue(builtIn != null, "The handed-over mesh outlives the pass that built it.");
				Assert.Greater(PictureComparison.TotalGlow(picture), 1.0, "The new passes draw with the handed-over meshes.");

				feature.SpotLightDescriptor = first;
				var fromFirst = Spot();
				Assert.AreNotSame(builtIn, fromFirst, "Built-in to an asset: a new mesh.");
				Assert.AreSame(point, Point(), "Only the spot source changed.");
				Assert.IsTrue(builtIn == null, "The replaced built-in mesh is destroyed with its pass.");

				feature.Create();
				Assert.AreSame(fromFirst, Spot(), "The same asset, unchanged: the same mesh.");

				first.SetLods(new[] { new SpotLightProxyDescriptor(0.1f, 12, 6), new SpotLightProxyDescriptor(0f, 6) });
				feature.Create();
				var edited = Spot();
				Assert.AreNotSame(fromFirst, edited, "The same asset, edited: a new mesh.");
				Assert.AreEqual(2, edited.subMeshCount, "The edited asset's LODs.");

				feature.SpotLightDescriptor = second;
				var fromSecond = Spot();
				Assert.AreNotSame(edited, fromSecond, "Another asset: a new mesh.");

				var secondPass = feature.SpotLightRenderPass;
				feature.UseSpotLightLods = previousLods == false;
				Assert.AreSame(secondPass, feature.SpotLightRenderPass, "The LOD flag applies in place.");
				Assert.AreSame(fromSecond, Spot(), "The mesh holds every LOD either way: the same mesh.");
				Assert.AreEqual(feature.UseSpotLightLods ? fromSecond.subMeshCount : 1, feature.SpotLightRenderPass.LodCount,
					"The LOD flag picks how many of the mesh's LODs are drawn.");
				feature.UseSpotLightLods = previousLods;

				feature.SpotLightDescriptor = null;
				Assert.AreNotSame(fromSecond, Spot(), "Back to the built-in LODs: a new mesh.");
				scene.RenderLightContribution();
			}
			finally
			{
				feature.SpotLightDescriptor = previousDescriptor;
				feature.UseSpotLightLods = previousLods;
				scene.Dispose();
				Object.DestroyImmediate(first);
				Object.DestroyImmediate(second);
			}
		}

		/// <summary>
		/// Scene Depth, the LOD flags and the shaders apply to the living passes: a LOD flag picks how many of the proxy
		/// mesh's LODs culling sorts lights into (all, or LOD0); Scene Depth switches the materials' depth keywords and
		/// depth test, the full-resolution depth source and the light buffer's upsample and early pass; a shader swaps into
		/// the existing materials (here to a shader without any of Fuluma's keywords and properties and back, without a
		/// frame in between). The passes stay, and the next frame draws what passes rebuilt with the new value draw; Scene
		/// Depth off must also change the picture (an occluder hides part of the glow), a shader swapped back must not.
		/// <para>Guards an in-place change missing a part a rebuild would set (a keyword of the old shader, a copy still on
		/// the old shader, a depth source or early pass left over), with and without a light buffer.</para>
		/// </summary>
		[Test]
		public void Feature_SceneDepthAndShaderSetters_KeepThePasses_AndDrawLikeARebuild([Values] InPlaceSetting setting,
			[Values(1f, 0.5f)] float lightBufferScale)
		{
			GpuRequirement.IgnoreUnlessFakeLightsDraw();
			var scene = new RenderScene(size: Size);
			var feature = scene.Feature;
			var previousSceneDepth = feature.UseSceneDepth;
			var previousSpotLods = feature.UseSpotLightLods;
			var previousPointLods = feature.UsePointLightLods;
			var otherShader = Shader.Find("Hidden/InternalErrorShader");

			try
			{
				feature.UseSceneDepth = true;
				scene.UseLightBufferScale(lightBufferScale);
				AddLights(scene, withClipBoxes: true);
				scene.AddOccluder(new Vector3(0f, 0f, 5.5f), new Vector3(2.5f, 6f, 0.2f));

				scene.RenderLightContribution();
				var first = scene.RenderLightContribution();
				var spotPass = feature.SpotLightRenderPass;
				var pointPass = feature.PointLightRenderPass;
				var lightBufferPass = feature.LightBufferPass;

				// The stand-in shader has none of Fuluma's keywords: the passes log that, as a rebuild with it would.
				var ignoreFailingMessages = LogAssert.ignoreFailingMessages;
				switch (setting)
				{
					case InPlaceSetting.UseSceneDepth:
						feature.UseSceneDepth = false;
						break;
					case InPlaceSetting.UseSpotLightLods:
						feature.UseSpotLightLods = previousSpotLods == false;
						Assert.AreEqual(feature.UseSpotLightLods ? spotPass.ProxyMesh.subMeshCount : 1, spotPass.LodCount);
						break;
					case InPlaceSetting.UsePointLightLods:
						feature.UsePointLightLods = previousPointLods == false;
						Assert.AreEqual(feature.UsePointLightLods ? pointPass.ProxyMesh.subMeshCount : 1, pointPass.LodCount);
						break;
					case InPlaceSetting.SpotLightShader:
						var spotShader = feature.SpotLightShader;
						LogAssert.ignoreFailingMessages = true;
						feature.SpotLightShader = otherShader;
						LogAssert.ignoreFailingMessages = ignoreFailingMessages;
						feature.SpotLightShader = spotShader;
						break;
					case InPlaceSetting.PointLightShader:
						var pointShader = feature.PointLightShader;
						LogAssert.ignoreFailingMessages = true;
						feature.PointLightShader = otherShader;
						LogAssert.ignoreFailingMessages = ignoreFailingMessages;
						feature.PointLightShader = pointShader;
						break;
					case InPlaceSetting.LightBufferShader:
						var bufferShader = feature.LightBufferShader;
						LogAssert.ignoreFailingMessages = true;
						feature.LightBufferShader = otherShader;
						LogAssert.ignoreFailingMessages = ignoreFailingMessages;
						feature.LightBufferShader = bufferShader;
						break;
					default: throw new System.ArgumentOutOfRangeException(nameof(setting), setting, null);
				}

				Assert.IsFalse(feature.RecreatePending, $"{setting} applies in place.");
				scene.RenderLightContribution();
				var inPlace = scene.RenderLightContribution();
				Assert.AreSame(spotPass, feature.SpotLightRenderPass, $"{setting} keeps the spot pass.");
				Assert.AreSame(pointPass, feature.PointLightRenderPass, $"{setting} keeps the point pass.");
				Assert.AreSame(lightBufferPass, feature.LightBufferPass, $"{setting} keeps the light buffer pass.");

				feature.Create();
				scene.RenderLightContribution();
				var rebuilt = scene.RenderLightContribution();

				var difference = PictureComparison.RelativeDifference(rebuilt, inPlace);
				var moved = PictureComparison.RelativeDifference(first, inPlace);
				TestContext.WriteLine($"IN PLACE {setting} at scale {lightBufferScale}: differs from a rebuild by {difference:P4}; " +
				                      $"moved the picture {moved:P2}");
				Assert.AreEqual(0, inPlace.BadPixelCount, $"After {setting}: NaN, infinite or negative pixels.");
				Assert.Less(difference, SamePictureTolerance, $"{setting} in place draws what a rebuild draws.");
				if (setting == InPlaceSetting.UseSceneDepth)
				{
					Assert.Greater(moved, SamePictureTolerance, "Without scene depth the occluder no longer hides glow.");

					// (The shader cases toggle ignoreFailingMessages, which logs a line of its own.)
					LogAssert.NoUnexpectedReceived();
				}
				else if (setting is not (InPlaceSetting.UseSpotLightLods or InPlaceSetting.UsePointLightLods))
				{
					Assert.Less(moved, SamePictureTolerance, $"{setting} swapped back draws the first picture.");
				}
			}
			finally
			{
				feature.UseSceneDepth = previousSceneDepth;
				feature.UseSpotLightLods = previousSpotLods;
				feature.UsePointLightLods = previousPointLods;
				scene.Dispose();
			}
		}

		/// <summary>
		/// <see cref="FulumaRenderFeature.ReleaseUnusedProxyLods"/> frees the cached LODs of a descriptor no pass uses any
		/// more and keeps the ones the passes draw with (held by the pass, carried over to the pass replacing it).
		/// <para>Guards the passes not holding their LODs (a release would free what they draw with) or never letting go of
		/// them (nothing could ever be freed).</para>
		/// </summary>
		[Test]
		public void Feature_ReleaseUnusedProxyLods_FreesOnlyLodsNoPassUses()
		{
			GpuRequirement.IgnoreUnlessFakeLightsDraw();
			var first = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			var second = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			first.SetLods(new[] { new SpotLightProxyDescriptor(0.2f, 13, 9, 5), new SpotLightProxyDescriptor(0f, 7, 5) });
			second.SetLods(new[] { new SpotLightProxyDescriptor(0.3f, 11, 7), new SpotLightProxyDescriptor(0f, 5) });
			var scene = new RenderScene(size: Size);
			var feature = scene.Feature;
			var previousDescriptor = feature.SpotLightDescriptor;

			try
			{
				AddLights(scene, withClipBoxes: false);
				feature.SpotLightDescriptor = first;
				scene.RenderLightContribution();
				Assert.Greater(SpotLightProxyLodCache.HoldsOf(new[] { 13, 9, 5 }), 0, "The pass holds the LODs it draws with.");

				feature.Create();
				feature.ReleaseUnusedProxyLods();
				Assert.Greater(SpotLightProxyLodCache.HoldsOf(new[] { 13, 9, 5 }), 0, "A rebuild carries the hold over.");

				feature.SpotLightDescriptor = second;
				scene.RenderLightContribution();
				feature.ReleaseUnusedProxyLods();
				Assert.AreEqual(-1, SpotLightProxyLodCache.HoldsOf(new[] { 13, 9, 5 }), "The first descriptor's LODs are freed.");
				Assert.AreEqual(-1, SpotLightProxyLodCache.HoldsOf(new[] { 7, 5 }));
				Assert.Greater(SpotLightProxyLodCache.HoldsOf(new[] { 11, 7 }), 0, "The second descriptor's LODs stay.");
				Assert.Greater(PictureComparison.TotalGlow(scene.RenderLightContribution()), 1.0, "The lights still draw.");
			}
			finally
			{
				feature.SpotLightDescriptor = previousDescriptor;
				scene.Dispose();
				Object.DestroyImmediate(first);
				Object.DestroyImmediate(second);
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
			var previousDescriptor = feature.SpotLightDescriptor;
			var descriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();

			try
			{
				AddLights(scene, withClipBoxes: false);
				scene.RenderLightContribution();
				var spotPass = feature.SpotLightRenderPass;

				feature.SpotLightDescriptor = descriptor;
				Assert.IsTrue(feature.RecreatePending);
				Assert.AreNotEqual(GpuBufferStorage.None, feature.ActiveGpuBufferType);
				Assert.IsFalse(feature.RecreatePending, "Reading the buffer type rebuilt the passes.");
				Assert.IsFalse(spotPass.IsCreated, "The old spot pass is disposed.");
				Assert.IsTrue(feature.SpotLightRenderPass.IsCreated);
			}
			finally
			{
				feature.SpotLightDescriptor = previousDescriptor;
				scene.Dispose();
				Object.DestroyImmediate(descriptor);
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
		/// A setting changed in the feature's Inspector goes through <c>OnValidate</c>. Light Intensity doesn't shape the
		/// passes: the edit is applied to them as the setter does, without rebuilding them, and draws at once.
		/// <para>Guards every Inspector edit rebuilding the passes (about 2-3 ms, and as much again on the next frame, every
		/// frame while a field is dragged), and an edit that only shows after something else recreates the renderer.</para>
		/// </summary>
		[Test]
		public void Feature_InspectorEdit_OfTheIntensity_KeepsThePasses_AndDrawsAtOnce()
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

			try
			{
				EditInspector(feature, "lightIntensity", p => p.floatValue = 3f * previousIntensity);
				Assert.AreEqual(3f * previousIntensity, feature.LightIntensity);
				Assert.AreSame(spotPass, feature.SpotLightRenderPass, "The spot pass is kept.");
				Assert.AreSame(pointPass, feature.PointLightRenderPass, "The point pass is kept.");

				var after = scene.RenderLightContribution();
				var ratio = PictureComparison.TotalGlow(after) / PictureComparison.TotalGlow(before);
				Assert.AreEqual(3.0, ratio, 1e-3, "Three times the intensity, three times the glow, in the first render after the edit.");
				LogAssert.NoUnexpectedReceived();
			}
			finally
			{
				EditInspector(feature, "lightIntensity", p => p.floatValue = previousIntensity);
				EditorUtility.ClearDirty(feature);
			}
		}

		/// <summary>
		/// An Inspector edit of a setting that shapes the passes rebuilds them in <c>OnValidate</c>; the replaced passes own
		/// meshes and materials that Unity refuses to destroy inside <c>OnValidate</c> (it logs an error), so their disposal
		/// waits for the next Editor update. A GPU buffer type change (Auto to Prefer Structured: the same picture with either
		/// type) must rebuild, log nothing and draw as before.
		/// <para>Guards an error in the Console on every rebuilding Inspector edit.</para>
		/// </summary>
		[Test]
		public void Feature_InspectorEdit_ThatRebuilds_RecreatesWithoutTheOnValidateDestroyError()
		{
			GpuRequirement.IgnoreUnlessFakeLightsDraw();
			using var scene = new RenderScene(size: Size);
			var feature = scene.Feature;
			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
			scene.AddPointLight(new Vector3(1.5f, 1f, 5f));

			var before = scene.RenderLightContribution();
			var spotPass = feature.SpotLightRenderPass;
			var pointPass = feature.PointLightRenderPass;
			var previousType = feature.GpuBufferType;
			var otherType = previousType == GpuBufferType.PreferStructured ? GpuBufferType.Auto : GpuBufferType.PreferStructured;

			try
			{
				EditInspector(feature, "gpuBufferType", p => p.intValue = (int)otherType);
				Assert.AreNotSame(spotPass, feature.SpotLightRenderPass, "The Inspector edit rebuilt the spot pass.");
				Assert.AreNotSame(pointPass, feature.PointLightRenderPass, "The Inspector edit rebuilt the point pass.");

				var after = scene.RenderLightContribution();
				Assert.AreEqual(PictureComparison.TotalGlow(before), PictureComparison.TotalGlow(after), 1e-3 * PictureComparison.TotalGlow(before),
					"The rebuilt passes draw the same picture.");
				LogAssert.NoUnexpectedReceived();
			}
			finally
			{
				// Back, the same way, and nothing left to save in the renderer asset.
				EditInspector(feature, "gpuBufferType", p => p.intValue = (int)previousType);
				EditorUtility.ClearDirty(feature);

				// The replaced passes wait for the next Editor update, which a fast test run may not reach before the next
				// test: run it now, so no later test finds them still holding a mirror.
				RunDelayCalls();
			}
		}

		/// <summary>
		/// Every setting of the feature's Inspector, edited the Inspector's way (a <see cref="SerializedObject"/>, which
		/// runs <c>OnValidate</c>): the settings whose setters apply to living passes keep the passes, the ones whose
		/// setters recreate them rebuild them. Buffer sizes and the dynamic buffer count only size the store's GPU copy
		/// when it is created, which a rebuild would reuse anyway: they keep the passes too.
		/// <para>Guards an Inspector edit rebuilding the passes for nothing, and a setting that needs new passes being
		/// applied in place (drawn with the old passes' meshes, shaders or targets).</para>
		/// </summary>
		[TestCase("lightIntensity", false)]
		[TestCase("cullingBackend", false)]
		[TestCase("cameraLayers", false)]
		[TestCase("scatteringPhase", false)]
		[TestCase("scatteringAnisotropy", false)]
		[TestCase("distanceFalloff", false)]
		[TestCase("lampGlare", false)]
		[TestCase("nearPlaneFadeDistance", false)]
		[TestCase("dynamicBufferCount", false)]
		[TestCase("maxSpotLights", false)]
		[TestCase("spotLightBufferSize", false)]
		[TestCase("maxPointLights", false)]
		[TestCase("pointLightBufferSize", false)]
		[TestCase("lookupTableRows", false)]
		[TestCase("lookupTableBaking", false)]
		[TestCase("lookupTableAccuracy", false)]
		[TestCase("lookupTableReleaseDelay", false)]
		[TestCase("lookupTableStrategy", false)]
		[TestCase("clipBoxPieceLimit", false)]
		[TestCase("clipBoxBufferSize", false)]
		[TestCase("lightBufferTiming", false)]
		[TestCase("event", false)]
		[TestCase("fidelityFeatures", false, (int)FidelityFeatures.ClipBoxes)]
		[TestCase("fidelityFeatures", false, (int)FidelityFeatures.NearPlaneFade)]
		[TestCase("fidelityFeatures", false, (int)FidelityFeatures.WideConePrecision)]
		[TestCase("fidelityFeatures", false, (int)FidelityFeatures.PointLightProfiles)]
		[TestCase("fidelityFeatures", false, (int)FidelityFeatures.SceneDepth)]
		[TestCase("fidelityFeatures", false, (int)FidelityFeatures.SpotLightLods)]
		[TestCase("fidelityFeatures", false, (int)FidelityFeatures.PointLightLods)]
		[TestCase("gpuBufferType", true)]
		[TestCase("largeLightScreenSize", false)]
		[TestCase("lightBufferLights", false)]
		[TestCase("lightBufferUpsample", false)]
		[TestCase("lightBufferScale", true)]
		[TestCase("lightBufferScale", false)]
		public void Feature_InspectorEdit_RebuildsOnlyForSettingsThatShapeThePasses(string field, bool rebuilds, int fidelityBit = 0)
		{
			GpuRequirement.IgnoreUnlessFakeLightsDraw();
			using var scene = new RenderScene(size: Size);
			var feature = scene.Feature;
			scene.AddLight(new Vector3(-3f, 0f, 6f), Quaternion.LookRotation(Vector3.right));
			scene.AddPointLight(new Vector3(1.5f, 1f, 5f));

			// A downsampled buffer for a scale change below full resolution and for the buffer's own settings (the scene
			// starts at full resolution).
			if ((field == "lightBufferScale" && rebuilds == false) || field is "lightBufferLights" or "lightBufferUpsample" or "largeLightScreenSize")
				scene.UseLightBufferScale(0.5f);

			scene.RenderLightContribution();

			var spotPass = feature.SpotLightRenderPass;
			var pointPass = feature.PointLightRenderPass;
			var original = new SerializedObject(feature).FindProperty(field).Copy();
			var originalValue = ReadValue(original);
			try
			{
				EditInspector(feature, field, p => ChangeValue(p, fidelityBit));
				var kept = ReferenceEquals(spotPass, feature.SpotLightRenderPass) && ReferenceEquals(pointPass, feature.PointLightRenderPass);
				Assert.AreEqual(rebuilds == false, kept, rebuilds ? $"Editing {field} rebuilds the passes." : $"Editing {field} keeps the passes.");
				scene.RenderLightContribution();
				LogAssert.NoUnexpectedReceived();
			}
			finally
			{
				EditInspector(feature, field, p => WriteValue(p, originalValue));
				EditorUtility.ClearDirty(feature);
				RunDelayCalls();
			}
		}

		/// <summary>
		/// Edits one serialized field of <paramref name="feature"/> the Inspector's way (runs its <c>OnValidate</c>).
		/// </summary>
		private static void EditInspector(FulumaRenderFeature feature, string field, System.Action<SerializedProperty> edit)
		{
			var serialized = new SerializedObject(feature);
			var property = serialized.FindProperty(field);
			Assert.IsNotNull(property, field);
			edit(property);
			serialized.ApplyModifiedPropertiesWithoutUndo();
		}

		/// <summary>
		/// Another valid value for the field (an enum's next value, a number inside its range, a flipped bit).
		/// </summary>
		private static void ChangeValue(SerializedProperty property, int fidelityBit)
		{
			switch (property.name)
			{
				case "fidelityFeatures":
					property.intValue ^= fidelityBit;
					return;
				case "cameraLayers":
					property.intValue ^= 1 << 30;
					return;
				case "event":
					property.intValue = property.intValue == (int)RenderPassEvent.AfterRenderingTransparents
						? (int)RenderPassEvent.AfterRenderingSkybox
						: (int)RenderPassEvent.AfterRenderingTransparents;
					return;
				case "lightBufferScale":
					// From full resolution to downsampled (a rebuild), or between two downsampled scales (in place).
					property.floatValue = property.floatValue >= 1f ? 0.5f : property.floatValue * 0.8f;
					return;
				case "dynamicBufferCount":
					property.intValue = property.intValue == 1 ? 2 : property.intValue - 1;
					return;
				case "clipBoxPieceLimit":
					property.intValue = property.intValue == FulumaSpotLightRenderPass.MaxClipBoxPieces ? property.intValue - 1 : property.intValue + 1;
					return;
				case "lookupTableRows":
					property.intValue = property.intValue == 64 ? 128 : 64;
					return;
			}

			switch (property.propertyType)
			{
				case SerializedPropertyType.Enum:
					property.enumValueIndex = (property.enumValueIndex + 1) % property.enumNames.Length;
					return;
				case SerializedPropertyType.Float:
					property.floatValue = property.floatValue * 0.5f + 0.05f;
					return;
				case SerializedPropertyType.Integer:
					property.intValue = property.intValue > 1 ? property.intValue - 1 : property.intValue + 1;
					return;
				default:
					Assert.Fail($"No change defined for {property.name} ({property.propertyType}).");
					return;
			}
		}

		private static object ReadValue(SerializedProperty property)
		{
			// Boxed apart: a conditional expression would make every value a float.
			if (property.propertyType == SerializedPropertyType.Float)
				return property.floatValue;

			return property.intValue;
		}

		private static void WriteValue(SerializedProperty property, object value)
		{
			if (value is float f)
				property.floatValue = f;
			else
				property.intValue = (int)value;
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
			LightBufferScale,
			OverrideStore,
			GpuBufferType
		}

		public enum InPlaceSetting
		{
			UseSceneDepth,
			UseSpotLightLods,
			UsePointLightLods,
			SpotLightShader,
			PointLightShader,
			LightBufferShader
		}

		public enum InPlaceLightBufferSetting
		{
			LightBufferUpsample,
			LightBufferLights,
			LargeLightScreenSize
		}
	}
}

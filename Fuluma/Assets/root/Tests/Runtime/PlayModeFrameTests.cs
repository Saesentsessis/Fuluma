using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Components;
using Saesentsessis.Fuluma.Rendering.URP;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.TestTools;

namespace Saesentsessis.Fuluma.Tests
{
	/// <summary>
	/// What only real frames show: the work the package does once per <see cref="Time.frameCount"/> (writing the dynamic
	/// lights' transforms, polling linked lights) when several cameras render inside one frame, and from one frame to
	/// the next. Play mode, through the project's render pipeline and the store its renderer feature draws, with the
	/// public API only (plus the mirrors' internal diagnostics in failure messages); cameras render on request into small
	/// textures. Needs a graphics device.
	/// </summary>
	public class PlayModeFrameTests
	{
		private const int Size = 64;

		/// <summary>
		/// A side or channel counts as dark below this fraction of the lit one. The lights sit 2 units to one side of the
		/// view axis with a range of 1.8, so nothing of them reaches the other half of the picture, and pure colors have
		/// channels at exactly 0; the margin is for the light buffer's upsample at the middle column.
		/// </summary>
		private const double DarkFraction = 1e-3;

		/// <summary>
		/// How far two lights mirrored about the view axis may glow apart. Identical on GPUs (seven digits, D3D12), but
		/// Mesa's llvmpipe on CI's GPU-less runners drew the two halves 0.2% apart (Unity 6000.6); a light drawn at the
		/// origin or at the other light's place would be far more off.
		/// </summary>
		private const double MirrorFraction = 1e-2;

		private static PointLightData PointLight(Color32 color)
		{
			var data = PointLightData.Default;
			data.Color = color;
			data.Intensity = 1f;
			data.Range = 1.8f;
			return data;
		}

		private static void AssertDark(double value, double lit, string what, in Picture picture)
		{
			if (value > DarkFraction * lit)
				Assert.Fail($"{what}: {value:G4} against {lit:G4} lit. Picture: {picture}");
		}

		private static void AssertLit(double value, string what, in Picture picture)
		{
			if ((value > 1.0) == false)
				Assert.Fail($"{what}: {value:G4}. Picture: {picture}");
		}

		private static void AssertSame(double expected, double actual, string what, double fraction = DarkFraction)
		{
			if (math.abs(actual - expected) > fraction * math.max(expected, 1.0))
				Assert.Fail($"{what}: {actual:G6}, expected {expected:G6}.");
		}

		private readonly List<Object> _created = new();
		private readonly List<LightHandle> _lights = new();
		private LightStore _store;
		private FulumaRenderFeature _feature;
		private Camera _firstCamera;
		private Camera _secondCamera;
		private Texture2D _readback;
		private FidelityFeatures _fidelityBefore;
		private bool _fidelityReplaced;

		[UnitySetUp]
		public IEnumerator SetUp()
		{
			if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
				Assert.Ignore("Needs a graphics device.");

			if (GraphicsSettings.currentRenderPipeline is not UniversalRenderPipelineAsset)
				Assert.Ignore("Needs the Universal Render Pipeline.");

			_store = null;
			_feature = null;
			foreach (var feature in Resources.FindObjectsOfTypeAll<FulumaRenderFeature>())
			{
				if (feature.isActive)
				{
					_feature = feature;
					_store = feature.Store;
				}
			}

			if (_store == null)
				Assert.Ignore("The project's renderer has no active FulumaRenderFeature.");

			_firstCamera = CreateCamera("Fuluma Play Mode Camera A");
			_secondCamera = CreateCamera("Fuluma Play Mode Camera B");
			_readback = new Texture2D(Size, Size, TextureFormat.RGBAHalf, false, true);
			_created.Add(_readback);

			// A frame of its own for every test.
			yield return null;
		}

		[UnityTearDown]
		public IEnumerator TearDown()
		{
			foreach (var light in _lights)
				_store.Remove(light);

			_lights.Clear();
			if (_fidelityReplaced)
			{
				_feature.FidelityFeatures = _fidelityBefore;
				_fidelityReplaced = false;
			}

			foreach (var obj in _created)
			{
				if (obj is RenderTexture texture)
					texture.Release();

				if (obj != null)
					Object.Destroy(obj);
			}

			_created.Clear();
			yield return null;
		}

		/// <summary>
		/// The Transforms of dynamic lights are read and written to the GPU once per frame, by the frame's first render:
		/// every camera of that frame draws the same snapshot. A light that follows a Transform is rendered by one
		/// camera, the Transform is moved to the other side of the view, and a second camera renders in the same frame:
		/// it must still show the light where the first camera saw it. In the next frame the light is on the other side.
		/// <para>Guards cameras of one frame disagreeing about where a moving light is (a mirror, a split screen), and
		/// the transform ring being written once per camera: it holds three frames of data, so a second write in a frame
		/// overwrites data the GPU may still be reading (the Editor tests can't see this: they render many times per
		/// frame count and reset the frame guard each time).</para>
		/// </summary>
		[UnityTest]
		public IEnumerator DynamicTransforms_AreWrittenOncePerFrame_EveryCameraOfTheFrameSeesTheSamePlace()
		{
			var follower = CreateTransform("Follower", new Vector3(-2f, 0f, 6f));
			_lights.Add(_store.AddPointLight(follower, PointLight(new Color32(255, 255, 255, 255))));
			yield return null;

			var frame = Time.frameCount;
			var first = Render(_firstCamera);
			Assert.AreEqual(0, first.BadPixels);
			AssertLit(first.Left, "The light starts on the left", first);
			AssertDark(first.Right, first.Left, "Nothing on the right yet", first);

			follower.position = new Vector3(2f, 0f, 6f);
			var sameFrame = Render(_secondCamera);
			Assert.AreEqual(frame, Time.frameCount, "Both renders belong to one frame.");
			AssertSame(first.Left, sameFrame.Left, "The second camera of the frame draws the light where the first did (left half)");
			AssertDark(sameFrame.Right, sameFrame.Left, "The move doesn't show within the frame", sameFrame);

			yield return null;
			Assert.AreNotEqual(frame, Time.frameCount);
			var nextFrame = Render(_firstCamera);
			Debug.Log($"DYNAMIC ONCE PER FRAME first: {first}; same frame after the move: {sameFrame}; next frame: {nextFrame}");
			AssertLit(nextFrame.Right, "In the next frame the light is on the right", nextFrame);
			AssertDark(nextFrame.Left, nextFrame.Right, "And no longer on the left", nextFrame);
		}

		/// <summary>
		/// A dynamic light added after the frame's first render (from a script's late update, a coroutine). With structured
		/// buffers it has no transform on the GPU for that frame, since the frame's snapshot is already written: later
		/// cameras of that frame must draw exactly what the first one drew (not the new light at a stale or zero
		/// transform), and the light appears in the next frame. With constant buffers (OpenGL ES, WebGL, GPU-less CI
		/// runners) every camera gathers its records from the store's CPU copy, where the light got its Transform's place
		/// when it was added: later cameras of that frame already draw it, at that place. Another dynamic light is there
		/// from the start, so the frame's snapshot exists.
		/// <para>Guards a new light flashing at the world origin or at another light's place for one frame, and a light
		/// that never appears because the frame guard stays set.</para>
		/// </summary>
		[UnityTest]
		public IEnumerator DynamicLight_AddedAfterTheFramesFirstRender_AppearsFromTheNextFrame()
		{
			var resident = CreateTransform("Resident", new Vector3(-2f, 0f, 6f));
			_lights.Add(_store.AddPointLight(resident, PointLight(new Color32(255, 255, 255, 255))));
			yield return null;

			var frame = Time.frameCount;
			var first = Render(_firstCamera);
			AssertLit(first.Left, "The resident light on the left", first);
			AssertDark(first.Right, first.Left, "Nothing on the right", first);

			var newcomer = CreateTransform("Newcomer", new Vector3(2f, 0f, 6f));
			_lights.Add(_store.AddPointLight(newcomer, PointLight(new Color32(255, 255, 255, 255))));
			var sameFrame = Render(_secondCamera);
			Assert.AreEqual(frame, Time.frameCount, "Both renders belong to one frame.");
			Assert.AreEqual(0, sameFrame.BadPixels);
			Debug.Log($"ADDED MID-FRAME first: {first}; same frame after the add: {sameFrame}");
			AssertSame(first.Left, sameFrame.Left, "The resident light is unchanged in the same frame");
			if (_feature.ActiveGpuBufferType == GpuBufferStorage.Constant)
			{
				// Drawn already, at its own place: the resident light mirrored about the view axis.
				AssertLit(sameFrame.Right, "Constant buffers: the new light draws in the frame it was added in", sameFrame);
				AssertSame(sameFrame.Left, sameFrame.Right, "Constant buffers: the new light draws at its own place", MirrorFraction);
			}
			else
			{
				AssertDark(sameFrame.Right, sameFrame.Left, "Structured buffers: the new light isn't drawn in the frame it was added in", sameFrame);
			}

			yield return null;
			var nextFrame = Render(_firstCamera);
			Debug.Log($"ADDED MID-FRAME first: {first}; same frame after the add: {sameFrame}; next frame: {nextFrame}");
			AssertLit(nextFrame.Right, "The new light appears in the next frame", nextFrame);
			AssertSame(first.Left, nextFrame.Left, "The resident light is still where it was");
			// The same light mirrored about the view axis: the same glow (on GPUs identical to seven digits; see MirrorFraction).
			AssertSame(nextFrame.Left, nextFrame.Right, "Both lights glow alike", MirrorFraction);
		}

		/// <summary>
		/// A linked fake light copies its Unity Light. With Every Frame it is polled once per frame, right before the
		/// frame's first upload; with Editor Only it is not polled in play mode at all and changes only on
		/// <c>Refresh()</c>. Both lights start red and their Unity Lights turn green: a frame later the Every Frame
		/// light glows green and the Editor Only one is still red, until its <c>Refresh()</c>. Then the Every Frame
		/// light's Unity Light turns blue after the frame's first render: a second camera of that frame still shows
		/// green, the next frame blue.
		/// <para>Guards Editor Only lights paying the per-frame poll in a player (the point of the mode), Every Frame
		/// lights not following their Light, and a poll per camera instead of per frame.</para>
		/// </summary>
		[UnityTest]
		public IEnumerator LinkedLights_EveryFramePollsOncePerFrame_EditorOnlyWaitsForRefresh()
		{
			LinkedFakeLight Create(string name, Vector3 position, LinkedLightSyncMode mode, out Light unityLight)
			{
				var go = new GameObject(name);
				_created.Add(go);
				go.SetActive(false);
				go.transform.position = position;
				unityLight = go.AddComponent<Light>();
				unityLight.type = LightType.Point;
				unityLight.range = 1.8f;
				unityLight.intensity = 1f;
				unityLight.color = Color.red;
				var linked = go.AddComponent<LinkedFakeLight>();
				linked.SyncMode = mode;
				go.SetActive(true);
				return linked;
			}

			var everyFrame = Create("Every Frame", new Vector3(-2f, 0f, 6f), LinkedLightSyncMode.EveryFrame, out var everyFrameLight);
			var editorOnly = Create("Editor Only", new Vector3(2f, 0f, 6f), LinkedLightSyncMode.EditorOnly, out var editorOnlyLight);
			Assert.IsTrue(Application.isPlaying);
			Assert.IsTrue(everyFrame.HasFakeLight && editorOnly.HasFakeLight, "Both linked lights have a fake light.");
			yield return null;

			var start = Render(_firstCamera);
			Assert.AreEqual(0, start.BadPixels);
			AssertLit(start.LeftRed, "The Every Frame light starts red", start);
			AssertLit(start.RightRed, "The Editor Only light starts red", start);
			AssertDark(start.LeftGreen + start.LeftBlue + start.RightGreen + start.RightBlue, start.LeftRed, "Pure red at the start", start);

			// Both Unity Lights turn green.
			everyFrameLight.color = Color.green;
			editorOnlyLight.color = Color.green;
			yield return null;

			var polled = Render(_firstCamera);
			AssertLit(polled.LeftGreen, "The Every Frame light follows its Light", polled);
			AssertDark(polled.LeftRed, polled.LeftGreen, "The Every Frame light is no longer red", polled);
			AssertLit(polled.RightRed, "The Editor Only light is not polled in play mode", polled);
			AssertDark(polled.RightGreen, polled.RightRed, "The Editor Only light is not polled in play mode", polled);

			// Refresh() is how an Editor Only light changes at runtime.
			editorOnly.Refresh();
			yield return null;

			var refreshed = Render(_firstCamera);
			AssertLit(refreshed.RightGreen, "The Editor Only light after Refresh()", refreshed);
			AssertDark(refreshed.RightRed, refreshed.RightGreen, "The Editor Only light after Refresh()", refreshed);

			// A change after the frame's first render waits for the next frame's poll.
			var frame = Time.frameCount;
			everyFrameLight.color = Color.blue;
			var sameFrame = Render(_secondCamera);
			Assert.AreEqual(frame, Time.frameCount, "Both renders belong to one frame.");
			AssertSame(refreshed.LeftGreen, sameFrame.LeftGreen, "Polled once per frame: the second camera still sees green");
			AssertDark(sameFrame.LeftBlue, sameFrame.LeftGreen, "Polled once per frame: no blue yet", sameFrame);

			yield return null;
			var nextFrame = Render(_firstCamera);
			Debug.Log($"LINKED LIGHTS start: {start}; a frame after turning green: {polled}; after Refresh(): {refreshed}; " +
			          $"same frame after turning blue: {sameFrame}; next frame: {nextFrame}");
			AssertLit(nextFrame.LeftBlue, "The next frame's poll picks the change up", nextFrame);
			AssertDark(nextFrame.LeftGreen, nextFrame.LeftBlue, "The next frame's poll picks the change up", nextFrame);
			AssertLit(nextFrame.RightGreen, "The Editor Only light is untouched", nextFrame);
		}

#if UNITY_EDITOR
		/// <summary>
		/// An asset imported while the game runs (a screenshot tool imports its image after every capture) resets the
		/// passes' runtime materials, and only what a shader declares in its Properties block survives. The point shader
		/// read three values it didn't declare (the light model, the colored table, the profile colors), set once: in 0.4.1
		/// every point light stayed dark after the first import, until the passes were rebuilt. An unprofiled light on the
		/// left and a light with a two-color profile on the right must draw the same before and after.
		/// <para>Play mode only: an import in Edit mode doesn't reset the materials.</para>
		/// </summary>
		[UnityTest]
		public IEnumerator PointLights_AfterAnAssetImport_KeepDrawing()
		{
			// The feature's defaults (lookup table, profiles and profile colors on), whatever the renderer asset saved.
			_fidelityBefore = _feature.FidelityFeatures;
			_fidelityReplaced = true;
			_feature.FidelityFeatures = FulumaRenderFeature.DefaultFidelityFeatures;

			var profile = ScriptableObject.CreateInstance<Rendering.Lookup.LightProfile>();
			_created.Add(profile);
			profile.ColorMode = Rendering.Lookup.LightProfileColorMode.TwoColorGradient;
			profile.CoreColor = new Color(1f, 0.45f, 0.1f);
			profile.EdgeColor = new Color(0.15f, 0.4f, 1f);

			_lights.Add(_store.AddPointLight(new float3(-2f, 0f, 6f), PointLight(new Color32(255, 255, 255, 255))));
			var profiled = _store.AddPointLight(new float3(2f, 0f, 6f), PointLight(new Color32(255, 255, 255, 255)));
			_lights.Add(profiled);
			Assert.IsTrue(_store.SetProfile(profiled, profile));

			// The lookup tables bake during the first frames.
			var before = default(Picture);
			for (var frame = 0; frame < 60 && (before.Left > 1.0 && before.Right > 1.0) == false; frame++)
			{
				yield return null;
				before = Render(_firstCamera);
			}

			Assert.AreEqual(0, before.BadPixels);
			AssertLit(before.Left, "The unprofiled light draws before the import", before);
			AssertLit(before.Right, "The two-color light draws before the import", before);

			var path = $"Assets/FulumaImportProbe_{System.Guid.NewGuid():N}.png";
			var image = new Texture2D(4, 4);
			_created.Add(image);
			try
			{
				System.IO.File.WriteAllBytes(path, image.EncodeToPNG());
				UnityEditor.AssetDatabase.ImportAsset(path, UnityEditor.ImportAssetOptions.ForceSynchronousImport);

				yield return null;
				var after = Render(_firstCamera);
				Debug.Log($"ASSET IMPORT before: {before}; after: {after}");
				Assert.AreEqual(0, after.BadPixels);
				AssertSame(before.Left, after.Left, "The unprofiled light after the import");
				AssertSame(before.Right, after.Right, "The two-color light after the import");
			}
			finally
			{
				UnityEditor.AssetDatabase.DeleteAsset(path);
			}
		}
#endif

		private Camera CreateCamera(string name)
		{
			var target = new RenderTexture(Size, Size, 24, RenderTextureFormat.ARGBHalf);
			_created.Add(target);

			var go = new GameObject(name);
			_created.Add(go);
			var camera = go.AddComponent<Camera>();
			camera.enabled = false; // renders on request only
			camera.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
			camera.fieldOfView = 60f;
			camera.nearClipPlane = 0.1f;
			camera.farClipPlane = 100f;
			camera.clearFlags = CameraClearFlags.SolidColor;
			camera.backgroundColor = Color.black;
			camera.allowHDR = true;
			camera.targetTexture = target;
			return camera;
		}

		private Transform CreateTransform(string name, Vector3 position)
		{
			var go = new GameObject(name);
			_created.Add(go);
			go.transform.position = position;
			return go.transform;
		}

		/// <summary>
		/// Renders <paramref name="camera"/> now and sums its picture's halves. The scene is empty and the background
		/// black, so the picture is the fake lights' glow.
		/// </summary>
		private Picture Render(Camera camera)
		{
			camera.Render();

			var previous = RenderTexture.active;
			RenderTexture.active = camera.targetTexture;
			_readback.ReadPixels(new Rect(0, 0, Size, Size), 0, 0);
			RenderTexture.active = previous;

			var pixels = _readback.GetPixels();
			var picture = new Picture
			{
				State = $"frame {Time.frameCount}, store points {_store.StaticPointLightCount}+{_store.DynamicPointLightCount}, " +
				        $"mirrors {Rendering.Buffers.LightGpuMirror.DescribeMirrorsForTests()}"
			};
			for (var y = 0; y < Size; y++)
			for (var x = 0; x < Size; x++)
			{
				var pixel = pixels[y * Size + x];
				if (float.IsNaN(pixel.r + pixel.g + pixel.b) || float.IsInfinity(pixel.r + pixel.g + pixel.b) || pixel.r < 0f || pixel.g < 0f || pixel.b < 0f)
				{
					picture.BadPixels++;
					continue;
				}

				if (x < Size / 2)
				{
					picture.LeftRed += pixel.r;
					picture.LeftGreen += pixel.g;
					picture.LeftBlue += pixel.b;
				}
				else
				{
					picture.RightRed += pixel.r;
					picture.RightGreen += pixel.g;
					picture.RightBlue += pixel.b;
				}
			}

			picture.Left = picture.LeftRed + picture.LeftGreen + picture.LeftBlue;
			picture.Right = picture.RightRed + picture.RightGreen + picture.RightBlue;
			return picture;
		}

		private struct Picture
		{
			public double Left;
			public double Right;
			public double LeftRed, LeftGreen, LeftBlue;
			public double RightRed, RightGreen, RightBlue;
			public int BadPixels;

			/// <summary>
			/// The frame, the store's counts and every GPU mirror's state right after the render (diagnostics).
			/// </summary>
			public string State;

			public double Total => Left + Right;

			public override string ToString()
				=> $"left {Left:F3} (r {LeftRed:F3}, g {LeftGreen:F3}, b {LeftBlue:F3}), right {Right:F3} (r {RightRed:F3}, g {RightGreen:F3}, b {RightBlue:F3}); {State}";
		}
	}
}

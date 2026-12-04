using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.Components;
using Saesentsessis.Fuluma.Rendering.URP;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;

/// <summary>
/// Renders the README's pictures from a JSON description of setups (scene, fake lights, clip boxes) and shots (camera,
/// clip boxes on or off). Camera renders, so no gizmos; box outlines are optional meshes. The PNGs go to the config's
/// output folder, composed into the final images by <c>docs/dev/Scripts/compose_readme_images.py</c>. Nothing is saved
/// to the scenes. Command line (drop <c>-nographics</c>):
/// <c>Unity.exe -batchmode -projectPath &lt;project&gt; -executeMethod ReadmeCaptures.CaptureFromCommandLine
/// -readmeCaptureConfig &lt;json&gt;</c>.
/// </summary>
public static class ReadmeCaptures
{
	private const string ConfigArgument = "-readmeCaptureConfig";
	private const string DefaultConfigPath = "Builds/ReadmeCaptures/captures.json";

	/// <summary>
	/// Batch-mode entry point; exits with 1 on failure.
	/// </summary>
	public static void CaptureFromCommandLine()
	{
		try
		{
			Capture(ConfigPathFromCommandLine());
			EditorApplication.Exit(0);
		}
		catch (Exception exception)
		{
			Debug.LogException(exception);
			EditorApplication.Exit(1);
		}
	}

	[MenuItem("Tools/Fuluma/README Captures")]
	private static void CaptureFromMenu()
	{
		if (EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
			Capture(DefaultConfigPath);
	}

	private static string ConfigPathFromCommandLine()
	{
		var arguments = Environment.GetCommandLineArgs();
		var index = Array.IndexOf(arguments, ConfigArgument);
		return index >= 0 && index + 1 < arguments.Length ? arguments[index + 1] : DefaultConfigPath;
	}

	private static void Capture(string configPath)
	{
		var config = JsonUtility.FromJson<CaptureConfig>(File.ReadAllText(configPath));
		Directory.CreateDirectory(config.outputFolder);

		var feature = FindFeature();
		var saved = FeatureSettings.From(feature);
		var savedFidelity = feature.FidelityFeatures;
		var asyncCompilation = ShaderUtil.allowAsyncCompilation;
		ShaderUtil.allowAsyncCompilation = false;
		try
		{
			// The lookup table and profile features on (the feature's defaults), whatever the renderer asset says.
			feature.UseSpotLightLookupTable = true;
			feature.UsePointLightLookupTable = true;
			feature.UseSpotLightProfiles = true;
			feature.UseSpotLightProfileColors = true;
			feature.UsePointLightProfiles = true;
			feature.UsePointLightProfileColors = true;
			foreach (var setup in config.setups)
			{
				(setup.overrideFeature ? setup.feature : config.feature).ApplyTo(feature);
				var pointProfiles = setup.pointProfiles.Select(CreateProfile).ToArray();
				var spotProfiles = setup.spotProfiles.Select(CreateProfile).ToArray();
				WriteProfileCurves(config, setup, pointProfiles, spotProfiles);
				RenderSetup(config, setup, pointProfiles, spotProfiles);
			}
		}
		finally
		{
			ShaderUtil.allowAsyncCompilation = asyncCompilation;
			saved.ApplyTo(feature);
			feature.FidelityFeatures = savedFidelity;
		}
	}

	private static FulumaRenderFeature FindFeature()
	{
		var pipeline = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
		if (pipeline == null)
			throw new InvalidOperationException("The active render pipeline isn't URP.");

		foreach (var rendererData in pipeline.rendererDataList)
			if (rendererData != null && rendererData.TryGetRendererFeature(out FulumaRenderFeature feature))
				return feature;
		throw new InvalidOperationException("No renderer of the active URP asset has a Fuluma Render Feature.");
	}

	/// <summary>
	/// Renders one setup's shots; each light takes its profile (<see cref="LightSpec.profile"/>) from
	/// <paramref name="pointProfiles"/> or <paramref name="spotProfiles"/>, through its component.
	/// </summary>
	private static void RenderSetup(CaptureConfig config, CaptureSetup setup, LightProfile[] pointProfiles, LightProfile[] spotProfiles)
	{
		var scene = string.IsNullOrEmpty(setup.scene)
			? EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single)
			: EditorSceneManager.OpenScene(setup.scene, OpenSceneMode.Single);

		if (setup.disableSceneFakeLights)
			DisableSceneFakeLights();
		HideObjects(setup.hideObjectsNamed);
		if (setup.survey)
			LogSurvey(scene);

		var boxes = setup.boxes.Select(CreateBox).ToArray();
		var outlines = setup.boxes.Select((box, i) => box.outline ? CreateOutline(box, setup.outlineWidth, i) : null)
			.Where(outline => outline != null).ToArray();
		var lights = setup.lights.Select((spec, i) => CreateLight(spec, i, pointProfiles, spotProfiles)).ToArray();
		var camera = CreateCamera(setup);

		foreach (var shot in setup.shots)
		{
			for (var i = 0; i < lights.Length; i++)
				lights[i].ClipBoxes = shot.clipBoxes ? SlotsOf(setup.lights[i], boxes) : ClipBoxSlots.None;
			foreach (var outline in outlines)
				outline.SetActive(shot.outlines);
			RenderShot(config, camera, shot);
		}
	}

	private static void DisableSceneFakeLights()
	{
		foreach (var light in UnityEngine.Object.FindObjectsByType<FakeLightComponent>())
			light.enabled = false;
		foreach (var box in UnityEngine.Object.FindObjectsByType<FakeLightClipBox>())
			box.enabled = false;
	}

	private static void HideObjects(string[] namePrefixes)
	{
		if (namePrefixes.Length == 0)
			return;

		foreach (var transform in UnityEngine.Object.FindObjectsByType<Transform>())
			if (namePrefixes.Any(prefix => transform.name.StartsWith(prefix, StringComparison.Ordinal)))
			{
				transform.gameObject.SetActive(false);
				Debug.Log($"[ReadmeCaptures] hid {transform.name}");
			}
	}

	private static void LogSurvey(Scene scene)
	{
		var renderers = UnityEngine.Object.FindObjectsByType<Renderer>();
		if (renderers.Length == 0)
			return;

		var bounds = renderers[0].bounds;
		foreach (var renderer in renderers)
			bounds.Encapsulate(renderer.bounds);
		Debug.Log($"[ReadmeCaptures] {scene.name}: {renderers.Length} renderers, bounds {bounds.min} to {bounds.max}");

		foreach (var renderer in renderers.OrderByDescending(r => r.bounds.size.sqrMagnitude).Take(40))
			Debug.Log($"[ReadmeCaptures]   {renderer.name}: {renderer.bounds.min} to {renderer.bounds.max}");
		foreach (var camera in UnityEngine.Object.FindObjectsByType<Camera>())
			Debug.Log($"[ReadmeCaptures]   camera {camera.name}: {camera.transform.position} {camera.transform.eulerAngles}");
	}

	private static FakeLightClipBox CreateBox(BoxSpec spec, int index)
	{
		var gameObject = new GameObject($"Capture Box {index}");
		gameObject.transform.SetPositionAndRotation(spec.position, Quaternion.Euler(spec.euler));
		var box = gameObject.AddComponent<FakeLightClipBox>();
		box.Shape = new ClipBoxData { Center = Vector3.zero, Size = spec.size };
		return box;
	}

	/// <summary>
	/// A profile from its description (never saved): a Spot Light Profile when it has an angular curve; a profile asset
	/// of the project, as it is, when <see cref="ProfileSpec.asset"/> names one.
	/// </summary>
	private static LightProfile CreateProfile(ProfileSpec spec)
	{
		if (string.IsNullOrEmpty(spec.asset) == false)
		{
			var asset = AssetDatabase.LoadAssetAtPath<LightProfile>(spec.asset);
			if (asset == null)
				throw new InvalidOperationException($"No Light Profile at {spec.asset}.");
			return asset;
		}

		var profile = spec.angular.Length > 0 ? ScriptableObject.CreateInstance<SpotLightProfile>() : ScriptableObject.CreateInstance<LightProfile>();
		profile.name = spec.name;
		profile.hideFlags = HideFlags.DontSave;
		profile.Source = (LightProfileSource)Enum.Parse(typeof(LightProfileSource), spec.source);
		profile.Anisotropy = spec.anisotropy;
		if (spec.radial.Length > 0)
			profile.RadialProfile = CurveOf(spec.radial);
		profile.ColorMode = (LightProfileColorMode)Enum.Parse(typeof(LightProfileColorMode), spec.colorMode);
		profile.CoreColor = spec.coreColor;
		profile.EdgeColor = spec.edgeColor;
		if (spec.blend.Length > 0)
			profile.ColorBlend = CurveOf(spec.blend);
		if (profile is SpotLightProfile spot)
			spot.AngularProfile = CurveOf(spec.angular);
		return profile;
	}

	/// <summary>
	/// Writes <c>&lt;setup&gt;.curves.json</c> next to the renders: every profile of the setup with its source, colors and
	/// its curves sampled at 65 points, so the compose script can plot exactly what was drawn.
	/// </summary>
	private static void WriteProfileCurves(CaptureConfig config, CaptureSetup setup, LightProfile[] pointProfiles,
		LightProfile[] spotProfiles)
	{
		if (setup.pointProfiles.Length == 0 && setup.spotProfiles.Length == 0)
			return;

		var dump = new ProfileCurvesDump
		{
			point = pointProfiles.Select(SampleProfile).ToArray(),
			spot = spotProfiles.Select(SampleProfile).ToArray()
		};
		File.WriteAllText(Path.Combine(config.outputFolder, setup.name + ".curves.json"), JsonUtility.ToJson(dump, true));
	}

	private static SampledProfile SampleProfile(LightProfile profile) => new()
	{
		name = profile.name,
		source = profile.Source.ToString(),
		anisotropy = profile.Anisotropy,
		colorMode = profile.ColorMode.ToString(),
		coreColor = profile.CoreColor,
		edgeColor = profile.EdgeColor,
		radial = Sample(profile.RadialProfile),
		blend = Sample(profile.ColorBlend),
		angular = profile is SpotLightProfile spot ? Sample(spot.AngularProfile) : Array.Empty<float>()
	};

	private static float[] Sample(AnimationCurve curve)
	{
		const int count = 65;
		var values = new float[count];
		for (var i = 0; i < count; i++)
			values[i] = curve?.Evaluate(i / (count - 1f)) ?? 0f;
		return values;
	}

	/// <summary>
	/// A curve through the keys, with linear tangents (x = time, y = value).
	/// </summary>
	private static AnimationCurve CurveOf(Vector2[] keys)
	{
		var curve = new AnimationCurve(keys.Select(key => new Keyframe(key.x, key.y)).ToArray());
		for (var i = 0; i < keys.Length; i++)
		{
			AnimationUtility.SetKeyLeftTangentMode(curve, i, AnimationUtility.TangentMode.Linear);
			AnimationUtility.SetKeyRightTangentMode(curve, i, AnimationUtility.TangentMode.Linear);
		}

		return curve;
	}

	/// <summary>
	/// A fake light from its description, with its profile (<see cref="LightSpec.profile"/>: 1 for the first of the setup's
	/// profiles of its type, 0 for none).
	/// </summary>
	private static FakeLightComponent CreateLight(LightSpec spec, int index, LightProfile[] pointProfiles,
		LightProfile[] spotProfiles)
	{
		static LightProfile ProfileAt(LightProfile[] profiles, int profile)
			=> profile > 0 && profile <= profiles.Length ? profiles[profile - 1] : null;

		var gameObject = new GameObject($"Capture Light {index}");
		if (spec.type == "point")
		{
			gameObject.transform.position = spec.position;
			var point = gameObject.AddComponent<FakePointLight>();
			point.Data = new PointLightData
			{
				Color = spec.color,
				Intensity = spec.intensity,
				Range = spec.range
			};
			point.Profile = ProfileAt(pointProfiles, spec.profile);
			return point;
		}

		gameObject.transform.SetPositionAndRotation(spec.position,
			Quaternion.LookRotation(spec.target - spec.position, Math.Abs((spec.target - spec.position).normalized.y) > 0.99f ? Vector3.forward : Vector3.up));
		var light = gameObject.AddComponent<FakeSpotLight>();
		light.Data = new SpotLightData
		{
			Color = spec.color,
			Intensity = spec.intensity,
			Range = spec.range,
			InnerAngleDegrees = spec.inner,
			OuterAngleDegrees = spec.outer
		};
		light.Profile = ProfileAt(spotProfiles, spec.profile);
		return light;
	}

	private static ClipBoxSlots SlotsOf(LightSpec spec, FakeLightClipBox[] boxes)
	{
		var slots = ClipBoxSlots.None;
		for (var i = 0; i < spec.boxes.Length && i < ClipBoxSlots.Count; i++)
		{
			var role = i < spec.subtract.Length && spec.subtract[i] ? ClipBoxRole.Subtract : ClipBoxRole.Keep;
			slots[i] = new ClipBoxSlot(boxes[spec.boxes[i]], role);
		}

		return slots;
	}

	private static Camera CreateCamera(CaptureSetup setup)
	{
		var sceneCamera = setup.useSceneCamera ? Camera.main : null;
		if (sceneCamera != null)
			return sceneCamera;

		var camera = new GameObject("Capture Camera").AddComponent<Camera>();
		camera.clearFlags = CameraClearFlags.SolidColor;
		camera.backgroundColor = setup.background;
		camera.nearClipPlane = 0.05f;
		camera.farClipPlane = 500f;
		return camera;
	}

	private static void RenderShot(CaptureConfig config, Camera camera, Shot shot)
	{
		camera.transform.position = shot.position;
		camera.transform.LookAt(shot.target);
		camera.fieldOfView = shot.fov;

		var target = new RenderTexture(config.width, config.height, 24, RenderTextureFormat.ARGB32,
			RenderTextureReadWrite.sRGB);
		var previousTarget = camera.targetTexture;
		var previousActive = RenderTexture.active;
		var readback = new Texture2D(config.width, config.height, TextureFormat.RGBA32, false, false);
		try
		{
			camera.targetTexture = target;
			// The first render uploads the store and fills the culling history some passes are recorded from.
			for (var i = 0; i < config.renderCount; i++)
				camera.Render();

			RenderTexture.active = target;
			readback.ReadPixels(new Rect(0, 0, config.width, config.height), 0, 0);
			var path = Path.Combine(config.outputFolder, shot.output + ".png");
			File.WriteAllBytes(path, readback.EncodeToPNG());
			Debug.Log($"[ReadmeCaptures] wrote {path}");
		}
		finally
		{
			camera.targetTexture = previousTarget;
			RenderTexture.active = previousActive;
			UnityEngine.Object.DestroyImmediate(readback);
			target.Release();
			UnityEngine.Object.DestroyImmediate(target);
		}
	}

	private static GameObject CreateOutline(BoxSpec spec, float width, int index)
	{
		var gameObject = new GameObject($"Capture Box Outline {index}");
		gameObject.transform.SetPositionAndRotation(spec.position, Quaternion.Euler(spec.euler));
		gameObject.AddComponent<MeshFilter>().sharedMesh = CreateOutlineMesh(spec.size, width);

		var material = new Material(Shader.Find("Universal Render Pipeline/Unlit"));
		material.SetColor("_BaseColor", spec.outlineColor);
		gameObject.AddComponent<MeshRenderer>().sharedMaterial = material;
		return gameObject;
	}

	private static Mesh CreateOutlineMesh(Vector3 size, float width)
	{
		var vertices = new List<Vector3>();
		var indices = new List<int>();
		var half = size * 0.5f;
		for (var axis = 0; axis < 3; axis++)
		for (var corner = 0; corner < 4; corner++)
		{
			var center = Vector3.zero;
			var extents = Vector3.one * (width * 0.5f);
			var u = (axis + 1) % 3;
			var v = (axis + 2) % 3;
			center[u] = (corner & 1) == 0 ? -half[u] : half[u];
			center[v] = (corner & 2) == 0 ? -half[v] : half[v];
			extents[axis] = half[axis] + width * 0.5f;
			AddCuboid(vertices, indices, center, extents);
		}

		var mesh = new Mesh();
		mesh.SetVertices(vertices);
		mesh.SetTriangles(indices, 0);
		mesh.RecalculateBounds();
		return mesh;
	}

	private static void AddCuboid(List<Vector3> vertices, List<int> indices, Vector3 center, Vector3 extents)
	{
		var first = vertices.Count;
		for (var i = 0; i < 8; i++)
			vertices.Add(center + Vector3.Scale(extents,
				new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1)));

		// Two triangles per face, wound outward.
		int[] faces = { 0, 2, 3, 0, 3, 1, 4, 5, 7, 4, 7, 6, 0, 1, 5, 0, 5, 4, 2, 6, 7, 2, 7, 3, 0, 4, 6, 0, 6, 2, 1, 3, 7, 1, 7, 5 };
		foreach (var index in faces)
			indices.Add(first + index);
	}

	[Serializable]
	private class CaptureConfig
	{
		public int width = 3840;
		public int height = 2160;
		public int renderCount = 3;
		public string outputFolder = "Builds/ReadmeCaptures";
		/// <summary>Feature settings for the captures (the feature's defaults); the asset's are restored afterwards.</summary>
		public FeatureSettings feature = new();
		public CaptureSetup[] setups = Array.Empty<CaptureSetup>();
	}

	[Serializable]
	private class FeatureSettings
	{
		public static FeatureSettings From(FulumaRenderFeature feature) => new()
		{
			renderPassEvent = feature.RenderPassEvent,
			lightIntensity = feature.LightIntensity,
			scatteringPhase = feature.ScatteringPhase,
			scatteringAnisotropy = feature.ScatteringAnisotropy,
			distanceFalloff = feature.DistanceFalloff,
			lampGlare = feature.LampGlare,
			lightBufferScale = feature.LightBufferScale
		};

		/// <summary>After the skybox, so the sky doesn't overwrite glow drawn over it.</summary>
		public RenderPassEvent renderPassEvent = RenderPassEvent.AfterRenderingSkybox;
		public float lightIntensity = 1f;
		public ScatteringPhase scatteringPhase = ScatteringPhase.Isotropic;
		public float scatteringAnisotropy = 0.7f;
		public DistanceFalloff distanceFalloff = DistanceFalloff.RangeScaled;
		public LampGlare lampGlare = LampGlare.None;
		public float lightBufferScale = 0.5f;

		public void ApplyTo(FulumaRenderFeature feature)
		{
			feature.RenderPassEvent = renderPassEvent;
			feature.LightIntensity = lightIntensity;
			feature.ScatteringPhase = scatteringPhase;
			feature.ScatteringAnisotropy = scatteringAnisotropy;
			feature.DistanceFalloff = distanceFalloff;
			feature.LampGlare = lampGlare;
			feature.LightBufferScale = lightBufferScale;
		}
	}

	[Serializable]
	private class CaptureSetup
	{
		public string name;
		/// <summary>Scene asset path; empty for a new empty scene.</summary>
		public string scene;
		public bool disableSceneFakeLights = true;
		public bool useSceneCamera;
		/// <summary>Scene objects whose name starts with one of these are deactivated.</summary>
		public string[] hideObjectsNamed = Array.Empty<string>();
		public bool survey;
		/// <summary>Use <see cref="feature"/> instead of the config's feature settings for this setup.</summary>
		public bool overrideFeature;
		public FeatureSettings feature = new();
		public Color background = Color.black;
		public float outlineWidth = 0.03f;
		public LightSpec[] lights = Array.Empty<LightSpec>();
		/// <summary>The point lights' profiles for this setup (a light's profile 1 is the first).</summary>
		public ProfileSpec[] pointProfiles = Array.Empty<ProfileSpec>();
		/// <summary>The spot lights' profiles for this setup.</summary>
		public ProfileSpec[] spotProfiles = Array.Empty<ProfileSpec>();
		public BoxSpec[] boxes = Array.Empty<BoxSpec>();
		public Shot[] shots = Array.Empty<Shot>();
	}

	[Serializable]
	private class ProfileCurvesDump
	{
		public SampledProfile[] point;
		public SampledProfile[] spot;
	}

	[Serializable]
	private class SampledProfile
	{
		public string name;
		public string source;
		public float anisotropy;
		public string colorMode;
		public Color coreColor;
		public Color edgeColor;
		public float[] radial;
		public float[] blend;
		public float[] angular;
	}

	[Serializable]
	private class ProfileSpec
	{
		/// <summary>A Light Profile asset path (e.g. "Assets/Custom Light Profile.asset"), used as it is; empty: built from
		/// the fields below.</summary>
		public string asset;
		public string name = "Capture Profile";
		/// <summary>A <see cref="LightProfileSource"/> name (Model, Curve; Raw Table needs a texture).</summary>
		public string source = "Model";
		public float anisotropy;
		/// <summary>Radial Profile keys (distance / range, brightness); empty keeps the default.</summary>
		public Vector2[] radial = Array.Empty<Vector2>();
		/// <summary>A <see cref="LightProfileColorMode"/> name.</summary>
		public string colorMode = "None";
		public Color coreColor = Color.white;
		public Color edgeColor = Color.white;
		public Vector2[] blend = Array.Empty<Vector2>();
		/// <summary>Angular Profile keys (inner 0 to outer 1, brightness); non-empty makes a Spot Light Profile.</summary>
		public Vector2[] angular = Array.Empty<Vector2>();
	}

	[Serializable]
	private class LightSpec
	{
		/// <summary>"spot" (default) or "point" (position only).</summary>
		public string type = "spot";
		/// <summary>Index into the setup's profiles of the light's type, 1 for the first; 0 for the Scattering settings.</summary>
		public int profile;
		public Vector3 position;
		public Vector3 target;
		public Color color = Color.white;
		public float intensity = 1f;
		public float range = 5f;
		public float inner = 20f;
		public float outer = 30f;
		/// <summary>Indices into the setup's boxes, one per clip box slot.</summary>
		public int[] boxes = Array.Empty<int>();
		/// <summary>Per slot: true for Subtract, false (or missing) for Keep.</summary>
		public bool[] subtract = Array.Empty<bool>();
	}

	[Serializable]
	private class BoxSpec
	{
		public Vector3 position;
		public Vector3 euler;
		public Vector3 size = Vector3.one;
		public bool outline;
		public Color outlineColor = new(0.8f, 0.65f, 0.3f, 1f);
	}

	[Serializable]
	private class Shot
	{
		public string output;
		public Vector3 position;
		public Vector3 target;
		public float fov = 60f;
		public bool clipBoxes = true;
		public bool outlines = true;
	}
}

using System;
using System.IO;
using System.Reflection;
using Saesentsessis.Shaders.Stripping;
using Saesentsessis.Fuluma.Tests;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Prepares the benchmark scene for GPU profiling (Nsight, RenderDoc) and builds a Windows development player of it.
/// Menu: Tools > Fuluma > Profiling. Command line:
/// <c>Unity.exe -batchmode -quit -projectPath &lt;project&gt; -executeMethod FulumaProfilingBuild.BuildFromCommandLine</c>
/// (the player goes to <c>Builds/Profiling/Fuluma.exe</c>; exit code 1 on failure).
/// </summary>
public static class FulumaProfilingBuild
{
	private const string ScenePath = "Assets/Scenes/Benchmark.unity";
	private const string PlayerPath = "Builds/Profiling/Fuluma.exe";
	private const string AndroidPlayerPath = "Builds/Profiling/Fuluma.apk";
	private const string AndroidApplicationId = "com.saesentsessis.fuluma.profiling";
	private const string AndroidGlesPlayerPath = "Builds/Profiling/Fuluma_gles.apk";
	private const string AndroidLutGlesPlayerPath = "Builds/Profiling/Fuluma_lut_gles.apk";
	private const string WebGlLutPlayerPath = "Builds/Profiling/WebGL_lut";
	private const string AndroidVulkanPlayerPath = "Builds/Profiling/Fuluma_vulkan.apk";
	private const string AndroidLutPlayerPath = "Builds/Profiling/Fuluma_lut.apk";
	private const string FulumaSettingsTypeName = "Saesentsessis.Fuluma.Editor.Build.FulumaProjectSettings, Saesentsessis.Fuluma.Editor";
	private const string FulumaKeywordsTypeName = "Saesentsessis.Fuluma.Editor.Build.FulumaShaderKeywords, Saesentsessis.Fuluma.Editor";

	/// <summary>
	/// Command-line switch: keep only the spot light variants of the matrix scripts' pinned settings (no clip boxes, wide
	/// cones off, isotropic, range-scaled falloff, no glare, structured buffers) with every depth source, near fade on and
	/// off and both qualities, instead of every variant. A build in minutes rather than most of an hour; switches outside
	/// those settings then draw nothing.
	/// </summary>
	private const string MatrixVariantsArgument = "-fulumaMatrixVariants";

	private const string OccluderMaterialPath = "Assets/Profiling/Occluder.mat";
	private const string OccluderShaderName = "Universal Render Pipeline/Simple Lit";

	/// <summary>
	/// Spot light keyword groups (ids in FulumaShaderKeywords) and the value indices <see cref="MatrixVariantsArgument"/>
	/// keeps; every other value of these groups is denied.
	/// </summary>
	private static readonly (string group, int keep)[] MatrixVariants =
	{
		("clipClass", 0), ("wideConePrecision", 0), ("scatteringPhase", 0), ("distanceFalloff", 0),
		("gpuBufferType", 0)
	};

	// Spot lights keep both phases and both inner-cone settings (the lookup table prototype is measured on them).
	private static readonly (string group, int keep)[] PointLutSpotVariants =
	{
		("clipClass", 0), ("wideConePrecision", 0), ("distanceFalloff", 0), ("gpuBufferType", 0),
		("spotLightQuality", 0)
	};

	// What registry_matrix.sh draws: no clip boxes (none in the scene), range-scaled falloff, no glare, structured buffers
	// (Vulkan), Accurate LODs, near fade on (the dev renderer asset; inside pass only), the depth texture or the depth input
	// attachment (whichever the phone's Vulkan driver gets: full resolution, no MSAA); spot lights in both phases with and
	// without the inner table; point lights monochrome with sqrt columns (they have no phase keyword).
	private static readonly (string group, int[] keep)[] RegistrySpotVariants =
	{
		("depthSource", new[] { 0, 1 }), ("clipClass", new[] { 0 }),
		("wideConePrecision", new[] { 0 }), ("scatteringPhase", new[] { 0, 1 }), ("distanceFalloff", new[] { 0 }),
		("gpuBufferType", new[] { 0 }), ("spotLightQuality", new[] { 0 }),
		("spotLightLookupTable", new[] { 0, 1 })
	};

	private static readonly (string group, int[] keep)[] RegistryPointVariants =
	{
		("depthSource", new[] { 0, 1 }), ("clipClass", new[] { 0 }), ("gpuBufferType", new[] { 0 }),
		("pointLightProfileColor", new[] { 0 }), ("lookupTableAccuracy", new[] { 0 }),
		("pointLightLookupTable", new[] { 0 }), ("scatteringPhase", new[] { 0 }), ("pointLightQuality", new[] { 0 })
	};

	private static readonly (string group, int[] keep)[] RegistryLightBufferVariants =
	{
		("upsample", new[] { 0 }), ("lightBufferDepth", new[] { 0 })
	};

	// What spot_profile_matrix.sh draws: spot lights only (the point shader pinned to one variant), the inner cone table on,
	// Accurate and Fast, unprofiled and profiled, both phases; the rest as the registry build.
	private static readonly (string group, int[] keep)[] SpotProfileSpotVariants =
	{
		("depthSource", new[] { 0, 1 }), ("clipClass", new[] { 0 }),
		("wideConePrecision", new[] { 0 }), ("scatteringPhase", new[] { 0, 1 }), ("distanceFalloff", new[] { 0 }),
		("gpuBufferType", new[] { 0 }), ("spotLightQuality", new[] { 0, 1 }),
		("spotLightLookupTable", new[] { 1 }), ("spotLightProfile", new[] { 0, 1, 2 })
	};

	// What fasttable_matrix.sh draws: spot lights only (the point shader is never drawn: one variant), Fast with and
	// without the table and Accurate with it (Accurate without the table is excluded), both phases; the rest as the
	// registry build.
	private static readonly (string group, int[] keep)[] FastTableSpotVariants =
	{
		("depthSource", new[] { 0, 1 }), ("clipClass", new[] { 0 }),
		("wideConePrecision", new[] { 0 }), ("scatteringPhase", new[] { 0, 1 }), ("distanceFalloff", new[] { 0 }),
		("gpuBufferType", new[] { 0 }), ("spotLightQuality", new[] { 0, 1 }),
		("spotLightLookupTable", new[] { 0, 1 })
	};

	private static readonly (string group, int[] keep)[] FastTablePointVariants =
	{
		("depthSource", new[] { 0 }), ("clipClass", new[] { 0 }), ("gpuBufferType", new[] { 0 }),
		("pointLightProfileColor", new[] { 0 }), ("lookupTableAccuracy", new[] { 0 }),
		("pointLightLookupTable", new[] { 0 }), ("scatteringPhase", new[] { 0 }), ("pointLightQuality", new[] { 0 })
	};

	// Spot variant combinations the Fast table build excludes: Accurate (quality 0) without the table (0).
	private static readonly (string group, int value)[][] FastTableSpotExclusions =
	{
		new[] { ("spotLightQuality", 0), ("spotLightLookupTable", 0) }
	};

	// What closedform_ab.sh draws (docs/dev/PointLightClosedFormStudy.md, "On device"): full resolution without MSAA, so the
	// depth texture or the depth input attachment (whichever the phone's Vulkan driver gets), no clip boxes, structured
	// buffers, range-scaled falloff. Spot lights: both phases, Accurate and Fast, the inner cone table on (Fast materials
	// copy the holder's keyword), unprofiled.
	private static readonly (string group, int[] keep)[] ClosedFormSpotVariants =
	{
		("depthSource", new[] { 0, 1 }), ("clipClass", new[] { 0 }),
		("wideConePrecision", new[] { 0 }), ("scatteringPhase", new[] { 0, 1 }), ("distanceFalloff", new[] { 0 }),
		("gpuBufferType", new[] { 0 }), ("spotLightQuality", new[] { 0, 1 }),
		("spotLightLookupTable", new[] { 1 }), ("spotLightProfile", new[] { 0 })
	};

	// Point lights: the closed form only, both phases, Accurate and Fast (isotropic Fast LODs draw with the Accurate
	// variant: ClosedFormPointExclusions).
	private static readonly (string group, int[] keep)[] ClosedFormPointVariants =
	{
		("depthSource", new[] { 0, 1 }), ("clipClass", new[] { 0 }), ("gpuBufferType", new[] { 0 }),
		("pointLightProfileColor", new[] { 0 }), ("lookupTableAccuracy", new[] { 0 }),
		("pointLightLookupTable", new[] { 1 }), ("scatteringPhase", new[] { 0, 1 }), ("pointLightQuality", new[] { 0, 1 })
	};

	private static readonly (string group, int value)[][] ClosedFormPointExclusions =
	{
		new[] { ("scatteringPhase", 0), ("pointLightQuality", 1) }
	};

	private static readonly (string group, int keep)[] PointLutPointVariants =
	{
		// Both paths (the table and the closed form), both phases and qualities: the build compares them.
		("clipClass", 0), ("gpuBufferType", 0)
	};

	/// <summary>
	/// Spot variants <see cref="BuildAndroidClipLoopPlayer"/> keeps, only what <c>cliploop_matrix.sh</c> draws (24): both
	/// depth sources (which one a phone uses isn't logged), the one-box, pair and general clip classes (every light is in a
	/// room), structured and 64 KB constant buffers (Mali's Vulkan drivers bind 64 KB), the inner cone table on (the
	/// renderer's setting); Accurate, isotropic, default falloff and glare. A development player logs a missing variant.
	/// </summary>
	private static readonly (string group, int[] keep)[] ClipLoopSpotVariants =
	{
		("depthSource", new[] { 0, 1 }), ("clipClass", new[] { 1, 2, 5 }),
		("wideConePrecision", new[] { 0 }), ("scatteringPhase", new[] { 0 }), ("distanceFalloff", new[] { 0 }),
		("gpuBufferType", new[] { 0, 2 }), ("spotLightQuality", new[] { 0 }),
		("spotLightLookupTable", new[] { 1 })
	};

	/// <summary>
	/// Spot shader groups <see cref="BuildAndroidVulkanEighthPlayer"/> pins (17280 / 4 = 4320 variants since near fade and lamp glare became material values; 2160 when measured).
	/// </summary>
	private static readonly (string group, int keep)[] EighthSpotVariants =
	{
		("distanceFalloff", 0), ("wideConePrecision", 0)
	};

	/// <summary>
	/// Point shader groups <see cref="BuildAndroidVulkanEighthPlayer"/> pins (360 variants: the table path without the
	/// colored profiles, of 5760 since the closed form came back; 540 when measured).
	/// </summary>
	private static readonly (string group, int keep)[] EighthPointVariants =
	{
		("pointLightProfileColor", 0), ("pointLightLookupTable", 0), ("scatteringPhase", 0), ("pointLightQuality", 0)
	};

	private static bool _matrixVariants;

	/// <summary>
	/// The point light lookup table build (<see cref="BuildAndroidLutPlayer"/>): spot light variants pinned to one value
	/// per group (depth sources and near fade kept), point light variants without clip boxes, with range-scaled falloff,
	/// no glare and structured buffers, but every depth source and near fade value.
	/// </summary>
	private static bool _pointLutVariants;

	/// <summary>
	/// With <see cref="_pointLutVariants"/>: keep every GPU buffer type (OpenGL ES may draw through constant buffers).
	/// </summary>
	private static bool _pointLutEveryBufferType;

	/// <summary>
	/// The registry build (<see cref="BuildAndroidRegistryPlayer"/>).
	/// </summary>
	private static bool _registryVariants;

	/// <summary>
	/// The Fast spot table build (<see cref="BuildAndroidFastTablePlayer"/>).
	/// </summary>
	private static bool _fastTableVariants;

	/// <summary>
	/// The spot light profile build (<see cref="BuildAndroidSpotProfilePlayer"/>).
	/// </summary>
	private static bool _spotProfileVariants;

	/// <summary>
	/// The point closed form build (<see cref="BuildAndroidClosedFormPlayer"/>).
	/// </summary>
	private static bool _closedFormVariants;

	/// <summary>
	/// <see cref="BuildAndroidVulkanAutomaticPlayer"/>.
	/// </summary>
	private static bool _automaticStripping;

	/// <summary>
	/// <see cref="BuildAndroidClipLoopPlayer"/>.
	/// </summary>
	private static bool _clipLoopVariants;

	/// <summary>
	/// <see cref="BuildAndroidVulkanEighthPlayer"/>.
	/// </summary>
	private static bool _eighthVariants;

	/// <summary>
	/// Adds a <see cref="FlyCamera"/> to the scene's main camera if it has none, and saves the scene.
	/// </summary>
	[MenuItem("Tools/Fuluma/Profiling/Add Fly Camera To Benchmark Scene")]
	public static void PrepareScene()
	{
		var scene = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);

		var camera = FindMainCamera();
		if (camera == null)
			throw new InvalidOperationException($"No camera in {ScenePath}.");

		if (camera.GetComponent<FlyCamera>() == null)
		{
			Undo.AddComponent<FlyCamera>(camera.gameObject);
			EditorSceneManager.MarkSceneDirty(scene);
			EditorSceneManager.SaveScene(scene);
			Debug.Log($"[Fuluma] Added FlyCamera to '{camera.name}' in {ScenePath}.");
		}

		AssignOccluderMaterial(scene);
	}

	/// <summary>
	/// Development build (the stress test's profiler-marker timings need one), 64-bit Windows, the benchmark scene only.
	/// </summary>
	[MenuItem("Tools/Fuluma/Profiling/Build Windows Player")]
	public static bool BuildPlayer()
		=> Build(PlayerPath, BuildTarget.StandaloneWindows64, BuildTargetGroup.Standalone);

	/// <summary>
	/// Development APK for on-device measurement: IL2CPP, ARM64, the benchmark scene only, at
	/// <c>Builds/Profiling/Fuluma.apk</c> (install with <c>adb install -r</c>). The landscape-only orientation and
	/// frame timing stats are project settings.
	/// </summary>
	[MenuItem("Tools/Fuluma/Profiling/Build Android Player")]
	public static bool BuildAndroidPlayer()
	{
		var android = NamedBuildTarget.Android;
		PlayerSettings.SetScriptingBackend(android, ScriptingImplementation.IL2CPP);
		PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
		if (PlayerSettings.GetApplicationIdentifier(android) is var id && (string.IsNullOrEmpty(id) || id.StartsWith("com.DefaultCompany")))
			PlayerSettings.SetApplicationIdentifier(android, AndroidApplicationId);

		return Build(AndroidPlayerPath, BuildTarget.Android, BuildTargetGroup.Android);
	}

	/// <summary>
	/// Like <see cref="BuildAndroidPlayer"/> with OpenGL ES 3 as the only graphics API, at
	/// <c>Builds/Profiling/Fuluma_gles.apk</c>. Same application id, so installing one replaces the other: HyperOS asks
	/// on the phone before a USB install of a new package, not before an update. The project's graphics APIs are
	/// restored afterwards.
	/// </summary>
	[MenuItem("Tools/Fuluma/Profiling/Build Android Player (OpenGL ES 3)")]
	public static bool BuildAndroidGlesPlayer() => BuildAndroidPlayerWithApi(GraphicsDeviceType.OpenGLES3, AndroidGlesPlayerPath);

	/// <summary>
	/// Like <see cref="BuildAndroidPlayer"/> with Vulkan as the only graphics API, at
	/// <c>Builds/Profiling/Fuluma_vulkan.apk</c>: half the shader variants to compile, for Vulkan-only measurements.
	/// </summary>
	[MenuItem("Tools/Fuluma/Profiling/Build Android Player (Vulkan)")]
	public static bool BuildAndroidVulkanPlayer() => BuildAndroidPlayerWithApi(GraphicsDeviceType.Vulkan, AndroidVulkanPlayerPath);

	/// <summary>
	/// <see cref="BuildAndroidVulkanPlayer"/> with Automatic stripping (the variants the renderer's features can draw, what
	/// a user's build keeps) instead of every variant, at <c>Builds/Profiling/Fuluma_vulkan_auto.apk</c>.
	/// </summary>
	public static bool BuildAndroidVulkanAutomaticPlayer()
	{
		_automaticStripping = true;
		try
		{
			return BuildAndroidPlayerWithApi(GraphicsDeviceType.Vulkan, "Builds/Profiling/Fuluma_vulkan_auto.apk");
		}
		finally
		{
			_automaticStripping = false;
		}
	}

	public static void BuildAndroidVulkanAutomaticFromCommandLine() => RunFromCommandLine(BuildAndroidVulkanAutomaticPlayer);

	/// <summary>
	/// <see cref="BuildAndroidVulkanPlayer"/> with an eighth of every variant, at <c>Builds/Profiling/Fuluma_vulkan_eighth.apk</c>:
	/// three two-value groups of each light shader pinned to their defaults (<see cref="EighthSpotVariants"/>,
	/// <see cref="EighthPointVariants"/>), every clip class, depth source and GPU buffer type kept. Shader memory
	/// against the variant count without compiling every variant (hours).
	/// </summary>
	public static bool BuildAndroidVulkanEighthPlayer()
	{
		_eighthVariants = true;
		try
		{
			return BuildAndroidPlayerWithApi(GraphicsDeviceType.Vulkan, "Builds/Profiling/Fuluma_vulkan_eighth.apk");
		}
		finally
		{
			_eighthVariants = false;
		}
	}

	public static void BuildAndroidVulkanEighthFromCommandLine() => RunFromCommandLine(BuildAndroidVulkanEighthPlayer);

	/// <summary>
	/// The clip box measurement (vertex cost of the clip box loops): Vulkan, every clip class in every GPU buffer type
	/// (<see cref="ClipLoopSpotVariants"/>), the point shader and light buffer pinned, at
	/// <c>Builds/Profiling/Fuluma_cliploop.apk</c>.
	/// </summary>
	public static bool BuildAndroidClipLoopPlayer()
	{
		_clipLoopVariants = true;
		try
		{
			return BuildAndroidPlayerWithApi(GraphicsDeviceType.Vulkan, "Builds/Profiling/Fuluma_cliploop.apk");
		}
		finally
		{
			_clipLoopVariants = false;
		}
	}

	public static void BuildAndroidClipLoopFromCommandLine() => RunFromCommandLine(BuildAndroidClipLoopPlayer);

	/// <summary>
	/// <see cref="BuildAndroidVulkanEighthPlayer"/> with Android's Shader Variant Loading settings overridden for this build
	/// only (<c>-fulumaShaderChunkSize &lt;MB&gt; -fulumaShaderChunkCount &lt;n&gt;</c>; count 0 = unlimited), at
	/// <c>Builds/Profiling/Fuluma_vulkan_eighth_c{size}x{count}.apk</c>. The previous override, size and count are
	/// restored afterwards (the project's Player settings are the user's).
	/// </summary>
	public static void BuildAndroidVulkanEighthChunkedFromCommandLine() => RunFromCommandLine(() =>
	{
		var arguments = Environment.GetCommandLineArgs();
		int Argument(string name)
		{
			var index = Array.IndexOf(arguments, name);
			return index >= 0 && index + 1 < arguments.Length && int.TryParse(arguments[index + 1], out var value)
				? value
				: throw new ArgumentException($"{name} <int> is required.");
		}

		var size = Argument("-fulumaShaderChunkSize");
		var count = Argument("-fulumaShaderChunkCount");
		var overridden = PlayerSettings.GetOverrideShaderChunkSettingsForPlatform(BuildTarget.Android);
		var previousSize = PlayerSettings.GetShaderChunkSizeInMBForPlatform(BuildTarget.Android);
		var previousCount = PlayerSettings.GetShaderChunkCountForPlatform(BuildTarget.Android);
		_eighthVariants = true;
		try
		{
			PlayerSettings.SetOverrideShaderChunkSettingsForPlatform(BuildTarget.Android, true);
			PlayerSettings.SetShaderChunkSizeInMBForPlatform(BuildTarget.Android, size);
			PlayerSettings.SetShaderChunkCountForPlatform(BuildTarget.Android, count);
			Debug.Log($"[Fuluma] Shader variant loading for this build: chunk size {size} MB, chunk count {count}.");
			return BuildAndroidPlayerWithApi(GraphicsDeviceType.Vulkan, $"Builds/Profiling/Fuluma_vulkan_eighth_c{size}x{count}.apk");
		}
		finally
		{
			_eighthVariants = false;
			PlayerSettings.SetShaderChunkSizeInMBForPlatform(BuildTarget.Android, previousSize);
			PlayerSettings.SetShaderChunkCountForPlatform(BuildTarget.Android, previousCount);
			PlayerSettings.SetOverrideShaderChunkSettingsForPlatform(BuildTarget.Android, overridden);
		}
	});

	/// <summary>
	/// The lookup table registry measurement (<c>Builds/Profiling/registry_matrix.sh</c>): Vulkan only, exactly the variants
	/// it draws (<see cref="RegistrySpotVariants"/>, <see cref="RegistryPointVariants"/>, the light buffer pinned: unused at
	/// full resolution), at <c>Builds/Profiling/Fuluma_lut.apk</c> (the script installs it).
	/// </summary>
	[MenuItem("Tools/Fuluma/Profiling/Build Android Player (Lookup Registry)")]
	public static bool BuildAndroidRegistryPlayer()
	{
		_registryVariants = true;
		try
		{
			return BuildAndroidPlayerWithApi(GraphicsDeviceType.Vulkan, AndroidLutPlayerPath);
		}
		finally
		{
			_registryVariants = false;
		}
	}

	public static void BuildAndroidRegistryFromCommandLine() => RunFromCommandLine(BuildAndroidRegistryPlayer);

	/// <summary>
	/// The Fast spot table measurement (<c>Builds/Profiling/fasttable_matrix.sh</c>): Vulkan only, the variants it draws
	/// (<see cref="FastTableSpotVariants"/> without <see cref="FastTableSpotExclusions"/>, the point shader and light buffer
	/// pinned to one variant), at <c>Builds/Profiling/Fuluma_lut.apk</c>.
	/// </summary>
	public static bool BuildAndroidFastTablePlayer()
	{
		_fastTableVariants = true;
		try
		{
			return BuildAndroidPlayerWithApi(GraphicsDeviceType.Vulkan, AndroidLutPlayerPath);
		}
		finally
		{
			_fastTableVariants = false;
		}
	}

	public static void BuildAndroidFastTableFromCommandLine() => RunFromCommandLine(BuildAndroidFastTablePlayer);

	/// <summary>
	/// The spot light profile measurement (<c>Builds/Profiling/spot_profile_matrix.sh</c>): Vulkan only, the variants it
	/// draws (<see cref="SpotProfileSpotVariants"/>, the point shader and light buffer pinned to one variant), at
	/// <c>Builds/Profiling/Fuluma_lut.apk</c>.
	/// </summary>
	public static bool BuildAndroidSpotProfilePlayer()
	{
		_spotProfileVariants = true;
		try
		{
			return BuildAndroidPlayerWithApi(GraphicsDeviceType.Vulkan, AndroidLutPlayerPath);
		}
		finally
		{
			_spotProfileVariants = false;
		}
	}

	public static void BuildAndroidSpotProfileFromCommandLine() => RunFromCommandLine(BuildAndroidSpotProfilePlayer);

	/// <summary>
	/// The point closed form and spot atan measurement (<c>Builds/Profiling/closedform_ab.sh</c>): Vulkan only, the variants
	/// it draws (<see cref="ClosedFormSpotVariants"/>, <see cref="ClosedFormPointVariants"/> without
	/// <see cref="ClosedFormPointExclusions"/>, the light buffer pinned: unused at full resolution), at
	/// <c>Builds/Profiling/Fuluma_closedform.apk</c>.
	/// </summary>
	public static bool BuildAndroidClosedFormPlayer()
	{
		_closedFormVariants = true;
		try
		{
			return BuildAndroidPlayerWithApi(GraphicsDeviceType.Vulkan, "Builds/Profiling/Fuluma_closedform.apk");
		}
		finally
		{
			_closedFormVariants = false;
		}
	}

	public static void BuildAndroidClosedFormFromCommandLine() => RunFromCommandLine(BuildAndroidClosedFormPlayer);

	/// <summary>
	/// The point light lookup table showcase: Vulkan only, the variants of <see cref="_pointLutVariants"/>, at
	/// <c>Builds/Profiling/Fuluma_lut.apk</c> (same application id as the other profiling players).
	/// </summary>
	[MenuItem("Tools/Fuluma/Profiling/Build Android Player (Point Lookup Table)")]
	public static bool BuildAndroidLutPlayer()
	{
		_pointLutVariants = true;
		try
		{
			return BuildAndroidPlayerWithApi(GraphicsDeviceType.Vulkan, AndroidLutPlayerPath);
		}
		finally
		{
			_pointLutVariants = false;
		}
	}

	/// <summary>
	/// <see cref="BuildAndroidLutPlayer"/> on OpenGL ES 3, keeping every GPU buffer type, at
	/// <c>Builds/Profiling/Fuluma_lut_gles.apk</c> (same application id).
	/// </summary>
	[MenuItem("Tools/Fuluma/Profiling/Build Android Player (Point Lookup Table, OpenGL ES 3)")]
	public static bool BuildAndroidLutGlesPlayer()
	{
		_pointLutVariants = true;
		_pointLutEveryBufferType = true;
		try
		{
			return BuildAndroidPlayerWithApi(GraphicsDeviceType.OpenGLES3, AndroidLutGlesPlayerPath);
		}
		finally
		{
			_pointLutVariants = false;
			_pointLutEveryBufferType = false;
		}
	}

	/// <summary>
	/// The point light lookup table showcase as a WebGL 2 player at <c>Builds/Profiling/WebGL_lut</c>: every GPU buffer type
	/// kept (WebGL 2 draws through constant buffers), uncompressed so any static file server can serve it. The stress
	/// test reads its switches from the page URL's query there. The project's graphics APIs and compression are restored.
	/// </summary>
	[MenuItem("Tools/Fuluma/Profiling/Build WebGL 2 Player (Point Lookup Table)")]
	public static bool BuildWebGlLutPlayer()
	{
		var useDefaultApis = PlayerSettings.GetUseDefaultGraphicsAPIs(BuildTarget.WebGL);
		var apis = PlayerSettings.GetGraphicsAPIs(BuildTarget.WebGL);
		var compression = PlayerSettings.WebGL.compressionFormat;
		_pointLutVariants = true;
		_pointLutEveryBufferType = true;
		try
		{
			PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.WebGL, false);
			PlayerSettings.SetGraphicsAPIs(BuildTarget.WebGL, new[] { GraphicsDeviceType.OpenGLES3 });
			PlayerSettings.WebGL.compressionFormat = WebGLCompressionFormat.Disabled;
			return Build(WebGlLutPlayerPath, BuildTarget.WebGL, BuildTargetGroup.WebGL);
		}
		finally
		{
			_pointLutVariants = false;
			_pointLutEveryBufferType = false;
			PlayerSettings.WebGL.compressionFormat = compression;
			PlayerSettings.SetGraphicsAPIs(BuildTarget.WebGL, apis);
			PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.WebGL, useDefaultApis);
		}
	}

	public static void BuildAndroidFromCommandLine() => RunFromCommandLine(BuildAndroidPlayer);

	public static void BuildAndroidGlesFromCommandLine() => RunFromCommandLine(BuildAndroidGlesPlayer);

	public static void BuildAndroidVulkanFromCommandLine() => RunFromCommandLine(BuildAndroidVulkanPlayer);

	public static void BuildAndroidLutFromCommandLine() => RunFromCommandLine(BuildAndroidLutPlayer);

	public static void BuildAndroidLutGlesFromCommandLine() => RunFromCommandLine(BuildAndroidLutGlesPlayer);

	public static void BuildWebGlLutFromCommandLine() => RunFromCommandLine(BuildWebGlLutPlayer);

	public static void BuildFromCommandLine() => RunFromCommandLine(BuildPlayer);

	/// <summary>
	/// Gives the stress test's occluder boxes a material asset (URP Simple Lit, created if missing): the scene then
	/// references its shader, so builds include it. Primitives' default material isn't in a build, and the boxes drew
	/// with the error shader.
	/// </summary>
	private static void AssignOccluderMaterial(UnityEngine.SceneManagement.Scene scene)
	{
		var material = AssetDatabase.LoadAssetAtPath<Material>(OccluderMaterialPath);
		if (material == null)
		{
			var shader = Shader.Find(OccluderShaderName);
			if (shader == null)
				throw new InvalidOperationException($"Shader '{OccluderShaderName}' not found.");

			material = new Material(shader) { name = "Occluder", color = new Color(0.45f, 0.45f, 0.48f) };
			AssetDatabase.CreateAsset(material, OccluderMaterialPath);
			AssetDatabase.SaveAssets();
		}

		var changed = false;
		foreach (var stressTest in FindAll<SpotLightStressTest>())
		{
			var serialized = new SerializedObject(stressTest);
			var property = serialized.FindProperty("occluderMaterial");
			if (property == null || property.objectReferenceValue == material)
				continue;

			property.objectReferenceValue = material;
			serialized.ApplyModifiedPropertiesWithoutUndo();
			changed = true;
		}

		if (changed)
		{
			EditorSceneManager.MarkSceneDirty(scene);
			EditorSceneManager.SaveScene(scene);
			Debug.Log($"[Fuluma] Assigned {OccluderMaterialPath} to the stress test in {ScenePath}.");
		}
	}

	private static bool BuildAndroidPlayerWithApi(GraphicsDeviceType api, string path)
	{
		var android = NamedBuildTarget.Android;
		var useDefaultApis = PlayerSettings.GetUseDefaultGraphicsAPIs(BuildTarget.Android);
		var apis = PlayerSettings.GetGraphicsAPIs(BuildTarget.Android);
		try
		{
			PlayerSettings.SetScriptingBackend(android, ScriptingImplementation.IL2CPP);
			PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
			PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.Android, false);
			PlayerSettings.SetGraphicsAPIs(BuildTarget.Android, new[] { api });
			if (PlayerSettings.GetApplicationIdentifier(android) is var id && (string.IsNullOrEmpty(id) || id.StartsWith("com.DefaultCompany")))
				PlayerSettings.SetApplicationIdentifier(android, AndroidApplicationId);
			return Build(path, BuildTarget.Android, BuildTargetGroup.Android);
		}
		finally
		{
			PlayerSettings.SetGraphicsAPIs(BuildTarget.Android, apis);
			PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.Android, useDefaultApis);
		}
	}

	private static bool Build(string path, BuildTarget target, BuildTargetGroup group)
	{
		PrepareScene();

		var options = new BuildPlayerOptions
		{
			scenes = new[] { ScenePath },
			locationPathName = path,
			target = target,
			targetGroup = group,
			// Never a clean build (user, 2026-12-04: it throws away hours of compiled shader variants). If an incremental
			// build ever keeps stale variants because the stripper didn't run, ask the user before cleaning.
			// -fulumaNonDevelopment: a release player (compile-time experiments; the stats overlay and markers need Development).
			options = Array.IndexOf(Environment.GetCommandLineArgs(), "-fulumaNonDevelopment") >= 0
				? BuildOptions.None
				: BuildOptions.Development
		};

		// The stress test switches variant settings at run time: keep every Fuluma shader variant (Custom stripping with
		// nothing denied) for this build only. The settings are internal to the package's Editor assembly; this
		// development tool reaches them by reflection and never saves them.
		var stripping = GetFulumaStrippingSettings();
		var mode = stripping.Mode;
		var schema = Schema("SpotLight");
		var pointSchema = Schema("PointLight");
		var changed = new System.Collections.Generic.List<(int group, int value)>();
		var pointChanged = new System.Collections.Generic.List<(int group, int value)>();
		var lightBufferSchema = Schema("LightBuffer");
		var lightBufferChanged = new System.Collections.Generic.List<(int group, int value)>();
		var exclusions = new System.Collections.Generic.List<ExcludedCombination>();
		BuildReport report;
		try
		{
			// Automatic: what a user's build keeps for the renderer's features (no denial below applies to it).
			stripping.Mode = _automaticStripping ? StrippingMode.Automatic : StrippingMode.Custom;
			if (_matrixVariants)
				DenyAllBut(stripping, schema, MatrixVariants, changed);

			if (_clipLoopVariants)
			{
				DenyAllBut(stripping, schema, ClipLoopSpotVariants, changed);
				DenyAllBut(stripping, pointSchema, FastTablePointVariants, pointChanged);
				DenyAllBut(stripping, lightBufferSchema, RegistryLightBufferVariants, lightBufferChanged);
			}

			if (_eighthVariants)
			{
				DenyAllBut(stripping, schema, EighthSpotVariants, changed);
				DenyAllBut(stripping, pointSchema, EighthPointVariants, pointChanged);
			}

			if (_registryVariants)
			{
				DenyAllBut(stripping, schema, RegistrySpotVariants, changed);
				DenyAllBut(stripping, pointSchema, RegistryPointVariants, pointChanged);
				DenyAllBut(stripping, lightBufferSchema, RegistryLightBufferVariants, lightBufferChanged);
				AssignPointLightShaders();
			}

			if (_spotProfileVariants)
			{
				DenyAllBut(stripping, schema, SpotProfileSpotVariants, changed);
				DenyAllBut(stripping, pointSchema, FastTablePointVariants, pointChanged);
				DenyAllBut(stripping, lightBufferSchema, RegistryLightBufferVariants, lightBufferChanged);
				AssignPointLightShaders();
			}

			if (_closedFormVariants)
			{
				DenyAllBut(stripping, schema, ClosedFormSpotVariants, changed);
				DenyAllBut(stripping, pointSchema, ClosedFormPointVariants, pointChanged);
				DenyAllBut(stripping, lightBufferSchema, RegistryLightBufferVariants, lightBufferChanged);
				foreach (var combination in ClosedFormPointExclusions)
				{
					var exclusion = stripping.AddExclusion(pointSchema);
					foreach (var (groupId, value) in combination)
						exclusion.SetValue(pointSchema, pointSchema.IndexOf(groupId), value);

					exclusions.Add(exclusion);
				}
			}

			if (_fastTableVariants)
			{
				DenyAllBut(stripping, schema, FastTableSpotVariants, changed);
				DenyAllBut(stripping, pointSchema, FastTablePointVariants, pointChanged);
				DenyAllBut(stripping, lightBufferSchema, RegistryLightBufferVariants, lightBufferChanged);
				foreach (var combination in FastTableSpotExclusions)
				{
					var exclusion = stripping.AddExclusion(schema);
					foreach (var (groupId, value) in combination)
						exclusion.SetValue(schema, schema.IndexOf(groupId), value);

					exclusions.Add(exclusion);
				}

				AssignPointLightShaders();
			}

			if (_pointLutVariants)
			{
				static (string group, int keep)[] Kept((string group, int keep)[] variants)
					=> _pointLutEveryBufferType ? System.Array.FindAll(variants, v => v.group != "gpuBufferType") : variants;

				DenyAllBut(stripping, schema, Kept(PointLutSpotVariants), changed);
				DenyAllBut(stripping, pointSchema, Kept(PointLutPointVariants), pointChanged);

				// Players only include referenced shaders: the renderer asset may predate the point light shader and the
				// lookup table's bake shaders, which the feature fills in only when the Editor creates it.
				AssignPointLightShaders();
			}

			// Every profiling player references the point light and lookup bake shaders (the renderer asset may predate them).
			AssignPointLightShaders();
			report = BuildPipeline.BuildPlayer(options);
		}
		finally
		{
			foreach (var (deniedGroup, deniedValue) in changed)
				stripping.SetDenied(schema, deniedGroup, deniedValue, false);

			foreach (var (deniedGroup, deniedValue) in pointChanged)
				stripping.SetDenied(pointSchema, deniedGroup, deniedValue, false);

			foreach (var (deniedGroup, deniedValue) in lightBufferChanged)
				stripping.SetDenied(lightBufferSchema, deniedGroup, deniedValue, false);

			foreach (var exclusion in exclusions)
				stripping.Exclusions.Remove(exclusion);

			stripping.Mode = mode;
		}

		var summary = report.summary;

		if (summary.result != BuildResult.Succeeded)
		{
			Debug.LogError($"[Fuluma] Profiling build {summary.result}: {summary.totalErrors} errors.");
			return false;
		}

		Debug.Log($"[Fuluma] Profiling build at {Path.GetFullPath(path)} " +
		          $"({summary.totalSize / (1024f * 1024f):F1} MB, {summary.totalTime.TotalSeconds:F0} s).");
		LogShaderSizes(report, path);
		return true;
	}

	/// <summary>
	/// Logs the packed size of every Fuluma shader in the build (the build report's packed assets) and the player file's
	/// size: what the kept variants cost on disk.
	/// </summary>
	private static void LogShaderSizes(BuildReport report, string path)
	{
		var text = new System.Text.StringBuilder("[Fuluma] Packed shader sizes:");
		ulong total = 0;
		foreach (var packed in report.packedAssets)
		{
			foreach (var content in packed.contents)
			{
				if (content.sourceAssetPath.Contains("com.saesentsessis.fuluma") == false && content.sourceAssetPath.Contains("Assets/root/") == false)
					continue;

				if (content.type != typeof(Shader) && content.type != typeof(ComputeShader))
					continue;

				total += content.packedSize;
				text.Append($" {Path.GetFileNameWithoutExtension(content.sourceAssetPath)} {content.packedSize / 1024f:F0} KB;");
			}
		}

		var playerSize = File.Exists(path) ? new FileInfo(path).Length : 0;
		Debug.Log($"{text} total {total / 1024f:F0} KB; player file {playerSize / (1024f * 1024f):F2} MB");
	}

	private static void RunFromCommandLine(Func<bool> build)
	{
		var succeeded = false;
		try
		{
			_matrixVariants = Array.IndexOf(Environment.GetCommandLineArgs(), MatrixVariantsArgument) >= 0;
			succeeded = build();
		}
		catch (Exception exception)
		{
			Debug.LogException(exception);
		}

		EditorApplication.Exit(succeeded ? 0 : 1);
	}

	/// <summary>
	/// Every Fuluma feature on a renderer asset gets the point light shader and the lookup table's two bake shaders where
	/// it has none, saved so the build references them (the dev renderer asset is restored from git afterwards).
	/// </summary>
	private static void AssignPointLightShaders()
	{
		var pointShader = Shader.Find("Hidden/Fuluma/Analytical/PointLight");
		var rasterShader = Shader.Find("Hidden/Fuluma/PointChordTableBake");
		ComputeShader computeShader = null;
		foreach (var guid in AssetDatabase.FindAssets("FulumaPointChordTableBake t:ComputeShader"))
			computeShader = AssetDatabase.LoadAssetAtPath<ComputeShader>(AssetDatabase.GUIDToAssetPath(guid));

		if (pointShader == null || rasterShader == null || computeShader == null)
			throw new InvalidOperationException("A point light or lookup table bake shader is missing.");

		foreach (var guid in AssetDatabase.FindAssets("t:UniversalRendererData"))
		{
			var renderer = AssetDatabase.LoadAssetAtPath<UnityEngine.Rendering.Universal.UniversalRendererData>(AssetDatabase.GUIDToAssetPath(guid));
			if (renderer == null)
				continue;

			foreach (var feature in renderer.rendererFeatures)
			{
				if (feature is not Saesentsessis.Fuluma.Rendering.URP.FulumaRenderFeature fuluma)
					continue;

				if (fuluma.PointLightShader == null)
					fuluma.PointLightShader = pointShader;
				if (fuluma.LookupTableRasterShader == null)
					fuluma.LookupTableRasterShader = rasterShader;
				if (fuluma.LookupTableComputeShader == null)
					fuluma.LookupTableComputeShader = computeShader;

				EditorUtility.SetDirty(fuluma);
				Debug.Log($"[Fuluma] {renderer.name}: point shader {fuluma.PointLightShader.name}, bake shaders {fuluma.LookupTableRasterShader.name} / {fuluma.LookupTableComputeShader.name}.");
			}
		}

		AssetDatabase.SaveAssets();
	}

	private static ShaderKeywordSchema Schema(string name) => (ShaderKeywordSchema)Type.GetType(FulumaKeywordsTypeName, true)!
		.GetField(name, BindingFlags.Public | BindingFlags.Static)!.GetValue(null);

	/// <summary>
	/// Denies every value of <paramref name="variants"/>' groups but the kept one, recording what it changed so the
	/// caller can undo it (the settings are the project's, never saved by this tool).
	/// </summary>
	/// <summary>
	/// The single-value DenyAllBut below with several kept values per group.
	/// </summary>
	private static void DenyAllBut(ShaderStrippingSettings stripping, ShaderKeywordSchema schema, (string group, int[] keep)[] variants,
		System.Collections.Generic.List<(int group, int value)> changed)
	{
		foreach (var (groupId, keep) in variants)
		{
			var group = schema.IndexOf(groupId);
			if (group < 0)
				throw new InvalidOperationException($"No keyword group '{groupId}' in {schema.Id}.");

			for (var value = 0; value < schema.Groups[group].Count; value++)
			{
				if (Array.IndexOf(keep, value) >= 0 || stripping.IsDenied(schema, group, value))
					continue;

				stripping.SetDenied(schema, group, value, true);
				changed.Add((group, value));
			}
		}

		Debug.Log($"[Fuluma] Profiling build keeps only the listed {schema.Id} variants ({changed.Count} values denied so far).");
	}

	private static void DenyAllBut(ShaderStrippingSettings stripping, ShaderKeywordSchema schema, (string group, int keep)[] variants,
		System.Collections.Generic.List<(int group, int value)> changed)
	{
		foreach (var (groupId, keep) in variants)
		{
			var group = schema.IndexOf(groupId);
			if (group < 0)
				throw new InvalidOperationException($"No keyword group '{groupId}' in {schema.Id}.");

			for (var value = 0; value < schema.Groups[group].Count; value++)
			{
				if (value == keep || stripping.IsDenied(schema, group, value))
					continue;

				stripping.SetDenied(schema, group, value, true);
				changed.Add((group, value));
			}
		}

		Debug.Log($"[Fuluma] Profiling build keeps only the listed {schema.Id} variants ({changed.Count} values denied so far).");
	}

	private static ShaderStrippingSettings GetFulumaStrippingSettings()
	{
		var type = Type.GetType(FulumaSettingsTypeName, true);
		var settings = type.BaseType!.GetProperty("instance", BindingFlags.Public | BindingFlags.Static)!.GetValue(null);
		var stripping = type.GetProperty("Stripping", BindingFlags.Public | BindingFlags.Instance)!.GetValue(settings);
		return (ShaderStrippingSettings)stripping;
	}

	/// <summary>
	/// Every loaded <typeparamref name="T"/>, inactive ones included (the overload without a sort mode exists from Unity
	/// 6000.7; the 2022.3 and 6000.0 profiling projects use this script too).
	/// </summary>
	private static T[] FindAll<T>() where T : UnityEngine.Object
#if UNITY_6000_7_OR_NEWER
		=> UnityEngine.Object.FindObjectsByType<T>(FindObjectsInactive.Include);
#else
		=> UnityEngine.Object.FindObjectsByType<T>(FindObjectsInactive.Include, FindObjectsSortMode.None);
#endif

	private static Camera FindMainCamera()
	{
		var cameras = FindAll<Camera>();
		foreach (var camera in cameras)
			if (camera.CompareTag("MainCamera"))
				return camera;

		return cameras.Length > 0 ? cameras[0] : null;
	}
}

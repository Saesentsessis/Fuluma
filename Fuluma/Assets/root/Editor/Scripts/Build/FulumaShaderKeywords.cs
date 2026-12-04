using Saesentsessis.Shaders.Stripping;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Editor.Build
{
#if UNITY_6000_5_OR_NEWER
	// Immutable: keyword schemas built once.
	[NoAutoStaticsCleanup]
#endif
	/// <summary>
	/// The keyword groups of Fuluma's shaders, as variant stripping sees them. Ids are stored in the project's settings:
	/// keep them, and list old ones as former ids when renaming. Keywords must match the shaders' <c>multi_compile_local</c>
	/// lines (a schema keyword the shader doesn't declare makes stripping keep everything, with a warning).
	/// </summary>
	internal static class FulumaShaderKeywords
	{
		public const string SpotLightShaderName = "Hidden/Fuluma/Analytical/SpotLight";
		public const string PointLightShaderName = "Hidden/Fuluma/Analytical/PointLight";
		public const string LightBufferShaderName = "Hidden/Fuluma/LightBuffer";

		public const int DepthTexture = 0;
		public const int DepthInputAttachment = 1;
		public const int DepthInputAttachmentMsaa = 2;
		public const int DepthLowResolution = 3;
		public const int DepthNone = 4;

		public const int StructuredBuffers = 0;
		public const int ConstantBuffers = 1;
		public const int LargeConstantBuffers = 2;

		public const int QualityAccurate = 0;
		public const int QualityFast = 1;

		public const int PointTableLookup = 0;
		public const int PointClosedForm = 1;

		public const int SpotProfileNone = 0;
		public const int SpotProfileMonochrome = 1;
		public const int SpotProfileTwoColor = 2;

		public static readonly KeywordGroup DepthSource = new("depthSource", "Scene Depth Source", new[]
		{
			KeywordValue.None("Depth texture"),
			// Renamed from URP's keywords, which URP's build stripper removes from every shader; settings saved with the
			// old names still apply.
			KeywordValue.Of("_FULUMA_DEPTH_INPUT_ATTACHMENT", "Depth input attachment", "_DEPTH_AS_INPUT_ATTACHMENT"),
			KeywordValue.Of("_FULUMA_DEPTH_INPUT_ATTACHMENT_MSAA", "Depth input attachment (MSAA)", "_DEPTH_AS_INPUT_ATTACHMENT_MSAA"),
			KeywordValue.Of("_DEPTH_LOW_RES", "Downsampled depth (light buffer)"),
			KeywordValue.Of("_DEPTH_NONE", "No scene depth")
		});

		// Every value is a keyword (multi_compile without "_"): a variant always has one of them.
		public static readonly KeywordGroup GpuBufferType = new("gpuBufferType", "GPU Buffer Type", new[]
		{
			KeywordValue.Of("_FULUMA_STRUCTURED_BUFFERS", "Structured buffers"),
			KeywordValue.Of("_FULUMA_CONSTANT_BUFFERS", "Constant buffers (16 KB windows)"),
			KeywordValue.Of("_FULUMA_CONSTANT_BUFFERS_LARGE", "Constant buffers (64 KB windows)")
		});

		public static readonly KeywordGroup ClipClass = new("clipClass", "Clip Boxes", new[]
		{
			KeywordValue.None("No clip boxes"),
			KeywordValue.Of("_FULUMA_CLIP_BOX_SINGLE", "One box"),
			KeywordValue.Of("_FULUMA_CLIP_BOX_PAIR", "Keep minus subtract"),
			KeywordValue.Of("_FULUMA_CLIP_BOX_UNION", "Two keeps"),
			KeywordValue.Of("_FULUMA_CLIP_BOX_EXCLUDE", "Two subtracts"),
			KeywordValue.Of("_FULUMA_CLIP_BOXES", "General (3-4 boxes)")
		});

		public static readonly KeywordGroup WideConePrecision = OnOff("wideConePrecision", "Wide Cone Precision", "_FULUMA_WIDE_CONES");

		public static readonly KeywordGroup ScatteringPhase = new("scatteringPhase", "Scattering Phase", new[]
		{
			KeywordValue.None("Isotropic"),
			KeywordValue.Of("_FULUMA_PHASE_HG", "Henyey-Greenstein")
		});

		public static readonly KeywordGroup DistanceFalloff = new("distanceFalloff", "Distance Falloff", new[]
		{
			KeywordValue.None("Range Scaled"),
			KeywordValue.Of("_FULUMA_FALLOFF_UNITY", "Unity")
		});

		/// <summary>
		/// Whether a point light's profile draws with a two-color gradient (culling draws those lights apart).
		/// </summary>
		public static readonly KeywordGroup PointLightProfileColor = new("pointLightProfileColor", "Point Light Profile Color", new[]
		{
			KeywordValue.None("Monochrome"),
			KeywordValue.Of("_FULUMA_2COLOR_GRADIENT_PROFILE", "Two-color gradient")
		});

		/// <summary>
		/// The point light lookup table's column layout (<c>FulumaRenderFeature.LookupTableAccuracy</c>).
		/// </summary>
		public static readonly KeywordGroup PointLightLookupAccuracy = new("lookupTableAccuracy", "Point Light Lookup Accuracy", new[]
		{
			KeywordValue.None("Sqrt Chord Columns"),
			KeywordValue.Of("_FULUMA_ACCURATE_CHORD_COLUMNS", "Accurate Chord Columns")
		});

		/// <summary>
		/// The shading quality of a proxy LOD (<c>SpotLightProxyDescriptor.Quality</c>).
		/// </summary>
		public static readonly KeywordGroup SpotLightQuality = new("spotLightQuality", "Spot Light Quality", new[]
		{
			KeywordValue.None("Accurate"),
			KeywordValue.Of("_FULUMA_ONE_SAMPLE", "Fast")
		});

		/// <summary>
		/// The spot lights' inner cone from the shared lookup table (<c>FulumaRenderFeature.UseSpotLightLookupTable</c>).
		/// </summary>
		public static readonly KeywordGroup SpotLightLookupTable = new("spotLightLookupTable", "Spot Light Lookup Table", new[]
		{
			KeywordValue.None("Off"),
			KeywordValue.Of("_FULUMA_SPOT_INNER_TABLE", "Inner Cone")
		});

		/// <summary>
		/// The shading quality of a point light proxy LOD (<c>PointLightProxyDescriptor.Quality</c>): only the closed form
		/// under Henyey-Greenstein scattering reads it.
		/// </summary>
		public static readonly KeywordGroup PointLightQuality = new("pointLightQuality", "Point Light Quality", new[]
		{
			KeywordValue.None("Accurate"),
			KeywordValue.Of("_FULUMA_ONE_SAMPLE", "Fast")
		});

		/// <summary>
		/// Unprofiled point lights through the shared lookup table or in closed form
		/// (<c>FulumaRenderFeature.UsePointLightLookupTable</c> off).
		/// </summary>
		public static readonly KeywordGroup PointLightLookupTable = new("pointLightLookupTable", "Point Light Lookup Table", new[]
		{
			KeywordValue.None("Table"),
			KeywordValue.Of("_FULUMA_POINT_CLOSED_FORM", "Closed Form")
		});

		/// <summary>
		/// Profiled spot lights (<c>LightStore.SetProfile</c>, with <c>FulumaRenderFeature.UseSpotLightProfiles</c>), drawn
		/// through the lookup table, and those whose profile has a two-color gradient (with
		/// <c>FulumaRenderFeature.UseSpotLightProfileColors</c>).
		/// </summary>
		public static readonly KeywordGroup SpotLightProfile = new("spotLightProfile", "Spot Light Profile", new[]
		{
			KeywordValue.None("Unprofiled"),
			KeywordValue.Of("_FULUMA_SPOT_PROFILE", "Profiled"),
			KeywordValue.Of("_FULUMA_SPOT_PROFILE_2COLOR", "Profiled Two-Color")
		});

		public static readonly KeywordGroup Upsample = new("upsample", "Light Buffer Upsample", new[]
		{
			KeywordValue.None("Bilinear"),
			KeywordValue.Of("_FULUMA_CHECKERBOARD", "Depth Aware")
		});

		/// <summary>
		/// Where the light buffer's downsample and depth-aware composite read scene depth.
		/// </summary>
		public static readonly KeywordGroup LightBufferDepth = new("lightBufferDepth", "Light Buffer Scene Depth", new[]
		{
			KeywordValue.None("Given texture"),
			KeywordValue.Of("_FULUMA_CAMERA_DEPTH_TEXTURE", "URP depth texture (Compatibility Mode)")
		});

		public static readonly ShaderKeywordSchema SpotLight = new("spotLight", SpotLightShaderName, "Spot Light Shader", new[]
		{
			DepthSource, ClipClass, WideConePrecision, ScatteringPhase, DistanceFalloff, GpuBufferType,
			SpotLightQuality, SpotLightLookupTable, SpotLightProfile
		});

		// The phase and quality only matter for the closed form (the chord table holds the phase); the profile color and column
		// layout only for the table (FulumaShaderStrippingSource.PointLightPatterns keeps each path's own combinations).
		public static readonly ShaderKeywordSchema PointLight = new("pointLight", PointLightShaderName, "Point Light Shader", new[]
		{
			DepthSource, ClipClass, GpuBufferType, PointLightProfileColor,
			PointLightLookupAccuracy, PointLightLookupTable, ScatteringPhase, PointLightQuality
		});

		public static readonly ShaderKeywordSchema LightBuffer = new("lightBuffer", LightBufferShaderName, "Light Buffer Shader", new[]
		{
			Upsample, LightBufferDepth
		});

		private static KeywordGroup OnOff(string id, string displayName, string keyword)
			=> new(id, displayName, new[] { KeywordValue.None("Off"), KeywordValue.Of(keyword, "On") });
	}
}

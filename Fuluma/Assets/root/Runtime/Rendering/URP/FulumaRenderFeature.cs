using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Rendering.Buffers;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Utils;
using Saesentsessis.Rendering.Capabilities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// URP renderer feature that draws the fake volumetric spot lights of one <see cref="LightStore"/>: per camera it
	/// culls them on the CPU and draws them additively with an analytical shader, at full resolution or through a
	/// downsampled light buffer.
	/// </summary>
	/// <remarks>
	/// Add it to a Universal Renderer. Some property setters recreate the feature's passes; each property says which. The
	/// rebuild is deferred to the start of the next frame's rendering (right before the lights are uploaded, before any
	/// camera), so several such changes in a row rebuild once; anything that needs the passes before that (a camera, the
	/// pass accessors, <see cref="ActiveGpuBufferType"/>) rebuilds them first. Values are corrected at once.
	/// </remarks>
	public class FulumaRenderFeature : ScriptableRendererFeature
	{
		/// <summary>
		/// The features a new render feature starts with: everything except <see cref="FidelityFeatures.WideConePrecision"/>.
		/// </summary>
		public const FidelityFeatures DefaultFidelityFeatures = FidelityFeatures.SceneDepth | FidelityFeatures.ClipBoxes
		                                                         | FidelityFeatures.NearPlaneFade | FidelityFeatures.SpotLightLods
		                                                         | FidelityFeatures.PointLightLods | LookupAndProfileFeatures;

		/// <summary>
		/// Every fidelity feature; serialized bits outside it are dropped.
		/// </summary>
		internal const FidelityFeatures AllFidelityFeatures = FidelityFeatures.SceneDepth | FidelityFeatures.ClipBoxes
		                                                    | FidelityFeatures.NearPlaneFade | FidelityFeatures.SpotLightLods
		                                                    | FidelityFeatures.WideConePrecision | FidelityFeatures.PointLightLods
		                                                    | LookupAndProfileFeatures;

		/// <summary>
		/// The lookup table and light profile features: each applies from the next frame, without rebuilding the passes.
		/// </summary>
		private const FidelityFeatures LookupAndProfileFeatures = FidelityFeatures.SpotLightLookupTable
		                                                          | FidelityFeatures.PointLightLookupTable
		                                                          | FidelityFeatures.SpotLightProfiles
		                                                          | FidelityFeatures.SpotLightProfileColors
		                                                          | FidelityFeatures.PointLightProfiles
		                                                          | FidelityFeatures.PointLightProfileColors;

		private const string DefaultSpotLightShaderName = "Hidden/Fuluma/Analytical/SpotLight";
		private const string DefaultPointLightShaderName = "Hidden/Fuluma/Analytical/PointLight";
		private const float DefaultLightIntensity = 1f;
		private const float DefaultNearPlaneFadeDistance = 0.5f;
		private const float MinNearPlaneFadeDistance = 0.001f;
		private const float DefaultScatteringAnisotropy = 0.7f;
		private const float MaxScatteringAnisotropy = 0.95f;

#if UNITY_EDITOR && !UNITY_6000_0_OR_NEWER
		/// <summary>
		/// Unity 2022.3 Editor: whether Unity has finished loading scripts since the last domain load. Before that, Burst's
		/// Editor compiler isn't initialized, and the first call of a Burst function (building the proxy mesh through
		/// MeshGen) crashes the Editor; URP creates its renderers, and so this feature, while Unity loads its assets at
		/// startup. Set by the first deferred <see cref="Create"/>; a domain load resets it.
		/// </summary>
		private static bool _scriptsLoaded;
#endif

		/// <summary>
		/// <paramref name="value"/> clamped to [min, max], or <paramref name="fallback"/> when it isn't finite.
		/// </summary>
		private static float ClampFinite(float value, float min, float max, float fallback)
			=> math.isfinite(value) ? math.clamp(value, min, max) : fallback;

		// A defined value, else the default: the setters and Create never keep a value outside the enum (a cast from an
		// int, a stale serialized value).

		private static ScatteringPhase Defined(ScatteringPhase value)
			=> (uint)value > (uint)ScatteringPhase.HenyeyGreenstein ? ScatteringPhase.Isotropic : value;

		private static DistanceFalloff Defined(DistanceFalloff value)
			=> (uint)value > (uint)DistanceFalloff.Unity ? DistanceFalloff.RangeScaled : value;

		private static LampGlare Defined(LampGlare value) => (uint)value > (uint)LampGlare.Point ? LampGlare.None : value;

		private static LightBufferTiming Defined(LightBufferTiming value)
			=> (uint)value > (uint)LightBufferTiming.BeforeOpaques ? LightBufferTiming.Auto : value;

		private static LookupTableStrategy Defined(LookupTableStrategy value)
			=> (uint)value > (uint)LookupTableStrategy.LeastMemory ? LookupTableStrategy.FewerRebuilds : value;

		private static LightBufferUpsample Defined(LightBufferUpsample value)
			=> (uint)value > (uint)LightBufferUpsample.Bilinear ? LightBufferUpsample.DepthAware : value;

		private static LightBufferLights Defined(LightBufferLights value)
			=> (uint)value > (uint)LightBufferLights.LargeOnly ? LightBufferLights.All : value;

		/// <summary>
		/// A camera rendering into a depth-only texture (shadow or depth captures).
		/// </summary>
		private static bool RendersDepthOnly(Camera camera)
		{
			var target = camera.targetTexture;
			return target != null && target.format == RenderTextureFormat.Depth;
		}

		[Tooltip("When in URP's frame the lights are drawn (default: after the skybox, so the sky doesn't cover the glow). With Light Buffer Timing, part of a downsampled light buffer is recorded after URP's prepasses instead.")]
		[SerializeField] private RenderPassEvent @event = RenderPassEvent.AfterRenderingSkybox;

		[InspectorSection("Lights", expandedByDefault: true)]
		[Tooltip("Store whose fake lights this feature draws. Empty: the default store, where fake light components register unless they name a store of their own. Lights in any other store need a feature of their own that uses that store.")]
		[SerializeField] private LightStore overrideStore;

		[Tooltip("Cameras draw this feature's fake lights only if their culling mask includes one of these layers, as if the lights lived on them. Preview cameras never draw them.")]
		[SerializeField] private LayerMask cameraLayers = ~0;

		[Tooltip("Global multiplier on the brightness of every fake light this feature draws, whatever its type. 0 skips the feature entirely: no culling, no passes.")]
		[SerializeField, Min(0f)] private float lightIntensity = DefaultLightIntensity;

		[InspectorSection("Scattering")]
		[Tooltip("How the haze scatters light toward the camera. Isotropic: equally in every direction, a beam looks the same from every side. Henyey-Greenstein: mostly onward (as real haze does), so beams look faint from the side and bright when looking toward their lamp.")]
		[SerializeField] private ScatteringPhase scatteringPhase = ScatteringPhase.Isotropic;

		[Tooltip("Henyey-Greenstein only: how strongly the haze scatters onward (the mean cosine of the scattering angle). 0 scatters equally in every direction; toward 1 nearly all light keeps its direction (beams only show when looking toward their lamp). Above 0.8 the glow toward the lamp gets less accurate.")]
		[SerializeField, Range(0f, MaxScatteringAnisotropy)] private float scatteringAnisotropy = DefaultScatteringAnisotropy;

		[Tooltip("How the glow fades with the distance from the lamp. Range Scaled: inverse square scaled by the light's range, so a light looks the same at any size. Unity: as URP's lights, inverse square in world units with URP's fade toward the range; the intensity means what a Unity Light's does (an isotropic beam glows with the Light's attenuation summed along the view ray).")]
		[SerializeField] private DistanceFalloff distanceFalloff = DistanceFalloff.RangeScaled;

		[Tooltip("How bright a light gets at its lamp. None: the lamp has a small size (2% of the range), keeping the glow next to it finite. Point: a point lamp, glaring where rays pass close to it.")]
		[SerializeField] private LampGlare lampGlare = LampGlare.None;

		[InspectorSection("Fidelity")]
		[Tooltip("Optional parts of the rendering, each trading quality against cost. Scene Depth: geometry hides the glow and stops it at surfaces (off: glow shows through everything, no depth reads). Clip Boxes: lights are limited by their FakeLightClipBoxes (free while the store has none). Near Plane Fade: hides the hard edge the near plane cuts through a light the camera is at. Wide Cone Precision: exact glow near the axis of lights wider than about 160 degrees (a few more instructions on every light). Spot Light LODs / Point Light LODs: proxy mesh LOD per light by screen size (off: always LOD0). Spot Light Lookup Table: Accurate spot lights' inner cones from the lookup table (off: their quadrature). Point Light Lookup Table: unprofiled point lights through the lookup table (off: closed form). Spot / Point Light Profiles: lights draw with their light profile (off: like unprofiled lights; builds strip the profiled variants). Spot / Point Light Profile Colors: two-color profiles draw their gradient (off: monochrome; builds strip the two-color variants).")]
		[SerializeField] private FidelityFeatures fidelityFeatures = DefaultFidelityFeatures;

		[Tooltip("Distance past the near clipping plane (along the view direction) over which the glow fades in.")]
		[SerializeField, Min(MinNearPlaneFadeDistance)] private float nearPlaneFadeDistance = DefaultNearPlaneFadeDistance;

		[InspectorSection("Memory")]
		[Tooltip("GPU buffers that per-frame data (dynamic lights' transforms, dynamic clip boxes) rotates through, used when the store's GPU buffers are first created. Each frame writes the next one, so the GPU can still read the frames before. 3 covers a GPU running one to two frames behind; 2 saves memory where the GPU runs at most one frame behind; 1 rewrites the buffer the GPU may still be reading (a stall, or moving lights and boxes a frame off), fine without dynamic lights or boxes.")]
		[SerializeField, Range(LightGpuMirror.MinimumRingLength, LightGpuMirror.MaximumRingLength)]
		private int dynamicBufferCount = LightGpuMirror.DefaultRingLength;

		[Tooltip("How the light data reaches the shader. Auto: constant buffers on OpenGL ES 3, OpenGL Core and Switch, structured buffers elsewhere, each falling back to the other. Prefer Structured: structured buffers wherever the device has them in vertex shaders, else constant buffers. Constant: constant buffers only. The type in use is ActiveGpuBufferType.")]
		[SerializeField] private GpuBufferType gpuBufferType = GpuBufferType.Auto;

		[InspectorSection("Spot Lights")]
		[Tooltip("Proxy mesh LODs for spot lights, picked per light by its size on screen. The built-in set is used when left empty.")]
		[SerializeField] private SpotLightProxyArrayDescriptor spotLightDescriptor;

		[Tooltip("Most fake spot lights drawn per camera, static and dynamic together. Visible lights past it are skipped, with a warning.")]
		[SerializeField, Min(1)] private int maxSpotLights = FulumaSpotLightRenderPass.DefaultMaxVisibleLights;

		[Tooltip("Initial capacity, in spot lights, of the store's GPU buffers (used when they are first created). They grow when needed.")]
		[SerializeField, Min(1), ByteSize(0, SpotLightGpuSection.GpuBytesPerLight, LightGpuMirror.MinimumCapacity, roundUpToPowerOfTwo: true,
			 gpuBytesPerItemPerBuffer: SpotLightGpuSection.GpuBytesPerLightPerRingBuffer, bufferCountField: nameof(dynamicBufferCount))]
		private int spotLightBufferSize = 256;

		[Tooltip("Hidden/Fuluma/Analytical/SpotLight by default (filled in by the Editor when empty, so builds include it).")]
		[SerializeField] private Shader spotLightShader;

		[InspectorSection("Point Lights")]
		[Tooltip("Proxy mesh LODs for point lights, picked per light by its size on screen. The built-in set is used when left empty.")]
		[SerializeField] private PointLightProxyArrayDescriptor pointLightDescriptor;

		[Tooltip("Most fake point lights drawn per camera, static and dynamic together. Visible lights past it are skipped, with a warning.")]
		[SerializeField, Min(1)] private int maxPointLights = FulumaPointLightRenderPass.DefaultMaxVisibleLights;

		[Tooltip("Initial capacity, in point lights, of the store's GPU buffers (used when they are first created). They grow when needed.")]
		[SerializeField, Min(1), ByteSize(0, PointLightGpuSection.GpuBytesPerLight, LightGpuMirror.MinimumCapacity, roundUpToPowerOfTwo: true,
			 gpuBytesPerItemPerBuffer: PointLightGpuSection.GpuBytesPerLightPerRingBuffer, bufferCountField: nameof(dynamicBufferCount))]
		private int pointLightBufferSize = 256;

		[Tooltip("Hidden/Fuluma/Analytical/PointLight by default (filled in by the Editor when empty, so builds include it).")]
		[SerializeField] private Shader pointLightShader;

		[InspectorSection("Lookup Table")]
		[Tooltip("Rows of the lookup table (a pre-integrated chord table: two texture fetches per light and ray, whatever the phase or profile) that point lights (with the Point Light Lookup Table fidelity feature every one, else the profiled ones), profiled spot lights and, with the Spot Light Lookup Table fidelity feature, the spot lights' inner cones draw through; it is always twice as wide. More rows are more accurate; each slice (one per scattering model or light profile in use) costs rows x rows x 8 bytes and a rebake whenever the scattering settings change.")]
		[SerializeField, Range(PointLightChordTable.MinRows, PointLightChordTable.MaxRows)] private int lookupTableRows = PointLightChordTable.Rows;

		[Tooltip("How the lookup table is baked: compute shader, a full-screen triangle (devices without compute shaders), or a CPU job. Each falls back to the next one when the device can't do it.")]
		[SerializeField] private LookupTableBaking lookupTableBaking = LookupTableBaking.PreferGpuCompute;

		[Tooltip("How the lookup table lays out its columns, each row along its own chord through the light. Sqrt Chord Columns (default): the cheapest shading, accurate from every viewpoint (rays very close to a Point lamp glare are a little less accurate). Accurate Chord Columns: denser at the ray's closest point to the lamp, also accurate there, for about a fifth more point light shading. Changing it rebakes the table.")]
		[SerializeField] private PointLightLookupAccuracy lookupTableAccuracy = PointLightLookupAccuracy.SqrtChordColumns;

		[Tooltip("Seconds a table slice (a light profile, or the Scattering settings) stays after the last light using it is gone (0: freed at the next frame). Lights that come back within it reuse the slice without a rebake.")]
		[SerializeField, Min(0f)] private float lookupTableReleaseDelay = FulumaPointLightRenderPass.DefaultLightProfileReleaseDelay;

		[Tooltip("How the lookup table's slice count follows the slices in use. Fewer Rebuilds: doubles when full and keeps free slices for the next ones, shrinks only at a quarter use (up to twice the memory). Least Memory: exactly the slices in use, recreated on every change. Features sharing a table: Fewer Rebuilds wins.")]
		[SerializeField] private LookupTableStrategy lookupTableStrategy = LookupTableStrategy.FewerRebuilds;

		[Tooltip("FulumaPointChordTableBake, the lookup table's compute bake (filled in by the Editor when empty, so builds include it).")]
		[SerializeField] private ComputeShader lookupTableComputeShader;

		[Tooltip("Hidden/Fuluma/PointChordTableBake, the lookup table's full-screen triangle bake (filled in by the Editor when empty, so builds include it).")]
		[SerializeField] private Shader lookupTableRasterShader;

		[InspectorSection("Clip Boxes")]
		[Tooltip("Most pieces a clipped light's ray is integrated in. Each piece costs one more integration on the pixels that have it; past the limit, further pieces merge into the last one (the gaps between them glow). 3 covers rooms with one cut-out; 5 is exact for any 4 boxes.")]
		[SerializeField, Range(FulumaSpotLightRenderPass.MinClipBoxPieces, FulumaSpotLightRenderPass.MaxClipBoxPieces)]
		private int clipBoxPieceLimit = FulumaSpotLightRenderPass.MinClipBoxPieces;

		[Tooltip("Initial capacity, in clip boxes, of the store's GPU box buffers (used when they are first created). They grow when needed.")]
		[SerializeField, Min(1), ByteSize(0, ClipBoxGpuSection.GpuBytesPerClipBox, ClipBoxGpuSection.MinimumCapacity, roundUpToPowerOfTwo: true,
			 gpuBytesPerItemPerBuffer: ClipBoxGpuSection.GpuBytesPerClipBoxPerRingBuffer, bufferCountField: nameof(dynamicBufferCount))]
		private int clipBoxBufferSize = ClipBoxGpuSection.MinimumCapacity;

		[InspectorSection("Light Buffer")]
		[Tooltip("Resolution the lights are shaded at, as a fraction of the camera's width and height (0.5 = a quarter of the pixels). Below 1 they draw into a smaller buffer that is then upscaled onto the camera; the buffer reads the camera's depth attachment directly, and URP's depth texture only with MSAA. 1 draws straight onto the camera.")]
		[SerializeField, Range(LightBufferScaling.Min, LightBufferScaling.Full)] private float lightBufferScale = 0.5f;

		[Tooltip("Which lights a downsampled light buffer shades. All: every light. Large Only: lights at least 'Large Light Screen Size' on screen, and lights the camera is inside of; smaller lights draw at full resolution (one more pass; consider All on tile-based mobile GPUs).")]
		[SerializeField] private LightBufferLights lightBufferLights = LightBufferLights.All;

		[Tooltip("Large Only: a light's bounding-sphere diameter as a fraction of the screen height from which it is shaded in the downsampled buffer.")]
		[SerializeField, Range(LightBufferScaling.MinLargeLightScreenSize, 1f)] private float largeLightScreenSize = LightBufferScaling.DefaultLargeLightScreenSize;

		[Tooltip("How a downsampled light buffer is upscaled. Depth-aware keeps glow from bleeding over nearer geometry (3 texture reads per pixel, 6 at depth edges); bilinear is cheapest (1).")]
		[SerializeField] private LightBufferUpsample lightBufferUpsample = LightBufferUpsample.DepthAware;

		[Tooltip("Downsampled light buffer only: when it is shaded. Before the opaques (from URP's depth prepass) only the composite runs after them, so on tile-based mobile GPUs URP's opaque and transparent passes stay one render pass instead of storing and reloading the camera's color and depth around the buffer (2-7% of the frame on Mali). Auto: before the opaques when the renderer's settings make URP render a depth prepass anyway (Depth Texture Mode 'Force Prepass' with a depth texture, depth priming), else after; never adds a prepass. Auto can't see prepasses other features cause (SSAO, depth normals): with those, choose Before Opaques. Without any prepass, Before Opaques makes URP add one, which draws every opaque object twice and costs about what it saves.")]
		[SerializeField] private LightBufferTiming lightBufferTiming = LightBufferTiming.Auto;

		[Tooltip("Hidden/Fuluma/LightBuffer by default (filled in by the Editor when empty, so builds include it). Only used with a downsampled light buffer.")]
		[SerializeField] private Shader lightBufferShader;

		// GPU culling isn't implemented yet (PreferGpu falls back to the CPU): kept serialized, hidden until it is.
		[SerializeField, HideInInspector] private Shader cullingShader;

		[SerializeField, HideInInspector] private CullingBackend cullingBackend = CullingBackend.PreferGpu;

		/// <summary>
		/// Compatibility path: what the passes share about the camera being rendered, reset per camera in
		/// <see cref="AddRenderPasses"/> (the RenderGraph path keeps it in URP's <c>frameData</c>).
		/// </summary>
		private readonly FulumaCameraContext _compatibilityContext = new();

		/// <summary>
		/// Tests only: an empty shader field stays empty (no default shader assigned or found), so a missing shader can
		/// be tested in the Editor. Takes effect at the next <see cref="Create"/>.
		/// </summary>
		[System.NonSerialized] internal bool KeepEmptyShadersForTests;

		private FulumaSpotLightRenderPass _spotLightRenderPass;

		/// <summary>
		/// <see cref="GpuBufferType"/> resolved for this device by the last <see cref="Create"/> (both light passes resolve
		/// the same setting on the same device).
		/// </summary>
		private GpuBufferStorage _bufferStorage;
		private FulumaPointLightRenderPass _pointLightRenderPass;

		/// <summary>
		/// The downsampled light buffer every light pass draws into; null at full resolution.
		/// </summary>
		private FulumaLightBufferPass _lightBufferPass;

		private bool _forceGeneralClipVariant;
		private bool _profiledFastAsAccurate;
		private bool _forceSmallConstantWindow;

		/// <summary>
		/// True while <see cref="OnValidate"/> runs <see cref="Create"/>, where the replaced pass can't be destroyed at once.
		/// </summary>
		[System.NonSerialized] private bool _validating;

#if UNITY_EDITOR
		/// <summary>
		/// The settings the passes were last built (<see cref="Create"/>) or updated (<see cref="OnValidate"/>) with: an
		/// Inspector edit rebuilds the passes only when a setting that shapes them changed.
		/// </summary>
		[System.NonSerialized] private FulumaRenderFeatureSettings _appliedSettings;
#endif

		/// <summary>
		/// Whether <see cref="AddRenderPasses"/> already looked for this feature's renderer data again (once per pass: on
		/// URP 14 the lookup scans every loaded object and allocates).
		/// </summary>
		[System.NonSerialized] private bool _rendererDataRetried;

		/// <summary>
		/// A setter changed what the passes are built from: <see cref="Create"/> runs at the start of the next frame's
		/// rendering (<see cref="GpuUploadEvents.BeforeUpload"/>, or <see cref="RenderPipelineManager.beginContextRendering"/>
		/// when no light is uploaded) or when the passes are needed first.
		/// </summary>
		[System.NonSerialized] private bool _recreatePending;

		/// <summary>
		/// The optional rendering features in use. Setting it applies only what changed: Scene Depth, the LOD, lookup table
		/// and light profile features from the next frame, the others immediately. None recreates the passes.
		/// </summary>
		public FidelityFeatures FidelityFeatures
		{
			get => fidelityFeatures;
			set
			{
				// Unknown bits are dropped, as Create would.
				value &= AllFidelityFeatures;
				var changed = fidelityFeatures ^ value;
				if (changed == FidelityFeatures.None)
					return;

				fidelityFeatures = value;
				ApplyFidelityFeatures(changed);
			}
		}

		/// <summary>
		/// Whether lights are limited by their clip boxes (<see cref="FidelityFeatures.ClipBoxes"/>). Applies immediately.
		/// </summary>
		public bool UseClipBoxes
		{
			get => IsUsing(FidelityFeatures.ClipBoxes);
			set => SetFidelityFeature(FidelityFeatures.ClipBoxes, value);
		}

		/// <summary>
		/// Most pieces a clipped light's ray is integrated in (3 to 5). Applies immediately.
		/// </summary>
		public int ClipBoxPieceLimit
		{
			get => clipBoxPieceLimit;
			set
			{
				clipBoxPieceLimit = math.clamp(value, FulumaSpotLightRenderPass.MinClipBoxPieces, FulumaSpotLightRenderPass.MaxClipBoxPieces);
				_spotLightRenderPass?.SetClipBoxes(IsUsing(FidelityFeatures.ClipBoxes), clipBoxPieceLimit);
				_pointLightRenderPass?.SetClipBoxes(IsUsing(FidelityFeatures.ClipBoxes), clipBoxPieceLimit);
			}
		}

		/// <summary>
		/// Whether the glow fades out where the near clipping plane cuts a light's volume
		/// (<see cref="FidelityFeatures.NearPlaneFade"/>). Applies immediately.
		/// </summary>
		public bool UseNearPlaneFade
		{
			get => IsUsing(FidelityFeatures.NearPlaneFade);
			set => SetFidelityFeature(FidelityFeatures.NearPlaneFade, value);
		}

		/// <summary>
		/// Distance past the near clipping plane over which the glow fades in. Applies immediately.
		/// </summary>
		public float NearPlaneFadeDistance
		{
			get => nearPlaneFadeDistance;
			set
			{
				nearPlaneFadeDistance = ClampFinite(value, MinNearPlaneFadeDistance, float.MaxValue, DefaultNearPlaneFadeDistance);
				_spotLightRenderPass?.SetNearPlaneFade(IsUsing(FidelityFeatures.NearPlaneFade), nearPlaneFadeDistance);
				_pointLightRenderPass?.SetNearPlaneFade(IsUsing(FidelityFeatures.NearPlaneFade), nearPlaneFadeDistance);
			}
		}

		/// <summary>
		/// Whether the lights use the cancellation-free cone intersection (<see cref="FidelityFeatures.WideConePrecision"/>).
		/// Applies immediately.
		/// </summary>
		public bool UseWideConePrecision
		{
			get => IsUsing(FidelityFeatures.WideConePrecision);
			set => SetFidelityFeature(FidelityFeatures.WideConePrecision, value);
		}

		/// <summary>
		/// Global multiplier on the brightness of every fake light this feature draws, whatever its type; at least 0.
		/// Applies immediately. At 0 the feature does no work at all: no culling, no passes for any camera.
		/// </summary>
		public float LightIntensity
		{
			get => lightIntensity;
			set
			{
				lightIntensity = ClampFinite(value, 0f, float.MaxValue, DefaultLightIntensity);
				_spotLightRenderPass?.SetIntensity(lightIntensity);
				_pointLightRenderPass?.SetIntensity(lightIntensity);
			}
		}

		/// <summary>
		/// How the haze scatters light toward the camera (a shader variant per value). Applies immediately.
		/// </summary>
		public ScatteringPhase ScatteringPhase
		{
			get => scatteringPhase;
			set
			{
				scatteringPhase = Defined(value);
				ApplyScattering();
			}
		}

		/// <summary>
		/// How strongly the haze scatters onward with <see cref="URP.ScatteringPhase.HenyeyGreenstein"/>: the mean cosine
		/// of the scattering angle, 0 (every direction alike) to 0.95. Above 0.8 the glow toward the lamp gets less
		/// accurate (the worst view ray is off by up to about a third at 0.9). Applies immediately.
		/// </summary>
		public float ScatteringAnisotropy
		{
			get => scatteringAnisotropy;
			set
			{
				scatteringAnisotropy = ClampFinite(value, 0f, MaxScatteringAnisotropy, DefaultScatteringAnisotropy);
				ApplyScattering();
			}
		}

		/// <summary>
		/// How the glow fades with the distance from the lamp (a shader variant per value). Applies immediately.
		/// </summary>
		public DistanceFalloff DistanceFalloff
		{
			get => distanceFalloff;
			set
			{
				distanceFalloff = Defined(value);
				ApplyScattering();
			}
		}

		/// <summary>
		/// How bright a light gets at its lamp (a shader variant per value). Applies immediately.
		/// </summary>
		public LampGlare LampGlare
		{
			get => lampGlare;
			set
			{
				lampGlare = Defined(value);
				ApplyScattering();
			}
		}

		/// <summary>
		/// Shader the spot lights are drawn with; null means the default (<c>Hidden/Fuluma/Analytical/SpotLight</c>).
		/// Applies from the next camera (recreates the passes only when the spot pass has no shader to swap).
		/// </summary>
		public Shader SpotLightShader
		{
			get => spotLightShader;
			set
			{
				if (value == spotLightShader)
					return;

				spotLightShader = value;
				ApplyLightShaders();
			}
		}

		/// <summary>
		/// Whether each light gets a proxy LOD by its screen size (<see cref="FidelityFeatures.SpotLightLods"/>); off draws
		/// every light with LOD0 (and culls faster). Applies from the next camera.
		/// </summary>
		public bool UseSpotLightLods
		{
			get => IsUsing(FidelityFeatures.SpotLightLods);
			set => SetFidelityFeature(FidelityFeatures.SpotLightLods, value);
		}

		/// <summary>
		/// Shader the point lights are drawn with; null means the default (<c>Hidden/Fuluma/Analytical/PointLight</c>).
		/// Applies from the next camera (recreates the passes only when the point pass has no shader to swap).
		/// </summary>
		public Shader PointLightShader
		{
			get => pointLightShader;
			set
			{
				if (value == pointLightShader)
					return;

				pointLightShader = value;
				ApplyLightShaders();
			}
		}

		/// <summary>
		/// Point lights drawn without a profile (none set, or <see cref="UsePointLightProfiles"/> off) draw through the
		/// shared lookup table (<see cref="FidelityFeatures.PointLightLookupTable"/>, default on), else in closed form
		/// (<c>_FULUMA_POINT_CLOSED_FORM</c>: no table slice for them; exact with isotropic scattering, Henyey-Greenstein adds
		/// a quadrature of 3 nodes, in a rational variable on Accurate LODs and in phi on Fast ones). Profiled point lights always draw through the table.
		/// Applies from the next frame.
		/// </summary>
		public bool UsePointLightLookupTable
		{
			get => IsUsing(FidelityFeatures.PointLightLookupTable);
			set => SetFidelityFeature(FidelityFeatures.PointLightLookupTable, value);
		}

		/// <summary>
		/// Whether point lights draw with their light profile (<see cref="FidelityFeatures.PointLightProfiles"/>, default
		/// on; <see cref="LightStore.SetProfile"/>). Off: profiled point lights draw like unprofiled ones. Applies from the
		/// next frame.
		/// </summary>
		public bool UsePointLightProfiles
		{
			get => IsUsing(FidelityFeatures.PointLightProfiles);
			set => SetFidelityFeature(FidelityFeatures.PointLightProfiles, value);
		}

		/// <summary>
		/// Whether point light profiles with a two-color gradient draw it (<see cref="FidelityFeatures.PointLightProfileColors"/>,
		/// default on; it needs <see cref="UsePointLightProfiles"/>). Off: they draw monochrome. Applies from the next frame.
		/// </summary>
		public bool UsePointLightProfileColors
		{
			get => IsUsing(FidelityFeatures.PointLightProfileColors);
			set => SetFidelityFeature(FidelityFeatures.PointLightProfileColors, value);
		}

		/// <summary>
		/// Whether each point light gets a proxy LOD by its screen size (<see cref="FidelityFeatures.PointLightLods"/>);
		/// off draws every point light with LOD0 (and culls faster). Applies from the next camera.
		/// </summary>
		public bool UsePointLightLods
		{
			get => IsUsing(FidelityFeatures.PointLightLods);
			set => SetFidelityFeature(FidelityFeatures.PointLightLods, value);
		}

		/// <summary>
		/// Proxy LODs of the point lights; null means the built-in set. Changing it recreates the passes.
		/// </summary>
		public PointLightProxyArrayDescriptor PointLightDescriptor
		{
			get => pointLightDescriptor;
			set
			{
				if (value == pointLightDescriptor)
					return;

				pointLightDescriptor = value;
				RequestRecreate();
			}
		}

		/// <summary>
		/// Rows of the shared chord lookup table the point lights and spot inner cones draw through (a pre-integrated table,
		/// docs/dev/LookupTextures.md, one slice per scattering model or light profile in use); the table is always twice as wide, so its resolution is one number. Applies from the
		/// next camera that draws (the texture is recreated and rebaked).
		/// </summary>
		public int LookupTableRows
		{
			get => lookupTableRows;
			set
			{
				lookupTableRows = PointLightChordTable.ClampRows(value);
				ApplyScattering();
			}
		}

		/// <summary>
		/// How the lookup table lays out its columns (<see cref="Rendering.Lookup.PointLightLookupAccuracy"/>):
		/// sqrt or asinh (accurate) chord columns. Applies from the next camera (every slice
		/// rebakes; the shader variant follows).
		/// </summary>
		public PointLightLookupAccuracy LookupTableAccuracy
		{
			get => lookupTableAccuracy;
			set
			{
				lookupTableAccuracy = value;
				ApplyScattering();
			}
		}

		/// <summary>
		/// How the lookup table is baked (<see cref="LookupTableBaking"/>). Applies from the next camera (the texture is
		/// recreated and rebaked).
		/// </summary>
		public LookupTableBaking LookupTableBaking
		{
			get => lookupTableBaking;
			set
			{
				lookupTableBaking = value;
				ApplyScattering();
			}
		}

		/// <summary>
		/// Seconds a table slice stays after the last light using it is gone (0: freed at the next frame).
		/// Applies from the next camera.
		/// </summary>
		public float LookupTableReleaseDelay
		{
			get => lookupTableReleaseDelay;
			set
			{
				lookupTableReleaseDelay = ClampFinite(value, 0f, float.MaxValue, FulumaPointLightRenderPass.DefaultLightProfileReleaseDelay);
				ApplyScattering();
			}
		}

		/// <summary>
		/// How the lookup table's slice count follows the slices in use (<see cref="Lookup.LookupTableStrategy"/>).
		/// Applies from the next camera.
		/// </summary>
		public LookupTableStrategy LookupTableStrategy
		{
			get => lookupTableStrategy;
			set
			{
				lookupTableStrategy = Defined(value);
				ApplyScattering();
			}
		}

		/// <summary>
		/// The lookup table's compute bake (<see cref="LookupTableBaking.PreferGpuCompute"/>); null: that bake
		/// falls back. Applies to the next bakes.
		/// </summary>
		public ComputeShader LookupTableComputeShader
		{
			get => lookupTableComputeShader;
			set
			{
				lookupTableComputeShader = value;
				_pointLightRenderPass?.SetLookupShaders(lookupTableComputeShader, lookupTableRasterShader);
			}
		}

		/// <summary>
		/// The lookup table's full-screen triangle bake (<see cref="LookupTableBaking.GpuRaster"/>,
		/// <c>Hidden/Fuluma/PointChordTableBake</c>); null: that bake falls back. Applies to the next bakes.
		/// </summary>
		public Shader LookupTableRasterShader
		{
			get => lookupTableRasterShader;
			set
			{
				lookupTableRasterShader = value;
				_pointLightRenderPass?.SetLookupShaders(lookupTableComputeShader, lookupTableRasterShader);
			}
		}

		/// <summary>
		/// Most fake point lights drawn per camera, over both pools.
		/// </summary>
		public int MaxPointLights
		{
			get => maxPointLights;
			set
			{
				maxPointLights = math.max(1, value);

				if (_pointLightRenderPass != null)
					_pointLightRenderPass.MaxVisibleLights = maxPointLights;
			}
		}

		/// <summary>
		/// Resolution fake lights are shaded at, as a fraction of the camera's width and height, clamped to
		/// [<see cref="LightBufferScaling.Min"/>, 1]. 1 draws straight onto the camera. Changing it between two
		/// downsampled scales takes effect from the next camera; crossing full resolution recreates the pass.
		/// </summary>
		public float LightBufferScale
		{
			get => lightBufferScale;
			set
			{
				value = LightBufferScaling.Clamp(value);
				if (value == lightBufferScale)
					return;

				var wasDownsampled = LightBufferScaling.IsDownsampled(lightBufferScale);
				lightBufferScale = value;

				if (wasDownsampled && LightBufferScaling.IsDownsampled(value) && _lightBufferPass != null)
					_lightBufferPass.Scale = value;
				else
					RequestRecreate();
			}
		}

		/// <summary>
		/// Whether the lights read the scene's depth (<see cref="FidelityFeatures.SceneDepth"/>; see
		/// <see cref="FulumaSpotLightRenderPass.UsesSceneDepth"/>). Applies from the next frame.
		/// </summary>
		public bool UseSceneDepth
		{
			get => IsUsing(FidelityFeatures.SceneDepth);
			set => SetFidelityFeature(FidelityFeatures.SceneDepth, value);
		}

		/// <summary>
		/// When a downsampled light buffer is shaded, relative to URP's opaques (see
		/// <see cref="FulumaLightBufferPass.Timing"/>). Applies immediately.
		/// </summary>
		public LightBufferTiming LightBufferTiming
		{
			get => lightBufferTiming;
			set
			{
				lightBufferTiming = Defined(value);
				if (_lightBufferPass != null)
					_lightBufferPass.Timing = lightBufferTiming;
			}
		}

		/// <summary>
		/// How a downsampled light buffer is upscaled. Applies from the next camera.
		/// </summary>
		public LightBufferUpsample LightBufferUpsample
		{
			get => lightBufferUpsample;
			set
			{
				lightBufferUpsample = Defined(value);
				if (_lightBufferPass != null)
					_lightBufferPass.Upsample = lightBufferUpsample;
			}
		}

		/// <summary>
		/// Which lights a downsampled light buffer shades. Applies from the next frame.
		/// </summary>
		public LightBufferLights LightBufferLights
		{
			get => lightBufferLights;
			set
			{
				lightBufferLights = Defined(value);
				if (_lightBufferPass != null)
					_lightBufferPass.Lights = lightBufferLights;
			}
		}

		/// <summary>
		/// With <see cref="Rendering.URP.LightBufferLights.LargeOnly"/>: the screen size (bounding-sphere diameter over
		/// screen height) from which a light is shaded in the downsampled buffer. A culling threshold: applies from the next
		/// culling.
		/// </summary>
		public float LargeLightScreenSize
		{
			get => largeLightScreenSize;
			set
			{
				largeLightScreenSize = math.clamp(value, LightBufferScaling.MinLargeLightScreenSize, 1f);
				if (_lightBufferPass != null)
					_lightBufferPass.LargeLightScreenSize = largeLightScreenSize;
			}
		}

		/// <summary>
		/// Proxy LODs of the spot lights; null means the built-in set. Changing it recreates the pass.
		/// </summary>
		public SpotLightProxyArrayDescriptor SpotLightDescriptor
		{
			get => spotLightDescriptor;
			set
			{
				if (value == spotLightDescriptor)
					return;

				spotLightDescriptor = value;
				RequestRecreate();
			}
		}

		/// <summary>
		/// Cameras draw this feature only if their culling mask overlaps these layers.
		/// </summary>
		public LayerMask CameraLayers
		{
			get => cameraLayers;
			set => cameraLayers = value;
		}

		/// <summary>
		/// Accurate spot lights integrate the inner cone's part of each ray from the shared lookup table
		/// (<see cref="FidelityFeatures.SpotLightLookupTable"/>, <c>_FULUMA_SPOT_INNER_TABLE</c>) instead of their quadrature
		/// (default on). Applies from the next frame.
		/// </summary>
		public bool UseSpotLightLookupTable
		{
			get => IsUsing(FidelityFeatures.SpotLightLookupTable);
			set => SetFidelityFeature(FidelityFeatures.SpotLightLookupTable, value);
		}

		/// <summary>
		/// Whether spot lights draw with their light profile (<see cref="FidelityFeatures.SpotLightProfiles"/>, default on;
		/// <see cref="LightStore.SetProfile"/>). Off: profiled spot lights draw like unprofiled ones. Applies from the next
		/// frame.
		/// </summary>
		public bool UseSpotLightProfiles
		{
			get => IsUsing(FidelityFeatures.SpotLightProfiles);
			set => SetFidelityFeature(FidelityFeatures.SpotLightProfiles, value);
		}

		/// <summary>
		/// Whether spot light profiles with a two-color gradient draw it (<see cref="FidelityFeatures.SpotLightProfileColors"/>,
		/// default on; it needs <see cref="UseSpotLightProfiles"/>). Off: they draw monochrome. Applies from the next frame.
		/// </summary>
		public bool UseSpotLightProfileColors
		{
			get => IsUsing(FidelityFeatures.SpotLightProfileColors);
			set => SetFidelityFeature(FidelityFeatures.SpotLightProfileColors, value);
		}

		/// <summary>
		/// Most fake spot lights drawn per camera, over both pools.
		/// </summary>
		public int MaxSpotLights
		{
			get => maxSpotLights;
			set
			{
				maxSpotLights = math.max(1, value);

				if (_spotLightRenderPass != null)
					_spotLightRenderPass.MaxVisibleLights = maxSpotLights;
			}
		}

		/// <summary>
		/// When in URP's frame the lights are drawn. Applies from the next frame.
		/// </summary>
		public RenderPassEvent RenderPassEvent
		{
			get => @event;
			set
			{
				@event = value;

				if (_spotLightRenderPass != null)
					_spotLightRenderPass.renderPassEvent = value;

				if (_pointLightRenderPass != null)
					_pointLightRenderPass.renderPassEvent = value;

				if (_lightBufferPass != null)
					_lightBufferPass.renderPassEvent = value;
			}
		}

		/// <summary>
		/// The store this feature draws; null means <see cref="LightStore.Default"/>. Unlike <see cref="Store"/>, reading
		/// it never creates the default store. Changing it recreates the pass.
		/// </summary>
		public LightStore OverrideStore
		{
			get => overrideStore;
			set
			{
				if (value == overrideStore)
					return;

				overrideStore = value;
				RequestRecreate();
			}
		}

		/// <summary>
		/// Initial capacity, in spot lights, of the store's GPU buffers, used when they are first created (they grow when
		/// needed). Set in the Inspector.
		/// </summary>
		public int SpotLightBufferSize => spotLightBufferSize;

		/// <summary>
		/// Initial capacity, in point lights, of the store's GPU buffers (used when they are first created).
		/// </summary>
		public int PointLightBufferSize => pointLightBufferSize;

		/// <summary>
		/// Initial capacity, in clip boxes, of the store's GPU box buffers, used when they are first created (they grow
		/// when needed). Set in the Inspector.
		/// </summary>
		public int ClipBoxBufferSize => clipBoxBufferSize;

		/// <summary>
		/// GPU buffers per-frame data (dynamic lights' transforms, dynamic clip boxes) rotates through, used when the
		/// store's GPU buffers are first created. Set in the Inspector.
		/// </summary>
		public int DynamicBufferCount => dynamicBufferCount;

		/// <summary>
		/// How the light data reaches the shader (structured or constant buffers). Changing it recreates the pass.
		/// </summary>
		public GpuBufferType GpuBufferType
		{
			get => gpuBufferType;
			set
			{
				if (value == gpuBufferType)
					return;

				gpuBufferType = value;
				RequestRecreate();
			}
		}

		/// <summary>
		/// The GPU buffer type in use on this device, from <see cref="GpuBufferType"/>, resolved once per
		/// <see cref="Create"/> for every light type; None when no light pass could be created (they log why).
		/// </summary>
		public GpuBufferStorage ActiveGpuBufferType
		{
			get
			{
				ApplyPendingRecreate();
				return (_spotLightRenderPass?.IsCreated ?? false) || (_pointLightRenderPass?.IsCreated ?? false)
					? _bufferStorage
					: GpuBufferStorage.None;
			}
		}

		/// <summary>
		/// Shader of the downsampled light buffer; null means the default (<c>Hidden/Fuluma/LightBuffer</c>). Applies from
		/// the next camera (recreates the passes only when a downsampled buffer is missing for want of a shader).
		/// </summary>
		public Shader LightBufferShader
		{
			get => lightBufferShader;
			set
			{
				if (value == lightBufferShader)
					return;

				lightBufferShader = value;
				ApplyLightBufferShader();
			}
		}

		/// <summary>
		/// The store this feature draws: the override store, or <see cref="LightStore.Default"/> when none is set.
		/// </summary>
		public LightStore Store => overrideStore == null ? LightStore.Default : overrideStore;

		/// <summary>
		/// Where the lights are culled. Only CPU culling exists so far, so every value culls on the CPU and changing it has
		/// no effect yet (no rebuild either; GPU culling will decide what it needs).
		/// </summary>
		internal CullingBackend Culling
		{
			get => cullingBackend;
			set => cullingBackend = value;
		}

		/// <summary>
		/// Constant-buffer path: binds 16 KB windows where the device binds 64 KB
		/// (<see cref="FulumaSpotLightRenderPass.ForceSmallConstantWindow"/>), for tests; kept across pass rebuilds.
		/// </summary>
		internal bool ForceSmallConstantWindow
		{
			get => _forceSmallConstantWindow;
			set
			{
				_forceSmallConstantWindow = value;
				if (_spotLightRenderPass != null)
					_spotLightRenderPass.ForceSmallConstantWindow = value;

				if (_pointLightRenderPass != null)
					_pointLightRenderPass.ForceSmallConstantWindow = value;
			}
		}

		/// <summary>
		/// Draws every clipped light with the general clip box variant (<see cref="FulumaSpotLightRenderPass.ForceGeneralClipVariant"/>),
		/// for tests; kept across pass rebuilds.
		/// </summary>
		internal bool ForceGeneralClipVariant
		{
			get => _forceGeneralClipVariant;
			set
			{
				_forceGeneralClipVariant = value;
				if (_spotLightRenderPass != null)
					_spotLightRenderPass.ForceGeneralClipVariant = value;

				if (_pointLightRenderPass != null)
					_pointLightRenderPass.ForceGeneralClipVariant = value;
			}
		}

		/// <summary>
		/// Profiled spot lights of Fast LODs draw with the table penumbra (<see cref="FulumaSpotLightRenderPass.ProfiledFastAsAccurate"/>),
		/// for tests and measurements; kept across pass rebuilds.
		/// </summary>
		internal bool ProfiledFastAsAccurate
		{
			get => _profiledFastAsAccurate;
			set
			{
				_profiledFastAsAccurate = value;
				if (_spotLightRenderPass != null)
					_spotLightRenderPass.ProfiledFastAsAccurate = value;
			}
		}

		/// <summary>
		/// The spot light pass (tests and tools), rebuilt first if a setter asked for it.
		/// </summary>
		internal FulumaSpotLightRenderPass SpotLightRenderPass
		{
			get
			{
				ApplyPendingRecreate();
				return _spotLightRenderPass;
			}
		}

		/// <summary>
		/// The point light pass (tests and tools), rebuilt first if a setter asked for it.
		/// </summary>
		internal FulumaPointLightRenderPass PointLightRenderPass
		{
			get
			{
				ApplyPendingRecreate();
				return _pointLightRenderPass;
			}
		}

		/// <summary>
		/// The downsampled light buffer's pass; null at full resolution (tests).
		/// </summary>
		internal FulumaLightBufferPass LightBufferPass
		{
			get
			{
				ApplyPendingRecreate();
				return _lightBufferPass;
			}
		}

		/// <summary>
		/// Whether a setter's rebuild is still waiting for the next frame (tests).
		/// </summary>
		internal bool RecreatePending => _recreatePending;

		/// <summary>
		/// Frees, at the next frame, every lookup table slice no light uses (in every feature), without waiting for
		/// <see cref="LookupTableReleaseDelay"/>, and shrinks the lookup table as far as its strategy allows.
		/// </summary>
		public void ReleaseUnusedLookupSlices() => LookupTableRegistry.ReleaseUnused();

		/// <summary>
		/// Frees, at once, every cached spot light proxy LOD no render pass draws with (in every feature): LODs built for
		/// descriptors, or LOD sets, no longer assigned. A later rebuild that needs one builds it again (about 0.1 ms per
		/// LOD) instead of copying it.
		/// </summary>
		public void ReleaseUnusedProxyLods() => SpotLightProxyLodCache.ReleaseUnused();

		/// <summary>
		/// (Re)creates the spot light, point light and light buffer passes from the current settings. URP calls it when the
		/// renderer is built and when the feature changes in the inspector; in the Editor it also fills empty shader fields
		/// with the default shaders. A light pass whose shader can't be found logs an error and draws nothing; the light
		/// buffer pass exists only below full resolution.
		/// </summary>
		public override void Create()
		{
			// Any rebuild satisfies a setter's pending one.
			StopWaitingForRecreate();

#if UNITY_EDITOR && !UNITY_6000_0_OR_NEWER
			if (_scriptsLoaded == false)
			{
				// Shader references need no Burst, and a player build started right after loading (-executeMethod, before
				// any delayCall) needs them to include the shaders.
				AssignDefaultShaders();

				// EditorApplication.delayCall runs once Unity has loaded scripts, Burst's initialization included.
				UnityEditor.EditorApplication.delayCall += CreateAfterScriptsLoaded;
				return;
			}
#endif

#if UNITY_EDITOR
			if (KeepEmptyShadersForTests == false)
				AssignDefaultShaders();
#endif
			SanitizeSettings();

			// The old pass is disposed only after the new one exists: both hold the store's GPU mirror, which then carries
			// over instead of being freed and fully re-uploaded. (URP's own renderer rebuilds dispose the feature first;
			// the mirror keeps itself alive through such a frame, see LightGpuMirror.Release.)
			var previous = _spotLightRenderPass;
			var previousPoint = _pointLightRenderPass;
			var previousLightBuffer = _lightBufferPass;
			_spotLightRenderPass = null;
			_pointLightRenderPass = null;
			_lightBufferPass = null;

			try
			{
				CreatePasses(previous, previousPoint);
			}
			finally
			{
				DisposeReplacedPass(previous);
				DisposeReplacedPass(previousPoint);
				DisposeReplacedPass(previousLightBuffer);
			}

#if UNITY_EDITOR
			_appliedSettings = CaptureSettings();
#endif
		}

		/// <summary>
		/// Starts culling the lights for a camera that draws them, so the culling jobs overlap URP's own culling and the
		/// render graph recording.
		/// </summary>
		public override void OnCameraPreCull(ScriptableRenderer renderer, in CameraData cameraData)
		{
			// A setter called between the frame's start and this camera.
			ApplyPendingRecreate();

			// Start culling before URP's own culling and the graph recording, so it overlaps them.
			ref readonly var camera = ref cameraData.camera;
			
			if (DrawsFor(camera) == false)
				return;

			var view = cameraData.GetViewMatrix();
			var projection = cameraData.GetProjectionMatrix();
			_spotLightRenderPass?.BeginCulling(camera, view, projection, cameraData.worldSpaceCameraPos);
			_pointLightRenderPass?.BeginCulling(camera, view, projection, cameraData.worldSpaceCameraPos);
		}

		/// <summary>
		/// Enqueues the spot and point light passes, then the light buffer's pass (and, with <see cref="LightBufferTiming"/>,
		/// its early pass) for the cameras <see cref="DrawsFor"/> accepts. Passes at the same event run in the order
		/// enqueued: the light buffer's comes after every light pass's full-resolution draws.
		/// </summary>
		public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
		{
			ApplyPendingRecreate();
			var spot = _spotLightRenderPass != null && _spotLightRenderPass.IsCreated;
			var point = _pointLightRenderPass != null && _pointLightRenderPass.IsCreated;
			if ((spot == false && point == false) || DrawsFor(renderingData.cameraData.camera) == false)
				return;

			_compatibilityContext.Reset();
			if (spot)
				renderer.EnqueuePass(_spotLightRenderPass);

			if (point)
				renderer.EnqueuePass(_pointLightRenderPass);

			if (_lightBufferPass == null)
				return;

			// Before URP sets up its own passes: whether this camera needs URP's depth copy depends on its MSAA and targets.
			_lightBufferPass.ConfigureDepthSource(ref renderingData.cameraData);
			renderer.EnqueuePass(_lightBufferPass);

			// The early pass draws the buffer before the opaques: with an event at or before it, the light passes already
			// run that early, and an early pass after them would draw the buffer twice (and on the Compatibility path
			// composite the previous frame's).
			if (_lightBufferPass.BeforeOpaquesPass != null && @event > RenderPassEvent.AfterRenderingPrePasses)
			{
				// Auto reads the renderer's settings; find them if this feature was created before its renderer was listed.
				if (_lightBufferPass.RendererData == null && _rendererDataRetried == false)
				{
					_rendererDataRetried = true;
					_lightBufferPass.RendererData = FindRendererData();
				}
				renderer.EnqueuePass(_lightBufferPass.BeforeOpaquesPass);
			}
		}

		/// <summary>
		/// Whether <paramref name="feature"/> is on: a bit test (<see cref="System.Enum.HasFlag"/> would box).
		/// </summary>
		private bool IsUsing(FidelityFeatures feature) => (fidelityFeatures & feature) != 0;

		/// <summary>
		/// Asks for one <see cref="Create"/> at the start of the next frame's rendering instead of rebuilding the passes now:
		/// a script changing several settings in a row pays for one rebuild, not one per setting. The values are corrected
		/// now, as <see cref="Create"/> would.
		/// </summary>
		/// <remarks>
		/// The rebuild runs right before the store's GPU mirror uploads (<see cref="GpuUploadEvents.BeforeUpload"/>): a new
		/// pass may acquire a new mirror (another store, other capacities), which must upload in that frame or the frame
		/// draws nothing. Without any mirror there is no upload event; <see cref="RenderPipelineManager.beginContextRendering"/>
		/// covers that.
		/// </remarks>
		private void RequestRecreate()
		{
			SanitizeSettings();
			if (_recreatePending)
				return;

			_recreatePending = true;
			GpuUploadEvents.BeforeUpload += ApplyPendingRecreate;
			RenderPipelineManager.beginContextRendering += OnBeginContextRendering;
		}

		/// <summary>
		/// Runs the rebuild a setter asked for, now (before something uses the passes).
		/// </summary>
		private void ApplyPendingRecreate()
		{
			if (_recreatePending == false)
				return;

			// Destroyed without Dispose (an asset deleted in the Editor): only drop the subscriptions.
			if (this == null)
			{
				StopWaitingForRecreate();
				return;
			}

			Create();
		}

		private void StopWaitingForRecreate()
		{
			if (_recreatePending == false)
				return;

			_recreatePending = false;
			GpuUploadEvents.BeforeUpload -= ApplyPendingRecreate;
			RenderPipelineManager.beginContextRendering -= OnBeginContextRendering;
		}

		private void OnBeginContextRendering(ScriptableRenderContext context, System.Collections.Generic.List<Camera> cameras)
			=> ApplyPendingRecreate();

		private void SetFidelityFeature(FidelityFeatures feature, bool enabled)
			=> FidelityFeatures = enabled ? fidelityFeatures | feature : fidelityFeatures & ~feature;

		/// <summary>
		/// The Lookup Table settings as the consumer passes take them.
		/// </summary>
		private LookupTableSettings LookupSettings()
			=> new(lookupTableRows, lookupTableAccuracy, lookupTableBaking, lookupTableStrategy, lookupTableReleaseDelay,
				lookupTableComputeShader, lookupTableRasterShader);

		/// <summary>
		/// Applies the <paramref name="changed"/> fidelity features that don't shape the passes to the existing ones.
		/// </summary>
		private void ApplyFidelityFeatures(FidelityFeatures changed)
		{
			if ((changed & FidelityFeatures.SceneDepth) != 0)
			{
				var useSceneDepth = IsUsing(FidelityFeatures.SceneDepth);
				if (_lightBufferPass != null)
					_lightBufferPass.UsesSceneDepth = useSceneDepth;

				_spotLightRenderPass?.SetSceneDepth(useSceneDepth);
				_pointLightRenderPass?.SetSceneDepth(useSceneDepth);
			}

			if ((changed & FidelityFeatures.ClipBoxes) != 0)
			{
				_spotLightRenderPass?.SetClipBoxes(IsUsing(FidelityFeatures.ClipBoxes), clipBoxPieceLimit);
				_pointLightRenderPass?.SetClipBoxes(IsUsing(FidelityFeatures.ClipBoxes), clipBoxPieceLimit);
			}

			if ((changed & FidelityFeatures.NearPlaneFade) != 0)
			{
				_spotLightRenderPass?.SetNearPlaneFade(IsUsing(FidelityFeatures.NearPlaneFade), nearPlaneFadeDistance);
				_pointLightRenderPass?.SetNearPlaneFade(IsUsing(FidelityFeatures.NearPlaneFade), nearPlaneFadeDistance);
			}

			if ((changed & FidelityFeatures.WideConePrecision) != 0)
				_spotLightRenderPass?.SetWideConePrecision(IsUsing(FidelityFeatures.WideConePrecision));

			if ((changed & FidelityFeatures.SpotLightLods) != 0)
				_spotLightRenderPass?.SetLods(IsUsing(FidelityFeatures.SpotLightLods));

			if ((changed & FidelityFeatures.PointLightLods) != 0)
				_pointLightRenderPass?.SetLods(IsUsing(FidelityFeatures.PointLightLods));

			if ((changed & LookupAndProfileFeatures) != 0)
				ApplyLookupAndProfileFeatures();
		}

		/// <summary>
		/// The spot and point shaders (the fields, or the defaults when empty) swapped into the existing passes, which then
		/// take every material setting again; a pass created without a shader, or a shader that can't be found, rebuilds
		/// the passes instead.
		/// </summary>
		private void ApplyLightShaders()
		{
			var spotShader = SpotLightShaderToUse();
			var pointShader = PointLightShaderToUse();
			if (spotShader == null || pointShader == null || _spotLightRenderPass == null || _pointLightRenderPass == null
			    || _spotLightRenderPass.IsCreated == false || _pointLightRenderPass.IsCreated == false)
			{
				RequestRecreate();
				return;
			}

			_spotLightRenderPass.SetShader(spotShader);
			_pointLightRenderPass.SetShader(pointShader);
			ApplyMaterialSettings();
		}

		/// <summary>
		/// The light buffer shader (the field, or the default when empty) swapped into the existing buffer; a downsampled
		/// buffer missing for want of a shader rebuilds the passes instead.
		/// </summary>
		private void ApplyLightBufferShader()
		{
			var shader = lightBufferShader != null ? lightBufferShader : Shader.Find(DownsampledLightBuffer.ShaderName);
			if (_lightBufferPass != null && shader != null)
				_lightBufferPass.SetShader(shader);
			else if (LightBufferScaling.IsDownsampled(lightBufferScale) && _spotLightRenderPass != null)
				RequestRecreate();
		}

		/// <summary>
		/// Every setting the light passes keep on their materials, applied again (after a shader swap).
		/// </summary>
		private void ApplyMaterialSettings()
		{
			_spotLightRenderPass?.SetIntensity(lightIntensity);
			_pointLightRenderPass?.SetIntensity(lightIntensity);
			_spotLightRenderPass?.SetNearPlaneFade(IsUsing(FidelityFeatures.NearPlaneFade), nearPlaneFadeDistance);
			_pointLightRenderPass?.SetNearPlaneFade(IsUsing(FidelityFeatures.NearPlaneFade), nearPlaneFadeDistance);
			_spotLightRenderPass?.SetWideConePrecision(IsUsing(FidelityFeatures.WideConePrecision));
			_spotLightRenderPass?.SetClipBoxes(IsUsing(FidelityFeatures.ClipBoxes), clipBoxPieceLimit);
			_pointLightRenderPass?.SetClipBoxes(IsUsing(FidelityFeatures.ClipBoxes), clipBoxPieceLimit);
			ApplyScattering();
		}

		/// <summary>
		/// The spot light shader passes are built with: the field, else the default (none in tests that keep it empty).
		/// </summary>
		private Shader SpotLightShaderToUse()
			=> spotLightShader != null || KeepEmptyShadersForTests ? spotLightShader : Shader.Find(DefaultSpotLightShaderName);

		/// <summary>
		/// The point light shader passes are built with: the field, else the default (none in tests that keep it empty).
		/// </summary>
		private Shader PointLightShaderToUse()
			=> pointLightShader != null || KeepEmptyShadersForTests ? pointLightShader : Shader.Find(DefaultPointLightShaderName);

		private void ApplyScattering()
		{
			_spotLightRenderPass?.SetScattering(scatteringPhase, scatteringAnisotropy, distanceFalloff, lampGlare);
			_pointLightRenderPass?.SetLookupTable(lookupTableRows, lookupTableBaking, lookupTableAccuracy);
			_pointLightRenderPass?.SetLightProfileSlots(lookupTableReleaseDelay, lookupTableStrategy);
			_pointLightRenderPass?.SetScattering(scatteringPhase, scatteringAnisotropy, distanceFalloff, lampGlare);
			ApplyLookupAndProfileFeatures();
		}

		/// <summary>
		/// The lookup table and light profile fidelity features on the passes (and, for the spot pass, the Lookup Table
		/// settings its table is held for).
		/// </summary>
		private void ApplyLookupAndProfileFeatures()
		{
			_spotLightRenderPass?.SetInnerTable(IsUsing(FidelityFeatures.SpotLightLookupTable), LookupSettings());
			_spotLightRenderPass?.SetProfileDrawing(IsUsing(FidelityFeatures.SpotLightProfiles),
				IsUsing(FidelityFeatures.SpotLightProfileColors));
			_pointLightRenderPass?.SetProfileDrawing(IsUsing(FidelityFeatures.PointLightProfiles),
				IsUsing(FidelityFeatures.PointLightProfileColors));
			_pointLightRenderPass?.SetUnprofiledLookupTable(IsUsing(FidelityFeatures.PointLightLookupTable));
		}

		/// <param name="previous">The spot pass being replaced (or null): its proxy mesh carries over when it fits.</param>
		/// <param name="previousPoint">Likewise for the point pass.</param>
		private void CreatePasses(FulumaSpotLightRenderPass previous, FulumaPointLightRenderPass previousPoint)
		{
			var useSceneDepth = IsUsing(FidelityFeatures.SceneDepth);

			// A missing shader still gets a pass, which logs an error and draws nothing.
			var shader = SpotLightShaderToUse();
			var pointShader = PointLightShaderToUse();

			// Only for light passes that draw: otherwise nothing is enqueued.
			var lightBuffer = shader != null || pointShader != null
				? FulumaLightBufferPass.TryCreate(lightBufferShader, lightBufferScale, lightBufferUpsample, lightBufferLights,
					largeLightScreenSize, useSceneDepth)
				: null;

			_bufferStorage = GpuBufferTypes.Resolve(gpuBufferType, GpuCapabilities.Current);

			_spotLightRenderPass = new FulumaSpotLightRenderPass(Store, shader, spotLightBufferSize, spotLightDescriptor,
				IsUsing(FidelityFeatures.SpotLightLods), lightBuffer, useSceneDepth, clipBoxBufferSize, dynamicBufferCount,
				gpuBufferType, pointLightBufferSize, previous)
			{
				renderPassEvent = @event,
				CompatibilityContext = _compatibilityContext,
				Owner = this
			};

			_pointLightRenderPass = new FulumaPointLightRenderPass(Store, pointShader, pointLightBufferSize, pointLightDescriptor,
				IsUsing(FidelityFeatures.PointLightLods), lightBuffer, useSceneDepth, spotLightBufferSize, clipBoxBufferSize,
				dynamicBufferCount, gpuBufferType, lookupTableComputeShader, lookupTableRasterShader, previousPoint)
			{
				renderPassEvent = @event,
				CompatibilityContext = _compatibilityContext,
				Owner = this,
				MaxVisibleLights = maxPointLights,
				ForceSmallConstantWindow = _forceSmallConstantWindow,
				ForceGeneralClipVariant = _forceGeneralClipVariant
			};

			_pointLightRenderPass.SetIntensity(lightIntensity);
			_pointLightRenderPass.SetNearPlaneFade(IsUsing(FidelityFeatures.NearPlaneFade), nearPlaneFadeDistance);
			_pointLightRenderPass.SetClipBoxes(IsUsing(FidelityFeatures.ClipBoxes), clipBoxPieceLimit);

			if (lightBuffer != null)
			{
				_lightBufferPass = lightBuffer;
				_lightBufferPass.renderPassEvent = @event;
				_lightBufferPass.Timing = lightBufferTiming;
				_lightBufferPass.RendererData = FindRendererData();

				// The order they draw into the buffer; blending is additive, so it only sets the GPU's work order.
				if (_spotLightRenderPass.IsCreated)
					_lightBufferPass.AddClient(_spotLightRenderPass);

				if (_pointLightRenderPass.IsCreated)
					_lightBufferPass.AddClient(_pointLightRenderPass);
			}

			_spotLightRenderPass.SetIntensity(lightIntensity);
			_spotLightRenderPass.SetNearPlaneFade(IsUsing(FidelityFeatures.NearPlaneFade), nearPlaneFadeDistance);
			_spotLightRenderPass.SetWideConePrecision(IsUsing(FidelityFeatures.WideConePrecision));
			ApplyScattering();
			_spotLightRenderPass.SetClipBoxes(IsUsing(FidelityFeatures.ClipBoxes), clipBoxPieceLimit);
			_spotLightRenderPass.ForceGeneralClipVariant = _forceGeneralClipVariant;
			_spotLightRenderPass.ProfiledFastAsAccurate = _profiledFastAsAccurate;
			_spotLightRenderPass.ForceSmallConstantWindow = _forceSmallConstantWindow;
			_spotLightRenderPass.MaxVisibleLights = maxSpotLights;
			_rendererDataRetried = false;
		}

#if UNITY_EDITOR
		/// <summary>
		/// <see cref="AssignDefaultShaders"/> before a player build (FulumaDefaultShadersBuildStep): a batch-mode or CI build
		/// may never render, so <c>Create</c> never ran and a renderer saved by an older version keeps the shader fields it
		/// didn't have (a 0.3.x renderer: the point light and lookup table bake shaders) empty, and the player would miss
		/// those shaders. Fills only empty fields; nothing for test features that keep them empty.
		/// </summary>
		/// <returns>Whether a field was filled.</returns>
		internal bool FillEmptyShadersForBuild() => KeepEmptyShadersForTests == false && AssignDefaultShaders();

		/// <summary>
		/// A player only contains shaders something references, and <c>Shader.Find</c> can't find a stripped one (a
		/// downsampled light buffer then silently fell back to full resolution in builds). So empty shader fields get the
		/// default shaders in the Editor, which the renderer asset then references. <c>Create</c> runs on load and on every
		/// inspector change, and <see cref="FillEmptyShadersForBuild"/> before every player build.
		/// </summary>
		/// <returns>Whether a field was filled.</returns>
		private bool AssignDefaultShaders()
		{
			var changed = false;

			if (spotLightShader == null)
			{
				spotLightShader = Shader.Find(DefaultSpotLightShaderName);
				changed |= spotLightShader != null;
			}

			if (pointLightShader == null)
			{
				pointLightShader = Shader.Find(DefaultPointLightShaderName);
				changed |= pointLightShader != null;
			}

			if (lookupTableRasterShader == null)
			{
				lookupTableRasterShader = Shader.Find(PointLightChordTableGpuBaker.ShaderName);
				changed |= lookupTableRasterShader != null;
			}

			if (lookupTableComputeShader == null)
			{
				foreach (var guid in UnityEditor.AssetDatabase.FindAssets(PointLightChordTableGpuBaker.ComputeShaderName + " t:ComputeShader"))
				{
					lookupTableComputeShader = UnityEditor.AssetDatabase.LoadAssetAtPath<ComputeShader>(UnityEditor.AssetDatabase.GUIDToAssetPath(guid));
					changed |= lookupTableComputeShader != null;
					break;
				}
			}

			if (lightBufferShader == null)
			{
				lightBufferShader = Shader.Find(DownsampledLightBuffer.ShaderName);
				changed |= lightBufferShader != null;
			}

			if (changed)
				UnityEditor.EditorUtility.SetDirty(this);

			return changed;
		}
#endif
		
#if UNITY_EDITOR && !UNITY_6000_0_OR_NEWER
		/// <summary>
		/// The <see cref="Create"/> a domain load deferred (Unity 2022.3 Editor; see <see cref="_scriptsLoaded"/>).
		/// </summary>
		private void CreateAfterScriptsLoaded()
		{
			_scriptsLoaded = true;

			// Destroyed, or already created by a later call.
			if (this == null || _spotLightRenderPass != null)
				return;

			Create();
		}
#endif

		/// <summary>
		/// Disposes a pass <see cref="Create"/> replaced. Inside <see cref="OnValidate"/> (every Inspector edit) the pass's
		/// proxy mesh and materials can't be destroyed, so there the disposal waits for the next Editor update.
		/// </summary>
		private void DisposeReplacedPass(System.IDisposable pass)
		{
			if (pass == null)
				return;

#if UNITY_EDITOR
			if (_validating)
			{
				UnityEditor.EditorApplication.delayCall += pass.Dispose;
				return;
			}
#endif
			pass.Dispose();
		}

		/// <summary>
		/// Brings serialized settings back into their valid ranges, for values the Inspector's attributes don't prevent
		/// (edited files, scripts, older versions): non-finite numbers return to their defaults, unknown enum values and
		/// fidelity bits are dropped.
		/// </summary>
		private void SanitizeSettings()
		{
			@event = (RenderPassEvent)math.clamp((int)@event, (int)RenderPassEvent.BeforeRendering, (int)RenderPassEvent.AfterRendering);
			lightIntensity = ClampFinite(lightIntensity, 0f, float.MaxValue, DefaultLightIntensity);
			scatteringAnisotropy = ClampFinite(scatteringAnisotropy, 0f, MaxScatteringAnisotropy, DefaultScatteringAnisotropy);
			fidelityFeatures &= AllFidelityFeatures;

			scatteringPhase = Defined(scatteringPhase);
			distanceFalloff = Defined(distanceFalloff);
			lampGlare = Defined(lampGlare);
			nearPlaneFadeDistance = ClampFinite(nearPlaneFadeDistance, MinNearPlaneFadeDistance, float.MaxValue, DefaultNearPlaneFadeDistance);
			dynamicBufferCount = math.clamp(dynamicBufferCount, LightGpuMirror.MinimumRingLength, LightGpuMirror.MaximumRingLength);
			maxSpotLights = math.max(1, maxSpotLights);
			maxPointLights = math.max(1, maxPointLights);
			spotLightBufferSize = math.max(1, spotLightBufferSize);
			pointLightBufferSize = math.max(1, pointLightBufferSize);
			lookupTableRows = PointLightChordTable.ClampRows(lookupTableRows);
			clipBoxPieceLimit = math.clamp(clipBoxPieceLimit, FulumaSpotLightRenderPass.MinClipBoxPieces, FulumaSpotLightRenderPass.MaxClipBoxPieces);
			clipBoxBufferSize = math.max(1, clipBoxBufferSize);
			lightBufferScale = LightBufferScaling.Clamp(lightBufferScale);
			largeLightScreenSize = ClampFinite(largeLightScreenSize, LightBufferScaling.MinLargeLightScreenSize, 1f,
				LightBufferScaling.DefaultLargeLightScreenSize);

			lightBufferLights = Defined(lightBufferLights);
			lightBufferUpsample = Defined(lightBufferUpsample);

			lightBufferTiming = Defined(lightBufferTiming);

			if ((uint)gpuBufferType > (uint)GpuBufferType.Constant)
				gpuBufferType = GpuBufferType.Auto;

			if ((uint)lookupTableBaking > (uint)LookupTableBaking.Cpu)
				lookupTableBaking = LookupTableBaking.PreferGpuCompute;

			if ((uint)lookupTableAccuracy > (uint)PointLightLookupAccuracy.AccurateChordColumns)
				lookupTableAccuracy = PointLightLookupAccuracy.SqrtChordColumns;

			lookupTableReleaseDelay = ClampFinite(lookupTableReleaseDelay, 0f, float.MaxValue,
				FulumaPointLightRenderPass.DefaultLightProfileReleaseDelay);
			lookupTableStrategy = Defined(lookupTableStrategy);
		}

		/// <summary>
		/// The URP renderer data this feature belongs to, among every configured pipeline asset (null if none lists it).
		/// </summary>
		private UniversalRendererData FindRendererData()
		{
#if UNITY_6000_0_OR_NEWER
			foreach (var pipeline in GraphicsSettings.allConfiguredRenderPipelines)
			{
				if (pipeline is not UniversalRenderPipelineAsset asset)
					continue;

				foreach (var rendererData in asset.rendererDataList)
					if (rendererData is UniversalRendererData universal && universal.rendererFeatures.Contains(this))
						return universal;
			}
#else
			// URP 14 has no public renderer list. A feature is a sub-asset of its renderer data, which is loaded with it.
			foreach (var universal in Resources.FindObjectsOfTypeAll<UniversalRendererData>())
				if (universal.rendererFeatures.Contains(this))
					return universal;
#endif

			return null;
		}

		/// <summary>
		/// Cameras the lights are drawn for: none while <see cref="LightIntensity"/> is 0 (everything would draw black), and
		/// otherwise not previews, not cameras rendering only into a depth texture (nothing to draw into), and only cameras
		/// seeing <see cref="CameraLayers"/>. A skipped camera gets neither culling nor passes, nor URP's depth copy.
		/// </summary>
		private bool DrawsFor(Camera camera)
			=> lightIntensity > 0f && camera != null && camera.cameraType != CameraType.Preview
			   && (camera.cullingMask & cameraLayers) != 0 && RendersDepthOnly(camera) == false;

#if UNITY_EDITOR
		/// <summary>
		/// Replaces <see cref="ScriptableRendererFeature"/>'s own <c>OnValidate</c> (same condition: a URP pipeline exists),
		/// which rebuilt the passes on every Inspector edit (about 2-3 ms, and as much again on the next frame): a change
		/// that doesn't shape the passes (<see cref="FulumaRenderFeatureSettings.NeedsRebuild"/>) is applied to them as the
		/// property setters do; others rebuild them, marking that <see cref="Create"/> runs from here.
		/// </summary>
		private void OnValidate()
		{
			if (RenderPipelineManager.currentPipeline is not UniversalRenderPipeline)
				return;

			SanitizeSettings();
			var current = CaptureSettings();
			if ((_spotLightRenderPass != null || _pointLightRenderPass != null)
			    && FulumaRenderFeatureSettings.NeedsRebuild(_appliedSettings, current) == false)
			{
				ApplyInPlace(_appliedSettings, current);
				_appliedSettings = current;
				return;
			}

			_validating = true;
			try
			{
				Create();
			}
			finally
			{
				_validating = false;
			}
		}

		/// <summary>
		/// The serialized settings as they are now (see <see cref="_appliedSettings"/>).
		/// </summary>
		private FulumaRenderFeatureSettings CaptureSettings() => new()
		{
			Store = overrideStore,
			SpotLightDescriptor = spotLightDescriptor,
			PointLightDescriptor = pointLightDescriptor,
			SpotLightShader = spotLightShader,
			PointLightShader = pointLightShader,
			LightBufferShader = lightBufferShader,
			LookupTableComputeShader = lookupTableComputeShader,
			LookupTableRasterShader = lookupTableRasterShader,
			Values = new FulumaRenderFeatureValues
			{
				Shape = new FulumaRenderFeatureShape
				{
					Captured = 1,
					GpuBufferType = gpuBufferType,
					Downsampled = LightBufferScaling.IsDownsampled(lightBufferScale) ? 1 : 0
				},
				Scattering = new FulumaRenderFeatureScattering
				{
					ScatteringPhase = scatteringPhase,
					ScatteringAnisotropy = scatteringAnisotropy,
					DistanceFalloff = distanceFalloff,
					LampGlare = lampGlare,
					LookupTableRows = lookupTableRows,
					LookupTableAccuracy = lookupTableAccuracy,
					LookupTableBaking = lookupTableBaking,
					LookupTableReleaseDelay = lookupTableReleaseDelay,
					LookupTableStrategy = lookupTableStrategy
				},
				FidelityFeatures = fidelityFeatures,
				LightBufferScale = lightBufferScale,
				LightBufferUpsample = lightBufferUpsample,
				LightBufferLights = lightBufferLights,
				LargeLightScreenSize = largeLightScreenSize,
				LightIntensity = lightIntensity,
				ClipBoxPieceLimit = clipBoxPieceLimit,
				NearPlaneFadeDistance = nearPlaneFadeDistance,
				MaxSpotLights = maxSpotLights,
				MaxPointLights = maxPointLights,
				LightBufferTiming = lightBufferTiming,
				RenderPassEvent = @event,
				CameraLayers = cameraLayers.value,
				DynamicBufferCount = dynamicBufferCount
			}
		};

		/// <summary>
		/// Applies an Inspector edit that doesn't need new passes (the fields already hold the new values): each changed
		/// group as its property setter does. Buffer sizes and the dynamic buffer count need nothing: they only size the
		/// store's GPU copy when it is created, which a rebuild would reuse too.
		/// </summary>
		private void ApplyInPlace(in FulumaRenderFeatureSettings previous, in FulumaRenderFeatureSettings current)
		{
			if (previous.SpotLightShader != current.SpotLightShader || previous.PointLightShader != current.PointLightShader)
				ApplyLightShaders();

			if (previous.LightBufferShader != current.LightBufferShader)
				ApplyLightBufferShader();

			if (previous.LookupTableComputeShader != current.LookupTableComputeShader
			    || previous.LookupTableRasterShader != current.LookupTableRasterShader)
				_pointLightRenderPass?.SetLookupShaders(lookupTableComputeShader, lookupTableRasterShader);

			var was = previous.Values;
			var now = current.Values;
			if (FulumaRenderFeatureSettings.Same(was, now))
				return;

			if (FulumaRenderFeatureSettings.Same(was.LightIntensity, now.LightIntensity) == false)
			{
				_spotLightRenderPass?.SetIntensity(lightIntensity);
				_pointLightRenderPass?.SetIntensity(lightIntensity);
			}

			if (FulumaRenderFeatureSettings.Same(was.Scattering, now.Scattering) == false)
				ApplyScattering();

			var changedFeatures = was.FidelityFeatures ^ now.FidelityFeatures;
			if (changedFeatures != FidelityFeatures.None)
				ApplyFidelityFeatures(changedFeatures);

			if (FulumaRenderFeatureSettings.Same(was.ClipBoxPieceLimit, now.ClipBoxPieceLimit) == false)
			{
				_spotLightRenderPass?.SetClipBoxes(IsUsing(FidelityFeatures.ClipBoxes), clipBoxPieceLimit);
				_pointLightRenderPass?.SetClipBoxes(IsUsing(FidelityFeatures.ClipBoxes), clipBoxPieceLimit);
			}

			if (FulumaRenderFeatureSettings.Same(was.NearPlaneFadeDistance, now.NearPlaneFadeDistance) == false)
			{
				_spotLightRenderPass?.SetNearPlaneFade(IsUsing(FidelityFeatures.NearPlaneFade), nearPlaneFadeDistance);
				_pointLightRenderPass?.SetNearPlaneFade(IsUsing(FidelityFeatures.NearPlaneFade), nearPlaneFadeDistance);
			}

			if (FulumaRenderFeatureSettings.Same(was.MaxSpotLights, now.MaxSpotLights) == false && _spotLightRenderPass != null)
				_spotLightRenderPass.MaxVisibleLights = maxSpotLights;

			if (FulumaRenderFeatureSettings.Same(was.MaxPointLights, now.MaxPointLights) == false && _pointLightRenderPass != null)
				_pointLightRenderPass.MaxVisibleLights = maxPointLights;

			// Both below full resolution (NeedsRebuild covers the other cases).
			if (FulumaRenderFeatureSettings.Same(was.LightBufferScale, now.LightBufferScale) == false && _lightBufferPass != null)
				_lightBufferPass.Scale = lightBufferScale;

			if (FulumaRenderFeatureSettings.Same(was.LightBufferTiming, now.LightBufferTiming) == false && _lightBufferPass != null)
				_lightBufferPass.Timing = lightBufferTiming;

			if (FulumaRenderFeatureSettings.Same(was.LightBufferUpsample, now.LightBufferUpsample) == false)
				LightBufferUpsample = lightBufferUpsample;

			if (FulumaRenderFeatureSettings.Same(was.LightBufferLights, now.LightBufferLights) == false)
				LightBufferLights = lightBufferLights;

			if (FulumaRenderFeatureSettings.Same(was.LargeLightScreenSize, now.LargeLightScreenSize) == false)
				LargeLightScreenSize = largeLightScreenSize;

			if (FulumaRenderFeatureSettings.Same(was.RenderPassEvent, now.RenderPassEvent) == false)
				RenderPassEvent = @event;
		}
#endif

		/// <summary>
		/// Disposes the light passes (their materials, proxy meshes and holds on the store's GPU buffers) and the light
		/// buffer pass.
		/// </summary>
		protected override void Dispose(bool disposing)
		{
			base.Dispose(disposing);
			StopWaitingForRecreate();

			if (_spotLightRenderPass != null)
			{
				_spotLightRenderPass.Dispose();
				_spotLightRenderPass = null;
			}

			if (_pointLightRenderPass != null)
			{
				_pointLightRenderPass.Dispose();
				_pointLightRenderPass = null;
			}

			if (_lightBufferPass != null)
			{
				_lightBufferPass.Dispose();
				_lightBufferPass = null;
			}
		}
	}
}
using System;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Profiling;
using Saesentsessis.Fuluma.Rendering.Buffers;
using Saesentsessis.Fuluma.Rendering.Culling;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Utils;
using Saesentsessis.Rendering.Buffers;
using Saesentsessis.Rendering.Capabilities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// Draws the fake point lights of one <see cref="LightStore"/>.
	/// </summary>
	/// <remarks>
	/// Built like <see cref="FulumaSpotLightRenderPass"/>: the store's GPU mirror (<c>LightGpuMirror</c>, shared with the
	/// spot lights) uploads once per frame; per camera this pass culls the lights on the CPU (<c>PointLightCuller</c>,
	/// started from <c>OnCameraPreCull</c> and waited for when the graph executes), binds the mirror's buffers and the
	/// visible-index list, and issues one instanced draw per pool (static, dynamic), shading quality, clip class, shader pass
	/// and proxy LOD: the inside pass always with LOD0, the outside pass with the LOD culling picked from each light's screen
	/// size.
	/// The LODs of the <see cref="PointLightProxyArrayDescriptor"/> are submeshes of one mesh, each a sphere already
	/// inflated to enclose the light's range.
	/// <para>
	/// Full-resolution draws read scene depth as a read-only depth input attachment where the platform supports it, else
	/// URP's <c>_CameraDepthTexture</c>. With a downsampled light buffer (<see cref="FulumaLightBufferPass"/>, enqueued
	/// after this pass) the lights it takes draw into it (<see cref="ILightBufferClient"/>), the others here.
	/// </para>
	/// <para>
	/// This file holds what doesn't depend on how URP runs the pass; <c>FulumaPointLightRenderPass.RenderGraph.cs</c>
	/// records it into URP's render graph (Unity 6), <c>FulumaPointLightRenderPass.Compatibility.cs</c> runs it through
	/// <c>Execute</c> (Unity 2022.3, and Compatibility Mode on 6.0-6.3). With constant buffers (OpenGL ES 3 and the like,
	/// <see cref="GpuBufferType"/>) the culler gathers the visible lights' records and each draw binds a window of them, as
	/// for spot lights. Clip boxes work as for spot lights: culling orders each draw range by clip class
	/// (<see cref="ClipClassJob"/>) and each class draws with its own variant.
	/// </para>
	/// </remarks>
#if UNITY_6000_5_OR_NEWER
	// Immutable: shader property IDs.
	[NoAutoStaticsCleanup]
#endif
	internal partial class FulumaPointLightRenderPass : ScriptableRenderPass, ILightBufferClient, IDisposable
	{
		/// <summary>
		/// Default of <see cref="MaxVisibleLights"/>.
		/// </summary>
		public const int DefaultMaxVisibleLights = 65536;

		private const string MissingPointLightShaderMessage =
			"The fake point lights need a point light shader (Hidden/Fuluma/Analytical/PointLight); no point lights are drawn.";

		private const string InvalidProxyDescriptorMessage =
			"The point light proxy descriptor is invalid ({0}); using the built-in proxy LODs.";

		private const string MissingDepthTextureMessage =
			"Fake point lights need URP's depth texture here (no depth input attachment on this platform); enable 'Depth Texture' in the URP asset.";

		private const string SkippedClipBoxLightsMessage =
			"{0} fake point lights were not drawn: with constant buffers, a camera's visible point lights can use {1} distinct clip boxes at most, and they used {2}. Share boxes between lights (a room's keep box for all its lights), or use structured buffers where the device has them.";

		private const string DroppedLightsMessage =
			"More fake point lights are visible than the render feature's maximum; the rest are skipped. Raise the maximum if this is expected.";

		// Shader passes of Hidden/Fuluma/Analytical/PointLight.
		private const int InsidePass = 0;
		private const int OutsidePass = 1;

		private const string DepthInputKeywordName = "_FULUMA_DEPTH_INPUT_ATTACHMENT";
		private const string DepthInputMsaaKeywordName = "_FULUMA_DEPTH_INPUT_ATTACHMENT_MSAA";
		private const string DepthLowResKeywordName = "_DEPTH_LOW_RES";
		private const string DepthNoneKeywordName = "_DEPTH_NONE";
		private const string NearFadeKeywordName = "_FULUMA_NEAR_FADE";
		private const string PhaseHenyeyGreensteinKeywordName = "_FULUMA_PHASE_HG";
		private const string FalloffUnityKeywordName = "_FULUMA_FALLOFF_UNITY";
		private const string PointLampKeywordName = "_FULUMA_POINT_LAMP";
		private const string OneSampleKeywordName = "_FULUMA_ONE_SAMPLE";
		private const string LookupKeywordName = "_FULUMA_LUT";
		private const string ClipBoxesKeywordName = "_FULUMA_CLIP_BOXES";
		private const string ClipBoxSingleKeywordName = "_FULUMA_CLIP_BOX_SINGLE";
		private const string ClipBoxPairKeywordName = "_FULUMA_CLIP_BOX_PAIR";
		private const string ClipBoxUnionKeywordName = "_FULUMA_CLIP_BOX_UNION";
		private const string ClipBoxExcludeKeywordName = "_FULUMA_CLIP_BOX_EXCLUDE";
		private const string StructuredBuffersKeywordName = "_FULUMA_STRUCTURED_BUFFERS";
		private const string ConstantBuffersKeywordName = "_FULUMA_CONSTANT_BUFFERS";
		private const string LargeConstantBuffersKeywordName = "_FULUMA_CONSTANT_BUFFERS_LARGE";

		/// <summary>
		/// Shading qualities (<see cref="LightQuality"/>): each has its own material per pool, resolution and clip class.
		/// </summary>
		private const int QualityCount = 2;

		/// <summary>
		/// Clip classes drawn with their own material (<see cref="ClipClassJob"/>): no boxes, one box, keep minus subtract,
		/// two keeps, two subtracts, general.
		/// </summary>
		private const int ClipClassCount = ClipClassJob.ClassCount;

		/// <summary>
		/// Materials per pool and resolution: one per quality and clip class (<see cref="MaterialIndex"/>).
		/// </summary>
		private const int MaterialSetSize = QualityCount * ClipClassCount;

		private static readonly int OutsideZTestId = Shader.PropertyToID("_FulumaOutsideZTest");
		private static readonly int TransformsId = Shader.PropertyToID("_FulumaPointTransforms");
		private static readonly int LightsId = Shader.PropertyToID("_FulumaPointLights");
		private static readonly int MsaaSampleCountId = Shader.PropertyToID("_FulumaMsaaSampleCount");
		private static readonly int IntensityId = Shader.PropertyToID("_Intensity");
		private static readonly int NearFadeDistanceId = Shader.PropertyToID("_FulumaNearFadeDistance");
		private static readonly int PhaseId = Shader.PropertyToID("_FulumaPhase");
		private static readonly int ChordTableId = Shader.PropertyToID("_FulumaPointChordTable");
		private static readonly int ChordScaleId = Shader.PropertyToID("_FulumaPointChordScale");
		private static readonly int ChordSlicesId = Shader.PropertyToID("_FulumaPointChordSlices");
		private static readonly int VisibleLightsId = Shader.PropertyToID("_FulumaVisiblePointLights");
		private static readonly int VisibleOffsetId = Shader.PropertyToID("_FulumaVisibleOffset");
		private static readonly int LowResDepthId = Shader.PropertyToID("_FulumaLowResDepth");
		private static readonly int RecordsId = Shader.PropertyToID("FulumaPointLightRecords");
		private static readonly int BoxTableId = Shader.PropertyToID("FulumaClipBoxRecords");
		private static readonly int ClipBoxesId = Shader.PropertyToID("_FulumaClipBoxes");
		private static readonly int ClipBoxReferencesId = Shader.PropertyToID("_FulumaPointClipBoxReferences");
		private static readonly int ClipPieceLimitId = Shader.PropertyToID("_FulumaClipPieceLimit");

		/// <summary>
		/// One light pass's draws, when it executes, through whichever command buffer URP gives it.
		/// </summary>
		/// <param name="lowResDepth">Downsampled buffer only: the low-resolution depth the shader reads; else null.</param>
		private static void ExecuteDraws<TCommands>(TCommands cmd, DrawPassData data, Texture lowResDepth)
			where TCommands : struct, IDrawCommands
		{
			// FinishCulling also unlocks the dynamic transform buffer (locked until its copy job finishes) before any draw.
			var culler = data.Pass.FinishCulling(data.Camera);
			if (culler == null)
				return;

			data.Culler = culler;

			// The property block is copied when a draw is recorded, so the values set here hold for this pass's draws. With
			// constant buffers each draw binds its own window of records instead (DrawLightWindows).
			if (data.Mirror.ConstantBuffers == false)
				data.Properties.SetBuffer(VisibleLightsId, culler.Buffer);
			else if (data.ClipClasses && culler.BoxTable != null)
				data.Properties.SetConstantBuffer(BoxTableId, culler.BoxTable, 0, culler.BoxTable.count * PointLightRecords.RowBytes);

			if (lowResDepth != null)
				data.Properties.SetTexture(LowResDepthId, lowResDepth);

			DrawPool(cmd, data, LightTransformMode.Static);
			DrawPool(cmd, data, LightTransformMode.Dynamic);
		}

		/// <summary>
		/// The draws of <see cref="DrawPassData.DrawSet"/>: all lights; the small outside ones (full resolution next to the
		/// downsampled buffer); or the inside and large outside ones (the downsampled buffer). Without a large-light split,
		/// <see cref="PointLightCuller.LargeDraw"/> is empty and the small outside draws hold every outside light.
		/// </summary>
		private static void DrawPool<TCommands>(TCommands cmd, DrawPassData data, LightTransformMode pool)
			where TCommands : struct, IDrawCommands
		{
			var culler = data.Culler;
			var small = data.DrawSet != DrawSet.Large;
			var large = data.DrawSet != DrawSet.Small;
			var lodCount = math.min(culler.LodCount, data.LodQualities.Length);
			var lodQualities = data.LodQualities;

			// Material by material (quality, clip class), then LOD by LOD: blending is additive, so the order is free. Each LOD
			// draws with its own quality; the inside pass always uses LOD0, and so LOD0's quality.
			var materials = pool == LightTransformMode.Static ? data.StaticMaterials : data.DynamicMaterials;
			var classCount = data.ClipClasses ? ClipClassCount : 1;
			for (var quality = 0; quality < QualityCount; quality++)
			{
				if ((data.QualityMask & (1 << quality)) == 0)
					continue;

				for (var clipClass = 0; clipClass < classCount; clipClass++)
				{
					var material = materials[MaterialIndex((LightQuality)quality, clipClass)];

					if (large && (int)lodQualities[0] == quality)
						Draw(cmd, data, material, clipClass, InsidePass, 0, culler.InsideDraw(pool, out var clipClasses), clipClasses);

					for (var lod = 0; lod < lodCount; lod++)
					{
						if ((int)lodQualities[lod] != quality)
							continue;

						if (small)
							Draw(cmd, data, material, clipClass, OutsidePass, lod, culler.OutsideDraw(pool, lod, out var clipClasses), clipClasses);

						if (large)
							Draw(cmd, data, material, clipClass, OutsidePass, lod, culler.LargeDraw(pool, lod, out var clipClasses), clipClasses);
					}
				}
			}
		}

		/// <summary>
		/// A material's index in its set: by quality, then clip class.
		/// </summary>
		private static int MaterialIndex(LightQuality quality, int clipClass) => (int)quality * ClipClassCount + clipClass;

		/// <summary>
		/// One clip class's lights of one region (all of it without clip boxes). A region lists its classes in order
		/// (<paramref name="clipClasses"/>; the rest of the region is general).
		/// </summary>
		private static void Draw<TCommands>(TCommands cmd, DrawPassData data, Material material, int clipClass, int shaderPass,
			int lod, RangeInt lights, ClipClassCounts clipClasses) where TCommands : struct, IDrawCommands
		{
			if (lights.length == 0 || material == null)
				return;

			int start, count;
			if (data.ClipClasses == false)
			{
				start = lights.start;
				count = lights.length;
			}
			else
			{
				var before = 0;
				for (var c = 0; c < clipClass; c++)
					before += clipClasses[c];

				start = lights.start + before;
				count = clipClass < ClipClassJob.General ? clipClasses[clipClass] : lights.length - before;
			}

			if (count <= 0)
				return;

			if (data.Mirror.ConstantBuffers)
			{
				DrawLightWindows(cmd, data, material, shaderPass, lod, start, count);
				return;
			}

			// The property block is copied when the draw is recorded.
			data.Properties.SetInteger(VisibleOffsetId, start);
			cmd.DrawMeshInstancedProcedural(data.Mesh, lod, material, shaderPass, count, data.Properties);
		}

		/// <summary>
		/// Constant-buffer path: the lights <paramref name="start"/>..+<paramref name="count"/> as one draw per window. A
		/// window starts at the first light's row rounded down to the device's offset alignment; the shader starts reading at
		/// the remaining rows (_FulumaVisibleOffset) and the draw takes as many lights as fit before the window ends.
		/// </summary>
		private static void DrawLightWindows<TCommands>(TCommands cmd, DrawPassData data, Material material, int shaderPass,
			int lod, int start, int count) where TCommands : struct, IDrawCommands
		{
			var culler = data.Culler;
			var properties = data.Properties;

			while (count > 0)
			{
				var window = data.ConstantWindows.Window(culler.RecordRow(start), PointLightRecords.Rows);
				var lights = math.min(count, window.ItemCount);

				// Only an offset alignment close to the window's size could leave no room for a light; stop rather than
				// loop (no device reports one).
				if (lights <= 0)
					return;

				// The property block is copied when the draw is recorded.
				properties.SetConstantBuffer(RecordsId, culler.Records, window.ByteOffset, window.ByteSize);
				properties.SetInteger(VisibleOffsetId, window.LocalRow);
				cmd.DrawMeshInstancedProcedural(data.Mesh, lod, material, shaderPass, lights, properties);

				start += lights;
				count -= lights;
			}
		}

		/// <summary>
		/// The chord table's GPU bake shaders (<see cref="LookupTableBaking"/>); null: that path doesn't exist.
		/// </summary>
		private readonly ComputeShader _lookupCompute;
		private readonly Shader _lookupRasterShader;

		private readonly bool _depthAsInputAttachment;

		/// <summary>
		/// <see cref="FulumaSpotLightRenderPass.CompatibilityModeActive"/> when this pass was created.
		/// </summary>
		private readonly bool _compatibilityPath;

		private readonly bool _useSceneDepth;

		/// <summary>
		/// Whether the full-resolution draws read URP's <c>_CameraDepthTexture</c> (scene depth without a depth input
		/// attachment; fixed per pass).
		/// </summary>
		private readonly bool _needsCameraDepthTexture;

		/// <summary>
		/// The downsampled light buffer this pass draws into; null at full resolution.
		/// </summary>
		private readonly FulumaLightBufferPass _lightBufferPass;

		private LightGpuMirror _mirror;

		/// <summary>
		/// Full-resolution draws (depth keywords set per camera): the settings holder every full-resolution material
		/// copies.
		/// </summary>
		private Material _material;

		/// <summary>
		/// Draws into the downsampled buffer (<c>_DEPTH_LOW_RES</c>); null without one.
		/// </summary>
		private Material _lowResolutionMaterial;

		/// <summary>
		/// What changes per draw (the visible-light offset) plus what only exists while the pass executes (the
		/// visible-index buffer and the low-resolution depth); everything per camera or pool lives on the materials.
		/// </summary>
		private MaterialPropertyBlock _drawProperties;
		private MaterialPropertyBlock _lowResolutionDrawProperties;

		private LocalKeyword _depthInputKeyword;
		private LocalKeyword _depthInputMsaaKeyword;
		private LocalKeyword _depthLowResKeyword;
		private LocalKeyword _depthNoneKeyword;
		private LocalKeyword _nearFadeKeyword;
		private LocalKeyword _phaseHenyeyGreensteinKeyword;
		private LocalKeyword _falloffUnityKeyword;
		private LocalKeyword _pointLampKeyword;
		private LocalKeyword _oneSampleKeyword;
		private LocalKeyword _lookupKeyword;
		private LocalKeyword _clipBoxesKeyword;
		private LocalKeyword _clipBoxSingleKeyword;
		private LocalKeyword _clipBoxPairKeyword;
		private LocalKeyword _clipBoxUnionKeyword;
		private LocalKeyword _clipBoxExcludeKeyword;

		/// <summary>
		/// The materials each pool draws with, by quality (<see cref="LightQuality"/>; Fast adds <c>_FULUMA_ONE_SAMPLE</c>)
		/// and then clip class (<see cref="ClipClassJob"/>; see <see cref="MaterialIndex"/>). Each pool needs its own because
		/// the pool's buffers are bound on the materials. The static Accurate entry without boxes is the holder itself
		/// (<see cref="_material"/> / <see cref="_lowResolutionMaterial"/>); every other one is a copy, created on first use
		/// and synced from its holder when that changed (<see cref="_holderVersion"/>).
		/// </summary>
		private readonly Material[] _staticMaterials = new Material[MaterialSetSize];
		private readonly Material[] _staticLowResolutionMaterials = new Material[MaterialSetSize];
		private readonly Material[] _dynamicMaterials = new Material[MaterialSetSize];
		private readonly Material[] _dynamicLowResolutionMaterials = new Material[MaterialSetSize];

		/// <summary>
		/// Bumped whenever a holder changes: a copy is re-synced only when its synced version is older.
		/// </summary>
		private int _holderVersion = 1;
		private readonly int[] _staticSyncedVersions = new int[MaterialSetSize];
		private readonly int[] _staticLowResolutionSyncedVersions = new int[MaterialSetSize];
		private readonly int[] _dynamicSyncedVersions = new int[MaterialSetSize];
		private readonly int[] _dynamicLowResolutionSyncedVersions = new int[MaterialSetSize];

		/// <summary>
		/// Whether this pass draws lights limited by their clip boxes (the Clip Boxes fidelity feature).
		/// </summary>
		private bool _clipBoxesEnabled;

		/// <summary>
		/// Whether the clip box variants and buffers are used for the camera being drawn (enabled, and the store has boxes).
		/// </summary>
		private bool _clipBoxesActive;

		/// <summary>
		/// The near-plane fade distance while the fade is on, else 0: culling moves lights to the inside pass (the one that
		/// fades) that much earlier (see <see cref="PointLightCullingCamera.Create"/>).
		/// </summary>
		private float _nearFadeCullingDistance;

		/// <summary>
		/// Every proxy LOD: one mesh with a submesh per LOD, finest first.
		/// </summary>
		private Mesh _proxyMesh;

		// Per LOD, for culling: switch sizes and inflations; for statistics: triangles.
		private float[] _lodScreenSizes;
		private float[] _lodInflations;
		private int[] _lodTriangles;

		/// <summary>
		/// Each LOD's authored shading quality (the inside pass uses LOD0's).
		/// </summary>
		private LightQuality[] _lodQualities;

		/// <summary>
		/// The quality each LOD draws with, and a bit per quality any LOD draws with: Fast only differs from Accurate with
		/// Henyey-Greenstein scattering (fewer phase samples; isotropic scattering is exact either way), so with isotropic
		/// scattering every LOD draws with the Accurate variant (one material set, and stripping keeps no Fast variant).
		/// </summary>
		private LightQuality[] _drawQualities;
		private int _qualityMask;
		private bool _phaseHenyeyGreenstein;

		/// <summary>
		/// The chord lookup table (<see cref="PointLightChordTable"/>, keyword <c>_FULUMA_LUT</c>): an array, one slice per
		/// light profile (slice 0: the feature's Scattering settings, isotropic too). In use whenever requested; it replaces
		/// the closed form and the phase keyword, and every LOD draws with the Accurate variant (Fast's samples don't exist
		/// in it).
		/// </summary>
		private bool _lookupRequested;
		private bool _lookupActive;
		private int _lookupRows = PointLightChordTable.Rows;
		private LookupTableBaking _lookupBaking;
		private PointLightChordTableHolder _chordTable;

		/// <summary>
		/// The scattering settings the table is baked for (set with them, used only while the table is).
		/// </summary>
		private PointLightChordModel _lookupModel;

		/// <summary>
		/// The feature's light profiles (slices 1 and up), and the slice descriptions handed to the holder (reused).
		/// </summary>
		private LightProfile[] _lookupProfiles = System.Array.Empty<LightProfile>();
		private PointLightChordSlice[] _lookupSlices = System.Array.Empty<PointLightChordSlice>();

		private PointLightCuller _culler;

		/// <summary>
		/// Camera whose culling <see cref="BeginCulling"/> started and the next preparation consumes.
		/// </summary>
		private Camera _cullingCamera;

		/// <summary>
		/// The current camera's culling was completed and uploaded by the first of its draws to execute.
		/// </summary>
		private bool _cullingFinished;

		/// <summary>
		/// Per camera, with the light buffer: whether its last culling found lights for it (see
		/// <see cref="ILightBufferClient.HadLightBufferLights"/>).
		/// </summary>
		private readonly System.Collections.Generic.Dictionary<Camera, bool> _lightBufferLightsLastFrame =
			new(ReferenceEqualityComparer<Camera>.Instance);

		private bool _warnedMissingDepth;
		private bool _warnedDroppedLights;
		private bool _forceSmallConstantWindow;
		private bool _warnedSkippedClipBoxLights;

		/// <summary>
		/// Constant-buffer path (<see cref="BufferStorage"/> Constant): the window the shader declares (1024 or 4096 rows)
		/// and the device's offset alignment for binding it.
		/// </summary>
		private ConstantBufferWindowLayout _constantWindows;

		/// <summary>
		/// The camera context (and its <see cref="FulumaCameraContext.Generation"/>) this pass last prepared a camera for,
		/// and whether it draws anything for it (see <see cref="FulumaSpotLightRenderPass"/>).
		/// </summary>
		private FulumaCameraContext _preparedContext;
		private int _preparedGeneration;
		private bool _preparedResult;

		/// <summary>
		/// Creates the pass's materials, proxy mesh and culler, and acquires the store's GPU mirror.
		/// </summary>
		/// <param name="store">The store whose point lights this pass draws.</param>
		/// <param name="shader">The point light shader (<c>Hidden/Fuluma/Analytical/PointLight</c>).</param>
		/// <param name="initialCapacity">Capacity, in point lights, of the store's GPU buffers if this pass creates them;
		/// they grow when needed.</param>
		/// <param name="proxyDescriptor">Proxy LODs; null uses the built-in set.</param>
		/// <param name="useLods">False: only the descriptor's LOD0 is built and drawn, and culling takes its fast path.</param>
		/// <param name="lightBuffer">The downsampled light buffer the lights draw into (which ones: its
		/// <see cref="FulumaLightBufferPass.Lights"/>); null draws them all straight onto the camera. Add this pass to it
		/// (<see cref="FulumaLightBufferPass.AddClient"/>) once created.</param>
		/// <param name="useSceneDepth">False: the lights ignore the scene's geometry (no depth reads, no depth texture or
		/// prepass).</param>
		/// <param name="initialSpotCapacity">Capacity, in spot lights, of the store's GPU buffers if this pass creates them
		/// (the mirror holds every light type).</param>
		/// <param name="initialClipBoxCapacity">Capacity, in clip boxes, of the store's GPU box buffers if this pass creates
		/// them.</param>
		/// <param name="dynamicBufferCount">Buffers the store's per-frame GPU data rotates through, 1 to 3, if this pass
		/// creates them.</param>
		/// <param name="bufferType">The GPU buffer type setting, resolved as the spot light pass does so both share the
		/// store's GPU mirror.</param>
		/// <param name="lookupCompute">The chord table's compute bake shader, or null.</param>
		/// <param name="lookupRasterShader">The chord table's full-screen triangle bake shader, or null.</param>
		/// <exception cref="ArgumentNullException"><paramref name="store"/> is null.</exception>
		public FulumaPointLightRenderPass(LightStore store, Shader shader, int initialCapacity = 256,
			PointLightProxyArrayDescriptor proxyDescriptor = null, bool useLods = true, FulumaLightBufferPass lightBuffer = null,
			bool useSceneDepth = true, int initialSpotCapacity = LightGpuMirror.MinimumCapacity,
			int initialClipBoxCapacity = ClipBoxGpuSection.MinimumCapacity,
			int dynamicBufferCount = LightGpuMirror.DefaultRingLength, GpuBufferType bufferType = GpuBufferType.Auto,
			ComputeShader lookupCompute = null, Shader lookupRasterShader = null)
		{
			_lookupCompute = lookupCompute;
			_lookupRasterShader = lookupRasterShader;
			_compatibilityPath = FulumaSpotLightRenderPass.CompatibilityModeActive;
			_lightBufferPass = lightBuffer;
			_useSceneDepth = useSceneDepth;

			// The light buffer reads its own low-resolution depth. Full-resolution draws (no buffer, or the small lights of
			// LargeOnly) read the depth input attachment where supported, else URP's depth texture (always on the
			// Compatibility path).
			var fullResolution = _lightBufferPass == null || SplitsLargeLights;
			_depthAsInputAttachment = _useSceneDepth && fullResolution && _compatibilityPath == false
			                          && FulumaSpotLightRenderPass.DepthInputAttachmentSupported;
			_needsCameraDepthTexture = _useSceneDepth && fullResolution && _depthAsInputAttachment == false;
			ConfigureInput(_needsCameraDepthTexture ? ScriptableRenderPassInput.Depth : ScriptableRenderPassInput.None);
#if UNITY_6000_0_OR_NEWER
			requiresIntermediateTexture = _depthAsInputAttachment;
#endif

			if (store == null)
				throw new ArgumentNullException(nameof(store));

			// Without a shader the pass exists but draws nothing (see IsCreated).
			if (shader == null)
			{
				Debug.LogError(StringUtils.PrependFulumaPrefix(MissingPointLightShaderMessage));
				return;
			}

			// The spot light pass logs why a device can't draw fake lights at all.
			var capabilities = GpuCapabilities.Current;
			BufferStorage = GpuBufferTypes.Resolve(bufferType, capabilities);
			if (BufferStorage == GpuBufferStorage.None)
				return;

			if (BufferStorage == GpuBufferStorage.Constant)
			{
				_constantWindows = FulumaSpotLightRenderPass.ConstantWindows(GpuBufferTypes.SupportsLargeConstantWindow(capabilities),
					capabilities.ConstantBufferOffsetAlignment);
			}

			CreateMaterialAndProxy(shader, proxyDescriptor, useLods);
			SetBufferTypeKeyword(_material);
			if (_lightBufferPass != null)
				CreateLowResolutionMaterial();

			_culler = new PointLightCuller();
			_drawProperties = new MaterialPropertyBlock();
			_lowResolutionDrawProperties = new MaterialPropertyBlock();

			LightGpuMirror.TraceHolder(this, store);
			_mirror = LightGpuMirror.Acquire(store, initialSpotCapacity, initialClipBoxCapacity, dynamicBufferCount,
				constantBuffers: BufferStorage == GpuBufferStorage.Constant, initialPointCapacity: initialCapacity);
		}

		/// <summary>
		/// Whether the lights read the scene's depth, so geometry hides the glow behind it.
		/// </summary>
		public bool UsesSceneDepth => _useSceneDepth;

		/// <summary>
		/// Store this pass draws.
		/// </summary>
		public LightStore Store => _mirror?.Store;

		/// <summary>
		/// Whether URP runs this pass through <c>Execute</c> (Compatibility Mode, read when the pass was created).
		/// </summary>
		public bool UsesCompatibilityPath => _compatibilityPath;

		/// <summary>
		/// Whether full-resolution draws read scene depth as an input attachment (true) or from
		/// <c>_CameraDepthTexture</c> (false).
		/// </summary>
		public bool UsesDepthInputAttachment => _depthAsInputAttachment;

		/// <summary>
		/// Most point lights drawn per camera, over both pools. Visible lights past it are skipped (with a warning).
		/// </summary>
		public int MaxVisibleLights { get; set; } = DefaultMaxVisibleLights;

		/// <summary>
		/// Whether large and camera-inside lights go to the downsampled buffer while the rest draw at full resolution.
		/// </summary>
		internal bool SplitsLargeLights => _lightBufferPass != null && _lightBufferPass.SplitsLargeLights;

		/// <summary>
		/// The downsampled light buffer this pass draws into, or null.
		/// </summary>
		internal FulumaLightBufferPass LightBufferPass => _lightBufferPass;

		/// <summary>
		/// Compatibility path: the camera context the feature shares between its passes and resets per camera (see
		/// <see cref="FulumaCameraContext"/>). Null (a pass used without the feature): every <c>Execute</c> prepares the
		/// camera afresh.
		/// </summary>
		internal FulumaCameraContext CompatibilityContext { get; set; }

		internal Material Material => _material;

		internal Material LowResolutionMaterial => _lowResolutionMaterial;

		internal Mesh ProxyMesh => _proxyMesh;

		/// <summary>
		/// Proxy LODs drawn (submeshes of <see cref="ProxyMesh"/>).
		/// </summary>
		internal int LodCount => _lodQualities?.Length ?? 0;

		/// <summary>
		/// The shading quality LOD <paramref name="lod"/> draws with: its authored one with Henyey-Greenstein scattering,
		/// else Accurate (see <see cref="_drawQualities"/>).
		/// </summary>
		internal LightQuality LodQuality(int lod) => _drawQualities[lod];

		/// <summary>
		/// The material the static pool's lights of a quality and clip class drew with at full resolution, or null if none
		/// was needed yet (tests).
		/// </summary>
		internal Material StaticMaterial(LightQuality quality, int clipClass) => _staticMaterials[MaterialIndex(quality, clipClass)];

		/// <summary>
		/// Whether this pass limits lights by their clip boxes (see <see cref="SetClipBoxes"/>).
		/// </summary>
		public bool ClipBoxesEnabled => _clipBoxesEnabled;

		/// <summary>
		/// Whether the last prepared camera drew with the clip box variants (for tests).
		/// </summary>
		internal bool LastRecordedClipBoxes => _clipBoxesActive;

		/// <summary>
		/// Draw every clipped light with the general clip box variant, as when culling didn't order the lights by clip class
		/// (for tests).
		/// </summary>
		internal bool ForceGeneralClipVariant { get; set; }

		internal PointLightCuller Culler => _culler;

		/// <summary>
		/// Whether the last prepared camera's culling was started by <see cref="BeginCulling"/> (for tests).
		/// </summary>
		internal bool LastCullingStartedEarly { get; private set; }

		/// <summary>
		/// The GPU copy of the store this pass draws (for tests).
		/// </summary>
		internal LightGpuMirror Mirror => _mirror;

		/// <summary>
		/// Whether the pass could be built (a shader, and a GPU that supports it); a pass that couldn't draws nothing.
		/// </summary>
		internal bool IsCreated => _material != null && _mirror != null;

		/// <summary>
		/// The GPU buffer type the pass resolved its setting to on this device; None when it couldn't be created.
		/// </summary>
		internal GpuBufferStorage BufferStorage { get; }

		/// <summary>
		/// Constant-buffer path: bytes of the window each draw binds (16 or 64 KB); 0 with structured buffers.
		/// </summary>
		internal int ConstantWindowBytes => _constantWindows.WindowBytes;

		/// <summary>
		/// Constant-buffer path: binds 16 KB windows even where the device binds 64 KB (tests cover both sizes on one GPU).
		/// </summary>
		internal bool ForceSmallConstantWindow
		{
			get => _forceSmallConstantWindow;
			set
			{
				_forceSmallConstantWindow = value;
				if (BufferStorage != GpuBufferStorage.Constant || IsCreated == false)
					return;

				var capabilities = GpuCapabilities.Current;
				var large = value == false && GpuBufferTypes.SupportsLargeConstantWindow(capabilities);
				_constantWindows = FulumaSpotLightRenderPass.ConstantWindows(large, capabilities.ConstantBufferOffsetAlignment);
				SetBufferTypeKeyword(_material);
				if (_lowResolutionMaterial != null)
					SetBufferTypeKeyword(_lowResolutionMaterial);

				// The quality copies sync their keywords from the holders.
				_holderVersion++;
			}
		}

		/// <summary>
		/// Whether the draws read the chord table (requested, and Henyey-Greenstein scattering is on).
		/// </summary>
		internal bool UsesLookupTable => _lookupActive;

		/// <summary>
		/// The chord table texture while the table is in use (tests).
		/// </summary>
		internal Texture ChordTable => _lookupActive ? _chordTable?.Table : null;

		/// <summary>
		/// What baked the table (the requested type, or the fallback the device needed), while the table is in use (tests).
		/// </summary>
		internal LookupTableBaking LookupBaking => _chordTable?.Baking ?? LookupTableBaking.CPU;

		/// <summary>
		/// Fades the inside pass's glow to 0 where its proxy meets the near plane, over <paramref name="distance"/> (see
		/// <see cref="FulumaSpotLightRenderPass.SetNearPlaneFade"/>).
		/// </summary>
		public void SetNearPlaneFade(bool enabled, float distance)
		{
			distance = math.max(1e-4f, distance);
			_nearFadeCullingDistance = enabled ? distance : 0f;

			ApplyNearPlaneFade(_material, enabled, distance);
			ApplyNearPlaneFade(_lowResolutionMaterial, enabled, distance);
			_holderVersion++;
		}

		/// <summary>
		/// The light model's optional parts, shared with the spot lights (see
		/// <see cref="FulumaSpotLightRenderPass.SetScattering"/>).
		/// </summary>
		public void SetScattering(ScatteringPhase phase, float anisotropy, DistanceFalloff falloff, LampGlare glare)
		{
			var phaseConstants = FulumaSpotLightRenderPass.PhaseConstants(anisotropy);

			ApplyScattering(_material, phase, phaseConstants, falloff, glare);
			ApplyScattering(_lowResolutionMaterial, phase, phaseConstants, falloff, glare);

			// Fast differs from Accurate only with Henyey-Greenstein (see _drawQualities).
			_phaseHenyeyGreenstein = phase == ScatteringPhase.HenyeyGreenstein;
			// Slice 0: the feature's own model (isotropic: g 0).
			_lookupModel = new PointLightChordModel(_phaseHenyeyGreenstein ? anisotropy : 0f, falloff, glare);
			ApplyLookup();

			_holderVersion++;
		}

		/// <summary>
		/// Draws the point lights through the chord lookup table (<see cref="PointLightChordTable"/>) instead of the closed
		/// form and quadrature, isotropic or not: an array with one slice per light profile, slice 0 baked from the
		/// scattering settings, slice n from <paramref name="profiles"/>[n - 1] (a light's
		/// <see cref="Data.PointLightData.Profile"/>). Slices rebake when their settings or profiles change (no pass rebuild).
		/// Applies immediately.
		/// </summary>
		/// <param name="enabled">Whether to use the table.</param>
		/// <param name="rows">The table's rows (clamped to <see cref="PointLightChordTable.MinRows"/> to
		/// <see cref="PointLightChordTable.MaxRows"/>); it is always twice as wide. Changing it recreates the texture.</param>
		/// <param name="baking">How the table is baked; a type the device can't do falls back (see
		/// <see cref="LookupTableBaking"/>, <see cref="LookupBaking"/>). Changing it recreates the texture.</param>
		/// <param name="profiles">The feature's light profiles (null: none); empty entries bake slice 0's model. Changing the
		/// count recreates the texture.</param>
		public void SetLookupTable(bool enabled, int rows = PointLightChordTable.Rows,
			LookupTableBaking baking = LookupTableBaking.PreferGPUCompute, LightProfile[] profiles = null)
		{
			_lookupRequested = enabled;
			_lookupRows = PointLightChordTable.ClampRows(rows);
			_lookupBaking = baking;
			_lookupProfiles = profiles ?? System.Array.Empty<LightProfile>();
			ApplyLookup();
			_holderVersion++;
		}

		/// <summary>
		/// Global multiplier on every light's brightness (the materials' <c>_Intensity</c>). Applies immediately.
		/// </summary>
		public void SetIntensity(float intensity)
		{
			if (_material != null)
				_material.SetFloat(IntensityId, intensity);

			if (_lowResolutionMaterial != null)
				_lowResolutionMaterial.SetFloat(IntensityId, intensity);

			_holderVersion++;
		}

		/// <summary>
		/// Limits lights by their clip boxes (see <see cref="FulumaSpotLightRenderPass.SetClipBoxes"/>): off, or while the
		/// store has no boxes, the variants without them. A clipped ray is integrated in at most <paramref name="pieceLimit"/>
		/// pieces. Applies immediately.
		/// </summary>
		public void SetClipBoxes(bool enabled, int pieceLimit)
		{
			_clipBoxesEnabled = enabled;

			pieceLimit = math.clamp(pieceLimit, FulumaSpotLightRenderPass.MinClipBoxPieces, FulumaSpotLightRenderPass.MaxClipBoxPieces);
			if (_material != null)
				_material.SetFloat(ClipPieceLimitId, pieceLimit);

			if (_lowResolutionMaterial != null)
				_lowResolutionMaterial.SetFloat(ClipPieceLimitId, pieceLimit);

			_holderVersion++;
		}

		/// <summary>
		/// Starts this camera's culling early (see <see cref="FulumaSpotLightRenderPass.BeginCulling"/>).
		/// </summary>
		public void BeginCulling(Camera camera, Matrix4x4 view, Matrix4x4 projection, Vector3 position)
		{
			// Without point lights in the store's GPU copy (uploaded before any camera) there is nothing to cull.
			if (IsCreated == false || camera == null || _mirror.PointLights.StaticCount + _mirror.PointLights.DynamicCount == 0)
				return;

			ScheduleCulling(camera, view, projection, position);
		}

		/// <summary>
		/// Releases the culler, the materials and the proxy mesh, and this pass's hold on the store's GPU mirror.
		/// </summary>
		public void Dispose()
		{
			_culler?.Dispose();
			_culler = null;

			_clipBoxesEnabled = false;
			_chordTable?.Dispose();
			_chordTable = null;

			LightGpuMirror.UntraceHolder(this);
			_mirror?.Release();
			_mirror = null;

			_drawProperties?.Clear();
			_drawProperties = null;

			_lowResolutionDrawProperties?.Clear();
			_lowResolutionDrawProperties = null;

			if (_proxyMesh != null)
			{
				CoreUtils.Destroy(_proxyMesh);
				_proxyMesh = null;
			}

			if (_material != null)
			{
				CoreUtils.Destroy(_material);
				_material = null;
			}

			if (_lowResolutionMaterial != null)
			{
				CoreUtils.Destroy(_lowResolutionMaterial);
				_lowResolutionMaterial = null;
			}

			// The static sets' [0] (Accurate, no boxes) are the holders destroyed above; every other entry is a copy.
			for (var i = 0; i < MaterialSetSize; i++)
			{
				if (i > 0)
				{
					CoreUtils.Destroy(_staticMaterials[i]);
					CoreUtils.Destroy(_staticLowResolutionMaterials[i]);
				}

				CoreUtils.Destroy(_dynamicMaterials[i]);
				CoreUtils.Destroy(_dynamicLowResolutionMaterials[i]);
				_staticMaterials[i] = null;
				_staticLowResolutionMaterials[i] = null;
				_dynamicMaterials[i] = null;
				_dynamicLowResolutionMaterials[i] = null;
			}

			_lightBufferLightsLastFrame.Clear();
		}

		/// <summary>
		/// Starts preparing a camera: takes the camera whose culling <see cref="BeginCulling"/> started (consumed whatever
		/// happens next).
		/// </summary>
		/// <returns>False when there is nothing to draw.</returns>
		private bool TryBeginPreparingCamera(out Camera culledCamera)
		{
			culledCamera = _cullingCamera;
			_cullingCamera = null;
			if (IsCreated && _mirror.PointLights.StaticCount + _mirror.PointLights.DynamicCount > 0)
				return true;

			// Nothing drawn: the last camera's statistics are this one's zeros, not a previous camera's.
			FulumaProfiling.LastVisiblePointLights = 0;
			FulumaProfiling.LastPointLightTriangles = 0;
			Array.Clear(FulumaProfiling.PointLightsPerLod, 0, FulumaProfiling.PointLightsPerLod.Length);
			return false;
		}

		/// <summary>
		/// Finishes preparing a camera once its MSAA sample count is known: depth keywords, its culling (scheduled now if
		/// <see cref="BeginCulling"/> didn't run for it) and the materials' buffers.
		/// </summary>
		private void FinishPreparingCamera(int msaaSamples, Camera camera, Camera culledCamera, Matrix4x4 view,
			Matrix4x4 projection, Vector3 position)
		{
			RefreshLookupTable();

			SetDepthKeywords(msaaSamples);
			_clipBoxesActive = _clipBoxesEnabled && _mirror.ClipBoxes.Active;
			EnsureCullingStarted(camera, culledCamera, view, projection, position);
			BindMaterials(msaaSamples);

			// A CPU bake in flight is uploaded now; a GPU bake is recorded by the path's own hook (RecordLookupBake,
			// OnCameraSetup).
			if (_lookupActive)
				_chordTable.BeforeCamera();
		}

		/// <summary>
		/// Re-describes the table's slices before a camera uses them: profiles edited since (their versions) rebake their
		/// slices; a recreated table goes to the holders before the copies sync from them. Called when preparing a camera,
		/// and before that by the Compatibility path's bake (OnCameraSetup runs before any pass prepares the camera).
		/// </summary>
		private void RefreshLookupTable()
		{
			if (_lookupActive == false || UpdateLookupTable() == false)
				return;

			ApplyLookup(_material);
			ApplyLookup(_lowResolutionMaterial);
			_holderVersion++;
		}

		/// <summary>
		/// False, warned once, when the full-resolution draws need URP's <c>_CameraDepthTexture</c> and URP has none.
		/// </summary>
		/// <param name="needed">Whether these draws read it; when false, whether the pass's configuration does
		/// (<c>_needsCameraDepthTexture</c>).</param>
		private bool HasNeededDepthTexture(bool needed, bool cameraDepthTextureExists)
		{
			if ((needed == false && _needsCameraDepthTexture == false) || cameraDepthTextureExists)
				return true;

			if (_warnedMissingDepth == false)
			{
				Debug.LogWarning(StringUtils.PrependFulumaPrefix(MissingDepthTextureMessage));
				_warnedMissingDepth = true;
			}

			return false;
		}

		private void FillPassData(DrawPassData data, bool lowResolution, Camera camera, DrawSet drawSet)
		{
			data.Mirror = _mirror;
			data.ConstantWindows = _constantWindows;
			data.Mesh = _proxyMesh;
			data.LodQualities = _drawQualities;
			data.QualityMask = _qualityMask;
			data.StaticMaterials = lowResolution ? _staticLowResolutionMaterials : _staticMaterials;
			data.DynamicMaterials = lowResolution ? _dynamicLowResolutionMaterials : _dynamicMaterials;
			data.ClipClasses = _clipBoxesActive;
			data.Properties = lowResolution ? _lowResolutionDrawProperties : _drawProperties;
			data.Pass = this;
			data.Camera = camera;
			data.DrawSet = drawSet;
		}

		/// <summary>
		/// Whether this camera's last culling had lights for the downsampled buffer (a camera not seen yet counts as yes).
		/// Bounded: forgets every camera once it has seen many.
		/// </summary>
		private bool LightBufferLightsLastFrame(Camera camera)
		{
			if (_lightBufferLightsLastFrame.Count > 32)
				_lightBufferLightsLastFrame.Clear();

			return _lightBufferLightsLastFrame.TryGetValue(camera, out var any) == false || any;
		}

		private void CreateMaterialAndProxy(Shader shader, PointLightProxyArrayDescriptor proxyDescriptor, bool useLods)
		{
			var lodCount = useLods ? PointLightProxyArrayDescriptor.MaxLodCount : 1;
			PointLightProxyLods lods;
			try
			{
				lods = PointLightProxyMeshBuilder.CreateLods(proxyDescriptor, lodCount);
			}
			catch (ArgumentException exception) when (proxyDescriptor != null)
			{
				// No LODs, a band below 3 vertices, a resolution out of range, or more vertices than 16-bit indices allow.
				Debug.LogError(StringUtils.PrependFulumaPrefix(string.Format(InvalidProxyDescriptorMessage, exception.Message)),
					proxyDescriptor);
				lods = PointLightProxyMeshBuilder.CreateLods((PointLightProxyArrayDescriptor)null, lodCount);
			}

			_proxyMesh = lods.Mesh;
			_lodScreenSizes = lods.ScreenSizes;
			_lodInflations = lods.Inflations;
			_lodQualities = lods.Qualities;
			_drawQualities = new LightQuality[lods.Count];
			_lodTriangles = new int[lods.Count];
			for (var lod = 0; lod < lods.Count; lod++)
				_lodTriangles[lod] = (int)(_proxyMesh.GetIndexCount(lod) / 3);

			UpdateDrawQualities();

			_material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };

			_depthInputKeyword = new LocalKeyword(shader, DepthInputKeywordName);
			_depthInputMsaaKeyword = new LocalKeyword(shader, DepthInputMsaaKeywordName);
			_depthLowResKeyword = new LocalKeyword(shader, DepthLowResKeywordName);
			_depthNoneKeyword = new LocalKeyword(shader, DepthNoneKeywordName);
			_nearFadeKeyword = new LocalKeyword(shader, NearFadeKeywordName);
			_phaseHenyeyGreensteinKeyword = new LocalKeyword(shader, PhaseHenyeyGreensteinKeywordName);
			_falloffUnityKeyword = new LocalKeyword(shader, FalloffUnityKeywordName);
			_pointLampKeyword = new LocalKeyword(shader, PointLampKeywordName);
			_oneSampleKeyword = new LocalKeyword(shader, OneSampleKeywordName);
			_lookupKeyword = new LocalKeyword(shader, LookupKeywordName);
			_clipBoxesKeyword = new LocalKeyword(shader, ClipBoxesKeywordName);
			_clipBoxSingleKeyword = new LocalKeyword(shader, ClipBoxSingleKeywordName);
			_clipBoxPairKeyword = new LocalKeyword(shader, ClipBoxPairKeywordName);
			_clipBoxUnionKeyword = new LocalKeyword(shader, ClipBoxUnionKeywordName);
			_clipBoxExcludeKeyword = new LocalKeyword(shader, ClipBoxExcludeKeywordName);
			_material.SetKeyword(_depthNoneKeyword, _useSceneDepth == false);
			_material.SetFloat(OutsideZTestId, (float)(_useSceneDepth ? CompareFunction.LessEqual : CompareFunction.Always));
		}

		/// <summary>
		/// The quality each LOD draws with (see <see cref="_drawQualities"/>) and their mask.
		/// </summary>
		private void UpdateDrawQualities()
		{
			_qualityMask = 0;
			for (var lod = 0; lod < _lodQualities.Length; lod++)
			{
				_drawQualities[lod] = _phaseHenyeyGreenstein && _lookupActive == false ? _lodQualities[lod] : LightQuality.Accurate;
				_qualityMask |= 1 << (int)_drawQualities[lod];
			}
		}

		/// <summary>
		/// The material of the draws into the downsampled buffer: the scene depth comes from the buffer's own
		/// low-resolution depth (<c>_DEPTH_LOW_RES</c>).
		/// </summary>
		private void CreateLowResolutionMaterial()
		{
			_lowResolutionMaterial = new Material(_material.shader) { hideFlags = HideFlags.HideAndDontSave };
			_lowResolutionMaterial.SetKeyword(_depthLowResKeyword, _useSceneDepth);
			_lowResolutionMaterial.SetKeyword(_depthNoneKeyword, _useSceneDepth == false);
			_lowResolutionMaterial.SetFloat(OutsideZTestId, _material.GetFloat(OutsideZTestId));
			SetBufferTypeKeyword(_lowResolutionMaterial);
		}

		/// <summary>
		/// The GPU buffer type's keyword (one of the set is always on); the quality copies inherit it.
		/// </summary>
		private void SetBufferTypeKeyword(Material material)
		{
			var shader = material.shader;
			var large = _constantWindows.WindowBytes == GpuCapabilities.LargeConstantWindowBytes;
			var constant = BufferStorage == GpuBufferStorage.Constant;
			material.SetKeyword(new LocalKeyword(shader, StructuredBuffersKeywordName), constant == false);
			material.SetKeyword(new LocalKeyword(shader, ConstantBuffersKeywordName), constant && large == false);
			material.SetKeyword(new LocalKeyword(shader, LargeConstantBuffersKeywordName), constant && large);
		}

		private void ScheduleCulling(Camera camera, Matrix4x4 view, Matrix4x4 projection, Vector3 position)
		{
			using var profilerScope = FulumaProfiling.PointCullingSchedule.Auto();

			var cullingCamera = PointLightCullingCamera.Create(view, projection, position, camera.orthographic,
				camera.nearClipPlane, _lodScreenSizes, _lodInflations,
				SplitsLargeLights ? _lightBufferPass.LargeLightScreenSize : 0f, _nearFadeCullingDistance);

			var partitionByClipClass = _clipBoxesEnabled && _mirror.ClipBoxes.Active && ForceGeneralClipVariant == false;
			_culler.Schedule(_mirror.Store, cullingCamera, _mirror.PointLights.StaticCount, _mirror.PointLights.DynamicCount,
				partitionByClipClass);
			_cullingCamera = camera;
			_cullingFinished = false;

			JobHandle.ScheduleBatchedJobs();
		}

		/// <summary>
		/// CPU culling for this camera; normally already running since <c>OnCameraPreCull</c>.
		/// </summary>
		private void EnsureCullingStarted(Camera camera, Camera culledCamera, Matrix4x4 view, Matrix4x4 projection,
			Vector3 position)
		{
			LastCullingStartedEarly = culledCamera == camera;

			if (LastCullingStartedEarly == false)
				ScheduleCulling(camera, view, projection, position);
		}

		/// <summary>
		/// The full-resolution material's depth keywords for this camera (the downsampled buffer's always reads
		/// <c>_DEPTH_LOW_RES</c>); see <see cref="FulumaSpotLightRenderPass"/>.
		/// </summary>
		private void SetDepthKeywords(int msaaSamples)
		{
			var single = _depthAsInputAttachment && msaaSamples <= 1;
			var multi = _depthAsInputAttachment && msaaSamples > 1;
			if (_material.IsKeywordEnabled(_depthInputKeyword) == single && _material.IsKeywordEnabled(_depthInputMsaaKeyword) == multi)
				return;

			_material.SetKeyword(_depthInputKeyword, single);
			_material.SetKeyword(_depthInputMsaaKeyword, multi);
			_holderVersion++;
		}

		/// <summary>
		/// Per camera, while it is recorded: every material this camera may draw with takes the holder's current state and
		/// its pool's buffers (the mirror uploaded them at <c>beginContextRendering</c> and may have recreated them).
		/// </summary>
		private void BindMaterials(int msaaSamples)
		{
			using var profilerScope = FulumaProfiling.PointMaterialBinding.Auto();

			var classCount = _clipBoxesActive ? ClipClassCount : 1;
			if (_mirror.PointLights.StaticCount > 0)
			{
				BindPool(_material, _staticMaterials, _staticSyncedVersions, classCount, LightTransformMode.Static, msaaSamples);
				if (_lowResolutionMaterial != null)
					BindPool(_lowResolutionMaterial, _staticLowResolutionMaterials, _staticLowResolutionSyncedVersions,
						classCount, LightTransformMode.Static, 1);
			}

			if (_mirror.PointLights.DynamicCount > 0)
			{
				BindPool(_material, _dynamicMaterials, _dynamicSyncedVersions, classCount, LightTransformMode.Dynamic, msaaSamples);
				if (_lowResolutionMaterial != null)
					BindPool(_lowResolutionMaterial, _dynamicLowResolutionMaterials, _dynamicLowResolutionSyncedVersions,
						classCount, LightTransformMode.Dynamic, 1);
			}
		}

		private void BindPool(Material holder, Material[] materials, int[] syncedVersions, int classCount,
			LightTransformMode pool, int msaaSamples)
		{
			var dynamic = pool == LightTransformMode.Dynamic;
			var transforms = dynamic ? _mirror.PointLights.DynamicTransforms : _mirror.PointLights.StaticTransforms;
			var lights = dynamic ? _mirror.PointLights.DynamicLights : _mirror.PointLights.StaticLights;

			for (var quality = 0; quality < QualityCount; quality++)
			{
				if ((_qualityMask & (1 << quality)) == 0)
					continue;

				for (var clipClass = 0; clipClass < classCount; clipClass++)
				{
					var material = MaterialFor(holder, materials, syncedVersions, (LightQuality)quality, clipClass, dynamic);
					material.SetInteger(MsaaSampleCountId, msaaSamples);

					// Constant buffers: the records and the box table are bound per draw (ExecuteDraws, DrawLightWindows).
					if (_mirror.ConstantBuffers)
						continue;

					material.SetBuffer(TransformsId, transforms);
					material.SetBuffer(LightsId, lights);

					if (_clipBoxesActive == false)
						continue;

					material.SetBuffer(ClipBoxesId, _mirror.ClipBoxes.Buffer);
					material.SetBuffer(ClipBoxReferencesId,
						dynamic ? _mirror.PointLights.DynamicClipBoxReferences : _mirror.PointLights.StaticClipBoxReferences);
				}
			}
		}

		/// <summary>
		/// A pool's material for a quality and clip class, created on first use and synced from the holder when the holder
		/// changed since: the static set's Accurate material without boxes is the holder itself; every other one copies the
		/// holder's properties and keywords and adds its quality and clip class keywords.
		/// </summary>
		private Material MaterialFor(Material holder, Material[] materials, int[] syncedVersions, LightQuality quality,
			int clipClass, bool dynamic)
		{
			if (quality == LightQuality.Accurate && clipClass == ClipClassJob.NoBoxes && dynamic == false)
				return materials[0] = holder;

			var index = MaterialIndex(quality, clipClass);
			var material = materials[index];
			if (material != null && syncedVersions[index] == _holderVersion)
				return material;

			material = materials[index] ??= new Material(holder.shader) { hideFlags = HideFlags.HideAndDontSave };
			syncedVersions[index] = _holderVersion;
			material.CopyPropertiesFromMaterial(holder);
			material.SetKeyword(_oneSampleKeyword, quality == LightQuality.Fast);
			material.SetKeyword(_clipBoxSingleKeyword, clipClass == ClipClassJob.OneBox);
			material.SetKeyword(_clipBoxPairKeyword, clipClass == ClipClassJob.KeepMinusSubtract);
			material.SetKeyword(_clipBoxUnionKeyword, clipClass == ClipClassJob.TwoKeeps);
			material.SetKeyword(_clipBoxExcludeKeyword, clipClass == ClipClassJob.TwoSubtracts);
			material.SetKeyword(_clipBoxesKeyword, clipClass == ClipClassJob.General);
			return material;
		}

		/// <summary>
		/// Waits for this camera's culling and uploads the visible indices, once: the first of the camera's draws to
		/// execute does it. Null when nothing is visible.
		/// </summary>
		private PointLightCuller FinishCulling(Camera camera)
		{
			if (_culler == null)
				return null;

			if (_cullingFinished == false)
			{
				_cullingFinished = true;

				// The dynamic transform buffer is locked until its copy job finishes: unlock before the GPU reads it. The
				// constant path's gather also reads this frame's synced dynamic lights and boxes.
				_mirror.CompleteUploads();

				using (FulumaProfiling.PointCullingWait.Auto())
					_culler.Complete(MaxVisibleLights);

				WarnOnceIfLightsDropped();
				RecordDrawStats();

				if (_lightBufferPass != null && camera != null)
					_lightBufferLightsLastFrame[camera] = SplitsLargeLights ? _culler.LowResolutionLights > 0 : _culler.Visible > 0;

				if (_culler.Visible > 0)
				{
					using (FulumaProfiling.PointCullingUpload.Auto())
					{
						if (_mirror.ConstantBuffers)
							_culler.UploadRecords(_mirror.Store, _clipBoxesActive, _constantWindows);
						else
							_culler.Upload();
					}

					WarnOnceIfClipBoxLightsSkipped();
				}
			}

			return _culler.Visible == 0 ? null : _culler;
		}

		/// <summary>
		/// Lights and proxy triangles per LOD, for <see cref="FulumaProfiling"/>.
		/// </summary>
		private void RecordDrawStats()
		{
			var perLod = FulumaProfiling.PointLightsPerLod;
			Array.Clear(perLod, 0, perLod.Length);

			var triangles = 0L;
			for (var lod = 0; lod < math.min(_culler.LodCount, _lodTriangles.Length); lod++)
			{
				var lights = _culler.OutsideDraw(LightTransformMode.Static, lod).length + _culler.OutsideDraw(LightTransformMode.Dynamic, lod).length
				             + _culler.LargeDraw(LightTransformMode.Static, lod).length + _culler.LargeDraw(LightTransformMode.Dynamic, lod).length;
				if (lod == 0)
					lights += _culler.InsideDraw(LightTransformMode.Static).length + _culler.InsideDraw(LightTransformMode.Dynamic).length;

				perLod[lod] = lights;
				triangles += (long)lights * _lodTriangles[lod];
			}

			FulumaProfiling.LastVisiblePointLights = _culler.Visible;
			FulumaProfiling.LastPointLightTriangles = triangles;
		}

		private void WarnOnceIfClipBoxLightsSkipped()
		{
			if (_culler.SkippedClipBoxLights == 0 || _warnedSkippedClipBoxLights)
				return;

			Debug.LogWarning(StringUtils.PrependFulumaPrefix(string.Format(SkippedClipBoxLightsMessage,
				_culler.SkippedClipBoxLights, PointLightRecords.BoxCapacity(_constantWindows.WindowRows), _culler.NeededClipBoxes)));
			_warnedSkippedClipBoxLights = true;
		}

		private void WarnOnceIfLightsDropped()
		{
			if (_culler.Dropped == 0 || _warnedDroppedLights)
				return;

			Debug.LogWarning(StringUtils.PrependFulumaPrefix(DroppedLightsMessage));
			_warnedDroppedLights = true;
		}

		private void ApplyNearPlaneFade(Material material, bool enabled, float distance)
		{
			if (material == null)
				return;

			material.SetKeyword(_nearFadeKeyword, enabled);
			material.SetFloat(NearFadeDistanceId, distance);
		}

		private void ApplyScattering(Material material, ScatteringPhase phase, Vector4 phaseConstants, DistanceFalloff falloff,
			LampGlare glare)
		{
			if (material == null)
				return;

			material.SetKeyword(_phaseHenyeyGreensteinKeyword, phase == ScatteringPhase.HenyeyGreenstein);
			material.SetVector(PhaseId, phaseConstants);
			material.SetKeyword(_falloffUnityKeyword, falloff == DistanceFalloff.Unity);
			material.SetKeyword(_pointLampKeyword, glare == LampGlare.Point);
		}

		/// <summary>
		/// Sets the lookup keyword and table on both holders, and has the table rebaked (deferred) when its settings changed.
		/// </summary>
		private void ApplyLookup()
		{
			_lookupActive = _lookupRequested && _material != null;
			if (_lookupActive)
				UpdateLookupTable();

			ApplyLookup(_material);
			ApplyLookup(_lowResolutionMaterial);

			if (_lodQualities != null)
				UpdateDrawQualities();
		}

		/// <summary>
		/// Describes every slice (slice 0: the feature's model; then one per profile, its anisotropy with the feature's
		/// falloff and lamp) and hands them to the holder, which recreates, rebakes changed slices (deferred to the next
		/// camera that draws: BeforeCamera and the GPU bake passes) or does nothing.
		/// </summary>
		/// <returns>Whether the table is a new texture.</returns>
		private bool UpdateLookupTable()
		{
			var count = 1 + _lookupProfiles.Length;
			if (_lookupSlices.Length != count)
				_lookupSlices = new PointLightChordSlice[count];

			_lookupSlices[0] = new PointLightChordSlice(_lookupModel, null);
			for (var i = 0; i < _lookupProfiles.Length; i++)
			{
				var profile = _lookupProfiles[i];
				var model = profile != null ? new PointLightChordModel(profile.Anisotropy, _lookupModel.Falloff, _lookupModel.Glare) : _lookupModel;
				_lookupSlices[i + 1] = new PointLightChordSlice(model, profile);
			}

			_chordTable ??= new PointLightChordTableHolder(_lookupCompute, _lookupRasterShader);
			return _chordTable.Update(_lookupRows, _lookupSlices, _lookupBaking);
		}

		private void ApplyLookup(Material material)
		{
			if (material == null)
				return;

			// The table holds the phase, isotropic included: the phase keyword is off while it draws. The falloff's scale and the
			// lamp's padding stay keywords (constants in the shader: material values cost 1.8% GPU time on a Mali-G77,
			// docs/dev/LookupTextures.md, "Cost isolation").
			material.SetKeyword(_lookupKeyword, _lookupActive);
			material.SetKeyword(_phaseHenyeyGreensteinKeyword, _phaseHenyeyGreenstein && _lookupActive == false);
			material.SetKeyword(_falloffUnityKeyword, _lookupModel.UnityFalloff);
			material.SetKeyword(_pointLampKeyword, _lookupModel.PointLamp);
			material.SetTexture(ChordTableId, _lookupActive ? _chordTable.Table : null);
			if (_lookupActive == false)
				return;

			material.SetVector(ChordScaleId, PointLightChordTable.ShaderScale(_chordTable.Rows));
			material.SetFloat(ChordSlicesId, _chordTable.SliceCount);
		}

		/// <summary>
		/// Which visible lights a draw pass draws.
		/// </summary>
		private enum DrawSet
		{
			/// <summary>
			/// Every visible light.
			/// </summary>
			All,

			/// <summary>
			/// The small outside lights (full resolution, next to the downsampled buffer).
			/// </summary>
			Small,

			/// <summary>
			/// The inside and large outside lights (the downsampled buffer).
			/// </summary>
			Large
		}

		/// <summary>
		/// The command buffer a draw pass draws through: RenderGraph's raster command buffer, or URP's plain one in
		/// Compatibility Mode (a struct, so neither path boxes or allocates).
		/// </summary>
		private interface IDrawCommands
		{
			void DrawMeshInstancedProcedural(Mesh mesh, int submesh, Material material, int shaderPass, int count,
				MaterialPropertyBlock properties);
		}

		/// <summary>
		/// What one draw pass draws, filled when it is recorded (<see cref="FillPassData"/>).
		/// </summary>
		private class DrawPassData
		{
			public LightGpuMirror Mirror;
			public FulumaPointLightRenderPass Pass;

			/// <summary>
			/// Constant-buffer path: the windows the draws bind.
			/// </summary>
			public ConstantBufferWindowLayout ConstantWindows;
			public Camera Camera;
			public DrawSet DrawSet;
			public Mesh Mesh;
			public LightQuality[] LodQualities;

			/// <summary>
			/// A bit per quality some LOD uses: only those materials are bound.
			/// </summary>
			public int QualityMask;

			/// <summary>
			/// Each pool's materials by quality and clip class (bound per camera, <see cref="BindMaterials"/>; see
			/// <see cref="MaterialIndex"/>); only each quality's plain material is used while <see cref="ClipClasses"/> is
			/// false.
			/// </summary>
			public Material[] StaticMaterials;
			public Material[] DynamicMaterials;
			public bool ClipClasses;

			/// <summary>
			/// The per-draw block: the first light, the visible-index buffer, the buffer's low-resolution depth.
			/// </summary>
			public MaterialPropertyBlock Properties;

			/// <summary>
			/// The camera's culler, set when the pass executes (after <see cref="FinishCulling"/>).
			/// </summary>
			public PointLightCuller Culler;
		}
	}
}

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
	/// visible-index list, and issues one instanced draw per pool (static, dynamic), clip class, shader pass and proxy LOD: the inside pass always with LOD0, the outside pass with the LOD culling picked from each light's screen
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
	/// (<see cref="ClipClasses"/>) and each class draws with its own variant.
	/// </para>
	/// <para>
	/// Point lights draw through the chord lookup table; with <see cref="SetUnprofiledLookupTable"/> off, unprofiled ones
	/// draw with the closed form instead (no table, each LOD with its <see cref="LightQuality"/> under Henyey-Greenstein
	/// scattering), culling ordering them apart from the profiled ones, which keep the table. A light's profile is its
	/// slot in the store's profile table (<see cref="LightStore.SetProfile"/>), drawn while <see cref="SetProfileDrawing"/>
	/// says so.
	/// </para>
	/// </remarks>
#if UNITY_6000_5_OR_NEWER
	// Immutable: shader property IDs.
	[NoAutoStaticsCleanup]
#endif
	internal partial class FulumaPointLightRenderPass : ScriptableRenderPass, ILightBufferClient, ILookupTableConsumer, IDisposable
	{
		/// <summary>
		/// Default of <see cref="MaxVisibleLights"/>.
		/// </summary>
		public const int DefaultMaxVisibleLights = 65536;

		/// <summary>
		/// Default of the release delay (<see cref="SetLightProfileSlots"/>), seconds.
		/// </summary>
		public const float DefaultLightProfileReleaseDelay = 15f;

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

		private const string ClipBoxesKeywordName = "_FULUMA_CLIP_BOXES";
		private const string ClipBoxSingleKeywordName = "_FULUMA_CLIP_BOX_SINGLE";
		private const string ClipBoxPairKeywordName = "_FULUMA_CLIP_BOX_PAIR";
		private const string ClipBoxUnionKeywordName = "_FULUMA_CLIP_BOX_UNION";
		private const string ClipBoxExcludeKeywordName = "_FULUMA_CLIP_BOX_EXCLUDE";
		private const string TwoColorGradientKeywordName = "_FULUMA_2COLOR_GRADIENT_PROFILE";
		private const string AccurateChordColumnsKeywordName = "_FULUMA_ACCURATE_CHORD_COLUMNS";
		private const string ClosedFormKeywordName = "_FULUMA_POINT_CLOSED_FORM";
		private const string PhaseHenyeyGreensteinKeywordName = "_FULUMA_PHASE_HG";
		private const string OneSampleKeywordName = "_FULUMA_ONE_SAMPLE";
		private const string StructuredBuffersKeywordName = "_FULUMA_STRUCTURED_BUFFERS";
		private const string ConstantBuffersKeywordName = "_FULUMA_CONSTANT_BUFFERS";
		private const string LargeConstantBuffersKeywordName = "_FULUMA_CONSTANT_BUFFERS_LARGE";

		/// <summary>
		/// Clip classes drawn with their own material (<see cref="ClipClasses"/>): no boxes, one box, keep minus subtract,
		/// two keeps, two subtracts, general.
		/// </summary>
		private const int ClipClassCount = ClipClasses.Count;

		/// <summary>
		/// Shading qualities (<see cref="LightQuality"/>): only the closed form under Henyey-Greenstein scattering tells them
		/// apart (Fast: 3 phase samples in phi instead of a rational variable); every other light draws with the Accurate material.
		/// </summary>
		private const int QualityCount = 2;

		/// <summary>
		/// Materials per pool and resolution: one per quality and point light class (<see cref="LightClasses.Key"/>: clip
		/// class, then the profile flag: monochrome, two-color gradient, or with the table off profiled monochrome).
		/// </summary>
		private const int MaterialSetSize = QualityCount * LightClasses.Count;

		/// <summary>
		/// <c>_FulumaNearFadeScale</c> with the near-plane fade off: any eye depth past the near plane gives full glow.
		/// </summary>
		private const float NoNearFadeScale = 1e9f;

		private static readonly int OutsideZTestId = Shader.PropertyToID("_FulumaOutsideZTest");
		private static readonly int TransformsId = Shader.PropertyToID("_FulumaPointTransforms");
		private static readonly int LightsId = Shader.PropertyToID("_FulumaPointLights");
		private static readonly int MsaaSampleCountId = Shader.PropertyToID("_FulumaMsaaSampleCount");
		private static readonly int IntensityId = Shader.PropertyToID("_Intensity");
		private static readonly int NearFadeScaleId = Shader.PropertyToID("_FulumaNearFadeScale");
		private static readonly int ChordTableId = Shader.PropertyToID("_FulumaPointChordTable");
		private static readonly int ChordScaleId = Shader.PropertyToID("_FulumaPointChordScale");
		private static readonly int LightModelId = Shader.PropertyToID("_FulumaPointLightModel");
		private static readonly int ProfileSlicesId = Shader.PropertyToID("_FulumaPointProfileSlices");
		private static readonly int ProfileCountId = Shader.PropertyToID("_FulumaPointProfileCount");
		private static readonly int ColoredTableId = Shader.PropertyToID("_FulumaPointColoredTable");
		private static readonly int ProfileColorsId = Shader.PropertyToID("_FulumaPointProfileColors");
		private static readonly int PhaseId = Shader.PropertyToID("_FulumaPhase");

		private static readonly int VisibleLightsId = Shader.PropertyToID("_FulumaVisiblePointLights");
		private static readonly int VisibleOffsetId = Shader.PropertyToID("_FulumaVisibleOffset");
		private static readonly int LowResDepthId = Shader.PropertyToID("_FulumaLowResDepth");
		private static readonly int RecordsId = Shader.PropertyToID("FulumaPointLightRecords");
		private static readonly int BoxTableId = Shader.PropertyToID("FulumaClipBoxRecords");
		private static readonly int ClipBoxesId = Shader.PropertyToID("_FulumaClipBoxes");
		private static readonly int ClipBoxReferencesId = Shader.PropertyToID("_FulumaPointClipBoxReferences");
		private static readonly int ClipPieceLimitId = Shader.PropertyToID("_FulumaClipPieceLimit");

		/// <summary>
		/// The closed form's <c>_FulumaPhase</c>: (a, b, m) of <see cref="FulumaSpotLightRenderPass.PhaseConstants"/> and, in
		/// w, kappa = (1 - g) / (1 + g), the slope of the Henyey-Greenstein samples' variable (one division less per pixel).
		/// </summary>
		internal static Vector4 ClosedFormPhase(float anisotropy)
		{
			var constants = FulumaSpotLightRenderPass.PhaseConstants(anisotropy);
			constants.w = (constants.y - constants.z) / constants.x;
			return constants;
		}

		/// <summary>
		/// The closed form's <c>_FulumaPointLightModel</c>: <see cref="PointLightChordTable.ShaderModel"/> and, in w, the
		/// Henyey-Greenstein phase straight back, (1 - g) / (1 + g)^2 = a / (b + m)^1.5 of <paramref name="phase"/>
		/// (<see cref="ClosedFormPhase"/>), which the closed form carries (the samples integrate the rest).
		/// </summary>
		internal static Vector4 ClosedFormModel(bool unityFalloff, bool pointLamp, Vector4 phase)
		{
			var model = PointLightChordTable.ShaderModel(unityFalloff, pointLamp);
			var onePlusG = math.sqrt(phase.y + phase.z);
			model.w = phase.x / (onePlusG * onePlusG * onePlusG);
			return model;
		}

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
			else if (data.ClipClassCount > 1 && culler.BoxTable != null)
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
			var lodCount = math.min(culler.LodCount, data.LodCount);

			// Material by material (class: clip class, then the profile flag), then LOD by LOD: blending is additive, so the
			// order is free. The inside pass always uses LOD0. Monochrome lights draw with variants without the colored path; a
			// class without lights draws nothing. With the table off, unprofiled lights (flag 0) draw with the closed form,
			// each LOD with its quality under Henyey-Greenstein, and profiled ones only while their table is ready (else they
			// are skipped, culling having put them in classes of their own).
			var materials = pool == LightTransformMode.Static ? data.StaticMaterials : data.DynamicMaterials;
			for (var clipClass = 0; clipClass < data.ClipClassCount; clipClass++)
			for (var flag = 0; flag < data.FlagCount; flag++)
			{
				var closedForm = data.ClosedForm && flag == 0;
				if ((closedForm == false && data.TableReady == false) ||
				    (flag == LightClasses.PointTwoColor && data.DrawsGradients == false))
					continue;

				var key = LightClasses.Key(clipClass, flag);
				var byQuality = closedForm && data.FastShading;
				var material = materials[MaterialIndex(LightQuality.Accurate, key)];

				if (large)
				{
					var insideMaterial = byQuality ? materials[MaterialIndex(data.LodQualities[0], key)] : material;
					Draw(cmd, data, insideMaterial, key, InsidePass, 0, culler.InsideDraw(pool, out var classes), classes);
				}

				for (var lod = 0; lod < lodCount; lod++)
				{
					var lodMaterial = byQuality ? materials[MaterialIndex(data.LodQualities[lod], key)] : material;

					if (small)
						Draw(cmd, data, lodMaterial, key, OutsidePass, lod, culler.OutsideDraw(pool, lod, out var classes), classes);

					if (large)
						Draw(cmd, data, lodMaterial, key, OutsidePass, lod, culler.LargeDraw(pool, lod, out var classes), classes);
				}
			}
		}

		/// <summary>
		/// A material's index in its set: by quality, then class (<see cref="LightClasses.Key"/>).
		/// </summary>
		private static int MaterialIndex(LightQuality quality, int key) => (int)quality * LightClasses.Count + key;

		/// <summary>
		/// One class's lights of one region. A region lists its classes in order (<paramref name="classes"/>).
		/// </summary>
		private static void Draw<TCommands>(TCommands cmd, DrawPassData data, Material material, int key, int shaderPass,
			int lod, RangeInt lights, LightClassCounts classes) where TCommands : struct, IDrawCommands
		{
			if (lights.length == 0 || material == null)
				return;

			var start = lights.start + classes.Before(key);
			var count = classes[key];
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
		/// Whether a light may draw <paramref name="previous"/>'s slice while <paramref name="key"/>'s has none: the same
		/// profile (or the Scattering settings) and the same falloff and lamp, which the shader's keywords already follow;
		/// only the anisotropy (the table's own content) may differ for that frame.
		/// </summary>
		private static bool CanDrawInstead(in LookupSliceKey previous, in LookupSliceKey key)
			=> previous.Profile == key.Profile && previous.Falloff == key.Falloff && previous.Glare == key.Glare;

		/// <summary>
		/// The chord table's GPU bake shaders (<see cref="LookupTableBaking"/>); null: that path doesn't exist.
		/// </summary>
		private ComputeShader _lookupCompute;
		private Shader _lookupRasterShader;

		private bool _depthAsInputAttachment;

		/// <summary>
		/// <see cref="FulumaSpotLightRenderPass.CompatibilityModeActive"/> when this pass was created.
		/// </summary>
		private readonly bool _compatibilityPath;

		private bool _useSceneDepth;

		/// <summary>
		/// Whether the full-resolution draws read URP's <c>_CameraDepthTexture</c> (scene depth without a depth input
		/// attachment; follows <see cref="SplitsLargeLights"/>).
		/// </summary>
		private bool _needsCameraDepthTexture;

		/// <summary>
		/// The downsampled light buffer this pass draws into; null at full resolution.
		/// </summary>
		private readonly FulumaLightBufferPass _lightBufferPass;

		/// <summary>
		/// The materials each pool draws with, by quality and class (<see cref="MaterialIndex"/>). Each pool needs its own
		/// because the pool's buffers are bound on the materials. The static Accurate entry without boxes and profile flag is
		/// the holder itself (<see cref="_material"/> / <see cref="_lowResolutionMaterial"/>); every other one is a copy,
		/// created on first use and synced from its holder when that changed (<see cref="_holderVersion"/>).
		/// </summary>
		private readonly Material[] _staticMaterials = new Material[MaterialSetSize];
		private readonly Material[] _staticLowResolutionMaterials = new Material[MaterialSetSize];
		private readonly Material[] _dynamicMaterials = new Material[MaterialSetSize];
		private readonly Material[] _dynamicLowResolutionMaterials = new Material[MaterialSetSize];

		private readonly int[] _staticSyncedVersions = new int[MaterialSetSize];
		private readonly int[] _staticLowResolutionSyncedVersions = new int[MaterialSetSize];
		private readonly int[] _dynamicSyncedVersions = new int[MaterialSetSize];
		private readonly int[] _dynamicLowResolutionSyncedVersions = new int[MaterialSetSize];

		/// <summary>
		/// Per camera, with the light buffer: whether its last culling found lights for it (see
		/// <see cref="ILightBufferClient.HadLightBufferLights"/>).
		/// </summary>
		private readonly System.Collections.Generic.Dictionary<Camera, bool> _lightBufferLightsLastFrame =
			new(ReferenceEqualityComparer<Camera>.Instance);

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
		private LocalKeyword _clipBoxesKeyword;
		private LocalKeyword _clipBoxSingleKeyword;
		private LocalKeyword _clipBoxPairKeyword;
		private LocalKeyword _clipBoxUnionKeyword;
		private LocalKeyword _clipBoxExcludeKeyword;
		private LocalKeyword _twoColorGradientKeyword;
		private LocalKeyword _accurateChordColumnsKeyword;
		private LocalKeyword _closedFormKeyword;
		private LocalKeyword _phaseHenyeyGreensteinKeyword;
		private LocalKeyword _oneSampleKeyword;

		/// <summary>
		/// Bumped whenever a holder changes: a copy is re-synced only when its synced version is older.
		/// </summary>
		private int _holderVersion = 1;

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

		/// <summary>
		/// What <see cref="_proxyMesh"/> was built from (see <see cref="TryHandOverProxyLods"/>).
		/// </summary>
		private ProxyLodsKey _proxyKey;

		// Per LOD, one slot for each LOD the culler can sort into (PointLightProxyArrayDescriptor.MaxLodCount); the first
		// _builtLodCount hold the proxy mesh's LODs. For culling: switch sizes and inflations; for statistics: triangles.
		private readonly float[] _lodScreenSizes = new float[PointLightProxyArrayDescriptor.MaxLodCount];
		private readonly float[] _lodInflations = new float[PointLightProxyArrayDescriptor.MaxLodCount];
		private readonly int[] _lodTriangles = new int[PointLightProxyArrayDescriptor.MaxLodCount];

		/// <summary>
		/// Per LOD its authored <see cref="LightQuality"/>: only the closed form (unprofiled lights with the table off)
		/// under Henyey-Greenstein scattering reads them.
		/// </summary>
		private readonly LightQuality[] _lodQualities = new LightQuality[PointLightProxyArrayDescriptor.MaxLodCount];

		/// <summary>
		/// LODs the proxy mesh holds: every LOD of the descriptor, whether or not <see cref="_useLods"/>.
		/// </summary>
		private int _builtLodCount;

		/// <summary>
		/// Whether culling picks a LOD per light (<see cref="SetLods"/>); off: LOD0 for every light.
		/// </summary>
		private bool _useLods;

		/// <summary>
		/// A bit per quality any drawn LOD uses (<see cref="LodCount"/>).
		/// </summary>
		private int _qualityMask;

		/// <summary>
		/// Whether unprofiled lights draw with the closed form instead of the chord table (<see cref="SetUnprofiledLookupTable"/>
		/// off): no slice for them, and no table held while no profile is set either.
		/// </summary>
		private bool _closedForm;

		/// <summary>
		/// Whether profiled lights draw with their profiles (the feature's Point Light Profiles; off: like unprofiled ones)
		/// and two-color profiles with their gradient (Point Light Profile Colors; off: monochrome), and whether the
		/// store's point lights had a profile since then (the table is held for them whatever <see cref="_closedForm"/>
		/// says, <see cref="RefreshProfileHold"/>).
		/// </summary>
		private bool _profilesEnabled;
		private bool _profileColorsEnabled;
		private bool _holdsProfileTable;

		/// <summary>
		/// The closed form's phase: Henyey-Greenstein (<c>_FULUMA_PHASE_HG</c>, with <see cref="_phaseConstants"/>) or
		/// isotropic.
		/// </summary>
		private bool _phaseHenyeyGreenstein;
		private Vector4 _phaseConstants = ClosedFormPhase(0f);

		/// <summary>
		/// Whether the drawn tables have slices and a texture, as of the last camera that culled or prepared: lights drawn
		/// through them are skipped meanwhile.
		/// </summary>
		private bool _tableReady;

		/// <summary>
		/// The chord lookup table (<see cref="PointLightChordTable"/>) monochrome point lights draw through (with
		/// <see cref="_closedForm"/>, only the profiled ones) and the colored table two-color gradient profiles draw through (<see cref="LookupTableKind.PointColored"/>: the chord
		/// integral and the one with the profile's Blend weight inside it in one RGBA16F slice), both held from the shared registry (<see cref="LookupTableRegistry"/>) for this pass's rows and
		/// column layout: a slice per light profile some light uses (the feature's Scattering settings count as one), shared
		/// with every pass and feature asking for the same one. This pass states its slices at each settle
		/// (<see cref="CollectLookupRequests"/>) and reads where they landed when a camera is prepared
		/// (<see cref="RefreshLookupBindings"/>). Null while not held (<see cref="HoldLookupTables"/>). The LODs' authored
		/// <see cref="LightQuality"/> only applies to the closed form.
		/// </summary>
		private int _lookupRows = PointLightChordTable.Rows;
		private LookupTableBaking _lookupBaking;
		private LookupTable _chordTable;
		private LookupTable _coloredTable;

		/// <summary>
		/// The tables of new rows or columns, held from the change until a settle has given them this pass's slices: until
		/// then the lights keep drawing from the current ones (<see cref="SwitchToSettledTables"/>).
		/// </summary>
		private LookupTable _nextChordTable;
		private LookupTable _nextColoredTable;
		private bool _nextTablesSettled;

		/// <summary>
		/// The scattering settings the Scattering slice is baked from, and the falloff and lamp every slice uses.
		/// </summary>
		private PointLightChordModel _lookupModel;

		/// <summary>
		/// The tables' column layout (<see cref="PointLightLookupAccuracy"/>), part of their key.
		/// </summary>
		private PointLightLookupAccuracy _lookupColumns;

		/// <summary>
		/// How long a slice nothing uses is kept, and the tables' slice count strategy.
		/// </summary>
		private float _profileReleaseDelay = DefaultLightProfileReleaseDelay;
		private LookupTableStrategy _lookupStrategy;

		/// <summary>
		/// Profile slot to chord table slice, uploaded as <see cref="_profileRemap"/>; and the tables' layout versions it
		/// was built for. A profile whose key has no slice yet keeps the slice of the key it last drew with while that one
		/// exists (<see cref="_boundKeys"/>), else -1: the shader skips its lights for the frame.
		/// </summary>
		private Unity.Collections.NativeList<short> _remap;

		/// <summary>
		/// Per profile slot, the slice key it last drew with (<see cref="UpdateProfileClasses"/>).
		/// </summary>
		private Unity.Collections.NativeList<BoundKey> _boundKeys;
		// A table's LayoutVersion only counts within that table: UnboundLayout after the drawn tables change, since a new
		// table may be at the version the old one was bound at.
		private const int UnboundLayout = int.MinValue;

		private int _remapChordLayout = UnboundLayout;
		private int _remapColoredLayout = UnboundLayout;
		private bool _remapStale = true;

		/// <summary>
		/// Whether the remap or the classes changed since the remap texture and the colors were uploaded, and the remap
		/// length the holders' <c>_FulumaPointProfileCount</c> was set for.
		/// </summary>
		private bool _remapChanged = true;
		private bool _profileColorsDirty = true;
		private int _boundRemapLength = -1;

		/// <summary>
		/// What <see cref="UpdateProfileClasses"/> last ran for: while a camera's key is the same, the classes and the remap
		/// hold.
		/// </summary>
		private ProfileFlagsKey _flagsKey;
		private bool _flagsKeyValid;

		/// <summary>
		/// Per profile slot how its lights draw (<see cref="DrawClass"/>) and the identity of the store profile that was
		/// decided for: a slot keeps its draw class until the wanted one's slice exists, for the same profile only.
		/// </summary>
		private Unity.Collections.NativeList<byte> _drawClasses;
		private Unity.Collections.NativeList<UnityObjectId> _drawProfiles;

		/// <summary>
		/// Whether some profile slot point lights use has a colored slice, and with <see cref="_closedForm"/> whether a
		/// profiled monochrome one has a chord slice (<see cref="UpdateProfileClasses"/>).
		/// </summary>
		private bool _drawsGradients;
		private bool _drawsProfiled;

		/// <summary>
		/// The keys this pass asked for at the last settle, hashed (<see cref="CollectLookupRequests"/>).
		/// </summary>
		private int _requestedKeysHash;

		/// <summary>
		/// Profile slot to slice, as the shader reads it: an R16_SFloat texture, one texel per profile slot (exact integers
		/// up to 2048, the texture array's layer limit; Unity won't create integer textures it can't sample). A material array
		/// measured the same on phones and capped the profiles (archived in the repository's
		/// Fuluma/Assets/Archive/PointLightProfileRemapArray).
		/// </summary>
		private Texture2D _profileRemap;

		/// <summary>
		/// Per profile slot, as the vertex stage reads it (RGBA16F, rows of 256 slots in pairs, <see cref="ProfileRemapLayout"/>):
		/// the core color (linear), then in the row below the edge color. Monochrome profiles hold white, so a light drawn
		/// with the colored variant a frame early still looks right.
		/// </summary>
		private Texture2D _profileColors;

		/// <summary>
		/// Per profile slot its culling class flag (<see cref="UpdateProfileClasses"/>): the culling partition's input (copied
		/// by the culler).
		/// </summary>
		private Unity.Collections.NativeList<byte> _profileFlags;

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
		/// What the last scheduled culling read (<see cref="CullingReuseKey"/>), while its result is still the culler's.
		/// </summary>
		private CullingReuseKey _culledKey;
		private bool _culledKeyValid;

		/// <summary>
		/// Changes whenever <see cref="_profileFlags"/> does (the partition reads it): part of the reuse key.
		/// </summary>
		private int _profileFlagsVersion;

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
		/// <param name="proxySource">The pass this one replaces, or null: its proxy mesh is taken over when it was built
		/// from the same descriptor, contents and LOD count (<see cref="TryHandOverProxyLods"/>).</param>
		/// <exception cref="ArgumentNullException"><paramref name="store"/> is null.</exception>
		public FulumaPointLightRenderPass(LightStore store, Shader shader, int initialCapacity = 256,
			PointLightProxyArrayDescriptor proxyDescriptor = null, bool useLods = true, FulumaLightBufferPass lightBuffer = null,
			bool useSceneDepth = true, int initialSpotCapacity = LightGpuMirror.MinimumCapacity,
			int initialClipBoxCapacity = ClipBoxGpuSection.MinimumCapacity,
			int dynamicBufferCount = LightGpuMirror.DefaultRingLength, GpuBufferType bufferType = GpuBufferType.Auto,
			ComputeShader lookupCompute = null, Shader lookupRasterShader = null, FulumaPointLightRenderPass proxySource = null)
		{
			_lookupCompute = lookupCompute;
			_lookupRasterShader = lookupRasterShader;
			_compatibilityPath = FulumaSpotLightRenderPass.CompatibilityModeActive;
			_lightBufferPass = lightBuffer;
			_useSceneDepth = useSceneDepth;

			ConfigureFullResolutionDepth();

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

			CreateMaterialAndProxy(shader, proxyDescriptor, useLods, proxySource);
			SetBufferTypeKeyword(_material);
			if (_lightBufferPass != null)
				CreateLowResolutionMaterial();

			_culler = new PointLightCuller();
			_culledKeyValid = false;
			_remap = new Unity.Collections.NativeList<short>(16, Unity.Collections.Allocator.Persistent);
			_boundKeys = new Unity.Collections.NativeList<BoundKey>(16, Unity.Collections.Allocator.Persistent);
			// At construction, not lazily: a pass URP rebuilds mid-frame picks up the table its predecessor let go of, with
			// its slices, before the next settle.
			AcquireLookupTables();
			LookupTableRegistry.Register(this);
			_profileFlags = new Unity.Collections.NativeList<byte>(16, Unity.Collections.Allocator.Persistent);
			_drawClasses = new Unity.Collections.NativeList<byte>(16, Unity.Collections.Allocator.Persistent);
			_drawProfiles = new Unity.Collections.NativeList<UnityObjectId>(16, Unity.Collections.Allocator.Persistent);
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
		/// Whether this pass limits lights by their clip boxes (see <see cref="SetClipBoxes"/>).
		/// </summary>
		public bool ClipBoxesEnabled => _clipBoxesEnabled;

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
		internal int LodCount => _useLods ? _builtLodCount : math.min(1, _builtLodCount);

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
		/// Whether the last camera reused the previous culling (same camera, matrices, store generation and settings):
		/// no culling job, no visible-index upload.
		/// </summary>
		internal bool LastCullingReused { get; private set; }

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

				// The clip class copies sync their keywords from the holders.
				_holderVersion++;
			}
		}

		/// <summary>
		/// The chord table texture, once a camera was prepared (tests).
		/// </summary>
		internal Texture ChordTable => _chordTable?.Texture;

		/// <summary>
		/// What baked the table (the requested type, or the fallback the device needed), once a camera was prepared (tests).
		/// </summary>
		internal LookupTableBaking LookupBaking => _chordTable?.Baking ?? LookupTableBaking.Cpu;

		/// <summary>
		/// Slices the table array has (occupied or free), as of the last prepared camera (tests).
		/// </summary>
		internal int ProfileSliceCapacity => _chordTable?.Capacity ?? 0;

		/// <summary>
		/// Slices holding a profile some light uses (or used within the release delay), as of the last prepared camera
		/// (tests).
		/// </summary>
		internal int OccupiedProfileSlices => _chordTable?.Occupied ?? 0;

		/// <summary>
		/// The colored table array, once a colored profile was used (tests).
		/// </summary>
		internal Texture ColoredTable => _coloredTable?.Texture;

		/// <summary>
		/// What baked the colored table (the requested type, or the fallback the device needed), once a camera was prepared
		/// (tests, development tools).
		/// </summary>
		internal LookupTableBaking ColoredLookupBaking => _coloredTable?.Baking ?? LookupTableBaking.Cpu;

		/// <summary>
		/// Colored slices holding a colored profile some light uses (or used within the release delay), as of the last
		/// prepared camera (tests).
		/// </summary>
		internal int OccupiedColoredSlices => _coloredTable?.Occupied ?? 0;

		/// <summary>
		/// Profile flags the materials are bound for (<see cref="FlagCount"/>; tests).
		/// </summary>
		internal int DrawnProfileFlags => FlagCount;

		/// <summary>
		/// Whether the last culling ordered the lights by profile flag: some light's profile draws with a two-color gradient,
		/// or with the closed form some profile is set (tests).
		/// </summary>
		internal bool LastCullingPartitionedByProfile => _culler != null && _culler.PartitionedByProfile;

		/// <summary>
		/// Whether the last culling ordered the lights by clip class (tests).
		/// </summary>
		internal bool LastCullingPartitionedByClipClass => _culler != null && _culler.PartitionedByClipClass;

		/// <summary>
		/// The feature that created this pass (null: a pass made by hand, tests). While it is inactive
		/// (<see cref="ScriptableRendererFeature.SetActive"/>) or destroyed, URP draws nothing with this pass, so it asks
		/// the lookup tables for nothing either: its slices go after their release delay.
		/// </summary>
		internal ScriptableRendererFeature Owner { get; set; }

		/// <summary>
		/// Whether the owning feature draws (always, for a pass without one).
		/// </summary>
		private bool OwnerDraws => Owner is null || (Owner != null && Owner.isActive);

		/// <summary>
		/// Profile slots the remap covers: every slot of the store's table (only those point lights use get an entry; the
		/// others keep theirs).
		/// </summary>
		private int RemapLength => math.max(1, _mirror?.Store != null ? _mirror.Store.ProfileSlotRange : 0);

		/// <summary>
		/// Profile flags drawn (<see cref="LightClasses"/>): with the table off and a profiled monochrome light drawn, 3
		/// (closed form, colored, profiled); while some profile of this pass draws with its two-color gradient, 2 (monochrome
		/// and colored); else 1 (the colored table is shared: other features' colored profiles don't count).
		/// </summary>
		private int FlagCount => _drawsProfiled ? 3 : _drawsGradients ? 2 : 1;

		/// <summary>
		/// Whether unprofiled lights draw with the closed form, each LOD with its own quality: Henyey-Greenstein scattering
		/// and some Fast LOD (isotropic scattering is exact either way: Fast LODs draw with the Accurate material).
		/// </summary>
		private bool FastShading
			=> _closedForm && _phaseHenyeyGreenstein && (_qualityMask & (1 << (int)LightQuality.Fast)) != 0;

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
		/// Follows the light buffer's new <see cref="FulumaLightBufferPass.Lights"/>: the full-resolution draws' depth
		/// source and URP's depth inputs from the next frame, and forgets which cameras had lights for the buffer.
		/// </summary>
		public void OnLightBufferLightsChanged()
		{
			ConfigureFullResolutionDepth();
			_lightBufferLightsLastFrame.Clear();
		}

		/// <summary>
		/// Whether culling picks a proxy LOD per light by its screen size, from the next camera; off: every light draws with
		/// LOD0 and culling takes its fast path. The proxy mesh holds every LOD either way, so nothing is built.
		/// </summary>
		public void SetLods(bool enabled)
		{
			if (enabled == _useLods)
				return;

			_useLods = enabled;
			UpdateQualityMask();

			// The reuse key doesn't hold the LOD count.
			_culledKeyValid = false;
		}

		/// <summary>
		/// Draws with <paramref name="shader"/> from the next camera: the holder materials take it (Unity keeps their
		/// properties and keyword states by name, and the scene depth keywords are set again), and so do the copies, which
		/// sync from them again (nothing is destroyed: this runs inside <c>OnValidate</c> too). The feature applies every
		/// other setting again after it. Ignored for null or the shader
		/// already in use, and on a pass created without a shader (which the feature rebuilds instead).
		/// </summary>
		public void SetShader(Shader shader)
		{
			if (shader == null || _material == null || shader == _material.shader)
				return;

			_material.shader = shader;
			if (_lowResolutionMaterial != null)
				_lowResolutionMaterial.shader = shader;

			CreateKeywords(shader);
			SetBufferTypeKeyword(_material);
			if (_lowResolutionMaterial != null)
				SetBufferTypeKeyword(_lowResolutionMaterial);

			ApplySceneDepth();
			ApplyModelKeywords(_material);
			if (_lowResolutionMaterial != null)
				ApplyModelKeywords(_lowResolutionMaterial);

			SetCopiesShader(shader);
			_holderVersion++;
		}

		/// <summary>
		/// The chord table's GPU bake shaders, for the next bakes (slices already baked stay); null: that path falls back.
		/// </summary>
		public void SetLookupShaders(ComputeShader lookupCompute, Shader lookupRasterShader)
		{
			_lookupCompute = lookupCompute;
			_lookupRasterShader = lookupRasterShader;
		}

		/// <summary>
		/// Whether the lights read the scene's depth, from the next frame (see <see cref="UsesSceneDepth"/>): the depth
		/// keywords and outside-pass depth test of the materials, the full-resolution draws' depth source and URP's depth
		/// inputs. The light buffer pass follows separately (<see cref="FulumaLightBufferPass.UsesSceneDepth"/>).
		/// </summary>
		public void SetSceneDepth(bool enabled)
		{
			if (enabled == _useSceneDepth)
				return;

			_useSceneDepth = enabled;
			ConfigureFullResolutionDepth();
			_lightBufferLightsLastFrame.Clear();
			ApplySceneDepth();
			_holderVersion++;
		}

		/// <summary>
		/// Hands this pass's proxy mesh to a pass replacing it, when <paramref name="key"/> is what it was built from: the
		/// mesh then belongs to the caller and this pass (being replaced, never drawn again) no longer destroys it.
		/// </summary>
		internal bool TryHandOverProxyLods(in ProxyLodsKey key, out PointLightProxyLods lods)
		{
			if (_proxyMesh == null || _proxyKey != key)
			{
				lods = default;
				return false;
			}

			lods = new PointLightProxyLods(_proxyMesh, _lodInflations.AsSpan(0, _builtLodCount).ToArray(),
				_lodScreenSizes.AsSpan(0, _builtLodCount).ToArray(), _lodQualities.AsSpan(0, _builtLodCount).ToArray());
			_proxyMesh = null;
			return true;
		}

		/// <summary>
		/// The light model's optional parts, shared with the spot lights (see
		/// <see cref="FulumaSpotLightRenderPass.SetScattering"/>): slice 0 of the chord table is baked from them, and every
		/// slice uses the falloff and lamp. The table follows when the next camera is prepared.
		/// </summary>
		public void SetScattering(ScatteringPhase phase, float anisotropy, DistanceFalloff falloff, LampGlare glare)
		{
			// Slice 0: the feature's own model (isotropic: g 0), in the table's column layout.
			_lookupModel = new PointLightChordModel(phase == ScatteringPhase.HenyeyGreenstein ? anisotropy : 0f, falloff, glare,
				_lookupColumns);

			// The closed form reads the phase in the shader (a keyword and its constants).
			_phaseHenyeyGreenstein = phase == ScatteringPhase.HenyeyGreenstein;
			_phaseConstants = ClosedFormPhase(anisotropy);
			_remapStale = true;
			ApplyModelKeywords(_material);
			ApplyModelKeywords(_lowResolutionMaterial);
			_holderVersion++;
		}

		/// <summary>
		/// The chord lookup table (<see cref="PointLightChordTable"/>) the point lights draw through: an array with one
		/// slice per light profile in use (<see cref="LightStore.SetProfile"/>) and one for the scattering settings. Slices
		/// rebake when their settings or profiles change (no pass rebuild); the table follows when the next camera is
		/// prepared.
		/// </summary>
		/// <param name="rows">The table's rows (clamped to <see cref="PointLightChordTable.MinRows"/> to
		/// <see cref="PointLightChordTable.MaxRows"/>); it is always twice as wide. Changing it recreates the texture.</param>
		/// <param name="baking">How the table is baked; a type the device can't do falls back (see
		/// <see cref="LookupTableBaking"/>, <see cref="LookupBaking"/>). Changing it recreates the texture.</param>
		/// <param name="accuracy">The table's column layout (<see cref="PointLightLookupAccuracy"/>): changing it rebakes every
		/// slice and switches the shader variant.</param>
		public void SetLookupTable(int rows = PointLightChordTable.Rows,
			LookupTableBaking baking = LookupTableBaking.PreferGpuCompute,
			PointLightLookupAccuracy accuracy = PointLightLookupAccuracy.SqrtChordColumns)
		{
			rows = PointLightChordTable.ClampRows(rows);
			var keyChanged = rows != _lookupRows || accuracy != _lookupColumns;
			_lookupRows = rows;
			_lookupBaking = baking;
			_remapStale = true;

			if (accuracy != _lookupColumns)
			{
				_lookupColumns = accuracy;
				_lookupModel = new PointLightChordModel(_lookupModel.Anisotropy, _lookupModel.Falloff, _lookupModel.Glare, accuracy);
				ApplyModelKeywords(_material);
				ApplyModelKeywords(_lowResolutionMaterial);
				_holderVersion++;
			}

			// After the columns: the tables are keyed by them.
			if (keyChanged && IsCreated && _chordTable != null)
				AcquireLookupTables();

			HoldLookupTables();
		}

		/// <summary>
		/// Whether lights with a profile (<see cref="LightStore.SetProfile"/>) draw with it, through the chord table with that
		/// profile's slice; off, like unprofiled lights (the Scattering slice, or the closed form with
		/// <see cref="SetUnprofiledLookupTable"/> off). With <paramref name="colors"/> off, a two-color profile draws
		/// monochrome (its chord slice, no gradient). Applies from the next settle (the slices) and camera (the bindings).
		/// </summary>
		public void SetProfileDrawing(bool enabled, bool colors)
		{
			if (enabled == _profilesEnabled && colors == _profileColorsEnabled)
				return;

			_profilesEnabled = enabled;
			_profileColorsEnabled = colors;
			_remapStale = true;
			RefreshProfileHold();
		}

		/// <summary>
		/// Whether unprofiled lights (no profile, or profiles off) draw through the chord table
		/// (true, the default: the slice of the Scattering settings) or with the closed form (false: no table slice or bake
		/// for them; exact with isotropic scattering, Henyey-Greenstein adds a quadrature of 3 nodes, in a rational variable
		/// on Accurate LODs and in phi on Fast ones). Profiled lights always draw through the table, which is held only while they may need it. Applies
		/// from the next camera, without rebuilding the pass.
		/// </summary>
		public void SetUnprofiledLookupTable(bool enabled)
		{
			if (_closedForm == (enabled == false))
				return;

			_closedForm = enabled == false;
			_remapStale = true;
			ApplyModelKeywords(_material);
			ApplyModelKeywords(_lowResolutionMaterial);
			_holderVersion++;
			HoldLookupTables();
		}

		/// <summary>
		/// How profile slices come and go (<see cref="LookupTable"/>): a profile no light has used for
		/// <paramref name="releaseDelay"/> seconds loses its slice, and the array's slice count follows
		/// <paramref name="strategy"/>. Applies from the next frame (the next settle).
		/// </summary>
		public void SetLightProfileSlots(float releaseDelay, LookupTableStrategy strategy)
		{
			_profileReleaseDelay = math.max(0f, releaseDelay);
			_lookupStrategy = strategy;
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
			// Without point lights in the store's GPU copy (uploaded before any camera), or a table to draw them through
			// (unprofiled lights with the closed form need none), there is nothing to cull.
			if (IsCreated == false || camera == null || PrepareLookupTable() == false ||
			    _mirror.PointLights.StaticCount + _mirror.PointLights.DynamicCount == 0)
				return;

			ScheduleCulling(camera, view, projection, position);
		}

		/// <summary>
		/// The material the static pool's lights of a quality, clip class and profile flag (<see cref="LightClasses"/>) drew
		/// with at full resolution, or null if none was needed yet (tests).
		/// </summary>
		internal Material StaticMaterial(LightQuality quality, int clipClass, int flag = 0)
			=> _staticMaterials[MaterialIndex(quality, LightClasses.Key(clipClass, flag))];

		/// <summary>
		/// Whether unprofiled lights draw with the closed form (tests).
		/// </summary>
		internal bool UsesClosedForm => _closedForm;

		/// <summary>
		/// Whether the pass holds the lookup tables (tests).
		/// </summary>
		internal bool HoldsLookupTables => _chordTable != null;

		/// <summary>
		/// The chord table's slices (test messages).
		/// </summary>
		internal string DescribeChordSlices() => _chordTable?.DescribeSlices() ?? "no table";

		/// <summary>
		/// What a camera's preparation does for the tables, alone (tests: its allocations).
		/// </summary>
		internal void RefreshLookupBindingsForTests() => RefreshLookupBindings();

		/// <summary>
		/// The slice profile slot <paramref name="profile"/> draws with, as of the last prepared camera (tests).
		/// </summary>
		internal int SliceOfProfile(int profile) => _remap.Length > 0 ? _remap[math.min(profile, _remap.Length - 1)] : 0;

		/// <summary>
		/// The colored slice profile slot <paramref name="profile"/> draws with, or -1 (monochrome), as of the last prepared
		/// camera (tests).
		/// </summary>
		internal int ColoredSliceOfProfile(int profile) => TryGetColoredSlice(profile, out var slice) ? slice : -1;

		/// <summary>
		/// <see cref="SliceOfProfile(int)"/> of the slot <paramref name="profile"/> holds in the store (tests).
		/// </summary>
		internal int SliceOfProfile(LightProfile profile) => SliceOfProfile(_mirror.Store.ProfileSlotOf(profile));

		/// <summary>
		/// <see cref="ColoredSliceOfProfile(int)"/> of the slot <paramref name="profile"/> holds in the store (tests).
		/// </summary>
		internal int ColoredSliceOfProfile(LightProfile profile) => ColoredSliceOfProfile(_mirror.Store.ProfileSlotOf(profile));

		/// <summary>
		/// Before a camera culls or prepares: switches to the next tables once settled, and brings the drawn tables' textures
		/// up to date (created by their first reader). Lights drawn through them are skipped while neither has slices and a
		/// texture (<see cref="_tableReady"/>; a pass rebuilt mid-frame with new table settings has none: it skips that frame
		/// instead of reading an unbound array). Colored profiles take no chord slice, so the colored table alone may hold
		/// every light's.
		/// </summary>
		/// <returns>Whether some light can draw: the tables are ready, or unprofiled lights draw with the closed form.</returns>
		private bool PrepareLookupTable()
		{
			SwitchToSettledTables();
			_tableReady = IsReady(_chordTable) | IsReady(_coloredTable);
			return _tableReady || _closedForm;

			static bool IsReady(LookupTable table)
			{
				if (table == null || table.Capacity == 0)
					return false;

				table.BeforeCamera();
				return table.Texture != null;
			}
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
			if (IsCreated && PrepareLookupTable() && _mirror.PointLights.StaticCount + _mirror.PointLights.DynamicCount > 0)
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
			RefreshLookupBindings();

			SetDepthKeywords(msaaSamples);
			_clipBoxesActive = _clipBoxesEnabled && _mirror.ClipBoxes.Active;
			EnsureCullingStarted(camera, culledCamera, view, projection, position);
			BindMaterials(msaaSamples);
		}

		/// <summary>
		/// Before a camera draws: uploads the tables' finished CPU bakes (GPU bakes are recorded by the path's own hook:
		/// <see cref="LookupTableRegistry.Import"/>, OnCameraSetup), brings the classes and the remap up to date
		/// (<see cref="UpdateProfileClasses"/>), uploads the remap and the per-profile colors where they changed, and binds
		/// the tables on the holders before the copies sync from them when a table's layout (a slice moved, appeared or
		/// went, or the texture was recreated) or a texture changed.
		/// </summary>
		private void RefreshLookupBindings()
		{
			_chordTable?.BeforeCamera();
			_coloredTable?.BeforeCamera();
			UpdateProfileClasses();

			var chordLayout = _chordTable?.LayoutVersion ?? -1;
			var coloredLayout = _coloredTable?.LayoutVersion ?? -1;
			var rebind = chordLayout != _remapChordLayout || coloredLayout != _remapColoredLayout;
			if (_remapChanged || _profileRemap == null)
			{
				rebind |= UploadProfileRemap();
				_remapChanged = false;
			}

			if (_profileColorsDirty || _profileColors == null)
			{
				rebind |= UploadProfileColors();
				_profileColorsDirty = false;
			}

			if (rebind == false)
				return;

			_remapChordLayout = chordLayout;
			_remapColoredLayout = coloredLayout;
			ApplyLookupTable(_material);
			ApplyLookupTable(_lowResolutionMaterial);
			_holderVersion++;
		}

		/// <summary>
		/// The remap (profile slot to slice) where the shader reads it: the R16_SFloat texture (<see cref="ProfileRemapLayout"/>),
		/// recreated when the slot range outgrows it; slots past the remap read slice 0's entry (the shader clamps to it).
		/// </summary>
		/// <returns>Whether the texture was recreated or the remap's length changed (the holders need their bindings).</returns>
		private bool UploadProfileRemap()
		{
			var recreated = ProfileRemapLayout.Ensure(ref _profileRemap, _remap.Length, 1,
				UnityEngine.Experimental.Rendering.GraphicsFormat.R16_SFloat, "Fuluma Point Light Profile Slices");

			// Row-major, 256 slots per row: texel index = slot.
			var texels = _profileRemap.GetPixelData<half>(0);
			for (var slot = 0; slot < texels.Length; slot++)
				texels[slot] = new half(slot < _remap.Length ? _remap[slot] : 0);

			_profileRemap.Apply(false, false);
			var lengthChanged = _remap.Length != _boundRemapLength;
			_boundRemapLength = _remap.Length;
			return recreated || lengthChanged;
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
			data.LodCount = LodCount;
			data.StaticMaterials = lowResolution ? _staticLowResolutionMaterials : _staticMaterials;
			data.DynamicMaterials = lowResolution ? _dynamicLowResolutionMaterials : _dynamicMaterials;
			data.ClipClassCount = _clipBoxesActive ? ClipClassCount : 1;
			data.FlagCount = FlagCount;
			data.DrawsGradients = _drawsGradients;
			data.ClosedForm = _closedForm;
			data.FastShading = FastShading;
			data.TableReady = _tableReady;
			data.LodQualities = _lodQualities;
			data.Properties = lowResolution ? _lowResolutionDrawProperties : _drawProperties;
			data.Pass = this;
			data.Camera = camera;
			data.DrawSet = drawSet;
		}

		/// <summary>
		/// The light buffer reads its own low-resolution depth. Full-resolution draws (no buffer, or the small lights of
		/// LargeOnly) read the depth input attachment where supported, else URP's depth texture (always on the
		/// Compatibility path).
		/// </summary>
		private void ConfigureFullResolutionDepth()
		{
			var fullResolution = _lightBufferPass == null || SplitsLargeLights;
			_depthAsInputAttachment = _useSceneDepth && fullResolution && _compatibilityPath == false
			                          && FulumaSpotLightRenderPass.DepthInputAttachmentSupported;
			_needsCameraDepthTexture = _useSceneDepth && fullResolution && _depthAsInputAttachment == false;
			ConfigureInput(_needsCameraDepthTexture ? ScriptableRenderPassInput.Depth : ScriptableRenderPassInput.None);
#if UNITY_6000_0_OR_NEWER
			requiresIntermediateTexture = _depthAsInputAttachment;
#endif
		}

		/// <summary>
		/// <see cref="_qualityMask"/> from the LODs drawn now (<see cref="LodCount"/>).
		/// </summary>
		private void UpdateQualityMask()
		{
			_qualityMask = 0;
			for (var lod = 0; lod < LodCount; lod++)
				_qualityMask |= 1 << (int)_lodQualities[lod];
		}

		/// <summary>
		/// The scene depth keywords and outside-pass depth test of the holder materials (<see cref="_useSceneDepth"/>); the
		/// copies take them when they sync.
		/// </summary>
		private void ApplySceneDepth()
		{
			var zTest = (float)(_useSceneDepth ? CompareFunction.LessEqual : CompareFunction.Always);
			if (_material != null)
			{
				_material.SetKeyword(_depthNoneKeyword, _useSceneDepth == false);
				_material.SetFloat(OutsideZTestId, zTest);
			}

			if (_lowResolutionMaterial != null)
			{
				_lowResolutionMaterial.SetKeyword(_depthLowResKeyword, _useSceneDepth);
				_lowResolutionMaterial.SetKeyword(_depthNoneKeyword, _useSceneDepth == false);
				_lowResolutionMaterial.SetFloat(OutsideZTestId, zTest);
			}
		}

		/// <summary>
		/// Gives every material copy <paramref name="shader"/> ([0] of the static sets is the holder itself); they sync
		/// their properties and keywords from the holders on next use.
		/// </summary>
		private void SetCopiesShader(Shader shader)
		{
			for (var i = 0; i < MaterialSetSize; i++)
			{
				if (i > 0)
				{
					SetShaderOf(_staticMaterials[i], shader);
					SetShaderOf(_staticLowResolutionMaterials[i], shader);
				}

				SetShaderOf(_dynamicMaterials[i], shader);
				SetShaderOf(_dynamicLowResolutionMaterials[i], shader);
			}

			static void SetShaderOf(Material material, Shader shader)
			{
				if (material != null)
					material.shader = shader;
			}
		}

		/// <summary>
		/// Destroys every material copy ([0] of the static sets is the holder itself).
		/// </summary>
		private void DestroyMaterialCopies()
		{
			for (var i = 0; i < MaterialSetSize; i++)
			{
				if (i > 0)
				{
					CoreUtils.Destroy(_staticMaterials[i]);
					CoreUtils.Destroy(_staticLowResolutionMaterials[i]);
					_staticMaterials[i] = null;
					_staticLowResolutionMaterials[i] = null;
				}

				CoreUtils.Destroy(_dynamicMaterials[i]);
				CoreUtils.Destroy(_dynamicLowResolutionMaterials[i]);
				_dynamicMaterials[i] = null;
				_dynamicLowResolutionMaterials[i] = null;
			}
		}

		/// <summary>
		/// Builds the proxy mesh LODs; an invalid descriptor logs why and falls back to the built-in LODs.
		/// </summary>
		private static PointLightProxyLods CreateProxyLods(PointLightProxyArrayDescriptor proxyDescriptor, int lodCount)
		{
			try
			{
				return PointLightProxyMeshBuilder.CreateLods(proxyDescriptor, lodCount);
			}
			catch (ArgumentException exception) when (proxyDescriptor != null)
			{
				// No LODs, a band below 3 vertices, a resolution out of range, or more vertices than 16-bit indices allow.
				Debug.LogError(StringUtils.PrependFulumaPrefix(string.Format(InvalidProxyDescriptorMessage, exception.Message)),
					proxyDescriptor);
				return PointLightProxyMeshBuilder.CreateLods((PointLightProxyArrayDescriptor)null, lodCount);
			}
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

		private void CreateMaterialAndProxy(Shader shader, PointLightProxyArrayDescriptor proxyDescriptor, bool useLods,
			FulumaPointLightRenderPass proxySource)
		{
			// Every LOD is built, whether or not they are used: SetLods switches between them and LOD0 in place.
			const int lodCount = PointLightProxyArrayDescriptor.MaxLodCount;
			_proxyKey = ProxyLodsKey.Of(proxyDescriptor, lodCount);
			if (proxySource == null || proxySource.TryHandOverProxyLods(_proxyKey, out var lods) == false)
				lods = CreateProxyLods(proxyDescriptor, lodCount);

			_proxyMesh = lods.Mesh;
			_builtLodCount = lods.Count;
			for (var lod = 0; lod < lods.Count; lod++)
			{
				_lodTriangles[lod] = (int)(_proxyMesh.GetIndexCount(lod) / 3);
				_lodScreenSizes[lod] = lods.ScreenSizes[lod];
				_lodInflations[lod] = lods.Inflations[lod];
				_lodQualities[lod] = lods.Qualities[lod];
			}

			_useLods = useLods;
			UpdateQualityMask();

			_material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
			CreateKeywords(shader);
			ApplySceneDepth();
			ApplyModelKeywords(_material);
		}

		/// <summary>
		/// The keywords this pass sets, for <paramref name="shader"/> (a <see cref="LocalKeyword"/> belongs to one shader).
		/// </summary>
		private void CreateKeywords(Shader shader)
		{
			_depthInputKeyword = new LocalKeyword(shader, DepthInputKeywordName);
			_depthInputMsaaKeyword = new LocalKeyword(shader, DepthInputMsaaKeywordName);
			_depthLowResKeyword = new LocalKeyword(shader, DepthLowResKeywordName);
			_depthNoneKeyword = new LocalKeyword(shader, DepthNoneKeywordName);
			_clipBoxesKeyword = new LocalKeyword(shader, ClipBoxesKeywordName);
			_clipBoxSingleKeyword = new LocalKeyword(shader, ClipBoxSingleKeywordName);
			_clipBoxPairKeyword = new LocalKeyword(shader, ClipBoxPairKeywordName);
			_clipBoxUnionKeyword = new LocalKeyword(shader, ClipBoxUnionKeywordName);
			_clipBoxExcludeKeyword = new LocalKeyword(shader, ClipBoxExcludeKeywordName);
			_twoColorGradientKeyword = new LocalKeyword(shader, TwoColorGradientKeywordName);
			_accurateChordColumnsKeyword = new LocalKeyword(shader, AccurateChordColumnsKeywordName);
			_closedFormKeyword = new LocalKeyword(shader, ClosedFormKeywordName);
			_phaseHenyeyGreensteinKeyword = new LocalKeyword(shader, PhaseHenyeyGreensteinKeywordName);
			_oneSampleKeyword = new LocalKeyword(shader, OneSampleKeywordName);
		}

		/// <summary>
		/// The material of the draws into the downsampled buffer: the scene depth comes from the buffer's own
		/// low-resolution depth (<c>_DEPTH_LOW_RES</c>).
		/// </summary>
		private void CreateLowResolutionMaterial()
		{
			_lowResolutionMaterial = new Material(_material.shader) { hideFlags = HideFlags.HideAndDontSave };
			ApplySceneDepth();
			SetBufferTypeKeyword(_lowResolutionMaterial);
			ApplyModelKeywords(_lowResolutionMaterial);
		}

		/// <summary>
		/// The GPU buffer type's keyword (one of the set is always on); the clip class copies inherit it.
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

			var clipBoxes = _clipBoxesEnabled && _mirror.ClipBoxes.Active;
			var partitionByClipClass = clipBoxes && ForceGeneralClipVariant == false;
			var largeLightScreenSize = SplitsLargeLights ? _lightBufferPass.LargeLightScreenSize : 0f;
			UpdateProfileClasses();
			var key = CullingReuseKeyFor(camera, view, projection, largeLightScreenSize, clipBoxes, partitionByClipClass,
				_profileFlagsVersion);

			// The last culling was for this camera with the same matrices, store and settings: its result still holds.
			_cullingCamera = camera;
			LastCullingReused = _culledKeyValid && key.Equals(_culledKey);
			if (LastCullingReused)
				return;

			var cullingCamera = PointLightCullingCamera.Create(view, projection, position, camera.orthographic,
				camera.nearClipPlane, _lodScreenSizes.AsSpan(0, LodCount), _lodInflations.AsSpan(0, LodCount), largeLightScreenSize,
				_nearFadeCullingDistance);

			_culler.Schedule(_mirror.Store, cullingCamera, _mirror.PointLights.StaticCount, _mirror.PointLights.DynamicCount,
				partitionByClipClass, _profileFlags.AsArray(), clipBoxes ? ClipClasses.General : ClipClasses.NoBoxes);
			_culledKey = key;
			_culledKeyValid = true;
			_cullingFinished = false;

			JobHandle.ScheduleBatchedJobs();
		}

		/// <summary>
		/// The <see cref="CullingReuseKey"/> of a culling with these inputs (<paramref name="passVersion"/>: anything else
		/// of the pass's that culling reads). The camera's position, projection type and near plane are in its matrices,
		/// the light counts in the store's generation.
		/// </summary>
		private CullingReuseKey CullingReuseKeyFor(Camera camera, Matrix4x4 view, Matrix4x4 projection,
			float largeLightScreenSize, bool clipBoxes, bool partitionByClipClass, int passVersion)
		{
			var store = _mirror.Store;
			var constantBuffers = _mirror.ConstantBuffers;
			return new CullingReuseKey
			{
				View = view,
				Projection = projection,
				Camera = CullingReuseKey.IdOf(camera),
				StoreGeneration = store != null ? store.Generation : 0,
				StoreEpoch = store != null ? store.Epoch : 0,
				LargeLightScreenSize = largeLightScreenSize,
				NearFadeCullingDistance = _nearFadeCullingDistance,
				MaxVisibleLights = MaxVisibleLights,
				ConstantWindowBytes = constantBuffers ? _constantWindows.WindowBytes : 0,
				PassVersion = passVersion,
				PartitionByClipClass = partitionByClipClass,
				ConstantBuffers = constantBuffers,
				ClipBoxesActive = clipBoxes
			};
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
			var flagCount = FlagCount;
			if (_mirror.PointLights.StaticCount > 0)
			{
				BindPool(_material, _staticMaterials, _staticSyncedVersions, classCount, flagCount, LightTransformMode.Static,
					msaaSamples);
				if (_lowResolutionMaterial != null)
					BindPool(_lowResolutionMaterial, _staticLowResolutionMaterials, _staticLowResolutionSyncedVersions,
						classCount, flagCount, LightTransformMode.Static, 1);
			}

			if (_mirror.PointLights.DynamicCount > 0)
			{
				BindPool(_material, _dynamicMaterials, _dynamicSyncedVersions, classCount, flagCount, LightTransformMode.Dynamic,
					msaaSamples);
				if (_lowResolutionMaterial != null)
					BindPool(_lowResolutionMaterial, _dynamicLowResolutionMaterials, _dynamicLowResolutionSyncedVersions,
						classCount, flagCount, LightTransformMode.Dynamic, 1);
			}
		}

		private void BindPool(Material holder, Material[] materials, int[] syncedVersions, int classCount, int flagCount,
			LightTransformMode pool, int msaaSamples)
		{
			var dynamic = pool == LightTransformMode.Dynamic;
			var transforms = dynamic ? _mirror.PointLights.DynamicTransforms : _mirror.PointLights.StaticTransforms;
			var lights = dynamic ? _mirror.PointLights.DynamicLights : _mirror.PointLights.StaticLights;
			var fastShading = FastShading;

			for (var quality = 0; quality < QualityCount; quality++)
			for (var clipClass = 0; clipClass < classCount; clipClass++)
			for (var flag = 0; flag < flagCount; flag++)
			{
				// Fast only for the closed form's lights under Henyey-Greenstein (flag 0 with the table off); colored ones only
				// while a colored slice exists (the table off draws profiled monochrome lights as flag 2 without them).
				if ((quality == (int)LightQuality.Fast && (fastShading == false || flag != 0)) ||
				    (flag == LightClasses.PointTwoColor && _drawsGradients == false))
					continue;

				var key = LightClasses.Key(clipClass, flag);
				var material = MaterialFor(holder, materials, syncedVersions, (LightQuality)quality, key, dynamic);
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

		/// <summary>
		/// A pool's material for a quality and class (<see cref="LightClasses.Key"/>), created on first use and synced from
		/// the holder when the holder changed since: the static set's Accurate material without boxes and profile flag is
		/// the holder itself; every other one copies the holder's properties and keywords and adds its clip class and path
		/// keywords (<see cref="ApplyPathKeywords"/>).
		/// </summary>
		private Material MaterialFor(Material holder, Material[] materials, int[] syncedVersions, LightQuality quality, int key,
			bool dynamic)
		{
			var index = MaterialIndex(quality, key);
			if (index == 0 && dynamic == false)
				return materials[0] = holder;

			var clipClass = key / LightClasses.FlagCount;
			var material = materials[index];
			if (material != null && syncedVersions[index] == _holderVersion)
				return material;

			material = materials[index] ??= new Material(holder.shader) { hideFlags = HideFlags.HideAndDontSave };
			syncedVersions[index] = _holderVersion;
			material.CopyPropertiesFromMaterial(holder);
			ApplyLookupTable(material);
			material.SetKeyword(_clipBoxSingleKeyword, clipClass == ClipClasses.OneBox);
			material.SetKeyword(_clipBoxPairKeyword, clipClass == ClipClasses.KeepMinusSubtract);
			material.SetKeyword(_clipBoxUnionKeyword, clipClass == ClipClasses.TwoKeeps);
			material.SetKeyword(_clipBoxExcludeKeyword, clipClass == ClipClasses.TwoSubtracts);
			material.SetKeyword(_clipBoxesKeyword, clipClass == ClipClasses.General);
			ApplyPathKeywords(material, key % LightClasses.FlagCount, quality);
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

			// The dynamic transform buffer is locked until its copy job finishes: unlock before the GPU reads it, every camera
			// (a reused culling schedules nothing, but the frame's uploads still lock). The constant path's gather also reads
			// this frame's synced dynamic lights and boxes.
			_mirror.CompleteUploads();

			if (_cullingFinished == false)
			{
				_cullingFinished = true;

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
				_culler.SkippedClipBoxLights, PointLightRecords.ClipBoxLimit(_constantWindows.WindowRows), _culler.NeededClipBoxes)));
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

			material.SetFloat(NearFadeScaleId, enabled ? 1f / distance : NoNearFadeScale);
		}

		/// <summary>
		/// On a holder: the falloff's scale and the lamp's padding (material values, <see cref="PointLightChordTable.ShaderModel"/>;
		/// the table holds the phase and the window, the closed form reads the window's kind from them too), the closed
		/// form's phase constants, and the path keywords of the holder's own class (no profile flag, Accurate).
		/// </summary>
		private void ApplyModelKeywords(Material material)
		{
			if (material == null)
				return;

			material.SetVector(LightModelId, ClosedFormModel(_lookupModel.UnityFalloff, _lookupModel.PointLamp, _phaseConstants));
			material.SetVector(PhaseId, _phaseConstants);
			ApplyPathKeywords(material, 0, LightQuality.Accurate);
		}

		/// <summary>
		/// How a material's lights are integrated, by their profile flag (<see cref="LightClasses"/>) and LOD quality: the
		/// closed form (flag 0 with the table off; its phase, and Fast's phi samples under Henyey-Greenstein) or the table
		/// (its column layout; the colored table for two-color gradients). Each material gets the keywords of one path
		/// only (stripping keeps no other combination).
		/// </summary>
		private void ApplyPathKeywords(Material material, int flag, LightQuality quality)
		{
			var closedForm = _closedForm && flag == 0;

			// The column layout of the table drawn from (the next one's only once it is drawn).
			var columns = _chordTable != null ? _chordTable.Key.Columns : _lookupColumns;
			material.SetKeyword(_closedFormKeyword, closedForm);
			material.SetKeyword(_phaseHenyeyGreensteinKeyword, closedForm && _phaseHenyeyGreenstein);
			material.SetKeyword(_oneSampleKeyword, closedForm && _phaseHenyeyGreenstein && quality == LightQuality.Fast);
			material.SetKeyword(_twoColorGradientKeyword, flag == LightClasses.PointTwoColor);
			material.SetKeyword(_accurateChordColumnsKeyword,
				closedForm == false && columns == PointLightLookupAccuracy.AccurateChordColumns);
		}

		/// <summary>
		/// Holds the tables while some light may draw through them (unprofiled lights with the table on, or a profile is
		/// set), else lets them go (and so their slices, after the release delay).
		/// </summary>
		private void HoldLookupTables()
		{
			if (IsCreated == false)
				return;

			if (_closedForm == false || _holdsProfileTable)
			{
				if (_chordTable == null)
					AcquireLookupTables();

				return;
			}

			if (_chordTable == null)
				return;

			ReleaseNextTables();
			LookupTableRegistry.Release(_chordTable);
			LookupTableRegistry.Release(_coloredTable);
			_chordTable = null;
			_coloredTable = null;
			_remapChordLayout = UnboundLayout;
			_remapColoredLayout = UnboundLayout;
			_tableReady = false;
			_remapStale = true;
			ApplyModelKeywords(_material);
			ApplyModelKeywords(_lowResolutionMaterial);
			_holderVersion++;
		}

		/// <summary>
		/// Holds the chord and colored tables of this pass's rows and column layout from the registry. At construction they
		/// are the drawn ones; after a change they are the next ones, drawn once a settle has given them their slices
		/// (<see cref="SwitchToSettledTables"/>), the current ones meanwhile. Changing back before that drops the next ones.
		/// </summary>
		private void AcquireLookupTables()
		{
			var chordKey = new LookupTableKey(LookupTableKind.PointChord, _lookupRows, _lookupColumns);
			var coloredKey = new LookupTableKey(LookupTableKind.PointColored, _lookupRows, _lookupColumns);
			ReleaseNextTables();
			if (_chordTable == null)
			{
				_chordTable = LookupTableRegistry.Acquire(chordKey);
				_coloredTable = LookupTableRegistry.Acquire(coloredKey);
				_remapChordLayout = UnboundLayout;
				_remapColoredLayout = UnboundLayout;
				_remapStale = true;
				return;
			}

			if (_chordTable.Key.Equals(chordKey))
				return;

			_nextChordTable = LookupTableRegistry.Acquire(chordKey);
			_nextColoredTable = LookupTableRegistry.Acquire(coloredKey);
			_nextTablesSettled = false;
		}

		private void ReleaseNextTables()
		{
			LookupTableRegistry.Release(_nextChordTable);
			LookupTableRegistry.Release(_nextColoredTable);
			_nextChordTable = null;
			_nextColoredTable = null;
			_nextTablesSettled = false;
		}

		/// <summary>
		/// Draws from the next tables once a settle has given them this pass's slices, letting the current ones go; called
		/// before a camera culls or prepares, so a camera never finds the current tables without slices.
		/// </summary>
		private void SwitchToSettledTables()
		{
			if (_nextChordTable == null || _nextTablesSettled == false)
				return;

			LookupTableRegistry.Release(_chordTable);
			LookupTableRegistry.Release(_coloredTable);
			_chordTable = _nextChordTable;
			_coloredTable = _nextColoredTable;
			_nextChordTable = null;
			_nextColoredTable = null;
			_nextTablesSettled = false;
			// The holders still bind the old tables' textures, destroyed once nothing holds those tables.
			_remapChordLayout = UnboundLayout;
			_remapColoredLayout = UnboundLayout;
			_remapStale = true;
			ApplyModelKeywords(_material);
			ApplyModelKeywords(_lowResolutionMaterial);
			_holderVersion++;
		}

		/// <summary>
		/// The slices of every profile slot some light uses: in <paramref name="chordTable"/>, or for colored profiles in
		/// <paramref name="coloredTable"/>; with <paramref name="hashKeys"/>, marks the remap stale when the keys changed.
		/// </summary>
		private void RequestSlices(LookupRequestList requests, LookupTable chordTable, LookupTable coloredTable, bool hashKeys)
		{
			requests.Configure(chordTable, _lookupBaking, _lookupCompute, _lookupRasterShader, _lookupStrategy);
			requests.Configure(coloredTable, _lookupBaking, _lookupCompute, _lookupRasterShader, _lookupStrategy);

			var store = _mirror?.Store;
			var range = store != null ? store.PointLightProfileRange : 0;
			var keysHash = 17;
			for (var profile = 0; profile < range; profile++)
			{
				if (store.IsPointLightProfileUsed(profile) == false)
					continue;

				// With the closed form, unprofiled lights need no slice.
				var entry = ProfileEntry(profile);
				if (entry == null && _closedForm)
					continue;

				var key = SliceKeyOf(entry);
				var colored = entry != null && DrawsTwoColor(entry);
				requests.Add(colored ? coloredTable : chordTable, profile, key, entry, _profileReleaseDelay);

				keysHash = keysHash * 31 + profile;
				keysHash = keysHash * 31 + key.GetHashCode() + (colored ? 1 : 0);
			}

			// A key can change without the table's layout changing (an edited profile finds the slice its old anisotropy
			// still holds): rebuild the remap whenever the keys asked for change.
			if (hashKeys && keysHash != _requestedKeysHash)
			{
				_requestedKeysHash = keysHash;
				_remapStale = true;
			}
		}

		/// <summary>
		/// The profile of slot <paramref name="profile"/> in the store's table, or null: the Scattering settings (slot 0, a
		/// destroyed profile, or profiles off).
		/// </summary>
		private LightProfile ProfileEntry(int profile)
			=> _profilesEnabled && profile > 0 && _mirror?.Store != null ? _mirror.Store.ProfileOfSlot(profile) : null;

		/// <summary>
		/// Whether a profile's lights draw its two-color gradient (with Point Light Profile Colors on); else monochrome.
		/// </summary>
		private bool DrawsTwoColor(LightProfile profile) => _profileColorsEnabled && profile.HasTwoColorGradient;

		/// <summary>
		/// Holds the tables for profiled lights from the first time some point light of the store has a profile (while
		/// profiles are on): kept from then on, so their slices keep their release delay; let go (unless unprofiled lights
		/// need them) when profiles are turned off. Called at every settle, before the requests.
		/// </summary>
		private void RefreshProfileHold()
		{
			var hasProfiles = _profilesEnabled && (_holdsProfileTable || (_mirror?.Store != null && _mirror.Store.HasPointLightProfiles));
			if (hasProfiles == _holdsProfileTable)
				return;

			_holdsProfileTable = hasProfiles;
			_remapStale = true;
			HoldLookupTables();
		}

		/// <summary>
		/// The slice key of a profile (null: the Scattering settings): its identity and model, with the feature's falloff
		/// and lamp.
		/// </summary>
		private LookupSliceKey SliceKeyOf(LightProfile profile)
			=> new(UnityObjectId.Of(profile), profile != null ? profile.Anisotropy : _lookupModel.Anisotropy, _lookupModel.Falloff,
				_lookupModel.Glare);

		/// <summary>
		/// The colored slice profile slot <paramref name="profile"/> draws with, if its profile has a two-color gradient
		/// and the slice exists (or the slice of the key it last drew with, as for the chord table).
		/// </summary>
		private bool TryGetColoredSlice(int profile, out int slice)
		{
			slice = -1;
			var entry = ProfileEntry(profile);
			if (_coloredTable == null || entry == null || DrawsTwoColor(entry) == false)
				return false;

			var key = SliceKeyOf(entry);
			slice = _coloredTable.SliceOf(key);
			if (slice < 0 && profile < _boundKeys.Length && _boundKeys[profile].Valid && CanDrawInstead(_boundKeys[profile].Key, key))
				slice = _coloredTable.SliceOf(_boundKeys[profile].Key);

			return slice >= 0;
		}

		/// <summary>
		/// For every slot point lights use, how its lights draw (<see cref="DrawClass"/>), their culling class flag (the
		/// partition's input: <see cref="LightClasses.PointTwoColor"/> for a profile drawn with its two-color gradient; with
		/// the closed form <see cref="LightClasses.PointProfiled"/> for any other set profile; else 0) and their remap
		/// entry: the slice of their key in the colored table (two-color) or the chord table, or of the key they last drew
		/// with if that one differs only in anisotropy (<see cref="CanDrawInstead"/>) and is still kept; -1 with the closed
		/// form for unprofiled lights. A slot whose wanted draw class has no slice yet keeps the class it drew its profile
		/// with while that one's slice is kept (a profile feature toggled: no blink), else it is skipped (remap -1) until the
		/// slice exists; slots no point light uses keep their remap entry. Skipped while nothing it reads changed
		/// (<see cref="ProfileFlagsKey"/>); bumps <see cref="_profileFlagsVersion"/> when a flag changes.
		/// </summary>
		private void UpdateProfileClasses()
		{
			var store = _mirror.Store;
			var length = RemapLength;
			var key = new ProfileFlagsKey
			{
				Usage = store.PointLightProfileUsageKey,
				TableVersion = store.ProfileTableVersion,
				SlotRange = length,
				ProfileChanges = LightProfile.ChangeCount,
				ChordLayout = _chordTable?.LayoutVersion ?? -1,
				ColoredLayout = _coloredTable?.LayoutVersion ?? -1,
				Settings = (_profilesEnabled ? 1 : 0) + (_profileColorsEnabled ? 2 : 0) + (_closedForm ? 4 : 0) +
				           (_holdsProfileTable ? 8 : 0) + (QualitySettings.activeColorSpace == ColorSpace.Linear ? 16 : 0)
			};
			if (_remapStale == false && _flagsKeyValid && key.Equals(_flagsKey))
				return;

			_flagsKey = key;
			_flagsKeyValid = true;
			_remapStale = false;

			var oldLength = _remap.Length;
			var flagsChanged = length != _profileFlags.Length;
			_remapChanged |= length != oldLength;
			_profileFlags.Resize(length, Unity.Collections.NativeArrayOptions.ClearMemory);
			_drawClasses.Resize(length, Unity.Collections.NativeArrayOptions.ClearMemory);
			_drawProfiles.Resize(length, Unity.Collections.NativeArrayOptions.ClearMemory);
			_remap.Resize(length, Unity.Collections.NativeArrayOptions.UninitializedMemory);
			_boundKeys.Resize(length, Unity.Collections.NativeArrayOptions.ClearMemory);

			_drawsGradients = false;
			_drawsProfiled = false;
			for (var slot = 0; slot < length; slot++)
			{
				var previousRemap = slot < oldLength ? _remap[slot] : (short)-1;
				var used = slot == 0 || store.IsPointLightProfileUsed(slot);
				var stored = slot > 0 && used ? store.ProfileOfSlot(slot) : null;
				var storedId = UnityObjectId.Of(stored);
				var drawClass = DrawClass.Unprofiled;
				var remap = previousRemap;
				if (used)
				{
					var entry = _profilesEnabled ? stored : null;
					drawClass = entry == null ? DrawClass.Unprofiled : DrawsTwoColor(entry) ? DrawClass.TwoColor : DrawClass.Profiled;
					var previousClass = (DrawClass)_drawClasses[slot];
					var drawable = TryGetSlice(slot, drawClass, entry, out var slice);
					if (drawable == false && drawClass != previousClass && slot > 0 && _drawProfiles[slot].Equals(storedId) &&
					    TryGetSlice(slot, previousClass, previousClass == DrawClass.Unprofiled ? null : stored, out var previousSlice))
					{
						drawClass = previousClass;
						slice = previousSlice;
					}

					remap = (short)slice;
					_drawsGradients |= drawClass == DrawClass.TwoColor && slice >= 0;
					_drawsProfiled |= _closedForm && drawClass == DrawClass.Profiled && slice >= 0;
				}

				var flag = (byte)(drawClass == DrawClass.TwoColor ? LightClasses.PointTwoColor
					: drawClass == DrawClass.Profiled && _closedForm ? LightClasses.PointProfiled : 0);
				flagsChanged |= flag != _profileFlags[slot];
				_remapChanged |= remap != previousRemap;
				_profileFlags[slot] = flag;
				_drawClasses[slot] = (byte)drawClass;
				_drawProfiles[slot] = storedId;
				_remap[slot] = remap;
			}

			if (flagsChanged)
				_profileFlagsVersion++;

			_profileColorsDirty = true;
		}

		/// <summary>
		/// The slice slot <paramref name="slot"/> draws with in draw class <paramref name="drawClass"/> for
		/// <paramref name="profile"/> (null: the Scattering settings): with the closed form none for unprofiled lights
		/// (always drawable); else the slice of its key, or of the key the slot last drew with if that one differs only in
		/// anisotropy and is still kept.
		/// </summary>
		/// <returns>Whether the class can draw now.</returns>
		private bool TryGetSlice(int slot, DrawClass drawClass, LightProfile profile, out int slice)
		{
			slice = -1;
			if (drawClass == DrawClass.Unprofiled && _closedForm)
				return true;

			var table = drawClass == DrawClass.TwoColor ? _coloredTable : _chordTable;
			if (table == null)
				return false;

			var key = SliceKeyOf(profile);
			slice = table.SliceOf(key);
			if (slice >= 0)
				_boundKeys[slot] = new BoundKey { Key = key, Valid = true };
			else if (_boundKeys[slot].Valid && CanDrawInstead(_boundKeys[slot].Key, key))
				slice = table.SliceOf(_boundKeys[slot].Key);

			return slice >= 0;
		}

		/// <summary>
		/// The per-profile colors (<see cref="_profileColors"/>, <see cref="ProfileRemapLayout"/> with two rows per row of
		/// slots), written where they changed: white unless the slot draws its two-color gradient; recreated when the slot
		/// range outgrows it.
		/// </summary>
		/// <returns>Whether the texture was recreated (the materials need it bound).</returns>
		private bool UploadProfileColors()
		{
			var length = math.max(_remap.Length, 1);
			var recreated = ProfileRemapLayout.Ensure(ref _profileColors, length, 2,
				UnityEngine.Experimental.Rendering.GraphicsFormat.R16G16B16A16_SFloat, "Fuluma Point Light Profile Colors");

			var texels = _profileColors.GetPixelData<half4>(0);
			var width = _profileColors.width;
			var linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
			var store = _mirror.Store;
			var changed = recreated;
			for (var slot = 0; slot < length; slot++)
			{
				var core = new float4(1f, 1f, 1f, 0f);
				var edge = new float4(1f, 1f, 1f, 0f);
				var entry = slot < _drawClasses.Length && _drawClasses[slot] == (byte)DrawClass.TwoColor
					? store.ProfileOfSlot(slot)
					: null;
				if (entry != null)
				{
					var coreColor = linear ? entry.CoreColor.linear : entry.CoreColor;
					var edgeColor = linear ? entry.EdgeColor.linear : entry.EdgeColor;
					core = new float4(coreColor.r, coreColor.g, coreColor.b, 0f);
					edge = new float4(edgeColor.r, edgeColor.g, edgeColor.b, 0f);
				}

				changed |= Write(texels, ProfileRemapLayout.TexelOf(slot, width, 2, 0), new half4(core));
				changed |= Write(texels, ProfileRemapLayout.TexelOf(slot, width, 2, 1), new half4(edge));
			}

			if (changed)
				_profileColors.Apply(false, false);

			return recreated;

			static bool Write(Unity.Collections.NativeArray<half4> texels, int index, half4 value)
			{
				if (texels[index].Equals(value))
					return false;

				texels[index] = value;
				return true;
			}
		}

		/// <summary>
		/// The table, its addressing and the profile remap on a holder.
		/// </summary>
		private void ApplyLookupTable(Material material)
		{
			if (material == null || _chordTable == null)
				return;

			// Without chord slices (every light colored) the colored table stands in: the monochrome variant's lights all have
			// remap -1 then and draw nothing, but its draws never read an unbound array.
			var chordTexture = _chordTable.Texture != null ? _chordTable.Texture : _coloredTable?.Texture;
			material.SetTexture(ChordTableId, chordTexture);
			if (chordTexture != null)
				material.SetVector(ChordScaleId, PointLightChordTable.ShaderScale(_chordTable.Rows));

			material.SetFloat(ProfileCountId, _remap.Length);
			material.SetTexture(ProfileSlicesId, _profileRemap);

			// Colored variants only: the colored table and the per-profile colors.
			if (_coloredTable != null && _coloredTable.Texture != null)
				material.SetTexture(ColoredTableId, _coloredTable.Texture);

			if (_profileColors != null)
				material.SetTexture(ProfileColorsId, _profileColors);
		}

		/// <summary>
		/// At every settle: how this pass's tables are baked, and a slice for every profile slot some point light of the
		/// store uses (the Scattering settings for slot 0, a destroyed profile, or every slot with profiles off), or a
		/// colored slice for each such profile drawn with a two-color gradient. The role is the profile slot.
		/// </summary>
		public void CollectLookupRequests(LookupRequestList requests)
		{
			if (IsCreated == false || OwnerDraws == false)
				return;

			RefreshProfileHold();
			if (_chordTable == null)
				return;

			// Pending new tables get the slices, and the current ones keep being asked for theirs until the switch (drawn
			// meanwhile, maybe for longer if the settings change again before it).
			_nextTablesSettled = _nextChordTable != null;
			if (_nextChordTable != null)
				RequestSlices(requests, _nextChordTable, _nextColoredTable, false);

			RequestSlices(requests, _chordTable, _coloredTable, true);
		}

		/// <summary>
		/// Releases the culler, the materials and the proxy mesh, and this pass's hold on the store's GPU mirror.
		/// </summary>
		public void Dispose()
		{
			_culler?.Dispose();
			_culler = null;

			_clipBoxesEnabled = false;
			LookupTableRegistry.Unregister(this);
			LookupTableRegistry.Release(_chordTable);
			_chordTable = null;
			LookupTableRegistry.Release(_coloredTable);
			_coloredTable = null;
			if (_remap.IsCreated)
				_remap.Dispose();

			if (_boundKeys.IsCreated)
				_boundKeys.Dispose();

			ReleaseNextTables();

			CoreUtils.Destroy(_profileRemap);
			_profileRemap = null;
			CoreUtils.Destroy(_profileColors);
			_profileColors = null;
			if (_profileFlags.IsCreated)
				_profileFlags.Dispose();

			if (_drawClasses.IsCreated)
				_drawClasses.Dispose();

			if (_drawProfiles.IsCreated)
				_drawProfiles.Dispose();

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

			// The static sets' [0] (Accurate, no boxes, no flag) are the holders destroyed above.
			DestroyMaterialCopies();
			_staticMaterials[0] = null;
			_staticLowResolutionMaterials[0] = null;

			_lightBufferLightsLastFrame.Clear();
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

			/// <summary>
			/// Proxy LODs (submeshes of <see cref="Mesh"/>).
			/// </summary>
			public int LodCount;

			/// <summary>
			/// Each pool's materials by quality and class (<see cref="MaterialIndex"/>; bound per camera,
			/// <see cref="BindMaterials"/>), and the clip classes (1: without boxes) and profile flags (1: monochrome only)
			/// drawn.
			/// </summary>
			public Material[] StaticMaterials;
			public Material[] DynamicMaterials;
			public int ClipClassCount;
			public int FlagCount;

			/// <summary>
			/// Unprofiled lights draw with the closed form, each LOD with its own quality (<see cref="FastShading"/>,
			/// <see cref="LodQualities"/>); lights drawn through the tables draw only while they are ready.
			/// </summary>
			public bool ClosedForm;
			public bool FastShading;
			public bool TableReady;
			public LightQuality[] LodQualities;

			/// <summary>
			/// Whether colored lights (flag <see cref="LightClasses.PointTwoColor"/>) draw: some colored slice exists.
			/// </summary>
			public bool DrawsGradients;

			/// <summary>
			/// The per-draw block: the first light, the visible-index buffer, the buffer's low-resolution depth.
			/// </summary>
			public MaterialPropertyBlock Properties;

			/// <summary>
			/// The camera's culler, set when the pass executes (after <see cref="FinishCulling"/>).
			/// </summary>
			public PointLightCuller Culler;
		}

		/// <summary>
		/// How a profile slot's lights draw: like unprofiled lights (the Scattering slice, or the closed form), through
		/// their profile's chord slice, or with its two-color gradient (its colored slice).
		/// </summary>
		private enum DrawClass : byte
		{
			Unprofiled,
			Profiled,
			TwoColor
		}

		/// <summary>
		/// A slice key a profile slot drew with (<see cref="_boundKeys"/>); not valid before its first slice.
		/// </summary>
		private struct BoundKey
		{
			public LookupSliceKey Key;
			public bool Valid;
		}
	}
}

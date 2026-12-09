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
	// The shader has one model: inverse-square falloff, Gauss-Legendre quadrature in the airlight angle. Removed
	// alternatives (other sampling schemes, a reference raymarch, other falloffs) are archived in
	// Assets/Archive/SpotLightSampling.

	/// <summary>
	/// Draws the fake spot lights of one <see cref="LightStore"/>.
	/// </summary>
	/// <remarks>
	/// Light data lives in the store; its GPU copy is the store's shared GPU mirror (<c>LightGpuMirror</c>), which
	/// uploads once per frame on its own. Per camera, this pass culls the lights on the CPU (<c>SpotLightCuller</c>,
	/// started from <c>OnCameraPreCull</c> and waited for when the graph executes),
	/// binds the mirror's buffers and the visible-index lists, and issues one instanced draw per pool (static, dynamic),
	/// clip class, shader pass and proxy LOD: the inside pass always with LOD0, the outside pass with the LOD culling
	/// picked from each light's screen size. The LODs of the <see cref="SpotLightProxyArrayDescriptor"/> are submeshes of
	/// one mesh.
	/// <para>
	/// Full-resolution draws read scene depth as a read-only depth input attachment where the platform supports it (no
	/// copy on tile GPUs; emulated as a texture elsewhere by RenderGraph), with the nearest of all samples on MSAA targets.
	/// Otherwise the pass requests URP's depth texture and reads <c>_CameraDepthTexture</c>.
	/// </para>
	/// <para>
	/// With a downsampled light buffer (<see cref="FulumaLightBufferPass"/>, enqueued after this pass) the lights draw
	/// into it: all of them, or with <see cref="LightBufferLights.LargeOnly"/> only the large and camera-inside ones
	/// (culling splits them off), the others drawing at full resolution here. The buffer pass records those draws
	/// (<see cref="ILightBufferClient"/>) between its depth downsample and its composite.
	/// </para>
	/// <para>
	/// This file holds what doesn't depend on how URP runs the pass: settings, materials, culling and the draw loop.
	/// <c>FulumaSpotLightRenderPass.RenderGraph.cs</c> records it into URP's render graph (Unity 6);
	/// <c>FulumaSpotLightRenderPass.Compatibility.cs</c> runs it through <c>Execute</c> (Unity 2022.3, and Compatibility
	/// Mode on 6.0-6.3).
	/// </para>
	/// </remarks>
#if UNITY_6000_5_OR_NEWER
	// Immutable: shader property IDs.
	[NoAutoStaticsCleanup]
#endif
	internal partial class FulumaSpotLightRenderPass : ScriptableRenderPass, ILightBufferClient, ILookupTableConsumer, IDisposable
	{
		/// <summary>
		/// Default of <see cref="MaxVisibleLights"/>.
		/// </summary>
		public const int DefaultMaxVisibleLights = 65536;

		/// <summary>
		/// Smallest piece limit <see cref="SetClipBoxes"/> accepts: pieces of a clipped light's ray integrated separately
		/// (3 covers a room with one cut-out).
		/// </summary>
		public const int MinClipBoxPieces = 3;

		/// <summary>
		/// Largest piece limit <see cref="SetClipBoxes"/> accepts: four box references leave a ray at most five pieces,
		/// so this limit is exact for any boxes.
		/// </summary>
		public const int MaxClipBoxPieces = 5;

		/// <summary>
		/// Whether this Unity version can bind the depth as an input attachment at all (6000.6+); before, the shader's input
		/// attachment variants compile as the depth-texture path.
		/// </summary>
		internal const bool DepthInputAttachmentApiAvailable =
#if UNITY_6000_6_OR_NEWER
			true;
#else
			false;
#endif

		private const string NoInstancingMessage =
			"FulumaSpotLightRenderPass could not be initialized: it needs GPU instancing, which Unity doesn't support on this device (SystemInfo.supportsInstancing).";

		private const string NoGpuBufferTypeMessage =
			"FulumaSpotLightRenderPass could not be initialized: this device supports no GPU buffer type that GPU Buffer Type {0} allows (structured buffers need {1} in vertex shaders, it has {2}; constant buffers: {3}).";

		private const string MissingDepthTextureMessage =
			"Fake spot lights need URP's depth texture here (no depth input attachment on this platform); enable 'Depth Texture' in the URP asset.";

		private const string MissingSpotLightShaderMessage =
			"The fake spot lights need a spot light shader (Hidden/Fuluma/Analytical/SpotLight); no lights are drawn.";

		private const string InvalidProxyDescriptorMessage =
			"The spot light proxy descriptor is invalid ({0}); using the built-in proxy LODs.";

		private const string SkippedClipBoxLightsMessage =
			"{0} fake spot lights were not drawn: with constant buffers, a camera's visible lights can use {1} distinct clip boxes at most, and they used {2}. Share boxes between lights (a room's keep box for all its lights), or use structured buffers where the device has them.";

		private const string StructuredBuffersKeywordName = "_FULUMA_STRUCTURED_BUFFERS";
		private const string ConstantBuffersKeywordName = "_FULUMA_CONSTANT_BUFFERS";
		private const string LargeConstantBuffersKeywordName = "_FULUMA_CONSTANT_BUFFERS_LARGE";

		private const string DroppedLightsMessage =
			"More fake spot lights are visible than the render feature's maximum; the rest are skipped. Raise the maximum if this is expected.";

		// Shader passes of Hidden/Fuluma/Analytical/SpotLight.
		private const int InsidePass = 0;
		private const int OutsidePass = 1;

		// Fuluma's own names, not URP's _DEPTH_AS_INPUT_ATTACHMENT(_MSAA): URP's build stripper removes every shader's variants
		// with those unless a Render Objects feature uses them (FulumaSpotLightInput.hlsl).
		private const string DepthInputKeywordName = "_FULUMA_DEPTH_INPUT_ATTACHMENT";
		private const string DepthInputMsaaKeywordName = "_FULUMA_DEPTH_INPUT_ATTACHMENT_MSAA";
		private const string DepthLowResKeywordName = "_DEPTH_LOW_RES";
		private const string DepthNoneKeywordName = "_DEPTH_NONE";
		private const string ClipBoxesKeywordName = "_FULUMA_CLIP_BOXES";
		private const string ClipBoxSingleKeywordName = "_FULUMA_CLIP_BOX_SINGLE";
		private const string ClipBoxPairKeywordName = "_FULUMA_CLIP_BOX_PAIR";
		private const string ClipBoxUnionKeywordName = "_FULUMA_CLIP_BOX_UNION";
		private const string ClipBoxExcludeKeywordName = "_FULUMA_CLIP_BOX_EXCLUDE";
		private const string WideConesKeywordName = "_FULUMA_WIDE_CONES";

		private const string PhaseHenyeyGreensteinKeywordName = "_FULUMA_PHASE_HG";
		private const string FalloffUnityKeywordName = "_FULUMA_FALLOFF_UNITY";
		private const string OneSampleKeywordName = "_FULUMA_ONE_SAMPLE";
		private const string InnerTableKeywordName = "_FULUMA_SPOT_INNER_TABLE";
		private const string ProfileKeywordName = "_FULUMA_SPOT_PROFILE";
		private const string ProfileTwoColorKeywordName = "_FULUMA_SPOT_PROFILE_2COLOR";

		/// <summary>
		/// Clip classes drawn with their own material (<see cref="ClipClasses"/>): no boxes, one box, keep minus
		/// subtract, two keeps, two subtracts, general.
		/// </summary>
		private const int ClipClassCount = ClipClasses.Count;

		/// <summary>
		/// Shading qualities (<see cref="LightQuality"/>): each has its own material per pool and clip class.
		/// </summary>
		private const int QualityCount = 2;

		/// <summary>
		/// Materials per pool and resolution: one per quality and class (clip class, then unprofiled or profiled;
		/// <see cref="MaterialIndex"/>).
		/// </summary>
		private const int MaterialSetSize = QualityCount * LightClasses.Count;

		/// <summary>
		/// <c>_FulumaNearFadeScale</c> with the near-plane fade off: any eye depth past the near plane gives full glow.
		/// </summary>
		private const float NoNearFadeScale = 1e9f;

		/// <summary>
		/// Texels after <see cref="SpotLightProfileFit.RowsPerProfile"/> in a profile data row: the core color, the edge
		/// color.
		/// </summary>
		private const int ColorTexels = 2;

		private static readonly int ClipBoxesId = Shader.PropertyToID("_FulumaClipBoxes");
		private static readonly int ClipBoxReferencesId = Shader.PropertyToID("_FulumaSpotClipBoxReferences");
		private static readonly int ClipPieceLimitId = Shader.PropertyToID("_FulumaClipPieceLimit");
		private static readonly int OutsideZTestId = Shader.PropertyToID("_FulumaOutsideZTest");

		private static readonly int TransformsId = Shader.PropertyToID("_FulumaSpotTransforms");
		private static readonly int LightsId = Shader.PropertyToID("_FulumaSpotLights");
		private static readonly int MsaaSampleCountId = Shader.PropertyToID("_FulumaMsaaSampleCount");
		private static readonly int IntensityId = Shader.PropertyToID("_Intensity");
		private static readonly int NearFadeScaleId = Shader.PropertyToID("_FulumaNearFadeScale");
		private static readonly int PhaseId = Shader.PropertyToID("_FulumaPhase");
		private static readonly int ChordTableId = Shader.PropertyToID("_FulumaSpotChordTable");
		private static readonly int ChordScaleId = Shader.PropertyToID("_FulumaSpotChordScale");
		private static readonly int ChordSliceId = Shader.PropertyToID("_FulumaSpotChordSlice");
		private static readonly int ProfileSlicesId = Shader.PropertyToID("_FulumaSpotProfileSlices");
		private static readonly int ProfileDataId = Shader.PropertyToID("_FulumaSpotProfileData");
		private static readonly int AngularTableId = Shader.PropertyToID("_FulumaSpotAngularTable");
		private static readonly int ColoredTableId = Shader.PropertyToID("_FulumaSpotColoredTable");
		private static readonly int ProfileParamsId = Shader.PropertyToID("_FulumaSpotProfileParams");
		private static readonly int ProxyShapeId = Shader.PropertyToID("_FulumaSpotProxyShape");
		private static readonly int VisibleLightsId = Shader.PropertyToID("_FulumaVisibleSpotLights");
		private static readonly int RecordsId = Shader.PropertyToID("FulumaSpotLightRecords");
		private static readonly int BoxTableId = Shader.PropertyToID("FulumaClipBoxRecords");
		private static readonly int VisibleOffsetId = Shader.PropertyToID("_FulumaVisibleOffset");
		private static readonly int LowResDepthId = Shader.PropertyToID("_FulumaLowResDepth");

		/// <summary>
		/// Whether full-resolution draws can read the camera's depth attachment as an input attachment. The API exists
		/// from Unity 6000.6; older versions always read URP's depth texture instead.
		/// </summary>
		internal static bool DepthInputAttachmentSupported
#if UNITY_6000_6_OR_NEWER
			=> SystemInfo.supportsDepthAttachmentAsInputAttachment;
#else
			=> false;
#endif

		/// <summary>
		/// Whether URP runs passes through <c>Execute</c> (Compatibility Mode) instead of the render graph: always on
		/// Unity 2022.3 (URP 14); the Graphics settings' checkbox on 6.0-6.2, and on 6.3 with Unity's
		/// <c>URP_COMPATIBILITY_MODE</c> define; never otherwise. Changing it recreates URP's pipeline, and with it every
		/// feature's pass, so a pass reads it once (<see cref="UsesCompatibilityPath"/>).
		/// </summary>
		internal static bool CompatibilityModeActive
#if UNITY_6000_4_OR_NEWER || (UNITY_6000_3_OR_NEWER && !URP_COMPATIBILITY_MODE)
			=> false;
#elif UNITY_6000_0_OR_NEWER
			=> GraphicsSettings.TryGetRenderPipelineSettings<RenderGraphSettings>(out var settings)
			   && settings.enableRenderCompatibilityMode;
#else
			=> true;
#endif

		/// <summary>
		/// <c>_FulumaPhase</c>: (a, b, m) of Henyey-Greenstein's phase function relative to isotropic scattering, which the
		/// shader evaluates as a / (b - m c)^1.5, c being the cosine of the scattering angle: a = 1 - g^2, b = 1 + g^2,
		/// m = 2g.
		/// </summary>
		internal static Vector4 PhaseConstants(float anisotropy)
		{
			var g = math.clamp(anisotropy, 0f, 0.99f);
			return new Vector4(1f - g * g, 1f + g * g, 2f * g, 0f);
		}

		/// <summary>
		/// The constant-buffer path's windows: 64 KB when <paramref name="large"/>, else 16 KB, bound at multiples of
		/// <paramref name="alignmentBytes"/> (the device's constant buffer offset alignment).
		/// </summary>
		internal static ConstantBufferWindowLayout ConstantWindows(bool large, int alignmentBytes)
		{
			var windowBytes = large ? GpuCapabilities.LargeConstantWindowBytes : GpuCapabilities.MinimumConstantWindowBytes;
			return new ConstantBufferWindowLayout(windowBytes / ConstantBufferWindowLayout.RowBytes,
				alignmentBytes / ConstantBufferWindowLayout.RowBytes);
		}

		/// <summary>
		/// Why <see cref="GpuBufferTypes.Resolve(GpuBufferType, in GpuCapabilities)"/> found nothing: no instancing, or no
		/// buffer type the setting allows.
		/// </summary>
		private static void LogNoBufferStorage(GpuBufferType requested, in GpuCapabilities capabilities)
		{
			if (capabilities.SupportsInstancing == false)
			{
				Debug.LogError(StringUtils.PrependFulumaPrefix(NoInstancingMessage));
				return;
			}

			var constant = GpuBufferTypes.SupportsConstant(capabilities) ? "supported" : "not supported";
			var vertexBuffers = capabilities.SupportsComputeShaders ? capabilities.MaxComputeBufferInputsVertex : 0;
			Debug.LogError(StringUtils.PrependFulumaPrefix(string.Format(NoGpuBufferTypeMessage, requested,
				GpuBufferTypes.StructuredBuffersNeeded, vertexBuffers, constant)));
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

			// Per pool, each draw reads its own list of visible lights (offset into the index buffer). Culling decided per
			// light: camera near or inside its proxy: InsidePass, back faces without depth test, LOD0; otherwise OutsidePass,
			// depth-tested front faces, LOD by screen size. The property block is copied when a draw is recorded, so the
			// values set here hold for this pass's draws.
			var properties = data.Properties;
			if (data.Mirror.ConstantBuffers)
			{
				if (data.ClipClasses && culler.BoxTable != null)
					properties.SetConstantBuffer(BoxTableId, culler.BoxTable, 0, culler.BoxTable.count * SpotLightRecords.RowBytes);
			}
			else
			{
				properties.SetBuffer(VisibleLightsId, culler.Buffer);
			}
			if (lowResDepth != null)
				properties.SetTexture(LowResDepthId, lowResDepth);

			DrawPool(cmd, data, LightTransformMode.Static);
			DrawPool(cmd, data, LightTransformMode.Dynamic);
		}

		/// <summary>
		/// The draws of <see cref="DrawPassData.DrawSet"/>: all lights; the small outside ones (full resolution next to
		/// the downsampled buffer); or the inside and large outside ones (the downsampled buffer). Without a large-light
		/// split, <see cref="SpotLightCuller.LargeDraw"/> is empty and the small outside draws hold every outside light.
		/// </summary>
		private static void DrawPool<TCommands>(TCommands cmd, DrawPassData data, LightTransformMode pool)
			where TCommands : struct, IDrawCommands
		{
			var culler = data.Culler;
			var small = data.DrawSet != DrawSet.Large;
			var large = data.DrawSet != DrawSet.Small;
			var lodCount = math.min(culler.LodCount, data.LodShapes.Length);
			var lodQualities = data.LodQualities;

			// Material by material (quality, class), then region by region: blending is additive, so the order is free, and
			// each material is set once per shader pass instead of once per region. Each LOD draws with its own quality; the
			// inside pass always uses LOD0, and so LOD0's quality. Profiled lights draw only while their table exists (else
			// they are skipped, culling having put them in classes of their own).
			var materials = pool == LightTransformMode.Static ? data.StaticMaterials : data.DynamicMaterials;
			var classCount = data.ClipClasses ? ClipClassCount : 1;
			var flagCount = data.ProfilesDrawing && culler.PartitionedByProfile ? data.ProfileFlagCount : 1;
			for (var quality = 0; quality < QualityCount; quality++)
			{
				if ((data.QualityMask & (1 << quality)) == 0)
					continue;

				for (var clipClass = 0; clipClass < classCount; clipClass++)
				for (var flag = 0; flag < flagCount; flag++)
				{
					var key = LightClasses.Key(clipClass, flag);
					var material = materials[MaterialIndex((LightQuality)quality, key)];

					if (large && (int)lodQualities[0] == quality)
						Draw(cmd, data, material, key, InsidePass, 0, culler.InsideDraw(pool, out var classes), classes);

					for (var lod = 0; lod < lodCount; lod++)
					{
						if ((int)lodQualities[lod] != quality)
							continue;

						if (small)
							Draw(cmd, data, material, key, OutsidePass, lod, culler.OutsideDraw(pool, lod, out var classes), classes);

						if (large)
							Draw(cmd, data, material, key, OutsidePass, lod, culler.LargeDraw(pool, lod, out var classes), classes);
					}
				}
			}
		}

		/// <summary>
		/// A material's index in its set: by quality, then class (<see cref="LightClasses.Key"/>: clip class, then
		/// unprofiled or profiled).
		/// </summary>
		private static int MaterialIndex(LightQuality quality, int key) => (int)quality * LightClasses.Count + key;

		/// <summary>
		/// One class's lights of one region (<see cref="LightClasses.Key"/>). Each class draws with its own variant: lights
		/// only pay for the clipping and the profile they use, and the general variant's registers don't slow the others.
		/// Without clip boxes the whole region is clip class 0. A region lists its classes in order
		/// (<paramref name="classes"/>).
		/// </summary>
		private static void Draw<TCommands>(TCommands cmd, DrawPassData data, Material material, int key,
			int shaderPass, int lod, RangeInt lightsRange, LightClassCounts classes)
			where TCommands : struct, IDrawCommands
		{
			if (lightsRange.length == 0 || material == null)
				return;

			var start = lightsRange.start + classes.Before(key);
			var count = classes[key];
			if (count <= 0)
				return;

			data.Properties.SetVector(ProxyShapeId, data.LodShapes[lod]);
			if (data.Mirror.ConstantBuffers)
			{
				var rows = data.ClipClasses && key / LightClasses.FlagCount != ClipClasses.NoBoxes
					? SpotLightRecords.ClipRows
					: SpotLightRecords.PlainRows;
				DrawLightWindows(cmd, data, material, shaderPass, lod, start, count, rows);
				return;
			}

			DrawLights(cmd, data, material, shaderPass, lod, start, count);
		}

		private static void DrawLights<TCommands>(TCommands cmd, DrawPassData data, Material material, int shaderPass,
			int lod, int start, int count) where TCommands : struct, IDrawCommands
		{
			if (count <= 0)
				return;

			// The property block is copied when the draw is recorded.
			data.Properties.SetInteger(VisibleOffsetId, start);
			cmd.DrawMeshInstancedProcedural(data.Mesh, lod, material, shaderPass, count, data.Properties);
		}

		/// <summary>
		/// Constant-buffer path: the lights <paramref name="start"/>..+<paramref name="count"/> (one clip class of one
		/// region, <paramref name="rowsPerLight"/> record rows each) as one draw per window. A window starts at the first
		/// light's row rounded down to the device's offset alignment; the shader starts reading at the remaining rows
		/// (_FulumaVisibleOffset) and the draw takes as many lights as fit before the window ends.
		/// </summary>
		private static void DrawLightWindows<TCommands>(TCommands cmd, DrawPassData data, Material material, int shaderPass,
			int lod, int start, int count, int rowsPerLight) where TCommands : struct, IDrawCommands
		{
			var culler = data.Culler;
			var properties = data.Properties;

			while (count > 0)
			{
				var window = data.ConstantWindows.Window(culler.RecordRow(start), rowsPerLight);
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
		/// profile, falloff and lamp; only the anisotropy (the table's own content) may differ for that frame.
		/// </summary>
		private static bool CanDrawInstead(in LookupSliceKey previous, in LookupSliceKey key)
			=> previous.Profile == key.Profile && previous.Falloff == key.Falloff && previous.Glare == key.Glare;

		private static Texture2D CreateProfileTexture(string name, int width, int height,
			UnityEngine.Experimental.Rendering.GraphicsFormat format, FilterMode filter)
		{
			return new Texture2D(width, height, format, UnityEngine.Experimental.Rendering.TextureCreationFlags.None)
			{
				name = name,
				hideFlags = HideFlags.HideAndDontSave,
				filterMode = filter,
				wrapMode = TextureWrapMode.Clamp
			};
		}

		private bool _depthAsInputAttachment;

		/// <summary>
		/// <see cref="CompatibilityModeActive"/> when this pass was created.
		/// </summary>
		private readonly bool _compatibilityPath;

		/// <summary>
		/// The materials each pool draws with, by quality (<see cref="LightQuality"/>; Fast adds
		/// <c>_FULUMA_ONE_SAMPLE</c>) and then clip class (<see cref="ClipClasses"/>): no boxes, one box
		/// (<c>_FULUMA_CLIP_BOX_SINGLE</c>), keep minus subtract (<c>_FULUMA_CLIP_BOX_PAIR</c>), two keeps
		/// (<c>_FULUMA_CLIP_BOX_UNION</c>), two subtracts (<c>_FULUMA_CLIP_BOX_EXCLUDE</c>), the rest
		/// (<c>_FULUMA_CLIP_BOXES</c>); see <see cref="MaterialIndex"/>. Each pool needs its own set because the pool's
		/// buffers are bound on the materials. The static set's [0] (Accurate, no boxes) is <see cref="_material"/> /
		/// <see cref="_lowResolutionMaterial"/> itself (the settings holders); every other entry is a copy, created on first
		/// use (qualities only when a LOD uses them, clip classes only while clip boxes are active, the dynamic set only
		/// once the dynamic pool has lights) and synced from the holder per camera.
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
		/// The downsampled light buffer this pass draws into; null at full resolution.
		/// </summary>
		private readonly FulumaLightBufferPass _lightBufferPass;

		private bool _useSceneDepth;

		/// <summary>
		/// Whether the full-resolution draws read URP's <c>_CameraDepthTexture</c> (scene depth without a depth input
		/// attachment; follows <see cref="SplitsLargeLights"/>).
		/// </summary>
		private bool _needsCameraDepthTexture;

		/// <summary>
		/// Per camera, with the light buffer: whether its last culling found lights for it (with
		/// <see cref="LightBufferLights.LargeOnly"/> the large and camera-inside ones, else any visible light). On the
		/// RenderGraph path culling finishes after the graph is recorded, so this decides whether the next recording adds
		/// the buffer's passes; when it doesn't, the full-resolution pass draws every light.
		/// </summary>
		private readonly System.Collections.Generic.Dictionary<Camera, bool> _lightBufferLightsLastFrame =
			new(ReferenceEqualityComparer<Camera>.Instance);

		private LightGpuMirror _mirror;

		/// <summary>
		/// Full-resolution draws (depth keywords set per camera).
		/// </summary>
		private Material _material;

		/// <summary>
		/// Draws into the downsampled buffer (<c>_DEPTH_LOW_RES</c>); null at full resolution. A material of its own because
		/// with <see cref="LightBufferLights.LargeOnly"/> both kinds of draw happen in one frame.
		/// </summary>
		private Material _lowResolutionMaterial;

		/// <summary>
		/// What changes per draw (the visible-light offset, the LOD's proxy shape) plus what only exists while the pass
		/// executes (the visible-index buffer, which can be recreated at upload, and the low-resolution depth). Unity copies a
		/// draw's whole block into every recorded draw and binds it again, so everything per camera or per pool lives on the
		/// materials instead (<see cref="BindMaterials"/>): that halved the per-draw CPU cost on Mali phones.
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

		/// <summary>
		/// Bumped whenever a holder (<see cref="_material"/>, <see cref="_lowResolutionMaterial"/>) changes: a copy is
		/// re-synced from its holder only when its synced version is older (copying properties every camera cost ~0.08 ms
		/// per camera on a Mali-G52 phone).
		/// </summary>
		private int _holderVersion = 1;

		/// <summary>
		/// Whether this pass draws lights limited by their clip boxes (the Clip Boxes fidelity feature).
		/// </summary>
		private bool _clipBoxesEnabled;

		/// <summary>
		/// Whether the clip box variant and buffers are used for the camera being recorded.
		/// </summary>
		private bool _clipBoxesActive;

		/// <summary>
		/// The near-plane fade distance while the fade is on, else 0: culling moves lights to the inside pass (the one that
		/// fades) that much earlier (see <see cref="SpotLightCullingCamera.Create"/>).
		/// </summary>
		private float _nearFadeCullingDistance;
		private LocalKeyword _wideConesKeyword;
		private LocalKeyword _phaseHenyeyGreensteinKeyword;
		private LocalKeyword _falloffUnityKeyword;
		private LocalKeyword _oneSampleKeyword;
		private LocalKeyword _innerTableKeyword;
		private LocalKeyword _profileKeyword;
		private LocalKeyword _profileTwoColorKeyword;

		/// <summary>
		/// The shared chord table (<see cref="LookupTableRegistry"/>), held for the feature's Lookup Table settings while
		/// unprofiled Accurate lights read the inner cone's segment from it (<see cref="SetInnerTable"/>) or profiled spot
		/// lights draw (<see cref="SetProfileDrawing"/>, held from the first settle that finds one in the store); null
		/// otherwise. With the inner cone table on, this pass asks
		/// for the slice of the Scattering settings (<see cref="_innerTableKey"/>, role 0) while the store has spot lights,
		/// and binds it when a camera is prepared; the unprofiled lights then draw only through it: while it has no slice
		/// for them (the key it last drew with included) they are skipped, like point lights (players keep only the table
		/// variant). Every profile some light uses gets the slice of its profile (role = its profile slot); profiled
		/// lights always draw through the table, skipped while their slice or the texture is missing. Always sqrt columns:
		/// the spot shader reads no other layout.
		/// </summary>
		private LookupTable _chordTable;

		/// <summary>
		/// The table of new rows, held from the change until a settle has given it the slice: until then the lights keep
		/// drawing from <see cref="_chordTable"/> (<see cref="SwitchToSettledChordTable"/>).
		/// </summary>
		private LookupTable _nextChordTable;
		private bool _nextChordTableSettled;

		/// <summary>
		/// The slice key the lights last drew with: drawn while the current key has no slice yet (a Scattering change made
		/// after this frame's settle).
		/// </summary>
		private LookupSliceKey _boundInnerKey;
		private bool _innerKeyBound;

		private LookupTableSettings _tableSettings = new(PointLightChordTable.Rows, PointLightLookupAccuracy.SqrtChordColumns,
			LookupTableBaking.PreferGpuCompute, LookupTableStrategy.FewerRebuilds, 15f, null, null);
		private LookupSliceKey _innerTableKey = new(UnityObjectId.None, 0f, DistanceFalloff.RangeScaled, LampGlare.None);
		private bool _innerTableEnabled;

		/// <summary>
		/// Whether the holders draw with the table (keyword on), and the table layout their bindings were made for.
		/// </summary>
		private bool _innerTableDrawing;
		private int _innerTableLayout = -1;
		private int _innerTableSlice = -1;

		/// <summary>
		/// Whether profiled lights draw with their profiles (the feature's Spot Light Profiles; off: like unprofiled ones)
		/// and two-color profiles with their gradient (Spot Light Profile Colors; off: monochrome), and whether the store's
		/// spot lights had a profile since then (<see cref="_holdsProfileTable"/>: the table is held for them from then on,
		/// <see cref="RefreshProfileHold"/>).
		/// </summary>
		private bool _profilesEnabled;
		private bool _profileColorsEnabled;
		private bool _holdsProfileTable;

		/// <summary>
		/// Per profile slot its culling class flag (the culling partition's input, <see cref="UpdateProfileClasses"/>), the
		/// identity of the store profile it was decided for (a slot keeps its class until the wanted one's slice exists, for
		/// the same profile only), and a version bumped when the flags change (culling reuse reads it).
		/// </summary>
		private Unity.Collections.NativeList<byte> _profiledFlags;
		private Unity.Collections.NativeList<UnityObjectId> _flagProfiles;
		private int _profiledVersion;

		/// <summary>
		/// What <see cref="UpdateProfileClasses"/> last ran for: while a camera's key is the same, the flags and the remap
		/// hold.
		/// </summary>
		private ProfileFlagsKey _flagsKey;
		private bool _flagsKeyValid;

		/// <summary>
		/// Profile slot to profile data row (-1: unprofiled, or no slice: the shader skips the light), uploaded as
		/// <see cref="_profileRemap"/>; per slot the key it last drew with (<see cref="UpdateProfileClasses"/>), the table
		/// layout the bindings were made for, whether the remap must be rebuilt (the requested keys or settings changed)
		/// and whether it changed since its upload.
		/// </summary>
		private Unity.Collections.NativeList<short> _remap;
		private Unity.Collections.NativeList<BoundKey> _boundKeys;
		// A table's LayoutVersion only counts within that table: UnboundLayout after the drawn tables change, since a new
		// table may be at the version the old one was bound at.
		private const int UnboundLayout = int.MinValue;

		private int _remapLayout = UnboundLayout;
		private bool _remapStale = true;
		private bool _remapChanged = true;

		/// <summary>
		/// The remap length the holders' <c>_FulumaSpotProfileParams</c> were set for, and whether the profile rows may need
		/// writing (the classes were recomputed).
		/// </summary>
		private int _boundRemapLength = -1;
		private bool _profileRowsDirty = true;

		/// <summary>
		/// The profile keys this pass asked for at the last settle, hashed (<see cref="CollectLookupRequests"/>).
		/// </summary>
		private int _requestedKeysHash;

		/// <summary>
		/// Profile slot to profile data row, as the vertex stage reads it: an R16_SFloat texture, one texel per slot in rows
		/// of 256 (<see cref="ProfileRemapLayout"/>, as the point lights').
		/// </summary>
		private Texture2D _profileRemap;

		/// <summary>
		/// Per chord table slice a row of the weighted Fast path's data (<see cref="SpotLightProfileFit"/>: radial proxy,
		/// phase; RGBA32F, <see cref="SpotLightProfileFit.RowsPerProfile"/> texels), bound as <c>_FulumaSpotProfileData</c>;
		/// a row is refitted, with its angular row, only when its profile, the profile's curves or the falloff change, and
		/// only its color texels are rewritten when only the colors do (<see cref="_rowVersions"/>). A slice belongs to one
		/// profile, so rows by slice need no profile slot in the shader; both textures have as many rows as the table has
		/// slices (rounded up to a power of two).
		/// </summary>
		private Texture2D _profileData;

		/// <summary>
		/// Per profile data row what it was written from (<see cref="UploadProfileData"/>), and the settings every row
		/// depends on (falloff, color space): a change of those rewrites every row.
		/// </summary>
		private Unity.Collections.NativeList<ProfileRow> _rowVersions;
		private int _rowSettings = -1;

		/// <summary>
		/// Per chord table slice a row of <see cref="SpotLightProfileFit.AngularSamples"/> texels (RG16F): R the angular profile
		/// P, G its mean for Fast candidate A; written with <see cref="_profileData"/>.
		/// </summary>
		private Texture2D _angularTable;

		/// <summary>
		/// The shared colored table (<see cref="LookupTableKind.PointColored"/>: the chord integral and the one with a
		/// two-color profile's Blend weight inside it, one RGBA16F slice), held with <see cref="_chordTable"/> (same rows and
		/// columns, so its slices are the point lights' too); slices only for colored profiles some light uses, which take no
		/// chord slice. <see cref="_nextColoredTable"/> follows <see cref="_nextChordTable"/>.
		/// </summary>
		private LookupTable _coloredTable;
		private LookupTable _nextColoredTable;

		/// <summary>
		/// Whether some set profile draws with a two-color gradient (the third material class is bound and drawn), and the
		/// colored table layout the profile rows were written for.
		/// </summary>
		private bool _drawsGradients;
		private int _coloredLayout = UnboundLayout;

		/// <summary>
		/// Whether profiled lights draw (some profile is set and the table has a texture), as of the prepared camera.
		/// </summary>
		private bool _profilesDrawing;
		private bool _profiledFastAsAccurate;

		/// <summary>
		/// Every proxy LOD: one mesh with a submesh per LOD, finest first.
		/// </summary>
		private Mesh _proxyMesh;

		/// <summary>
		/// What <see cref="_proxyMesh"/> was built from (see <see cref="TryHandOverProxyLods"/>).
		/// </summary>
		private ProxyLodsKey _proxyKey;

		// Per LOD, one slot for each LOD the culler can sort into (SpotLightProxyArrayDescriptor.MaxLodCount); the first
		// _builtLodCount hold the proxy mesh's LODs.

		/// <summary>
		/// <c>_FulumaSpotProxyShape</c> of each LOD.
		/// </summary>
		private readonly Vector4[] _lodShapes = new Vector4[SpotLightProxyArrayDescriptor.MaxLodCount];

		/// <summary>
		/// Triangles of each LOD's submesh.
		/// </summary>
		private readonly int[] _lodTriangles = new int[SpotLightProxyArrayDescriptor.MaxLodCount];

		// For culling: switch sizes, and the shape the inside/outside test checks the camera against.
		private readonly float[] _lodScreenSizes = new float[SpotLightProxyArrayDescriptor.MaxLodCount];
		private readonly SpotLightProxyShape[] _lodProxyShapes = new SpotLightProxyShape[SpotLightProxyArrayDescriptor.MaxLodCount];

		/// <summary>
		/// Each LOD's shading quality (the inside pass uses LOD0's).
		/// </summary>
		private readonly LightQuality[] _lodQualities = new LightQuality[SpotLightProxyArrayDescriptor.MaxLodCount];

		/// <summary>
		/// LODs the proxy mesh holds: every LOD of the descriptor, whether or not <see cref="_useLods"/>.
		/// </summary>
		private int _builtLodCount;

		/// <summary>
		/// The band resolutions each LOD of the proxy mesh was built from (<see cref="SpotLightProxyLods.Bands"/>); this
		/// pass holds their <see cref="SpotLightProxyLodCache"/> entries while <see cref="_holdsProxyLods"/>.
		/// </summary>
		private int[] _lodBands;
		private int[] _lodBandCounts;
		private bool _holdsProxyLods;

		/// <summary>
		/// Whether culling picks a LOD per light (<see cref="SetLods"/>); off: LOD0 for every light.
		/// </summary>
		private bool _useLods;

		/// <summary>
		/// A bit per quality any drawn LOD uses (<see cref="LodCount"/>).
		/// </summary>
		private int _qualityMask;

		private SpotLightCuller _culler;

		/// <summary>
		/// Camera whose culling <see cref="BeginCulling"/> started and the next recording consumes.
		/// </summary>
		private Camera _cullingCamera;

		/// <summary>
		/// The current camera's culling was completed and uploaded by the first of its light passes to execute.
		/// </summary>
		private bool _cullingFinished;

		/// <summary>
		/// What the last scheduled culling read (<see cref="CullingReuseKey"/>), while its result is still the culler's.
		/// </summary>
		private CullingReuseKey _culledKey;
		private bool _culledKeyValid;

		private bool _warnedMissingDepth;
		private bool _warnedDroppedLights;
		private bool _warnedSkippedClipBoxLights;
		private bool _forceSmallConstantWindow;

		/// <summary>
		/// Constant-buffer path (<see cref="BufferStorage"/> Constant): the window the shader declares (1024 or 4096 rows)
		/// and the device's offset alignment for binding it.
		/// </summary>
		private ConstantBufferWindowLayout _constantWindows;

		/// <summary>
		/// The camera context (and its <see cref="FulumaCameraContext.Generation"/>) this pass last prepared a camera for,
		/// and whether it draws anything for it: the light buffer's passes and this pass's own recording each ask, and
		/// only the first prepares (culling, keywords, buffers).
		/// </summary>
		private FulumaCameraContext _preparedContext;
		private int _preparedGeneration;
		private bool _preparedResult;
		private int _preparedMsaaSamples;

		/// <summary>
		/// Creates the pass's materials, proxy mesh and culler, and acquires the store's GPU mirror. On a device without
		/// compute shaders or vertex-stage structured buffers it logs an error and the pass draws nothing.
		/// </summary>
		/// <param name="store">The store whose spot lights this pass draws.</param>
		/// <param name="shader">The spot light shader (<c>Hidden/Fuluma/Analytical/SpotLight</c>).</param>
		/// <param name="initialCapacity">Capacity, in lights, of the store's GPU buffers if this pass creates them; they
		/// grow when needed.</param>
		/// <param name="proxyDescriptor">Proxy LODs; null uses the built-in set.</param>
		/// <param name="useLods">False: only the descriptor's LOD0 is built and drawn, and culling takes its fast path.</param>
		/// <param name="lightBuffer">The downsampled light buffer the lights draw into (which ones: its
		/// <see cref="FulumaLightBufferPass.Lights"/>); null draws them all straight onto the camera. Its
		/// <see cref="FulumaLightBufferPass.UsesSceneDepth"/> must match <paramref name="useSceneDepth"/>. Add this pass to
		/// it (<see cref="FulumaLightBufferPass.AddClient"/>) once created.</param>
		/// <param name="useSceneDepth">False: the lights ignore the scene's geometry (no depth reads, no depth texture or
		/// prepass). See <see cref="UsesSceneDepth"/>.</param>
		/// <param name="initialClipBoxCapacity">Capacity, in clip boxes, of the store's GPU box buffers if this pass creates
		/// them; they grow when needed.</param>
		/// <param name="dynamicBufferCount">Buffers the store's per-frame GPU data (dynamic transforms and clip boxes)
		/// rotates through, 1 to 3, if this pass creates them. Fewer buffers save memory; with fewer than the frames the GPU
		/// runs behind, the CPU may overwrite data the GPU still reads (a stall, or moving lights drawn a frame off).</param>
		/// <param name="initialPointCapacity">Capacity, in point lights, of the store's GPU buffers if this pass creates
		/// them (the mirror holds every light type); they grow when needed.</param>
		/// <param name="proxySource">The pass this one replaces, or null: its proxy mesh is taken over when it was built
		/// from the same descriptor, contents and LOD count (<see cref="TryHandOverProxyLods"/>).</param>
		/// <exception cref="ArgumentNullException"><paramref name="store"/> or <paramref name="shader"/> is
		/// null.</exception>
		public FulumaSpotLightRenderPass(LightStore store, Shader shader, int initialCapacity = 256,
			SpotLightProxyArrayDescriptor proxyDescriptor = null, bool useLods = true, FulumaLightBufferPass lightBuffer = null,
			bool useSceneDepth = true, int initialClipBoxCapacity = ClipBoxGpuSection.MinimumCapacity,
			int dynamicBufferCount = LightGpuMirror.DefaultRingLength, GpuBufferType bufferType = GpuBufferType.Auto,
			int initialPointCapacity = LightGpuMirror.MinimumCapacity, FulumaSpotLightRenderPass proxySource = null)
		{
			_compatibilityPath = CompatibilityModeActive;
			_lightBufferPass = lightBuffer;
			_useSceneDepth = useSceneDepth;

			ConfigureFullResolutionDepth();

			if (store == null)
				throw new ArgumentNullException(nameof(store));

			// Without a shader the pass exists but draws nothing (see IsCreated).
			if (shader == null)
			{
				Debug.LogError(StringUtils.PrependFulumaPrefix(MissingSpotLightShaderMessage));
				return;
			}

			var capabilities = GpuCapabilities.Current;
			BufferStorage = GpuBufferTypes.Resolve(bufferType, capabilities);
			if (BufferStorage == GpuBufferStorage.None)
			{
				LogNoBufferStorage(bufferType, capabilities);
				return;
			}

			if (BufferStorage == GpuBufferStorage.Constant)
			{
				_constantWindows = ConstantWindows(GpuBufferTypes.SupportsLargeConstantWindow(capabilities),
					capabilities.ConstantBufferOffsetAlignment);
			}

			CreateMaterialAndProxy(shader, proxyDescriptor, useLods, proxySource);
			if (_lightBufferPass != null)
				CreateLowResolutionMaterial();

			_culler = new SpotLightCuller();
			_culledKeyValid = false;
			_drawProperties = new MaterialPropertyBlock();
			_lowResolutionDrawProperties = new MaterialPropertyBlock();

			LightGpuMirror.TraceHolder(this, store);
			LookupTableRegistry.Register(this);
			_mirror =LightGpuMirror.Acquire(store, initialCapacity, initialClipBoxCapacity, dynamicBufferCount,
				constantBuffers: BufferStorage == GpuBufferStorage.Constant, initialPointCapacity: initialPointCapacity);

			_profiledFlags = new Unity.Collections.NativeList<byte>(16, Unity.Collections.Allocator.Persistent);
			_flagProfiles = new Unity.Collections.NativeList<UnityObjectId>(16, Unity.Collections.Allocator.Persistent);
			_remap = new Unity.Collections.NativeList<short>(16, Unity.Collections.Allocator.Persistent);
			_boundKeys = new Unity.Collections.NativeList<BoundKey>(16, Unity.Collections.Allocator.Persistent);
			_rowVersions = new Unity.Collections.NativeList<ProfileRow>(16, Unity.Collections.Allocator.Persistent);
		}

		/// <summary>
		/// Whether the lights read the scene's depth, so geometry hides the glow behind it. Off: no depth reads and no
		/// depth texture, prepass or copy requested from URP; glow shows through all geometry.
		/// </summary>
		public bool UsesSceneDepth => _useSceneDepth;

		/// <summary>
		/// Store this pass draws.
		/// </summary>
		public LightStore Store => _mirror?.Store;

		/// <summary>
		/// Whether URP runs this pass through <c>Execute</c> (Compatibility Mode, read when the pass was created) instead of
		/// recording it into the render graph.
		/// </summary>
		public bool UsesCompatibilityPath => _compatibilityPath;

		/// <summary>
		/// Whether full-resolution draws read scene depth as an input attachment (true) or from
		/// <c>_CameraDepthTexture</c> (false). Draws into the downsampled buffer read its own low-resolution depth either
		/// way. Always false before Unity 6000.6, which has no depth input attachment API.
		/// </summary>
		public bool UsesDepthInputAttachment => _depthAsInputAttachment;

		/// <summary>
		/// Most lights drawn per camera, over both pools. Visible lights past it are skipped (with a warning).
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
		/// <see cref="FulumaCameraContext"/>; the RenderGraph path uses URP's <c>frameData</c> instead). Null (a pass used
		/// without the feature): every <c>Execute</c> prepares the camera afresh.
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
		/// Profiled lights of Fast LODs draw with the profiled Accurate shading (the table penumbra) instead of Fast's one
		/// table difference times the angular profile's mean (measurements compare both).
		/// </summary>
		internal bool ProfiledFastAsAccurate
		{
			get => _profiledFastAsAccurate;
			set
			{
				_profiledFastAsAccurate = value;
				_holderVersion++;
			}
		}

		/// <summary>
		/// Profile data rows fitted in full, and rows whose colors alone were rewritten, since the pass was created (tests).
		/// </summary>
		internal int ProfileRowFits { get; private set; }
		internal int ProfileRowColorWrites { get; private set; }

		/// <summary>
		/// Whether profiled lights drew for the last prepared camera (tests).
		/// </summary>
		internal bool ProfilesDrawing => _profilesDrawing;

		/// <summary>
		/// Whether the last culling ordered the lights by profile flag (tests).
		/// </summary>
		internal bool LastCullingPartitionedByProfile => _culler != null && _culler.PartitionedByProfile;

		internal SpotLightCuller Culler => _culler;

		/// <summary>
		/// Whether the last recorded camera's culling was started by <see cref="BeginCulling"/> (for tests).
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
		/// Whether the last recorded camera drew with the clip box variant (for tests).
		/// </summary>
		internal bool LastRecordedClipBoxes => _clipBoxesActive;

		/// <summary>
		/// Draw every clipped light's class with the general clip box variant, as when culling didn't order the lights by
		/// clip class (for tests).
		/// </summary>
		internal bool ForceGeneralClipVariant { get; set; }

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
				_constantWindows = ConstantWindows(large, capabilities.ConstantBufferOffsetAlignment);
				SetBufferTypeKeyword(_material);
				if (_lowResolutionMaterial != null)
					SetBufferTypeKeyword(_lowResolutionMaterial);

				// The clip class copies sync their keywords from the holders.
				_holderVersion++;
			}
		}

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
		/// The feature that created this pass (null: a pass made by hand, tests). While it is inactive
		/// (<see cref="ScriptableRendererFeature.SetActive"/>) or destroyed, URP draws nothing with this pass, so it asks
		/// the lookup tables for nothing either: its slices go after their release delay.
		/// </summary>
		internal ScriptableRendererFeature Owner { get; set; }

		/// <summary>
		/// The inner cone's table texture while lights draw with it (tests), or null.
		/// </summary>
		internal Texture InnerTable => _innerTableDrawing ? _chordTable?.Texture : null;

		/// <summary>
		/// Profile slots the remap covers: every slot of the store's table (only those spot lights use get an entry; the
		/// others keep theirs).
		/// </summary>
		private int RemapLength => math.max(1, _mirror?.Store != null ? _mirror.Store.ProfileSlotRange : 0);

		/// <summary>
		/// Profiled classes per clip class: unprofiled and profiled, and colored while some profile has a two-color gradient.
		/// </summary>
		private int ProfileFlagCount => _drawsGradients ? LightClasses.FlagCount : LightClasses.FlagCount - 1;

		/// <summary>
		/// Whether the owning feature draws (always, for a pass without one).
		/// </summary>
		private bool OwnerDraws => Owner is null || (Owner != null && Owner.isActive);

		/// <summary>
		/// Where a colored profile's rows start in the profile textures: past every chord slice's (the chord table's
		/// capacity, a power of two). The colored variant subtracts it from the remap to find its colored slice.
		/// </summary>
		private int ColoredRowOffset => math.ceilpow2(math.max(_chordTable != null ? _chordTable.Capacity : 0, 1));

		/// <summary>
		/// Fades the inside pass's glow to 0 where its proxy meets the near plane, over <paramref name="distance"/> (eye
		/// depth past the near plane), hiding the hard edge the near plane cuts when the camera is near a light. A material
		/// value, not a shader variant: off, the inside pass's fade is 1 everywhere.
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
			SetCopiesShader(shader);
			_holderVersion++;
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
		/// mesh, and the hold on its <see cref="SpotLightProxyLodCache"/> entries, then belong to the caller, and this pass
		/// (being replaced, never drawn again) no longer destroys or releases them.
		/// </summary>
		internal bool TryHandOverProxyLods(in ProxyLodsKey key, out SpotLightProxyLods lods)
		{
			if (_proxyMesh == null || _proxyKey != key)
			{
				lods = default;
				return false;
			}

			lods = new SpotLightProxyLods(_proxyMesh, _lodProxyShapes.AsSpan(0, _builtLodCount).ToArray(),
				_lodScreenSizes.AsSpan(0, _builtLodCount).ToArray(), _lodQualities.AsSpan(0, _builtLodCount).ToArray(),
				_lodBands, _lodBandCounts);
			_proxyMesh = null;
			_holdsProxyLods = false;
			return true;
		}

		/// <summary>
		/// Switches the lights to the cancellation-free cone intersection (shader variant <c>_FULUMA_WIDE_CONES</c>), exact
		/// near the axis of very wide cones, for a few more instructions per pixel. Off: the default variant.
		/// </summary>
		public void SetWideConePrecision(bool enabled)
		{
			if (_material != null)
				_material.SetKeyword(_wideConesKeyword, enabled);

			if (_lowResolutionMaterial != null)
				_lowResolutionMaterial.SetKeyword(_wideConesKeyword, enabled);

			_holderVersion++;
		}

		/// <summary>
		/// The light model's optional parts: the phase function (a shader variant, with its anisotropy, a material constant),
		/// the distance falloff (a variant) and the lamp glare (a material constant). The defaults (isotropic, range-scaled)
		/// are the variant without the keywords.
		/// </summary>
		public void SetScattering(ScatteringPhase phase, float anisotropy, DistanceFalloff falloff, LampGlare glare)
		{
			var phaseConstants = PhaseConstants(anisotropy);

			ApplyScattering(_material, phase, phaseConstants, falloff, glare);
			ApplyScattering(_lowResolutionMaterial, phase, phaseConstants, falloff, glare);

			// The inner cone's slice holds the same model (isotropic: g 0).
			_innerTableKey = new LookupSliceKey(UnityObjectId.None, phase == ScatteringPhase.HenyeyGreenstein ? anisotropy : 0f, falloff,
				glare);
			_innerTableLayout = -1;
			_remapLayout = UnboundLayout;
			_coloredLayout = UnboundLayout;
			_holderVersion++;
		}

		/// <summary>
		/// Accurate lights integrate the inner cone's segment of each ray from the shared chord lookup table (shader variant
		/// <c>_FULUMA_SPOT_INNER_TABLE</c>: two fetches instead of its quadrature, exact with any phase), held for
		/// <paramref name="settings"/> (the feature's Lookup Table settings; always sqrt columns, whatever their Accuracy: the
		/// spot shader reads no other layout). Off: the quadrature. Applies from the next settle (the slice) and camera (the
		/// binding); new rows are drawn once a settle has given their table the slice, the current table meanwhile.
		/// </summary>
		public void SetInnerTable(bool enabled, in LookupTableSettings settings)
		{
			_innerTableEnabled = enabled;
			_tableSettings = settings;
			HoldChordTable();
		}

		/// <summary>
		/// Whether lights with a profile (<see cref="LightStore.SetProfile"/>) draw with it: through the chord table with
		/// that profile's slice (its scattering and falloff) and angular profile (<see cref="SpotLightProfile.AngularProfile"/>;
		/// a plain <see cref="LightProfile"/>: the default penumbra), whatever <see cref="SetInnerTable"/> says; off, like
		/// unprofiled lights. With <paramref name="colors"/> off, a two-color profile draws monochrome (its chord slice, no
		/// gradient). Applies from the next settle (the slices) and camera (the bindings).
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
		/// Limits lights by their clip boxes (<see cref="Saesentsessis.Fuluma.Rendering.Components.FakeLightClipBox"/>).
		/// Off, or while the store has no boxes: the shader variant without them (the store's box buffers exist either
		/// way). A clipped ray is integrated in at most <paramref name="pieceLimit"/> pieces (<see cref="MinClipBoxPieces"/>
		/// to <see cref="MaxClipBoxPieces"/>); further pieces merge into the last one (their gaps glow). Applies immediately.
		/// </summary>
		public void SetClipBoxes(bool enabled, int pieceLimit)
		{
			_clipBoxesEnabled = enabled;

			pieceLimit = math.clamp(pieceLimit, MinClipBoxPieces, MaxClipBoxPieces);
			if (_material != null)
				_material.SetFloat(ClipPieceLimitId, pieceLimit);

			if (_lowResolutionMaterial != null)
				_lowResolutionMaterial.SetFloat(ClipPieceLimitId, pieceLimit);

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
		/// Starts this camera's culling early, so it runs on the worker threads while the main thread does URP's own
		/// culling, shadow culling and render graph recording. <see cref="FulumaRenderFeature"/> calls it from
		/// <c>OnCameraPreCull</c>; without it, recording schedules the culling itself. The draws wait for it when the
		/// graph executes.
		/// </summary>
		public void BeginCulling(Camera camera, Matrix4x4 view, Matrix4x4 projection, Vector3 position)
		{
			// Without spot lights in the store's GPU copy (uploaded before any camera), or the table slice they draw with,
			// there is nothing to cull.
			if (IsCreated == false || camera == null || InnerTableMissing() ||
			    _mirror.SpotLights.StaticCount + _mirror.SpotLights.DynamicCount == 0)
				return;

			ScheduleCulling(camera, view, projection, position);
		}

		/// <summary>
		/// The shading quality LOD <paramref name="lod"/> draws with.
		/// </summary>
		internal LightQuality LodQuality(int lod) => _lodQualities[lod];

		/// <summary>
		/// The material the static pool's lights of a quality and clip class drew with at full resolution, or null if
		/// none was needed yet (tests).
		/// </summary>
		internal Material StaticMaterial(LightQuality quality, int clipClass, bool profiled = false) =>
			_staticMaterials[MaterialIndex(quality, LightClasses.Key(clipClass, profiled))];

		/// <summary>
		/// <see cref="StaticMaterial(LightQuality, int, bool)"/> by flag (<see cref="LightClasses.ProfiledTwoColor"/>: colored).
		/// </summary>
		internal Material StaticMaterial(LightQuality quality, int clipClass, int flag) =>
			_staticMaterials[MaterialIndex(quality, LightClasses.Key(clipClass, flag))];

		/// <summary>
		/// The colored slice profile slot <paramref name="profile"/> draws with, as of the last prepared camera (-1: none;
		/// tests).
		/// </summary>
		internal int ColoredSliceOfProfile(int profile) => TryGetColoredSlice(profile, out var slice) ? slice : -1;

		/// <summary>
		/// The profile data row profile slot <paramref name="profile"/> draws with, as of the last prepared camera (-1:
		/// unprofiled or none; tests): its chord slice, or for a colored profile <see cref="ColoredRowOffset"/> plus its
		/// colored slice.
		/// </summary>
		internal int SliceOfProfile(int profile) => profile < _remap.Length ? _remap[profile] : -1;

		/// <summary>
		/// <see cref="SliceOfProfile(int)"/> of the slot <paramref name="profile"/> holds in the store (tests).
		/// </summary>
		internal int SliceOfProfile(LightProfile profile) => SliceOfProfile(_mirror.Store.ProfileSlotOf(profile));

		/// <summary>
		/// <see cref="ColoredSliceOfProfile(int)"/> of the slot <paramref name="profile"/> holds in the store (tests).
		/// </summary>
		internal int ColoredSliceOfProfile(LightProfile profile) => ColoredSliceOfProfile(_mirror.Store.ProfileSlotOf(profile));

		/// <summary>
		/// The chord table's slices (test messages).
		/// </summary>
		internal string DescribeChordSlices() => _chordTable?.DescribeSlices() ?? "no table";

		/// <summary>
		/// What a camera's preparation does for the inner cone table, alone (tests: its allocations).
		/// </summary>
		internal void RefreshInnerTableBindingForTests() => RefreshInnerTableBinding();

		/// <summary>
		/// Holds the chord table of the settings' rows while the inner cone table is on or some profile is set, else lets
		/// it go. A change of rows holds the next table, drawn once a settle has given it the slices
		/// (<see cref="SwitchToSettledChordTable"/>).
		/// </summary>
		private void HoldChordTable()
		{
			if (IsCreated == false)
				return;

			var enabled = _innerTableEnabled || (_profilesEnabled && _holdsProfileTable);
			var key = new LookupTableKey(LookupTableKind.PointChord, _tableSettings.Rows, PointLightLookupAccuracy.SqrtChordColumns);
			var coloredKey = new LookupTableKey(LookupTableKind.PointColored, _tableSettings.Rows,
				PointLightLookupAccuracy.SqrtChordColumns);

			// Called on every scattering change: a pending table for the same rows stays pending (and settled).
			if (enabled && _nextChordTable != null && _nextChordTable.Key.Equals(key))
				return;

			ReleaseNextChordTable();
			if (enabled == false)
			{
				LookupTableRegistry.Release(_chordTable);
				LookupTableRegistry.Release(_coloredTable);
				_chordTable = null;
				_coloredTable = null;
				_innerKeyBound = false;
				_remapStale = true;
			}
			else if (_chordTable == null)
			{
				_chordTable = LookupTableRegistry.Acquire(key);
				_coloredTable = LookupTableRegistry.Acquire(coloredKey);
				_remapStale = true;
			}
			else if (_chordTable.Key.Equals(key) == false)
			{
				_nextChordTable = LookupTableRegistry.Acquire(key);
				_nextColoredTable = LookupTableRegistry.Acquire(coloredKey);
				return;
			}
			else
			{
				return;
			}

			_innerTableLayout = -1;
			_remapLayout = UnboundLayout;
			_coloredLayout = UnboundLayout;
			_holderVersion++;
		}

		private void ReleaseNextChordTable()
		{
			LookupTableRegistry.Release(_nextChordTable);
			LookupTableRegistry.Release(_nextColoredTable);
			_nextChordTable = null;
			_nextColoredTable = null;
			_nextChordTableSettled = false;
		}

		/// <summary>
		/// Draws from the next table once a settle has given it the slice, letting the current one go; called before a camera
		/// culls or prepares.
		/// </summary>
		private void SwitchToSettledChordTable()
		{
			if (_nextChordTable == null || _nextChordTableSettled == false)
				return;

			LookupTableRegistry.Release(_chordTable);
			LookupTableRegistry.Release(_coloredTable);
			_chordTable = _nextChordTable;
			_coloredTable = _nextColoredTable;
			_nextChordTable = null;
			_nextColoredTable = null;
			_nextChordTableSettled = false;
			_innerTableLayout = -1;
			// The holders still bind the old tables' textures, destroyed once nothing holds those tables.
			_remapLayout = UnboundLayout;
			_coloredLayout = UnboundLayout;
			_remapStale = true;
		}

		/// <summary>
		/// The slice the lights draw with: the Scattering settings' key, else the key they last drew with while it is kept
		/// and differs only in anisotropy (the falloff and lamp in the shader already follow the new settings); -1 for none.
		/// </summary>
		private int InnerTableSlice()
		{
			var slice = _chordTable.SliceOf(_innerTableKey);
			var drawInstead = _innerKeyBound && _boundInnerKey.Falloff == _innerTableKey.Falloff &&
			                  _boundInnerKey.Glare == _innerTableKey.Glare;
			return slice < 0 && drawInstead ? _chordTable.SliceOf(_boundInnerKey) : slice;
		}

		/// <summary>
		/// Before a camera culls or prepares: switches to the next table once settled, and with the table on brings its
		/// texture up to date (created by its first reader).
		/// </summary>
		/// <returns>True when the table is on but has no slice or texture for the lights (not settled for them yet): they are
		/// skipped this camera, every LOD (one frame).</returns>
		private bool InnerTableMissing()
		{
			SwitchToSettledChordTable();
			if (_innerTableEnabled == false)
				return false;

			if (_chordTable == null || InnerTableSlice() < 0)
				return true;

			_chordTable.BeforeCamera();
			return _chordTable.Texture == null;
		}

		/// <summary>
		/// The slices this pass draws with in <paramref name="table"/> or, for colored profiles, <paramref name="coloredTable"/>;
		/// with <paramref name="hashKeys"/>, marks the remap stale when the profile keys asked for changed.
		/// </summary>
		private void RequestSlices(LookupRequestList requests, LookupTable table, LookupTable coloredTable, bool hashKeys)
		{
			var settings = _tableSettings;
			requests.Configure(table, settings.Baking, settings.Compute, settings.RasterShader, settings.Strategy);
			if (coloredTable != null)
				requests.Configure(coloredTable, settings.Baking, settings.Compute, settings.RasterShader, settings.Strategy);
			if (_innerTableEnabled)
				requests.Add(table, 0, _innerTableKey, null, settings.ReleaseDelay);

			var store = _mirror.Store;
			var range = _profilesEnabled ? store.SpotLightProfileRange : 0;
			var keysHash = 17;
			for (var profile = 1; profile < range; profile++)
			{
				var entry = ProfileEntry(profile);
				if (entry == null || store.IsSpotLightProfileUsed(profile) == false)
					continue;

				var key = SliceKeyOf(entry);
				var colored = coloredTable != null && DrawsTwoColor(entry);
				requests.Add(colored ? coloredTable : table, profile, key, entry, settings.ReleaseDelay);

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
		/// The profile of slot <paramref name="profile"/> in the store's table, or null: unprofiled (slot 0, a destroyed
		/// profile, or profiles off).
		/// </summary>
		private LightProfile ProfileEntry(int profile)
			=> _profilesEnabled && profile > 0 && _mirror?.Store != null ? _mirror.Store.ProfileOfSlot(profile) : null;

		/// <summary>
		/// Whether a profile's lights draw its two-color gradient (with Spot Light Profile Colors on); else monochrome.
		/// </summary>
		private bool DrawsTwoColor(LightProfile profile) => _profileColorsEnabled && profile.HasTwoColorGradient;

		/// <summary>
		/// Holds the table for profiled lights from the first time some spot light of the store has a profile (while
		/// profiles are on): kept from then on, so their slices keep their release delay; let go when profiles are turned
		/// off. Called at every settle, before the requests.
		/// </summary>
		private void RefreshProfileHold()
		{
			var hasProfiles = _profilesEnabled && (_holdsProfileTable || (_mirror?.Store != null && _mirror.Store.HasSpotLightProfiles));
			if (hasProfiles == _holdsProfileTable)
				return;

			_holdsProfileTable = hasProfiles;
			_remapStale = true;
			HoldChordTable();
		}

		/// <summary>
		/// The slice key of a profile: its identity and anisotropy, with the feature's falloff and lamp.
		/// </summary>
		private LookupSliceKey SliceKeyOf(LightProfile profile)
			=> new(UnityObjectId.Of(profile), profile.Anisotropy, _innerTableKey.Falloff, _innerTableKey.Glare);

		/// <summary>
		/// Per profile slot its culling class flag and its remap entry, for every slot spot lights use: flag 0 unprofiled
		/// (no profile, a destroyed one, or profiles off; remap -1), <see cref="LightClasses.Profiled"/> (the slot's chord
		/// slice) or <see cref="LightClasses.ProfiledTwoColor"/> for a profile drawn with its two-color gradient
		/// (<see cref="ColoredRowOffset"/> plus its colored slice). A slot whose wanted class has no slice yet keeps the class
		/// it drew its profile with while that one's slice is kept (a profile feature toggled: no blink), else it is skipped
		/// (remap -1) until the slice exists; slots no spot light uses keep their remap entry. Skipped while nothing it reads
		/// changed (<see cref="ProfileFlagsKey"/>); bumps <see cref="_profiledVersion"/> when a flag changes.
		/// </summary>
		private void UpdateProfileClasses()
		{
			var store = _mirror.Store;
			var length = RemapLength;
			var key = new ProfileFlagsKey
			{
				Usage = store.SpotLightProfileUsageKey,
				TableVersion = store.ProfileTableVersion,
				SlotRange = length,
				ProfileChanges = LightProfile.ChangeCount,
				ChordLayout = _chordTable?.LayoutVersion ?? -1,
				ColoredLayout = _coloredTable?.LayoutVersion ?? -1,
				Settings = (_profilesEnabled ? 1 : 0) + (_profileColorsEnabled ? 2 : 0) + (_holdsProfileTable ? 4 : 0) +
				           8 * (int)_innerTableKey.Falloff + 32 * (int)_innerTableKey.Glare + ColoredRowOffset * 128
			};
			if (_remapStale == false && _flagsKeyValid && key.Equals(_flagsKey))
				return;

			_flagsKey = key;
			_flagsKeyValid = true;
			_remapStale = false;

			var oldLength = _remap.Length;
			var flagsChanged = length != _profiledFlags.Length;
			_remapChanged |= length != oldLength;
			_profiledFlags.Resize(length, Unity.Collections.NativeArrayOptions.ClearMemory);
			_flagProfiles.Resize(length, Unity.Collections.NativeArrayOptions.ClearMemory);
			_remap.Resize(length, Unity.Collections.NativeArrayOptions.UninitializedMemory);
			_boundKeys.Resize(length, Unity.Collections.NativeArrayOptions.ClearMemory);

			var coloredOffset = ColoredRowOffset;
			var gradients = false;
			for (var slot = 0; slot < length; slot++)
			{
				var previousRemap = slot < oldLength ? _remap[slot] : (short)-1;
				var previousFlag = _profiledFlags[slot];
				byte flag = 0;
				short remap = -1;
				var used = slot > 0 && store.IsSpotLightProfileUsed(slot);
				var stored = used ? store.ProfileOfSlot(slot) : null;
				var storedId = UnityObjectId.Of(stored);
				if (slot > 0 && used == false)
				{
					// No spot light names the slot (since the frame's upload neither: changes wait for the next one).
					remap = previousRemap;
				}
				else if (stored != null)
				{
					var entry = _profilesEnabled ? stored : null;
					flag = (byte)(entry == null ? 0 : DrawsTwoColor(entry) ? LightClasses.ProfiledTwoColor : LightClasses.Profiled);
					var drawable = TryGetSlice(slot, flag, stored, out var slice);
					if (drawable == false && flag != previousFlag && _flagProfiles[slot].Equals(storedId) &&
					    TryGetSlice(slot, previousFlag, stored, out var previousSlice))
					{
						flag = previousFlag;
						slice = previousSlice;
					}

					remap = (short)(slice >= 0 && flag == LightClasses.ProfiledTwoColor ? coloredOffset + slice : slice);
				}

				flagsChanged |= flag != previousFlag;
				_remapChanged |= remap != previousRemap;
				gradients |= flag == LightClasses.ProfiledTwoColor;
				_profiledFlags[slot] = flag;
				_flagProfiles[slot] = storedId;
				_remap[slot] = remap;
			}

			if (flagsChanged)
				_profiledVersion++;

			_drawsGradients = gradients;
			_profileRowsDirty = true;
		}

		/// <summary>
		/// The slice slot <paramref name="slot"/>'s profile <paramref name="profile"/> draws with in class
		/// <paramref name="flag"/>: none for flag 0 (always drawable), else the slice of its key in the chord or colored table,
		/// or of the key the slot last drew with if that one differs only in anisotropy (<see cref="CanDrawInstead"/>) and is
		/// still kept.
		/// </summary>
		/// <returns>Whether the class can draw now.</returns>
		private bool TryGetSlice(int slot, byte flag, LightProfile profile, out int slice)
		{
			slice = -1;
			if (flag == 0)
				return true;

			var table = flag == LightClasses.ProfiledTwoColor ? _coloredTable : _chordTable;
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
		/// Starts preparing a camera, by whichever pass records it first: takes the camera whose culling
		/// <see cref="BeginCulling"/> started (consumed whatever happens next, so an early return can't leave it to a
		/// later recording).
		/// </summary>
		/// <returns>False when there is nothing to draw.</returns>
		private bool TryBeginPreparingCamera(out Camera culledCamera)
		{
			culledCamera = _cullingCamera;
			_cullingCamera = null;
			if (IsCreated && InnerTableMissing() == false && _mirror.SpotLights.StaticCount + _mirror.SpotLights.DynamicCount > 0)
				return true;

			// Nothing drawn: the last camera's statistics are this one's zeros, not a previous camera's.
			FulumaProfiling.LastVisibleSpotLights = 0;
			FulumaProfiling.LastSpotLightTriangles = 0;
			FulumaProfiling.LastSkippedClipBoxSpotLights = 0;
			System.Array.Clear(FulumaProfiling.SpotLightsPerLod, 0, FulumaProfiling.SpotLightsPerLod.Length);
			return false;
		}

		/// <summary>
		/// Finishes preparing a camera once its MSAA sample count is known: depth keywords, the clip box variant, its
		/// culling (scheduled now if <see cref="BeginCulling"/> didn't run for it) and the materials' buffers.
		/// </summary>
		private void FinishPreparingCamera(int msaaSamples, Camera camera, Camera culledCamera, Matrix4x4 view,
			Matrix4x4 projection, Vector3 position)
		{
			SetDepthKeywords(msaaSamples);
			RefreshInnerTableBinding();
			RefreshProfileBindings();
			_clipBoxesActive = _clipBoxesEnabled && _mirror.ClipBoxes.Active;
			EnsureCullingStarted(camera, culledCamera, view, projection, position);
			BindMaterials(msaaSamples);
			_preparedMsaaSamples = msaaSamples;
		}

		/// <summary>
		/// False, warned once, when this camera's draws need URP's <c>_CameraDepthTexture</c> and URP has none.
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
			data.LodShapes = _lodShapes;
			data.LodQualities = _lodQualities;
			data.QualityMask = _qualityMask;
			data.StaticMaterials = lowResolution ? _staticLowResolutionMaterials : _staticMaterials;
			data.DynamicMaterials = lowResolution ? _dynamicLowResolutionMaterials : _dynamicMaterials;
			data.ClipClasses = _clipBoxesActive;
			data.ProfilesDrawing = _profilesDrawing;
			data.ProfileFlagCount = ProfileFlagCount;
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
			                          && DepthInputAttachmentSupported;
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
		private static SpotLightProxyLods CreateProxyLods(SpotLightProxyArrayDescriptor proxyDescriptor, int lodCount)
		{
			try
			{
				return SpotLightProxyMeshBuilder.CreateLods(proxyDescriptor, lodCount);
			}
			catch (ArgumentException exception) when (proxyDescriptor != null)
			{
				// No LODs, a band below 3 vertices, or more vertices than 16-bit indices allow.
				Debug.LogError(StringUtils.PrependFulumaPrefix(string.Format(InvalidProxyDescriptorMessage, exception.Message)),
					proxyDescriptor);
				return SpotLightProxyMeshBuilder.CreateLods(null, lodCount);
			}
		}

		/// <summary>
		/// Whether this camera's last culling had lights for the downsampled buffer (a camera not seen yet counts as yes;
		/// see <see cref="_lightBufferLightsLastFrame"/>). Bounded: forgets every camera once it has seen many.
		/// </summary>
		private bool LightBufferLightsLastFrame(Camera camera)
		{
			if (_lightBufferLightsLastFrame.Count > 32)
				_lightBufferLightsLastFrame.Clear();

			return _lightBufferLightsLastFrame.TryGetValue(camera, out var any) == false || any;
		}

		private void CreateMaterialAndProxy(Shader shader, SpotLightProxyArrayDescriptor proxyDescriptor, bool useLods,
			FulumaSpotLightRenderPass proxySource)
		{
			// Every LOD is built, whether or not they are used: SetLods switches between them and LOD0 in place.
			const int lodCount = SpotLightProxyArrayDescriptor.MaxLodCount;
			_proxyKey = ProxyLodsKey.Of(proxyDescriptor, lodCount);
			// A handed-over mesh brings its predecessor's hold on the cache entries; a new one takes its own.
			if (proxySource == null || proxySource.TryHandOverProxyLods(_proxyKey, out var lods) == false)
			{
				lods = CreateProxyLods(proxyDescriptor, lodCount);
				SpotLightProxyLodCache.Hold(lods.Bands, lods.BandCounts);
			}

			_holdsProxyLods = true;
			_lodBands = lods.Bands;
			_lodBandCounts = lods.BandCounts;
			_proxyMesh = lods.Mesh;
			_builtLodCount = lods.Count;
			for (var lod = 0; lod < lods.Count; lod++)
			{
				_lodShapes[lod] = lods.Shapes[lod].ToVector();
				_lodTriangles[lod] = (int)(_proxyMesh.GetIndexCount(lod) / 3);
				_lodScreenSizes[lod] = lods.ScreenSizes[lod];
				_lodProxyShapes[lod] = lods.Shapes[lod];
				_lodQualities[lod] = lods.Qualities[lod];
			}

			_useLods = useLods;
			UpdateQualityMask();

			_material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
			CreateKeywords(shader);
			ApplySceneDepth();
			SetBufferTypeKeyword(_material);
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
			_wideConesKeyword = new LocalKeyword(shader, WideConesKeywordName);
			_phaseHenyeyGreensteinKeyword = new LocalKeyword(shader, PhaseHenyeyGreensteinKeywordName);
			_falloffUnityKeyword = new LocalKeyword(shader, FalloffUnityKeywordName);
			_oneSampleKeyword = new LocalKeyword(shader, OneSampleKeywordName);
			_innerTableKeyword = new LocalKeyword(shader, InnerTableKeywordName);
			_profileKeyword = new LocalKeyword(shader, ProfileKeywordName);
			_profileTwoColorKeyword = new LocalKeyword(shader, ProfileTwoColorKeywordName);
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

		/// <summary>
		/// The material of the draws into the downsampled buffer: the scene depth comes from the buffer's own
		/// low-resolution depth (<c>_DEPTH_LOW_RES</c>).
		/// </summary>
		private void CreateLowResolutionMaterial()
		{
			_lowResolutionMaterial = new Material(_material.shader) { hideFlags = HideFlags.HideAndDontSave };
			ApplySceneDepth();
			SetBufferTypeKeyword(_lowResolutionMaterial);
		}

		private void ScheduleCulling(Camera camera, Matrix4x4 view, Matrix4x4 projection, Vector3 position)
		{
			using var profilerScope = FulumaProfiling.CullingSchedule.Auto();

			var clipBoxes = _clipBoxesEnabled && _mirror.ClipBoxes.Active;
			var partitionByClipClass = clipBoxes && ForceGeneralClipVariant == false;
			var largeLightScreenSize = SplitsLargeLights ? _lightBufferPass.LargeLightScreenSize : 0f;
			UpdateProfileClasses();
			var key = CullingReuseKeyFor(camera, view, projection, largeLightScreenSize, clipBoxes, partitionByClipClass,
				_profiledVersion);

			// The last culling was for this camera with the same matrices, store and settings: its result still holds.
			_cullingCamera = camera;
			LastCullingReused = _culledKeyValid && key.Equals(_culledKey);
			if (LastCullingReused)
				return;

			var cullingCamera = SpotLightCullingCamera.Create(view, projection, position, camera.orthographic,
				camera.nearClipPlane, _lodScreenSizes.AsSpan(0, LodCount), _lodProxyShapes.AsSpan(0, LodCount), largeLightScreenSize,
				_nearFadeCullingDistance);

			// Clip boxes drawn without the partition (tests): every light with the general variant.
			var defaultClipClass = clipBoxes && partitionByClipClass == false ? ClipClasses.General : ClipClasses.NoBoxes;
			_culler.Schedule(_mirror.Store, cullingCamera, _mirror.SpotLights.StaticCount, _mirror.SpotLights.DynamicCount,
				partitionByClipClass, _profiledFlags.AsArray(), defaultClipClass);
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
		/// CPU culling for this camera (which lights are in the frustum, and which shader pass draws each). Normally
		/// already running since <c>OnCameraPreCull</c>; the render function waits for it, as late as possible.
		/// </summary>
		private void EnsureCullingStarted(Camera camera, Camera culledCamera, Matrix4x4 view, Matrix4x4 projection,
			Vector3 position)
		{
			LastCullingStartedEarly = culledCamera == camera;

			if (LastCullingStartedEarly == false)
				ScheduleCulling(camera, view, projection, position);
		}

		/// <summary>
		/// URP records and executes one camera before recording the next, so the material keywords set here hold for
		/// this camera's full-resolution draws (the downsampled buffer's material always has <c>_DEPTH_LOW_RES</c>). Keeps
		/// the pass free of global state changes (mergeable into the native render pass).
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
		/// Per camera, while it is recorded: every material this camera may draw with takes the holder's current state
		/// (keywords, settings), its clip class keyword, and its pool's buffers (the mirror uploaded them at
		/// <c>beginContextRendering</c> and may have recreated them), the clip boxes and the camera's MSAA sample count.
		/// Command buffers read material state when they run, and URP records and executes one camera before recording the
		/// next, so these hold for this camera's draws.
		/// </summary>
		private void BindMaterials(int msaaSamples)
		{
			using var profilerScope = FulumaProfiling.MaterialBinding.Auto();

			var classCount = _clipBoxesActive ? ClipClassCount : 1;

			// Culling was scheduled (or reused) for this camera before: whether it put profiled lights in classes of their own.
			var flagCount = _profilesDrawing && _culler.PartitionedByProfile ? ProfileFlagCount : 1;
			if (_mirror.SpotLights.StaticCount > 0)
			{
				BindPool(_material, _staticMaterials, _staticSyncedVersions, classCount, flagCount, LightTransformMode.Static,
					msaaSamples);
				if (_lowResolutionMaterial != null)
					BindPool(_lowResolutionMaterial, _staticLowResolutionMaterials, _staticLowResolutionSyncedVersions, classCount,
						flagCount, LightTransformMode.Static, 1);
			}

			if (_mirror.SpotLights.DynamicCount > 0)
			{
				BindPool(_material, _dynamicMaterials, _dynamicSyncedVersions, classCount, flagCount, LightTransformMode.Dynamic,
					msaaSamples);
				if (_lowResolutionMaterial != null)
					BindPool(_lowResolutionMaterial, _dynamicLowResolutionMaterials, _dynamicLowResolutionSyncedVersions, classCount,
						flagCount, LightTransformMode.Dynamic, 1);
			}
		}

		private void BindPool(Material holder, Material[] materials, int[] syncedVersions, int classCount, int flagCount,
			LightTransformMode pool, int msaaSamples)
		{
			var dynamic = pool == LightTransformMode.Dynamic;
			var transforms = dynamic ? _mirror.SpotLights.DynamicTransforms : _mirror.SpotLights.StaticTransforms;
			var lights = dynamic ? _mirror.SpotLights.DynamicLights : _mirror.SpotLights.StaticLights;

			for (var quality = 0; quality < QualityCount; quality++)
			{
				if ((_qualityMask & (1 << quality)) == 0)
					continue;

				for (var clipClass = 0; clipClass < classCount; clipClass++)
				for (var flag = 0; flag < flagCount; flag++)
				{
					var key = LightClasses.Key(clipClass, flag);
					var material = MaterialFor(holder, materials, syncedVersions, (LightQuality)quality, key, dynamic);
					if (_mirror.ConstantBuffers)
					{
						// Records and the box table are bound per draw (ExecuteDraws, DrawLightWindows).
						material.SetInteger(MsaaSampleCountId, msaaSamples);
						continue;
					}

					material.SetBuffer(TransformsId, transforms);
					material.SetBuffer(LightsId, lights);
					material.SetInteger(MsaaSampleCountId, msaaSamples);

					if (_clipBoxesActive == false)
						continue;

					material.SetBuffer(ClipBoxesId, _mirror.ClipBoxes.Buffer);
					material.SetBuffer(ClipBoxReferencesId, dynamic ? _mirror.SpotLights.DynamicClipBoxReferences : _mirror.SpotLights.StaticClipBoxReferences);
				}
			}
		}

		/// <summary>
		/// A pool's material for a quality and class (<see cref="LightClasses.Key"/>), created on first use and synced from
		/// the holder when the holder changed since (<see cref="_holderVersion"/>): the static set's Accurate plain
		/// unprofiled material is the holder itself; every other one copies the holder's properties and keywords (the
		/// camera's depth keywords included) and adds its quality, clip class and profile keywords. Profiled materials
		/// always read the table (<c>_FULUMA_SPOT_PROFILE</c>); they keep the holder's inner cone table keyword, which they
		/// don't read, so a build keeps one profiled variant per feature setting (the stripping's groups are independent).
		/// </summary>
		private Material MaterialFor(Material holder, Material[] materials, int[] syncedVersions, LightQuality quality,
			int key, bool dynamic)
		{
			if (quality == LightQuality.Accurate && key == 0 && dynamic == false)
				return materials[0] = holder;

			var index = MaterialIndex(quality, key);
			var material = materials[index];
			if (material != null && syncedVersions[index] == _holderVersion)
				return material;

			var clipClass = key / LightClasses.FlagCount;
			var flag = key % LightClasses.FlagCount;
			var profiled = flag != 0;
			material = materials[index] ??= new Material(holder.shader) { hideFlags = HideFlags.HideAndDontSave };
			syncedVersions[index] = _holderVersion;
			material.CopyPropertiesFromMaterial(holder);
			material.SetKeyword(_oneSampleKeyword,
				quality == LightQuality.Fast && (profiled == false || _profiledFastAsAccurate == false));
			// One keyword group: unprofiled, profiled, profiled with a two-color gradient.
			material.SetKeyword(_profileKeyword, flag == LightClasses.Profiled);
			material.SetKeyword(_profileTwoColorKeyword, flag == LightClasses.ProfiledTwoColor);

			material.SetKeyword(_clipBoxSingleKeyword, clipClass == ClipClasses.OneBox);
			material.SetKeyword(_clipBoxPairKeyword, clipClass == ClipClasses.KeepMinusSubtract);
			material.SetKeyword(_clipBoxUnionKeyword, clipClass == ClipClasses.TwoKeeps);
			material.SetKeyword(_clipBoxExcludeKeyword, clipClass == ClipClasses.TwoSubtracts);
			material.SetKeyword(_clipBoxesKeyword, clipClass == ClipClasses.General);
			return material;
		}

		/// <summary>
		/// Waits for this camera's culling and uploads the visible indices, once: the first of the camera's light passes
		/// to execute does it. Called while the graph executes: URP submits each camera before recording the next, so the
		/// upload can't reach an earlier camera's draws. Null when nothing is visible.
		/// </summary>
		private SpotLightCuller FinishCulling(Camera camera)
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

				using (FulumaProfiling.CullingWait.Auto())
					_culler.Complete(MaxVisibleLights);

				WarnOnceIfLightsDropped();
				RecordDrawStats();

				if (_lightBufferPass != null && camera != null)
					_lightBufferLightsLastFrame[camera] = SplitsLargeLights ? _culler.LowResolutionLights > 0 : _culler.Visible > 0;

				if (_culler.Visible > 0)
				{
					using (FulumaProfiling.CullingUpload.Auto())
					{
						if (_mirror.ConstantBuffers)
							_culler.UploadRecords(_mirror.Store, _clipBoxesActive, _constantWindows);
						else
							_culler.Upload();
					}

					WarnOnceIfClipBoxLightsSkipped();
				}

				FulumaProfiling.LastSkippedClipBoxSpotLights = _culler.SkippedClipBoxLights;
			}

			return _culler.Visible == 0 ? null : _culler;
		}

		/// <summary>
		/// Lights and proxy triangles per LOD, for <see cref="FulumaProfiling"/>.
		/// </summary>
		private void RecordDrawStats()
		{
			var perLod = FulumaProfiling.SpotLightsPerLod;
			System.Array.Clear(perLod, 0, perLod.Length);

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

			FulumaProfiling.LastVisibleSpotLights = _culler.Visible;
			FulumaProfiling.LastSpotLightTriangles = triangles;
		}

		private void WarnOnceIfClipBoxLightsSkipped()
		{
			if (_culler.SkippedClipBoxLights == 0 || _warnedSkippedClipBoxLights)
				return;

			Debug.LogWarning(StringUtils.PrependFulumaPrefix(string.Format(SkippedClipBoxLightsMessage,
				_culler.SkippedClipBoxLights, SpotLightRecords.ClipBoxLimit(_constantWindows.WindowRows), _culler.NeededClipBoxes)));
			_warnedSkippedClipBoxLights = true;
		}

		private void WarnOnceIfLightsDropped()
		{
			if (_culler.Dropped == 0 || _warnedDroppedLights)
				return;

			Debug.LogWarning(StringUtils.PrependFulumaPrefix(DroppedLightsMessage));
			_warnedDroppedLights = true;
		}

		/// <summary>
		/// Before a camera draws: uploads the table's finished CPU bakes (GPU bakes are recorded by the path's own hook), and
		/// binds the table (keyword, texture, addressing, slice) while it is on, or the quadrature while it is off (a camera
		/// with the table on and no slice was skipped before this, <see cref="InnerTableMissing"/>); rebinds when the table's
		/// layout or the slice changed.
		/// </summary>
		private void RefreshInnerTableBinding()
		{
			_chordTable?.BeforeCamera();
			_coloredTable?.BeforeCamera();
			var slice = -1;
			if (_innerTableEnabled && _chordTable != null)
			{
				slice = _chordTable.Texture != null ? InnerTableSlice() : -1;
				if (slice >= 0 && _chordTable.SliceOf(_innerTableKey) == slice)
				{
					_boundInnerKey = _innerTableKey;
					_innerKeyBound = true;
				}
			}

			var drawing = slice >= 0;
			if (drawing == _innerTableDrawing && slice == _innerTableSlice &&
			    (drawing == false || _chordTable.LayoutVersion == _innerTableLayout))
				return;

			_innerTableDrawing = drawing;
			_innerTableSlice = slice;
			_innerTableLayout = drawing ? _chordTable.LayoutVersion : -1;
			BindInnerTable(_material, slice);
			BindInnerTable(_lowResolutionMaterial, slice);
			_holderVersion++;
		}

		private void BindInnerTable(Material material, int slice)
		{
			if (material == null)
				return;

			material.SetKeyword(_innerTableKeyword, slice >= 0);
			if (slice < 0)
				return;

			material.SetTexture(ChordTableId, _chordTable.Texture);
			material.SetVector(ChordScaleId, PointLightChordTable.ShaderScale(_chordTable.Rows));
			material.SetFloat(ChordSliceId, slice);
		}

		/// <summary>
		/// Before a camera draws (after <see cref="RefreshInnerTableBinding"/>, which brought the table's texture up to
		/// date): whether profiled lights draw, the classes and the remap (<see cref="UpdateProfileClasses"/>) and, where they
		/// changed, the remap texture and the profile rows; bound on the holders when a texture or the table layout changed.
		/// </summary>
		private void RefreshProfileBindings()
		{
			// Colored profiles take no chord slice: the colored table alone may hold every profiled light's slice.
			var drawing = _holdsProfileTable && _chordTable != null
			                                 && (_chordTable.Texture != null || (_coloredTable != null && _coloredTable.Texture != null));
			var layout = drawing ? _chordTable.LayoutVersion : -1;
			var coloredLayout = drawing && _coloredTable != null ? _coloredTable.LayoutVersion : -1;
			if (drawing)
				UpdateProfileClasses();

			if (drawing == _profilesDrawing && _remapChanged == false && _profileRowsDirty == false && layout == _remapLayout &&
			    coloredLayout == _coloredLayout)
				return;

			var rebind = drawing != _profilesDrawing || layout != _remapLayout || coloredLayout != _coloredLayout;
			_profilesDrawing = drawing;
			_remapLayout = layout;
			_coloredLayout = coloredLayout;
			if (drawing == false)
				return;

			if (_remapChanged || _profileRemap == null)
			{
				rebind |= UploadProfileRemap();
				_remapChanged = false;
			}

			rebind |= UploadProfileData();
			if (rebind == false)
				return;

			BindProfiles(_material);
			BindProfiles(_lowResolutionMaterial);
			_holderVersion++;
		}

		/// <summary>
		/// The remap where the vertex stage reads it: the R16_SFloat texture (<see cref="ProfileRemapLayout"/>), recreated
		/// when the slot range outgrows it; slots past the remap read -1.
		/// </summary>
		/// <returns>Whether the texture was recreated or the remap's length changed (the holders need their bindings).</returns>
		private bool UploadProfileRemap()
		{
			var recreated = ProfileRemapLayout.Ensure(ref _profileRemap, _remap.Length, 1,
				UnityEngine.Experimental.Rendering.GraphicsFormat.R16_SFloat, "Fuluma Spot Light Profile Slices");

			// Row-major, 256 slots per row: texel index = slot.
			var texels = _profileRemap.GetPixelData<half>(0);
			for (var slot = 0; slot < texels.Length; slot++)
				texels[slot] = new half(slot < _remap.Length ? _remap[slot] : -1);

			_profileRemap.Apply(false, false);
			var lengthChanged = _remap.Length != _boundRemapLength;
			_boundRemapLength = _remap.Length;
			return recreated || lengthChanged;
		}

		/// <summary>
		/// The rows the remap names, from their profiles (<see cref="SpotLightProfileFit"/>, fitted under the feature's
		/// falloff): the chord slices' rows, then the colored slices' from <see cref="ColoredRowOffset"/>; the textures are
		/// recreated when the tables have more slices than they have rows. Only rows spot lights use, and only those whose
		/// profile, curves or colors changed since they were written (<see cref="_rowVersions"/>): a color change rewrites
		/// the two color texels alone.
		/// </summary>
		/// <returns>Whether the textures were recreated (the holders need their bindings).</returns>
		private bool UploadProfileData()
		{
			const int samples = SpotLightProfileFit.AngularSamples;
			const int dataTexels = SpotLightProfileFit.RowsPerProfile + ColorTexels;
			_profileRowsDirty = false;
			var rows = ColoredRowOffset + (_coloredTable != null ? math.ceilpow2(math.max(_coloredTable.Capacity, 1)) : 0);
			var recreated = false;
			if (_angularTable == null || _angularTable.height < rows)
			{
				CoreUtils.Destroy(_angularTable);
				CoreUtils.Destroy(_profileData);
				_angularTable = CreateProfileTexture("Fuluma Spot Light Angular Profiles", samples, rows,
					UnityEngine.Experimental.Rendering.GraphicsFormat.R16G16_SFloat, FilterMode.Bilinear);
				_profileData = CreateProfileTexture("Fuluma Spot Light Profile Data", dataTexels, rows,
					UnityEngine.Experimental.Rendering.GraphicsFormat.R32G32B32A32_SFloat, FilterMode.Point);
				_rowVersions.Clear();
				recreated = true;
			}

			var falloff = _innerTableKey.Falloff;
			var linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
			var rowSettings = (int)falloff * 2 + (linear ? 1 : 0);
			if (rowSettings != _rowSettings)
			{
				_rowSettings = rowSettings;
				_rowVersions.Clear();
			}

			_rowVersions.Resize(_angularTable.height, Unity.Collections.NativeArrayOptions.ClearMemory);

			var texels = _angularTable.GetPixelData<half2>(0);
			var data = _profileData.GetPixelData<Vector4>(0);
			System.Span<float> angular = stackalloc float[samples];
			System.Span<float> means = stackalloc float[samples];
			System.Span<Vector4> dataRow = stackalloc Vector4[dataTexels];
			var store = _mirror.Store;
			var dataWritten = false;
			var angularWritten = false;
			for (var slot = 1; slot < _remap.Length; slot++)
			{
				int row = _remap[slot];
				var flag = _profiledFlags[slot];
				if (flag == 0 || row < 0 || row >= rows || store.IsSpotLightProfileUsed(slot) == false)
					continue;

				var entry = store.ProfileOfSlot(slot);
				if (entry == null)
					continue;

				var colored = flag == LightClasses.ProfiledTwoColor;
				var version = new ProfileRow
				{
					Profile = UnityObjectId.Of(entry),
					TableVersion = entry.TableVersion,
					AngularVersion = entry is SpotLightProfile spot ? spot.AngularVersion : -1,
					ColorVersion = entry.ColorVersion,
					Colored = colored,
					Written = true
				};
				var previous = _rowVersions[row];
				if (previous.Equals(version))
					continue;

				_rowVersions[row] = version;
				var colorsOnly = previous.Written && previous.Profile.Equals(version.Profile) &&
				                 previous.TableVersion == version.TableVersion && previous.AngularVersion == version.AngularVersion;
				if (colorsOnly == false)
				{
					SpotLightProfileFit.WriteRows(entry, falloff, dataRow);
					for (var i = 0; i < SpotLightProfileFit.RowsPerProfile; i++)
						data[row * dataTexels + i] = dataRow[i];

					SpotLightProfileFit.SampleAngular(entry as SpotLightProfile, angular);
					SpotLightProfileFit.SampleAngularMean(angular, means);
					for (var i = 0; i < samples; i++)
						texels[row * samples + i] = new half2(new half(angular[i]), new half(means[i]));

					angularWritten = true;
					ProfileRowFits++;
				}
				else
				{
					ProfileRowColorWrites++;
				}

				// The colors (the vertex stage folds them into the radiance): white for monochrome profiles.
				var core = new Vector4(1f, 1f, 1f, 0f);
				var edge = new Vector4(1f, 1f, 1f, 0f);
				if (colored)
				{
					var coreColor = linear ? entry.CoreColor.linear : entry.CoreColor;
					var edgeColor = linear ? entry.EdgeColor.linear : entry.EdgeColor;
					core = new Vector4(coreColor.r, coreColor.g, coreColor.b, 0f);
					edge = new Vector4(edgeColor.r, edgeColor.g, edgeColor.b, 0f);
				}

				data[row * dataTexels + SpotLightProfileFit.RowsPerProfile] = core;
				data[row * dataTexels + SpotLightProfileFit.RowsPerProfile + 1] = edge;
				dataWritten = true;
			}

			if (angularWritten)
				_angularTable.Apply(false, false);

			if (dataWritten)
				_profileData.Apply(false, false);

			return recreated;
		}

		/// <summary>
		/// The profiled lights' bindings on a holder: the table and its addressing, the remap and the profile rows.
		/// </summary>
		private void BindProfiles(Material material)
		{
			if (material == null)
				return;

			material.SetTexture(ChordTableId, _chordTable.Texture);
			material.SetVector(ChordScaleId, PointLightChordTable.ShaderScale(_chordTable.Rows));
			material.SetTexture(ProfileSlicesId, _profileRemap);
			material.SetTexture(ProfileDataId, _profileData);
			material.SetTexture(AngularTableId, _angularTable);
			material.SetVector(ProfileParamsId, new Vector4(_remap.Length, 1f / _angularTable.height, ColoredRowOffset, 0f));

			// Colored variants only.
			if (_coloredTable != null && _coloredTable.Texture != null)
				material.SetTexture(ColoredTableId, _coloredTable.Texture);
		}

		private void ApplyNearPlaneFade(Material material, bool enabled, float distance)
		{
			if (material == null)
				return;

			material.SetFloat(NearFadeScaleId, enabled ? 1f / distance : NoNearFadeScale);
		}

		private void ApplyScattering(Material material, ScatteringPhase phase, Vector4 phaseConstants, DistanceFalloff falloff,
			LampGlare glare)
		{
			if (material == null)
				return;

			// w: the lamp's padding (FulumaMakeSpotSampleConstants), source radius^2 or 0 for a point lamp.
			phaseConstants.w = glare == LampGlare.Point ? 0f : (float)(PointLightChordTable.SourceRadius * PointLightChordTable.SourceRadius);
			material.SetKeyword(_phaseHenyeyGreensteinKeyword, phase == ScatteringPhase.HenyeyGreenstein);
			material.SetVector(PhaseId, phaseConstants);
			material.SetKeyword(_falloffUnityKeyword, falloff == DistanceFalloff.Unity);
		}

		/// <summary>
		/// At every settle, while the table is held and the store has spot lights: how it is baked, the Scattering
		/// settings' slice while the inner cone table is on (role 0), and with profiles on the slice of every profile some
		/// light uses (role = its profile slot).
		/// </summary>
		public void CollectLookupRequests(LookupRequestList requests)
		{
			if (IsCreated && OwnerDraws)
				RefreshProfileHold();

			if (_chordTable == null || IsCreated == false || OwnerDraws == false || _mirror.Store == null ||
			    _mirror.Store.SpotLightCount == 0)
				return;

			// A pending new table gets the slices, and the current one keeps being asked for its own until the switch (drawn
			// meanwhile, maybe for longer if the settings change again before it).
			_nextChordTableSettled = _nextChordTable != null;
			if (_nextChordTable != null)
				RequestSlices(requests, _nextChordTable, _nextColoredTable, false);

			RequestSlices(requests, _chordTable, _coloredTable, true);
		}

		/// <summary>
		/// Releases the culler, the materials and the proxy mesh, and this pass's hold on the store's
		/// GPU mirror (freed when no pass uses it any more).
		/// </summary>
		public void Dispose()
		{
			_culler?.Dispose();
			_culler = null;

			LookupTableRegistry.Unregister(this);
			LookupTableRegistry.Release(_chordTable);
			LookupTableRegistry.Release(_coloredTable);
			_chordTable = null;
			_coloredTable = null;
			ReleaseNextChordTable();

			if (_profiledFlags.IsCreated)
				_profiledFlags.Dispose();

			if (_remap.IsCreated)
				_remap.Dispose();

			if (_boundKeys.IsCreated)
				_boundKeys.Dispose();

			if (_flagProfiles.IsCreated)
				_flagProfiles.Dispose();

			if (_rowVersions.IsCreated)
				_rowVersions.Dispose();

			CoreUtils.Destroy(_profileRemap);
			_profileRemap = null;
			CoreUtils.Destroy(_angularTable);
			_angularTable = null;
			CoreUtils.Destroy(_profileData);
			_profileData = null;

			_clipBoxesEnabled = false;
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

			if (_holdsProxyLods)
			{
				SpotLightProxyLodCache.Release(_lodBands, _lodBandCounts);
				_holdsProxyLods = false;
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

			// [0] of the static sets is the holder destroyed above.
			DestroyMaterialCopies();
			_staticMaterials[0] = null;
			_staticLowResolutionMaterials[0] = null;

			_lightBufferLightsLastFrame.Clear();
		}

		/// <summary>
		/// Which visible lights a light pass draws.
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
		/// The command buffer a light pass draws through: RenderGraph's raster command buffer, or URP's plain one in
		/// Compatibility Mode. The draw loop is generic over it (a struct), so neither path boxes or allocates.
		/// </summary>
		private interface IDrawCommands
		{
			void DrawMeshInstancedProcedural(Mesh mesh, int submesh, Material material, int shaderPass, int count,
				MaterialPropertyBlock properties);
		}

		/// <summary>
		/// What one light pass draws, filled when it is recorded (<see cref="FillPassData"/>).
		/// </summary>
		private class DrawPassData
		{
			public LightGpuMirror Mirror;
			public FulumaSpotLightRenderPass Pass;
			public Camera Camera;
			public DrawSet DrawSet;
			public Mesh Mesh;
			public Vector4[] LodShapes;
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
			/// Whether profiled lights draw (their classes' materials are bound); else they are skipped. Profile flags drawn
			/// per clip class (2: unprofiled and profiled; 3: also two-color).
			/// </summary>
			public bool ProfilesDrawing;
			public int ProfileFlagCount;

			/// <summary>
			/// Constant-buffer path: the windows the draws bind.
			/// </summary>
			public ConstantBufferWindowLayout ConstantWindows;

			/// <summary>
			/// The per-draw block: the proxy shape and the first light; structured buffers: the visible-index buffer;
			/// constant buffers: the record window and the clip box table; the buffer's pass: the low-resolution depth.
			/// </summary>
			public MaterialPropertyBlock Properties;

			/// <summary>
			/// The camera's culler, set when the pass executes (after <see cref="FinishCulling"/>).
			/// </summary>
			public SpotLightCuller Culler;
		}

		/// <summary>
		/// A slice key a profile slot drew with (<see cref="_boundKeys"/>); not valid before its first slice.
		/// </summary>
		private struct BoundKey
		{
			public LookupSliceKey Key;
			public bool Valid;
		}

		/// <summary>
		/// What a profile data row was written from (<see cref="_rowVersions"/>); not written while <see cref="Written"/> is
		/// false.
		/// </summary>
		private struct ProfileRow : System.IEquatable<ProfileRow>
		{
			public UnityObjectId Profile;
			public int TableVersion;
			public int AngularVersion;
			public int ColorVersion;
			public bool Colored;
			public bool Written;

			public readonly bool Equals(ProfileRow other)
				=> Written == other.Written && Profile.Equals(other.Profile) && TableVersion == other.TableVersion &&
				   AngularVersion == other.AngularVersion && ColorVersion == other.ColorVersion && Colored == other.Colored;

			public override readonly bool Equals(object obj) => obj is ProfileRow other && Equals(other);

			public override readonly int GetHashCode() => System.HashCode.Combine(Profile, TableVersion, AngularVersion, ColorVersion);
		}
	}
}

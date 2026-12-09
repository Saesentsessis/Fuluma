using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Buffers;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Rendering.URP;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor.Utils
{
	/// <summary>
	/// A camera rendering through the project's URP asset (whose renderer contains FulumaRenderFeature, drawing
	/// the feature's store: LightStore.Default or its override store) into a small HDR texture.
	/// </summary>
	internal sealed class RenderScene : IDisposable
	{
		/// <summary>
		/// The point light table's column layout every scene starts with (the feature's default); raw tables a test authors
		/// must use it.
		/// </summary>
		public const PointLightLookupAccuracy LookupAccuracy = PointLightLookupAccuracy.SqrtChordColumns;

		public static SpotLightData DefaultTestLight()
		{
			var data = SpotLightData.Default;
			data.Range = 8f;
			data.InnerAngleDegrees = 40f;
			data.OuterAngleDegrees = 60f;
			return data;
		}

		/// <summary>
		/// A white point light of range 4 and intensity 1.
		/// </summary>
		public static PointLightData DefaultTestPointLight()
		{
			var data = PointLightData.Default;
			data.Color = new Color32(255, 255, 255, 255);
			data.Intensity = 1f;
			data.Range = 4f;
			return data;
		}

		private static RenderTexture CreateTarget(int size)
		{
			var target = new RenderTexture(size, size, GraphicsFormat.R16G16B16A16_SFloat, GraphicsFormat.D32_SFloat_S8_UInt)
			{
				hideFlags = HideFlags.HideAndDontSave
			};

			target.Create();
			return target;
		}

		private static FulumaRenderFeature FindFeature(UniversalRenderPipelineAsset asset, out UniversalRendererData universalData)
		{
			universalData = null;

			// rendererDataList is internal API surface; read the default renderer's features through serialization.
			var serialized = new SerializedObject(asset);
			var list = serialized.FindProperty("m_RendererDataList");
			if (list == null || list.arraySize == 0)
				return null;

			var rendererData = list.GetArrayElementAtIndex(0).objectReferenceValue as ScriptableRendererData;
			universalData = rendererData as UniversalRendererData;
			return rendererData == null ? null : rendererData.rendererFeatures.OfType<FulumaRenderFeature>().FirstOrDefault(f => f.isActive);
		}

		private readonly int _size;

		private readonly List<Object> _objects = new();
		private readonly List<(Vector3 position, Quaternion rotation, SpotLightData data, int profile)> _lightPlacements = new();
		private readonly List<LightHandle> _lights = new();

		/// <summary>
		/// Per light in <see cref="_lights"/>, its profile index into <see cref="_spotProfiles"/> or
		/// <see cref="_pointProfiles"/> (1 for the first; 0: none).
		/// </summary>
		private readonly List<int> _lightProfiles = new();
		private readonly List<ClipBoxReference[]> _lightBoxes = new();
		private readonly List<(Vector3 position, PointLightData data, ClipBoxReference[] boxes, bool dynamic, int profile)> _pointLightPlacements = new();
		private readonly List<GameObject> _lightObjects = new();
		private readonly List<ClipBoxHandle> _boxes = new();
		private readonly Camera _camera;
		private readonly RenderTexture _target;
		private readonly UniversalRenderPipelineAsset _asset;
		private readonly int _previousMsaa;

		/// <summary>
		/// The descriptor every scene starts with: the built-in LODs, all Accurate.
		/// </summary>
		private readonly SpotLightProxyArrayDescriptor _accurateLods;

		private readonly List<FulumaRenderFeature> _secondFeatures = new();
		private bool _pointDescriptorReplaced;
		private PointLightProxyArrayDescriptor _previousPointDescriptor;
		private bool _pointLodsReplaced;
		private bool _pointLookupReplaced;
		private int _previousPointLookupRows;

		/// <summary>
		/// The profiles the scene's lights name by index (<see cref="UseSpotLightProfiles"/>, <see cref="UsePointLightProfiles"/>).
		/// </summary>
		private LightProfile[] _spotProfiles = System.Array.Empty<LightProfile>();
		private LightProfile[] _pointProfiles = System.Array.Empty<LightProfile>();
		private bool _profileFeaturesReplaced;
		private FidelityFeatures _previousProfileFeatures;
		private LookupTableBaking _previousPointLookupBaking;
		private bool _pointLookupAccuracyReplaced;
		private PointLightLookupAccuracy _previousPointLookupAccuracy;
		private bool _profileSlotsReplaced;
		private float _previousReleaseDelay;
		private LookupTableStrategy _previousStrategy;
		private bool _previousPointLods;

		/// <summary>
		/// Whether the lights go into the dynamic pool (each following a GameObject's transform) instead of the static one.
		/// </summary>
		private bool _dynamicLights;

		private bool _previousUseClipBoxes;
		private int _previousClipBoxPieceLimit;
		private bool _descriptorReplaced;
		private bool _scaleReplaced;
		private float _previousScale;
		private bool _nearFadeReplaced;
		private bool _previousNearFade;
		private float _previousNearFadeDistance;
		private bool _wideConesReplaced;
		private bool _previousWideCones;
		private bool _spotLookupTableReplaced;
		private bool _previousSpotLookupTable;
		private bool _pointLookupTableReplaced;
		private bool _previousPointLookupTable;
		private bool _lightsReplaced;
		private LightBufferLights _previousLights;
		private float _previousLargeScreenSize;
		private bool _upsampleReplaced;
		private float _previousIntensity;
		private ScatteringPhase _previousPhase;
		private float _previousAnisotropy;
		private DistanceFalloff _previousFalloff;
		private LampGlare _previousGlare;
		private LightBufferUpsample _previousUpsample;
		private SpotLightProxyArrayDescriptor _previousDescriptor;
		private LightBufferTiming _previousTiming;
		private bool _previousUseSceneDepth;
		private GpuBufferType _previousGpuBufferType;
		private bool _previousSmallConstantWindow;
		private UniversalRendererData _rendererData;
		private bool _depthSettingsReplaced;
		private bool _previousDepthTexture;
		private CopyDepthMode _previousCopyDepthMode;
		private DepthPrimingMode _previousDepthPrimingMode;
#if UNITY_6000_2_OR_NEWER
		private bool _prepassLayersReplaced;
		private LayerMask _previousPrepassLayers;
#endif

		public RenderScene(int msaaSamples = 1, int size = 64)
		{
			_size = size;

			// Every render scene draws fake lights: without a capable graphics device the test can't run.
			GpuRequirement.IgnoreUnlessFakeLightsDraw();

			_asset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
			if (_asset == null)
				Assert.Ignore("The project's render pipeline isn't URP.");

			Feature = FindFeature(_asset, out _rendererData);
			if (Feature == null)
				Assert.Ignore("The active URP renderer has no FulumaRenderFeature.");

			_previousMsaa = _asset.msaaSampleCount;
			_asset.msaaSampleCount = msaaSamples;

			_target = CreateTarget(_size);
			_camera = CreateCamera(_target);

			// The lookup tables are shared and keep unused slices for their delay: drop earlier tests' slices at this scene's
			// first render, so slice counts and capacities are this scene's own.
			LookupTableRegistry.ReleaseUnused();

			// Tests start from full resolution and unit intensity whatever the project's renderer asset says (restored on
			// Dispose).
			if (Feature.LightBufferScale != LightBufferScaling.Full)
				UseLightBufferScale(LightBufferScaling.Full);

			if (Feature.LightBufferLights != LightBufferLights.All)
				UseLightBufferLights(LightBufferLights.All);

			// The brute-force references have no near-plane fade.
			UseNearPlaneFade(false, Feature.NearPlaneFadeDistance);

			// The default cone intersection, whatever the renderer asset says (tests opt in to the wide-cone variant).
			UseWideConePrecision(false);

			// The spot lights' default inner cone (the shared lookup table), whatever the renderer asset says (tests opt out to
			// check the quadrature).
			UseSpotLightLookupTable(true);

			// Unprofiled point lights through the lookup table (the feature's default), whatever the renderer asset says (tests
			// opt in to the closed form).
			UsePointLightClosedForm(false);

			// Profiles and their colors drawn for both light types (the feature's defaults), whatever the renderer asset says
			// (tests opt out to check the degraded looks).
			UseProfileFeatures(true, true, true, true);

			// The spot lights' Accurate path at every LOD (the built-in LODs' meshes and screen sizes), whatever descriptor the
			// renderer asset has (Fast LODs would leave the brute-force tests); tests opt in to theirs.
			_accurateLods = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			_accurateLods.hideFlags = HideFlags.DontSave;
			_accurateLods.SetLods(new[]
			{
				new SpotLightProxyDescriptor(0.25f, LightQuality.Accurate, 16, 12, 9, 7, 4),
				new SpotLightProxyDescriptor(0.08f, LightQuality.Accurate, 12, 9, 7, 4),
				new SpotLightProxyDescriptor(0f, LightQuality.Accurate, 10, 7, 4)
			});
			UseProxyDescriptor(_accurateLods);

			// The default point light table columns, whatever the renderer asset says (tests opt in to the other layouts).
			UsePointLightLookupAccuracy(LookupAccuracy);

			_previousIntensity = Feature.LightIntensity;
			Feature.LightIntensity = 1f;

			// Today's light model unless a test picks another (the brute-force references default to it).
			_previousPhase = Feature.ScatteringPhase;
			_previousAnisotropy = Feature.ScatteringAnisotropy;
			_previousFalloff = Feature.DistanceFalloff;
			_previousGlare = Feature.LampGlare;
			UseScattering(ScatteringPhase.Isotropic, _previousAnisotropy, DistanceFalloff.RangeScaled, LampGlare.None);

			// After the opaques: what the references were made with, whatever the renderer's prepass settings.
			_previousUseClipBoxes = Feature.UseClipBoxes;
			_previousClipBoxPieceLimit = Feature.ClipBoxPieceLimit;
			Feature.UseClipBoxes = true;
			Feature.ClipBoxPieceLimit = FulumaSpotLightRenderPass.MinClipBoxPieces;

			_previousTiming = Feature.LightBufferTiming;
			Feature.LightBufferTiming = LightBufferTiming.AfterOpaques;

			_previousUseSceneDepth = Feature.UseSceneDepth;
			Feature.UseSceneDepth = true;

			// FULUMA_GPU_BUFFER_TYPE (Auto, PreferStructured, Constant, ConstantSmall: 16 KB windows) runs every render test
			// through one GPU buffer type; unset, the renderer asset's setting.
			_previousGpuBufferType = Feature.GpuBufferType;
			_previousSmallConstantWindow = Feature.ForceSmallConstantWindow;
			UseGpuBufferType(ForcedGpuBufferType(out var smallWindow), smallWindow);
		}

		public FulumaRenderFeature Feature { get; }

		/// <summary>
		/// Whether the project's URP renderer uses a deferred path (Deferred or Deferred+).
		/// </summary>
		public bool RendersDeferred => _rendererData != null
#if UNITY_6000_1_OR_NEWER
		                               && _rendererData.renderingMode is RenderingMode.Deferred or RenderingMode.DeferredPlus;
#else
		                               // Deferred+ exists from Unity 6.1.
		                               && _rendererData.renderingMode == RenderingMode.Deferred;
#endif

		/// <summary>
		/// The GPU buffer type until <see cref="Dispose"/> (recreates the feature's pass when it changes); with
		/// <paramref name="smallConstantWindow"/>, constant buffers bind 16 KB windows even where 64 KB fit.
		/// </summary>
		public void UseGpuBufferType(GpuBufferType type, bool smallConstantWindow = false)
		{
			Feature.GpuBufferType = type;
			Feature.ForceSmallConstantWindow = smallConstantWindow;
		}

		/// <summary>
		/// Whether the lights read the scene's depth, until <see cref="Dispose"/> (recreates the feature's pass).
		/// </summary>
		public void UseSceneDepth(bool enabled) => Feature.UseSceneDepth = enabled;

		/// <summary>
		/// Shades a downsampled light buffer at this point of the frame until <see cref="Dispose"/>.
		/// </summary>
		public void UseLightBufferTiming(LightBufferTiming timing) => Feature.LightBufferTiming = timing;

		/// <summary>
		/// Sets the URP asset's depth texture and the renderer's depth texture mode and depth priming until
		/// <see cref="Dispose"/> (what decides whether URP renders a depth prepass).
		/// </summary>
		public void UseDepthPrepassSettings(bool depthTexture, CopyDepthMode copyDepthMode, DepthPrimingMode depthPrimingMode)
		{
			if (_rendererData == null)
				Assert.Ignore("The renderer isn't a UniversalRendererData.");

			if (_depthSettingsReplaced == false)
			{
				_previousDepthTexture = _asset.supportsCameraDepthTexture;
				_previousCopyDepthMode = _rendererData.copyDepthMode;
				_previousDepthPrimingMode = _rendererData.depthPrimingMode;
				_depthSettingsReplaced = true;
			}

			_asset.supportsCameraDepthTexture = depthTexture;
			_rendererData.copyDepthMode = copyDepthMode;
			_rendererData.depthPrimingMode = depthPrimingMode;
		}

#if UNITY_6000_2_OR_NEWER
		/// <summary>
		/// The layers the renderer's depth prepass draws, until <see cref="Dispose"/> (Unity 6.2 and newer: before, the
		/// prepass draws the opaque layers).
		/// </summary>
		public void UsePrepassLayerMask(LayerMask layers)
		{
			if (_rendererData == null)
				Assert.Ignore("The renderer isn't a UniversalRendererData.");

			if (_prepassLayersReplaced == false)
			{
				_previousPrepassLayers = _rendererData.prepassLayerMask;
				_prepassLayersReplaced = true;
			}

			_rendererData.prepassLayerMask = layers;
		}
#endif

		/// <summary>
		/// Lights only exist in the store during <see cref="RenderLightContribution"/>.
		/// </summary>
		public void AddLight(Vector3 position, Quaternion rotation) => AddLight(position, rotation, DefaultTestLight());

		public void AddLight(Vector3 position, Quaternion rotation, SpotLightData data)
			=> AddLight(position, rotation, data, 0);

		/// <summary>
		/// A spot light with the scene's spot light profile <paramref name="profile"/> (<see cref="UseSpotLightProfiles"/>: 1
		/// for the first; 0 or an empty entry: none), set through <see cref="LightStore.SetProfile"/>, and optional clip
		/// boxes.
		/// </summary>
		public void AddLight(Vector3 position, Quaternion rotation, SpotLightData data, int profile, params ClipBoxReference[] boxes)
		{
			_lightPlacements.Add((position, rotation, data, profile));
			_lightBoxes.Add(boxes.Length > 0 ? boxes : null);
		}

		/// <summary>
		/// A point light; like spot lights, it only exists in the store during <see cref="RenderLightContribution"/>.
		/// </summary>
		public void AddPointLight(Vector3 position) => AddPointLight(position, DefaultTestPointLight());

		public void AddPointLight(Vector3 position, PointLightData data) => _pointLightPlacements.Add((position, data, null, false, 0));

		/// <summary>
		/// A point light with the scene's point light profile <paramref name="profile"/> (<see cref="UsePointLightProfiles"/>:
		/// 1 for the first; 0 or an empty entry: none), set through <see cref="LightStore.SetProfile"/>, and optional clip
		/// boxes.
		/// </summary>
		public void AddPointLight(Vector3 position, PointLightData data, int profile, params ClipBoxReference[] boxes)
			=> _pointLightPlacements.Add((position, data, boxes.Length > 0 ? boxes : null, false, profile));

		/// <summary>
		/// A point light in the dynamic pool (following its own GameObject) whatever <see cref="UseDynamicLights"/> says, so
		/// one render can mix both pools.
		/// </summary>
		public void AddDynamicPointLight(Vector3 position, PointLightData data, int profile = 0)
			=> _pointLightPlacements.Add((position, data, null, true, profile));

		/// <summary>
		/// A point light limited by clip boxes (added with <see cref="AddClipBox"/>).
		/// </summary>
		public void AddPointLight(Vector3 position, PointLightData data, params ClipBoxReference[] boxes)
			=> _pointLightPlacements.Add((position, data, boxes, false, 0));

		/// <summary>
		/// The feature's point light proxy LODs until <see cref="Dispose"/> (null: the built-in set).
		/// </summary>
		public void UsePointLightDescriptor(PointLightProxyArrayDescriptor descriptor)
		{
			if (_pointDescriptorReplaced == false)
			{
				_previousPointDescriptor = Feature.PointLightDescriptor;
				_pointDescriptorReplaced = true;
			}

			Feature.PointLightDescriptor = descriptor;
		}

		/// <summary>
		/// The feature's point light chord lookup table size and baking until <see cref="Dispose"/>.
		/// </summary>
		/// <summary>
		/// The point light lookup table's column layout for this scene (restored on Dispose).
		/// </summary>
		public void UsePointLightLookupAccuracy(PointLightLookupAccuracy accuracy)
		{
			if (_pointLookupAccuracyReplaced == false)
			{
				_previousPointLookupAccuracy = Feature.LookupTableAccuracy;
				_pointLookupAccuracyReplaced = true;
			}

			if (Feature.LookupTableAccuracy != accuracy)
				Feature.LookupTableAccuracy = accuracy;
		}

		public void UsePointLightLookupTable(int rows = PointLightChordTable.Rows, LookupTableBaking baking = LookupTableBaking.PreferGpuCompute)
		{
			if (_pointLookupReplaced == false)
			{
				_previousPointLookupRows = Feature.LookupTableRows;
				_previousPointLookupBaking = Feature.LookupTableBaking;
				_pointLookupReplaced = true;
			}

			Feature.LookupTableRows = rows;
			Feature.LookupTableBaking = baking;
		}

		/// <summary>
		/// The profiles the scene's point lights name by index (<see cref="AddPointLight(Vector3, PointLightData, int, ClipBoxReference[])"/>: 1
		/// for the first entry). Lights already in the store (a call from <see cref="OnNextCamera"/>) get their new entry at
		/// once.
		/// </summary>
		public void UsePointLightProfiles(params LightProfile[] profiles)
		{
			_pointProfiles = profiles ?? System.Array.Empty<LightProfile>();
			ApplyLiveProfiles(FakeLightType.Point);
		}

		/// <summary>
		/// The profiles the scene's spot lights name by index (<see cref="AddLight(Vector3, Quaternion, SpotLightData, int, ClipBoxReference[])"/>:
		/// 1 for the first entry). Lights already in the store get their new entry at once.
		/// </summary>
		public void UseSpotLightProfiles(params LightProfile[] profiles)
		{
			_spotProfiles = profiles ?? System.Array.Empty<LightProfile>();
			ApplyLiveProfiles(FakeLightType.Spot);
		}

		/// <summary>
		/// The feature's Spot / Point Light Profiles and Profile Colors fidelity features until <see cref="Dispose"/> (all on
		/// unless set).
		/// </summary>
		public void UseProfileFeatures(bool spotProfiles, bool spotColors, bool pointProfiles, bool pointColors)
		{
			if (_profileFeaturesReplaced == false)
			{
				_previousProfileFeatures = Feature.FidelityFeatures;
				_profileFeaturesReplaced = true;
			}

			Feature.UseSpotLightProfiles = spotProfiles;
			Feature.UseSpotLightProfileColors = spotColors;
			Feature.UsePointLightProfiles = pointProfiles;
			Feature.UsePointLightProfileColors = pointColors;
		}

		/// <summary>
		/// The scene profile of index <paramref name="index"/> for a light of <paramref name="type"/> (null for 0 or past the
		/// list).
		/// </summary>
		private LightProfile ProfileAt(FakeLightType type, int index)
		{
			var profiles = type == FakeLightType.Point ? _pointProfiles : _spotProfiles;
			return index > 0 && index <= profiles.Length ? profiles[index - 1] : null;
		}

		/// <summary>
		/// Sets every live light of <paramref name="type"/> to its profile entry again.
		/// </summary>
		private void ApplyLiveProfiles(FakeLightType type)
		{
			for (var i = 0; i < _lights.Count; i++)
			{
				if (_lights[i].Type == type)
					Feature.Store.SetProfile(_lights[i], ProfileAt(type, _lightProfiles[i]));
			}
		}

		/// <summary>
		/// The feature's light profile release delay and lookup table strategy until <see cref="Dispose"/>.
		/// </summary>
		public void UseLightProfileSlots(float releaseDelay, LookupTableStrategy strategy)
		{
			if (_profileSlotsReplaced == false)
			{
				_previousReleaseDelay = Feature.LookupTableReleaseDelay;
				_previousStrategy = Feature.LookupTableStrategy;
				_profileSlotsReplaced = true;
			}

			Feature.LookupTableReleaseDelay = releaseDelay;
			Feature.LookupTableStrategy = strategy;
		}

		/// <summary>
		/// The feature's Point Light LODs fidelity setting until <see cref="Dispose"/>.
		/// </summary>
		public void UsePointLightLods(bool enabled)
		{
			if (_pointLodsReplaced == false)
			{
				_previousPointLods = Feature.UsePointLightLods;
				_pointLodsReplaced = true;
			}

			Feature.UsePointLightLods = enabled;
		}

		/// <summary>
		/// A light limited by clip boxes (added with <see cref="AddClipBox"/>).
		/// </summary>
		public void AddLight(Vector3 position, Quaternion rotation, SpotLightData data, params ClipBoxReference[] boxes)
		{
			_lightPlacements.Add((position, rotation, data, 0));
			_lightBoxes.Add(boxes);
		}

		/// <summary>
		/// A static clip box in the renderer's store until <see cref="Dispose"/>.
		/// </summary>
		public ClipBoxHandle AddClipBox(Matrix4x4 placement, ClipBoxData box)
		{
			var handle = Feature.Store.AddClipBox(placement, box);
			_boxes.Add(handle);
			return handle;
		}

		/// <summary>
		/// A box that follows a new GameObject's transform (re-packed every frame), placed by <paramref name="placement"/>.
		/// </summary>
		public ClipBoxHandle AddDynamicClipBox(Matrix4x4 placement, ClipBoxData box)
		{
			var go = new GameObject("Fuluma Test Clip Box") { hideFlags = HideFlags.HideAndDontSave };
			_objects.Add(go);
			go.transform.SetPositionAndRotation(placement.GetPosition(), placement.rotation);
			go.transform.localScale = placement.lossyScale;

			var handle = Feature.Store.AddClipBox(go.transform, box);
			_boxes.Add(handle);
			return handle;
		}

		/// <summary>
		/// Clip box settings until <see cref="Dispose"/>.
		/// </summary>
		public void UseClipBoxes(bool enabled, int pieceLimit = FulumaSpotLightRenderPass.MinClipBoxPieces)
		{
			Feature.UseClipBoxes = enabled;
			Feature.ClipBoxPieceLimit = pieceLimit;
		}

		/// <summary>
		/// World-space view ray through the center of pixel (x, y), bottom-left origin like the readback.
		/// </summary>
		/// <remarks>Starts at the camera, like the shader's ray. ViewportPointToRay starts on the near plane.</remarks>
		public Ray PixelRay(int x, int y)
		{
			var nearPlaneRay = _camera.ViewportPointToRay(new Vector3((x + 0.5f) / _size, (y + 0.5f) / _size, 0f));

			// Orthographic: parallel rays starting on the camera plane, like the shader's.
			return _camera.orthographic
				? new Ray(nearPlaneRay.origin - nearPlaneRay.direction * _camera.nearClipPlane, nearPlaneRay.direction)
				: new Ray(_camera.transform.position, nearPlaneRay.direction);
		}

		public void SetCamera(Vector3 position, Vector3 target, float fieldOfView = 60f)
		{
			_camera.transform.SetPositionAndRotation(position, Quaternion.LookRotation(target - position));
			_camera.fieldOfView = fieldOfView;
			_camera.orthographic = false;
		}

		public void SetOrthographicCamera(Vector3 position, Vector3 target, float orthographicSize)
		{
			_camera.transform.SetPositionAndRotation(position, Quaternion.LookRotation(target - position));
			_camera.orthographic = true;
			_camera.orthographicSize = orthographicSize;
		}

		/// <summary>
		/// Near-plane fade settings until <see cref="Dispose"/> (off for every test unless set).
		/// </summary>
		public void UseNearPlaneFade(bool enabled, float distance)
		{
			if (_nearFadeReplaced == false)
			{
				_previousNearFade = Feature.UseNearPlaneFade;
				_previousNearFadeDistance = Feature.NearPlaneFadeDistance;
			}

			_nearFadeReplaced = true;
			Feature.UseNearPlaneFade = enabled;
			Feature.NearPlaneFadeDistance = distance;
		}

		/// <summary>
		/// The light model's variants until <see cref="Dispose"/> (isotropic, range-scaled, no glare for every test unless
		/// set).
		/// </summary>
		public void UseScattering(ScatteringPhase phase, float anisotropy, DistanceFalloff falloff, LampGlare glare)
		{
			Feature.ScatteringPhase = phase;
			Feature.ScatteringAnisotropy = anisotropy;
			Feature.DistanceFalloff = falloff;
			Feature.LampGlare = glare;
		}

		/// <summary>
		/// The cancellation-free (wide-cone) intersection variant until <see cref="Dispose"/> (off for every test unless set).
		/// </summary>
		public void UseWideConePrecision(bool enabled)
		{
			if (_wideConesReplaced == false)
				_previousWideCones = Feature.UseWideConePrecision;

			_wideConesReplaced = true;
			Feature.UseWideConePrecision = enabled;
		}

		/// <summary>
		/// The spot lights' inner cone from the shared lookup table (on) or their quadrature (off) until <see cref="Dispose"/>
		/// (on unless set, the feature's default).
		/// </summary>
		public void UseSpotLightLookupTable(bool enabled)
		{
			if (_spotLookupTableReplaced == false)
				_previousSpotLookupTable = Feature.UseSpotLightLookupTable;

			_spotLookupTableReplaced = true;
			Feature.UseSpotLightLookupTable = enabled;
		}

		/// <summary>
		/// Unprofiled point lights in closed form (the feature's Point Light Lookup Table off) or through the lookup table
		/// until <see cref="Dispose"/> (the table unless set, the feature's default).
		/// </summary>
		public void UsePointLightClosedForm(bool closedForm)
		{
			if (_pointLookupTableReplaced == false)
				_previousPointLookupTable = Feature.UsePointLightLookupTable;

			_pointLookupTableReplaced = true;
			Feature.UsePointLightLookupTable = closedForm == false;
		}

		/// <summary>
		/// Shades these lights in a downsampled light buffer until <see cref="Dispose"/> (applied to the feature's passes).
		/// </summary>
		public void UseLightBufferLights(LightBufferLights lights, float largeScreenSize = LightBufferScaling.DefaultLargeLightScreenSize)
		{
			if (_lightsReplaced == false)
			{
				_previousLights = Feature.LightBufferLights;
				_previousLargeScreenSize = Feature.LargeLightScreenSize;
			}

			_lightsReplaced = true;
			Feature.LightBufferLights = lights;
			Feature.LargeLightScreenSize = largeScreenSize;
		}

		/// <summary>
		/// Upscales a downsampled light buffer this way until <see cref="Dispose"/> (applied to the feature's passes).
		/// </summary>
		public void UseLightBufferUpsample(LightBufferUpsample upsample)
		{
			if (_upsampleReplaced == false)
				_previousUpsample = Feature.LightBufferUpsample;

			_upsampleReplaced = true;
			Feature.LightBufferUpsample = upsample;
		}

		/// <summary>
		/// Shades the lights at this fraction of the resolution until <see cref="Dispose"/> (recreates the feature's pass
		/// when crossing full resolution).
		/// </summary>
		public void UseLightBufferScale(float scale)
		{
			if (_scaleReplaced == false)
				_previousScale = Feature.LightBufferScale;

			_scaleReplaced = true;
			Feature.LightBufferScale = scale;
		}

		/// <param name="layer">The cube's layer (0: Default).</param>
		public void AddOccluder(Vector3 position, Vector3 scale, int layer = 0)
		{
			var cube = Track(GameObject.CreatePrimitive(PrimitiveType.Cube));
			cube.transform.position = position;
			cube.transform.localScale = scale;
			cube.layer = layer;
		}

		/// <summary>
		/// Draws with <paramref name="descriptor"/>'s proxy LODs until <see cref="Dispose"/> (recreates the feature's pass).
		/// </summary>
		public void UseProxyDescriptor(SpotLightProxyArrayDescriptor descriptor)
		{
			var previous = SetFeatureDescriptor(descriptor);
			if (_descriptorReplaced == false)
				_previousDescriptor = previous;

			_descriptorReplaced = true;
		}

		/// <summary>
		/// Renders with and without the lights; the difference is the fake lights' contribution alone.
		/// </summary>
		/// <param name="afterLitRender">Runs right after the render with the lights (the pass's culling state is that
		/// render's then).</param>
		public LightContribution RenderLightContribution(Action afterLitRender = null)
			=> RenderContribution(AddLightsToStore, RemoveLightsFromStore, afterLitRender);

		/// <summary>
		/// Renders after <paramref name="addLights"/> and again after <paramref name="removeLights"/>: the difference is what
		/// those lights add (say, lights of another store, <see cref="AddSecondFeature"/>).
		/// </summary>
		public LightContribution RenderContribution(Action addLights, Action removeLights, Action afterLitRender = null)
		{
			addLights();
			var withLights = Render();
			afterLitRender?.Invoke();
			removeLights();
			var withoutLights = Render();

			var difference = new Color[withLights.Length];
			for (var i = 0; i < difference.Length; i++)
				difference[i] = withLights[i] - withoutLights[i];

			return new LightContribution(difference, _size);
		}

		/// <summary>
		/// Milliseconds per frame for <paramref name="frames"/> back-to-back renders with the current lights, including
		/// the wait for the GPU (a 1-pixel readback at the end). Lights are added for the measurement and removed after.
		/// </summary>
		public double TimeFrames(int frames, bool withLights)
		{
			if (withLights)
				AddLightsToStore();

			try
			{
				// Each render is a frame for the lights, as in Render: without it removals made after a frame's upload never
				// flush (Time.frameCount stays put in a test), and every run draws the previous runs' lights too.
				LightGpuMirror.ForgetFrameGuardsForTests();
				_camera.Render(); // warm-up: uploads, pipeline state, shader variants
				SyncGpu();

				var stopwatch = Stopwatch.StartNew();
				for (var i = 0; i < frames; i++)
				{
					LightGpuMirror.ForgetFrameGuardsForTests();
					_camera.Render();
				}
				SyncGpu();
				stopwatch.Stop();

				return stopwatch.Elapsed.TotalMilliseconds / frames;
			}
			finally
			{
				RemoveLightsFromStore();
			}
		}

		/// <summary>
		/// One frame with whatever the store holds now (the scene's own lights are not added), waiting for the GPU with a
		/// 1-pixel readback: what a change costs the next frame (benchmarks).
		/// </summary>
		public void RenderFrameAndWait()
		{
			LightGpuMirror.ForgetFrameGuardsForTests();
			_camera.Render();
			SyncGpu();
		}

		/// <summary>
		/// Adds the scene's lights, renders <paramref name="frames"/> frames in a row with them (each a frame for the lights),
		/// calling <paramref name="beforeFrame"/> before each (the frame index and the lights' handles, spot lights first, in
		/// the order added) and <paramref name="afterFrame"/> after it, then removes them: each frame's contribution, against
		/// one render without the lights.
		/// </summary>
		public LightContribution[] RenderFrames(int frames, Action<int, IReadOnlyList<LightHandle>> beforeFrame = null,
			Action<int> afterFrame = null)
		{
			var lit = new Color[frames][];
			AddLightsToStore();
			try
			{
				for (var frame = 0; frame < frames; frame++)
				{
					beforeFrame?.Invoke(frame, _lights);
					lit[frame] = Render();
					afterFrame?.Invoke(frame);
				}
			}
			finally
			{
				RemoveLightsFromStore();
			}

			var unlit = Render();
			var contributions = new LightContribution[frames];
			for (var frame = 0; frame < frames; frame++)
			{
				var difference = new Color[unlit.Length];
				for (var i = 0; i < difference.Length; i++)
					difference[i] = lit[frame][i] - unlit[i];

				contributions[frame] = new LightContribution(difference, _size);
			}

			return contributions;
		}

		/// <summary>
		/// Runs <paramref name="action"/> once, when the next camera starts rendering: after the frame's lookup table settle
		/// and before the light passes cull or prepare (a change made between two cameras of a frame).
		/// </summary>
		public void OnNextCamera(Action action)
		{
			void Run(ScriptableRenderContext context, Camera camera)
			{
				RenderPipelineManager.beginCameraRendering -= Run;
				action();
			}

			RenderPipelineManager.beginCameraRendering += Run;
		}

		/// <summary>
		/// A second <see cref="FulumaRenderFeature"/> on the renderer, drawing <paramref name="store"/> with this scene's
		/// feature's light model, intensity and near fade, until <see cref="Dispose"/> (rebuilds the renderer: re-read
		/// <see cref="Feature"/>'s passes after rendering).
		/// </summary>
		public FulumaRenderFeature AddSecondFeature(LightStore store)
		{
			Assert.IsNotNull(_rendererData, "The renderer isn't a UniversalRendererData.");
			var feature = ScriptableObject.CreateInstance<FulumaRenderFeature>();
			feature.name = "Fuluma Second Test Feature";
			feature.hideFlags = HideFlags.DontSave;
			feature.OverrideStore = store;
			feature.LightIntensity = Feature.LightIntensity;
			feature.ScatteringPhase = Feature.ScatteringPhase;
			feature.ScatteringAnisotropy = Feature.ScatteringAnisotropy;
			feature.DistanceFalloff = Feature.DistanceFalloff;
			feature.LampGlare = Feature.LampGlare;
			feature.UseNearPlaneFade = Feature.UseNearPlaneFade;
			feature.UseSpotLightLookupTable = Feature.UseSpotLightLookupTable;
			feature.UsePointLightLookupTable = Feature.UsePointLightLookupTable;
			feature.UseSpotLightProfiles = Feature.UseSpotLightProfiles;
			feature.UseSpotLightProfileColors = Feature.UseSpotLightProfileColors;
			feature.UsePointLightProfiles = Feature.UsePointLightProfiles;
			feature.UsePointLightProfileColors = Feature.UsePointLightProfileColors;

			_rendererData.rendererFeatures.Add(feature);
			_rendererData.SetDirty();
			_secondFeatures.Add(feature);
			return feature;
		}

		/// <summary>
		/// Puts the scene's lights into the dynamic pool (each following its own GameObject) instead of the static one.
		/// </summary>
		public void UseDynamicLights(bool dynamic) => _dynamicLights = dynamic;

		/// <summary>
		/// The GPU buffer type <c>FULUMA_GPU_BUFFER_TYPE</c> asks for, else the feature's own.
		/// </summary>
		private GpuBufferType ForcedGpuBufferType(out bool smallWindow)
		{
			var forced = System.Environment.GetEnvironmentVariable("FULUMA_GPU_BUFFER_TYPE");
			smallWindow = forced == "ConstantSmall";
			if (smallWindow)
				return GpuBufferType.Constant;

			return System.Enum.TryParse(forced, out GpuBufferType type) ? type : Feature.GpuBufferType;
		}

		/// <returns>The descriptor it replaced.</returns>
		private SpotLightProxyArrayDescriptor SetFeatureDescriptor(SpotLightProxyArrayDescriptor descriptor)
		{
			var previous = Feature.SpotLightDescriptor;
			Feature.SpotLightDescriptor = descriptor;
			return previous;
		}

		private Camera CreateCamera(RenderTexture target)
		{
			var cameraObject = Track(new GameObject("Fuluma Test Camera"));

			var camera = cameraObject.AddComponent<Camera>();
			camera.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
			camera.fieldOfView = 60f;
			camera.nearClipPlane = 0.1f;
			camera.farClipPlane = 100f;
			camera.clearFlags = CameraClearFlags.SolidColor;
			camera.backgroundColor = Color.black;
			camera.allowHDR = true;
			camera.targetTexture = target;

			var cameraData = cameraObject.AddComponent<UniversalAdditionalCameraData>();
			cameraData.renderPostProcessing = false;
			cameraData.antialiasing = AntialiasingMode.None;

			return camera;
		}

		private void AddLightsToStore()
		{
			for (var i = 0; i < _lightPlacements.Count; i++)
			{
				var (position, rotation, data, profile) = _lightPlacements[i];
				LightHandle handle;
				if (_dynamicLights)
				{
					var go = new GameObject("Fuluma Test Light") { hideFlags = HideFlags.HideAndDontSave };
					go.transform.SetPositionAndRotation(position, rotation);
					_lightObjects.Add(go);
					handle = Feature.Store.AddSpotLight(go.transform, data);
				}
				else
				{
					handle = Feature.Store.AddSpotLight(new Placement { Position = position, Rotation = rotation }, data);
				}
				_lights.Add(handle);
				_lightProfiles.Add(profile);
				if (profile != 0)
					Assert.IsTrue(Feature.Store.SetProfile(handle, ProfileAt(FakeLightType.Spot, profile)), "Profile of a test light.");

				if (_lightBoxes[i] != null)
					Assert.IsTrue(Feature.Store.SetClipBoxes(handle, _lightBoxes[i]), "Clip boxes of a test light.");
			}

			foreach (var (position, data, boxes, dynamic, profile) in _pointLightPlacements)
			{
				LightHandle handle;
				if (_dynamicLights || dynamic)
				{
					var go = new GameObject("Fuluma Test Point Light") { hideFlags = HideFlags.HideAndDontSave };
					go.transform.position = position;
					_lightObjects.Add(go);
					handle = Feature.Store.AddPointLight(go.transform, data);
				}
				else
				{
					handle = Feature.Store.AddPointLight(position, data);
				}

				_lights.Add(handle);
				_lightProfiles.Add(profile);
				if (profile != 0)
					Assert.IsTrue(Feature.Store.SetProfile(handle, ProfileAt(FakeLightType.Point, profile)), "Profile of a test point light.");

				if (boxes != null)
					Assert.IsTrue(Feature.Store.SetClipBoxes(handle, boxes), "Clip boxes of a test point light.");
			}
		}

		private void RemoveLightsFromStore()
		{
			foreach (var handle in _lights)
				Feature.Store.Remove(handle);

			_lights.Clear();
			_lightProfiles.Clear();

			foreach (var go in _lightObjects)
				Object.DestroyImmediate(go);

			_lightObjects.Clear();
		}

		/// <summary>
		/// Waits for the GPU with a 1-pixel readback.
		/// </summary>
		private void SyncGpu() => ReadPixels(1);

		private Color[] Render()
		{
			// Each render here is a frame as far as the lights are concerned (the test runner stays in one Time.frameCount).
			LightGpuMirror.ForgetFrameGuardsForTests();
			_camera.Render();
			return ReadPixels(_size);
		}

		/// <summary>
		/// The bottom-left <paramref name="size"/> × <paramref name="size"/> pixels of the target.
		/// </summary>
		private Color[] ReadPixels(int size)
		{
			var previous = RenderTexture.active;
			RenderTexture.active = _target;

			var readback = new Texture2D(size, size, TextureFormat.RGBAHalf, false, linear: true);
			readback.ReadPixels(new Rect(0, 0, size, size), 0, 0);
			readback.Apply();

			RenderTexture.active = previous;

			var pixels = readback.GetPixels();
			Object.DestroyImmediate(readback);
			return pixels;
		}

		private T Track<T>(T obj) where T : Object
		{
			_objects.Add(obj);
			return obj;
		}

		public void Dispose()
		{
			RemoveLightsFromStore();

			foreach (var feature in _secondFeatures)
			{
				_rendererData.rendererFeatures.Remove(feature);
				_rendererData.SetDirty();
				Object.DestroyImmediate(feature);
			}

			_secondFeatures.Clear();

			for (var i = _objects.Count - 1; i >= 0; i--)
				if (_objects[i] != null)
					Object.DestroyImmediate(_objects[i]);

			if (_target != null)
			{
				_target.Release();
				Object.DestroyImmediate(_target);
			}

			_asset.msaaSampleCount = _previousMsaa;
			Feature.ForceSmallConstantWindow = _previousSmallConstantWindow;
			Feature.GpuBufferType = _previousGpuBufferType;

			if (_descriptorReplaced)
				SetFeatureDescriptor(_previousDescriptor);

			if (_accurateLods != null)
				Object.DestroyImmediate(_accurateLods);

			if (_pointDescriptorReplaced)
				Feature.PointLightDescriptor = _previousPointDescriptor;

			if (_pointLodsReplaced)
				Feature.UsePointLightLods = _previousPointLods;

			if (_profileFeaturesReplaced)
			{
				Feature.UseSpotLightProfiles = (_previousProfileFeatures & FidelityFeatures.SpotLightProfiles) != 0;
				Feature.UseSpotLightProfileColors = (_previousProfileFeatures & FidelityFeatures.SpotLightProfileColors) != 0;
				Feature.UsePointLightProfiles = (_previousProfileFeatures & FidelityFeatures.PointLightProfiles) != 0;
				Feature.UsePointLightProfileColors = (_previousProfileFeatures & FidelityFeatures.PointLightProfileColors) != 0;
			}

			if (_profileSlotsReplaced)
			{
				Feature.LookupTableReleaseDelay = _previousReleaseDelay;
				Feature.LookupTableStrategy = _previousStrategy;
			}

			if (_pointLookupReplaced)
			{
				Feature.LookupTableRows = _previousPointLookupRows;
				Feature.LookupTableBaking = _previousPointLookupBaking;
			}

			if (_pointLookupAccuracyReplaced && Feature.LookupTableAccuracy != _previousPointLookupAccuracy)
				Feature.LookupTableAccuracy = _previousPointLookupAccuracy;

			if (_scaleReplaced)
				Feature.LightBufferScale = _previousScale;

			if (_upsampleReplaced)
				Feature.LightBufferUpsample = _previousUpsample;

			if (_nearFadeReplaced)
			{
				Feature.UseNearPlaneFade = _previousNearFade;
				Feature.NearPlaneFadeDistance = _previousNearFadeDistance;
			}

			if (_wideConesReplaced)
				Feature.UseWideConePrecision = _previousWideCones;

			if (_spotLookupTableReplaced)
				Feature.UseSpotLightLookupTable = _previousSpotLookupTable;

			if (_pointLookupTableReplaced)
				Feature.UsePointLightLookupTable = _previousPointLookupTable;

			if (_lightsReplaced)
			{
				Feature.LightBufferLights = _previousLights;
				Feature.LargeLightScreenSize = _previousLargeScreenSize;
			}

			Feature.LightIntensity = _previousIntensity;
			UseScattering(_previousPhase, _previousAnisotropy, _previousFalloff, _previousGlare);
			Feature.LightBufferTiming = _previousTiming;
			Feature.UseClipBoxes = _previousUseClipBoxes;
			Feature.ClipBoxPieceLimit = _previousClipBoxPieceLimit;
			Feature.ForceGeneralClipVariant = false;
			Feature.ProfiledFastAsAccurate = false;

			foreach (var box in _boxes)
				Feature.Store.Remove(box);

			_boxes.Clear();
			Feature.UseSceneDepth = _previousUseSceneDepth;

			if (_depthSettingsReplaced)
			{
				_asset.supportsCameraDepthTexture = _previousDepthTexture;
				_rendererData.copyDepthMode = _previousCopyDepthMode;
				_rendererData.depthPrimingMode = _previousDepthPrimingMode;
			}

#if UNITY_6000_2_OR_NEWER
			if (_prepassLayersReplaced)
				_rendererData.prepassLayerMask = _previousPrepassLayers;
#endif
		}
	}
}

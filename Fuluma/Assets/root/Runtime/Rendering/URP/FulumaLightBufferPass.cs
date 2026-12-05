using System;
using System.Collections.Generic;
using Saesentsessis.Fuluma.Utils;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// The downsampled light buffer of every light type (<see cref="ILightBufferClient"/>): per camera, a low-resolution
	/// depth made from the scene depth, the light passes' draws into the cleared buffer, and the composite onto the camera
	/// color. Enqueued after the light passes, at their event: they draw their full-resolution lights first, so the
	/// camera's targets see one break (downsample, low-resolution draws, composite) as with a single light pass.
	/// </summary>
	/// <remarks>
	/// With <see cref="LightBufferLights.All"/> every light goes through the buffer; with
	/// <see cref="LightBufferLights.LargeOnly"/> the large and camera-inside ones (culling splits them off), the others
	/// drawing at full resolution. With <see cref="URP.LightBufferTiming"/> before the opaques, <see cref="BeforeOpaquesPass"/>
	/// draws the buffer from URP's depth prepass and this pass only composites it.
	/// <para>
	/// This file holds what doesn't depend on how URP runs the pass; <c>FulumaLightBufferPass.RenderGraph.cs</c> records it
	/// into URP's render graph (Unity 6), <c>FulumaLightBufferPass.Compatibility.cs</c> runs it through <c>Execute</c>
	/// (Unity 2022.3, and Compatibility Mode on 6.0-6.3).
	/// </para>
	/// </remarks>
	internal sealed partial class FulumaLightBufferPass : ScriptableRenderPass, IDisposable
	{
		private const string MissingLightBufferShaderMessage =
			"The downsampled light buffer needs the shader '" + DownsampledLightBuffer.ShaderName + "'; drawing at full resolution.";

		private const string MissingDepthTextureMessage =
			"The downsampled light buffer needs URP's depth texture here (MSAA); enable 'Depth Texture' in the URP asset.";

		/// <summary>
		/// A light buffer pass at <paramref name="scale"/>, or null at full resolution or (logged) without its shader: the
		/// lights then draw straight onto the camera.
		/// </summary>
		/// <param name="shader"><c>Hidden/Fuluma/LightBuffer</c> (found by name when null).</param>
		/// <param name="scale">Resolution the lights are shaded at, as a fraction of the camera's width and height (see
		/// <see cref="LightBufferScaling"/>); 1 means no buffer.</param>
		/// <param name="upsample">How the buffer is upscaled; always bilinear without scene depth.</param>
		/// <param name="lights">Which lights the buffer shades.</param>
		/// <param name="largeLightScreenSize">With <see cref="LightBufferLights.LargeOnly"/>: the screen size
		/// (bounding-sphere diameter over screen height) from which a light is drawn into the buffer.</param>
		/// <param name="useSceneDepth">Whether the lights read the scene's depth: without it the buffer has no depth and is
		/// composited bilinearly, and <see cref="Timing"/> has no effect.</param>
		public static FulumaLightBufferPass TryCreate(Shader shader, float scale, LightBufferUpsample upsample,
			LightBufferLights lights, float largeLightScreenSize, bool useSceneDepth)
		{
			if (LightBufferScaling.IsDownsampled(scale) == false)
				return null;

			if (shader == null)
				shader = Shader.Find(DownsampledLightBuffer.ShaderName);

			if (shader == null)
			{
				Debug.LogError(StringUtils.PrependFulumaPrefix(MissingLightBufferShaderMessage));
				return null;
			}

			// Depth-aware upscaling compares depths, which needs the scene depth.
			return new FulumaLightBufferPass(new DownsampledLightBuffer(shader, scale,
				useSceneDepth ? upsample : LightBufferUpsample.Bilinear), upsample, lights, largeLightScreenSize, useSceneDepth);
		}

		/// <summary>
		/// <see cref="FulumaSpotLightRenderPass.CompatibilityModeActive"/> when this pass was created.
		/// </summary>
		private readonly bool _compatibilityPath;

		private LightBufferLights _lights;
		private float _largeLightScreenSize;
		private bool _useSceneDepth;

		/// <summary>
		/// The upsample asked for; without scene depth the buffer upscales bilinearly (see <see cref="Upsample"/>).
		/// </summary>
		private LightBufferUpsample _upsample;

		/// <summary>
		/// The light passes drawing into the buffer, in the order they draw.
		/// </summary>
		private readonly List<ILightBufferClient> _clients = new();

		private DownsampledLightBuffer _buffer;

		/// <summary>
		/// <see cref="Timing"/>'s early pass (null with <see cref="URP.LightBufferTiming.AfterOpaques"/> or without scene
		/// depth).
		/// </summary>
		private FulumaLightBufferEarlyPass _earlyPass;
		private LightBufferTiming _timing = LightBufferTiming.AfterOpaques;

		/// <summary>
		/// Whether <see cref="ConfigureDepthSource(int, bool)"/> asked URP for <c>_CameraDepthTexture</c> for the current
		/// camera.
		/// </summary>
		private bool _depthTextureRequested;

		/// <summary>
		/// Compatibility path: set when a camera's depth attachment turned out unsampleable although
		/// <see cref="ConfigureDepthSource(int, bool)"/> expected an intermediate one; from then on every camera asks for
		/// URP's depth texture.
		/// </summary>
		private bool _alwaysRequestDepthTexture;

		private bool _warnedMissingDepth;

		private FulumaLightBufferPass(DownsampledLightBuffer buffer, LightBufferUpsample upsample, LightBufferLights lights,
			float largeLightScreenSize, bool useSceneDepth)
		{
			_compatibilityPath = FulumaSpotLightRenderPass.CompatibilityModeActive;
			_buffer = buffer;
			_upsample = upsample;
			_lights = lights;
			LargeLightScreenSize = largeLightScreenSize;
			_useSceneDepth = useSceneDepth;
			ConfigureDepthSource(1, intermediateDepth: false);
		}

		/// <summary>
		/// Resolution the lights are shaded at, as a fraction of the camera's width and height (below 1). Set takes effect
		/// from the next camera; values of 1 and above are ignored (whether there is a buffer at all is fixed: it changes the
		/// light passes' depth sources).
		/// </summary>
		public float Scale
		{
			get => _buffer?.Scale ?? LightBufferScaling.Full;
			internal set
			{
				if (_buffer != null && LightBufferScaling.IsDownsampled(value))
					_buffer.Scale = value;
			}
		}

		/// <summary>
		/// How the buffer is upscaled. Set takes effect from the next camera; without scene depth the buffer stays
		/// bilinear (depth-aware upscaling compares depths).
		/// </summary>
		public LightBufferUpsample Upsample
		{
			get => _buffer?.Upsample ?? LightBufferUpsample.Bilinear;
			internal set
			{
				_upsample = value;
				if (_buffer != null)
					_buffer.Upsample = _useSceneDepth ? value : LightBufferUpsample.Bilinear;
			}
		}

		/// <summary>
		/// Which lights the buffer shades. Set takes effect from the next frame: the light passes switch their
		/// full-resolution depth source (<see cref="ILightBufferClient.OnLightBufferLightsChanged"/>).
		/// </summary>
		public LightBufferLights Lights
		{
			get => _lights;
			internal set
			{
				if (value == _lights)
					return;

				_lights = value;
				foreach (var client in _clients)
					client.OnLightBufferLightsChanged();
			}
		}

		/// <summary>
		/// With <see cref="LightBufferLights.LargeOnly"/>: the screen size from which a light is drawn into the buffer. A
		/// culling threshold: set takes effect from the next culling.
		/// </summary>
		public float LargeLightScreenSize
		{
			get => _largeLightScreenSize;
			internal set => _largeLightScreenSize = math.max(LightBufferScaling.MinLargeLightScreenSize, value);
		}

		/// <summary>
		/// Whether the lights read the scene's depth (see <see cref="FulumaSpotLightRenderPass.UsesSceneDepth"/>). Set
		/// takes effect from the next frame: the upsample (bilinear without depth), the early pass (none without depth) and
		/// the depth targets follow; the light passes take the same value through their own
		/// <see cref="FulumaSpotLightRenderPass.SetSceneDepth"/>.
		/// </summary>
		public bool UsesSceneDepth
		{
			get => _useSceneDepth;
			internal set
			{
				if (value == _useSceneDepth)
					return;

				_useSceneDepth = value;
				_warnedMissingDepth = false;
				Upsample = _upsample;
				Timing = _timing;
			}
		}

		/// <summary>
		/// Whether only the large and camera-inside lights go through the buffer, the rest drawing at full resolution.
		/// </summary>
		public bool SplitsLargeLights => _lights == LightBufferLights.LargeOnly;

		/// <summary>
		/// When the buffer is shaded relative to URP's opaques (see <see cref="URP.LightBufferTiming"/> and
		/// <see cref="BeforeOpaquesPass"/>). Before them, only the composite runs after the opaques, so URP's opaque and
		/// transparent passes stay one native render pass on tile-based GPUs. Enqueue <see cref="BeforeOpaquesPass"/> along
		/// with this pass. No effect without scene depth.
		/// </summary>
		public LightBufferTiming Timing
		{
			get => _timing;
			set
			{
				_timing = value;

				if (value == LightBufferTiming.AfterOpaques || _useSceneDepth == false)
				{
					_earlyPass = null;
					return;
				}

				_earlyPass ??= new FulumaLightBufferEarlyPass(this);
				_earlyPass.RequestDepthPrepass(value == LightBufferTiming.BeforeOpaques);
			}
		}

		/// <summary>
		/// The pass that draws the buffer before the opaques, or null (<see cref="URP.LightBufferTiming.AfterOpaques"/>, or no
		/// scene depth).
		/// </summary>
		public ScriptableRenderPass BeforeOpaquesPass => _earlyPass;

		/// <summary>
		/// The renderer data this pass draws for (set by the feature). <see cref="URP.LightBufferTiming.Auto"/> reads its
		/// settings to tell whether URP renders a depth prepass; without it, Auto draws after the opaques.
		/// </summary>
		internal UniversalRendererData RendererData { get; set; }

		/// <summary>
		/// The downsampled buffer itself (tests).
		/// </summary>
		internal DownsampledLightBuffer LightBuffer => _buffer;

		/// <summary>
		/// Whether the last recorded camera got the buffer's passes (for tests).
		/// </summary>
		internal bool LastRecordedLowResolutionPasses { get; private set; }

		/// <summary>
		/// Whether the last recorded camera's buffer was drawn before the opaques (<see cref="Timing"/>; for tests).
		/// </summary>
		internal bool LastRecordedLightBufferBeforeOpaques { get; private set; }

		/// <summary>
		/// Adds a light pass drawing into the buffer, after those added before it.
		/// </summary>
		public void AddClient(ILightBufferClient client)
		{
			if (client != null && _clients.Contains(client) == false)
				_clients.Add(client);
		}

		/// <summary>
		/// Per camera, before URP sets up its passes (the feature's <c>AddRenderPasses</c>): the buffer reads the camera's
		/// depth attachment as a texture where it can, which needs an intermediate target (the backbuffer's depth can't be
		/// read; the composite also blends into an intermediate color target). URP's depth texture only where
		/// <see cref="NeedsCameraDepthTexture"/>.
		/// </summary>
		internal void ConfigureDepthSource(ref CameraData cameraData)
		{
#if !UNITY_6000_3_OR_NEWER || (URP_COMPATIBILITY_MODE && !UNITY_6000_4_OR_NEWER)
			var intermediateDepth = _compatibilityPath && RendersIntoIntermediateDepth(ref cameraData);
#else
			const bool intermediateDepth = false;
#endif
			ConfigureDepthSource(cameraData.cameraTargetDescriptor.msaaSamples, intermediateDepth);
		}

		/// <param name="msaaSamples">The camera target's MSAA sample count.</param>
		/// <param name="intermediateDepth">See <see cref="NeedsCameraDepthTexture"/>.</param>
		internal void ConfigureDepthSource(int msaaSamples, bool intermediateDepth)
		{
			_depthTextureRequested = NeedsCameraDepthTexture(msaaSamples, intermediateDepth);
			ConfigureInput(_depthTextureRequested ? ScriptableRenderPassInput.Depth : ScriptableRenderPassInput.None);
#if UNITY_6000_0_OR_NEWER
			requiresIntermediateTexture = true;
#endif
		}

		/// <summary>
		/// Whether the buffer needs URP's <c>_CameraDepthTexture</c>: with MSAA (its passes read single samples), and on the
		/// Compatibility path unless the camera's depth attachment is an intermediate texture it can sample.
		/// </summary>
		/// <param name="intermediateDepth">Compatibility path: URP certainly renders this camera into an intermediate depth
		/// texture, which the buffer can then sample.</param>
		private bool NeedsCameraDepthTexture(int msaaSamples, bool intermediateDepth)
		{
			if (_useSceneDepth == false)
				return false;

			if (_compatibilityPath)
				return msaaSamples > 1 || intermediateDepth == false || _alwaysRequestDepthTexture;

			return msaaSamples > 1;
		}

		/// <summary>
		/// False, warned once, when the buffer needs URP's <c>_CameraDepthTexture</c> and URP has none.
		/// </summary>
		private bool HasNeededDepthTexture(int msaaSamples, bool cameraDepthTextureExists)
		{
			if (NeedsCameraDepthTexture(msaaSamples, intermediateDepth: false) == false || cameraDepthTextureExists)
				return true;

			if (_warnedMissingDepth == false)
			{
				Debug.LogWarning(StringUtils.PrependFulumaPrefix(MissingDepthTextureMessage));
				_warnedMissingDepth = true;
			}

			return false;
		}

		/// <summary>
		/// What this pass and the light passes ask URP for: whether some pass reads the depth texture decides how URP
		/// makes it (see <see cref="UrpDepthPrepass"/>).
		/// </summary>
		private ScriptableRenderPassInput RequestedInputs()
		{
			var inputs = input;
			foreach (var client in _clients)
			{
				if (client is ScriptableRenderPass pass)
					inputs |= pass.input;
			}

			return inputs;
		}

		/// <summary>
		/// The buffer's downsample and composite shader, from the next camera (see
		/// <see cref="DownsampledLightBuffer.SetShader"/>).
		/// </summary>
		internal void SetShader(Shader shader) => _buffer?.SetShader(shader);

		/// <summary>
		/// Releases the buffer's material and targets.
		/// </summary>
		public void Dispose()
		{
			_buffer?.Dispose();
			_buffer = null;
			_earlyPass = null;
			_clients.Clear();
		}
	}
}

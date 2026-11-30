#if !UNITY_6000_3_OR_NEWER || (URP_COMPATIBILITY_MODE && !UNITY_6000_4_OR_NEWER)
#define FULUMA_COMPATIBILITY_PATH
#endif

#if FULUMA_COMPATIBILITY_PATH
using Saesentsessis.Fuluma.Profiling;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

// URP 17 (Unity 6.0-6.3) marks the Compatibility Mode members obsolete; URP 14 (2022.3) has no other path.
#pragma warning disable 618, 672

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// The pass's Compatibility path: URP 14 (Unity 2022.3), and URP 17 with Compatibility Mode on (Unity 6.0-6.2, and 6.3
	/// with Unity's <c>URP_COMPATIBILITY_MODE</c> define). URP calls <see cref="Execute"/> instead of recording a render
	/// graph; full-resolution draws read scene depth from URP's <c>_CameraDepthTexture</c>.
	/// </summary>
	internal partial class FulumaPointLightRenderPass
	{
		/// <summary>
		/// Pass data of this path's draws (not pooled: each draw executes before the next is filled).
		/// </summary>
		private DrawPassData _compatibilityDrawData;

		/// <summary>
		/// Draws this camera's full-resolution lights: all of them without a light buffer, the small outside ones next to a
		/// Large Only buffer, none when every light goes through the buffer. Waits for the camera's culling first and
		/// records nothing without visible lights.
		/// </summary>
		public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
		{
			ref var cameraData = ref renderingData.cameraData;
			var camera = cameraData.camera;

			if (TryPrepareCamera(ref cameraData) == false || FinishCulling(camera) == null)
				return;

			if (_lightBufferPass != null && SplitsLargeLights == false)
				return;

			var cmd = CommandBufferPool.Get();
			var data = _compatibilityDrawData ??= new DrawPassData();
			FillPassData(data, lowResolution: false, camera, _lightBufferPass != null ? DrawSet.Small : DrawSet.All);

			using (new ProfilingScope(cmd, FulumaProfiling.PointDrawSampler))
				ExecuteDraws(new CommandBufferDrawCommands(cmd), data, null);

			context.ExecuteCommandBuffer(cmd);
			CommandBufferPool.Release(cmd);
		}

		public bool HasLightBufferLights(ref CameraData cameraData)
		{
			if (TryPrepareCamera(ref cameraData) == false)
				return false;

			var culler = FinishCulling(cameraData.camera);
			return culler != null && (SplitsLargeLights == false || culler.LowResolutionLights > 0);
		}

		/// <summary>
		/// The lights the light buffer takes (with Large Only the large and camera-inside ones, else all) into its bound
		/// targets.
		/// </summary>
		public void DrawLowResolution(CommandBuffer cmd, ref CameraData cameraData, Texture lowResDepth)
		{
			if (TryPrepareCamera(ref cameraData) == false)
				return;

			var data = _compatibilityDrawData ??= new DrawPassData();
			FillPassData(data, lowResolution: true, cameraData.camera, SplitsLargeLights ? DrawSet.Large : DrawSet.All);

			var sampler = SplitsLargeLights ? FulumaProfiling.PointDrawLowResolutionSampler : FulumaProfiling.PointDrawSampler;
			using (new ProfilingScope(cmd, sampler))
				ExecuteDraws(new CommandBufferDrawCommands(cmd), data, lowResDepth);
		}

		/// <summary>
		/// Once per camera, by whichever pass executes first (this one, or the light buffer's early pass): consumes the
		/// culling started for it (or starts it), sets the depth keywords and binds the mirror's buffers.
		/// </summary>
		/// <returns>False when nothing is drawn for this camera.</returns>
		private bool TryPrepareCamera(ref CameraData cameraData)
		{
			var context = CompatibilityContext;
			if (context != null && context.IsCurrent(_preparedContext, _preparedGeneration))
				return _preparedResult;

			_preparedContext = context;
			_preparedGeneration = context?.Generation ?? 0;
			_preparedResult = TryBeginPreparingCamera(out var culledCamera);
			if (_preparedResult)
			{
				var msaaSamples = math.max(1, cameraData.cameraTargetDescriptor.msaaSamples);
				FinishPreparingCamera(msaaSamples, cameraData.camera, culledCamera, cameraData.GetViewMatrix(),
					cameraData.GetProjectionMatrix(), cameraData.worldSpaceCameraPos);
			}

			return _preparedResult;
		}

		private readonly struct CommandBufferDrawCommands : IDrawCommands
		{
			private readonly CommandBuffer _cmd;

			public CommandBufferDrawCommands(CommandBuffer cmd) => _cmd = cmd;

			public void DrawMeshInstancedProcedural(Mesh mesh, int submesh, Material material, int shaderPass, int count,
				MaterialPropertyBlock properties)
				=> _cmd.DrawMeshInstancedProcedural(mesh, submesh, material, shaderPass, count, properties);
		}
	}
}
#endif

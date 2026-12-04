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
	/// graph; the draws go into a command buffer executed at once. URP executes each camera before the next, so material
	/// state set while a camera executes holds for its draws.
	/// </summary>
	/// <remarks>
	/// Full-resolution draws read scene depth from URP's <c>_CameraDepthTexture</c> (no depth input attachment on this
	/// path). The light buffer's draws (<see cref="ILightBufferClient"/>) read its own low-resolution depth.
	/// </remarks>
	internal partial class FulumaSpotLightRenderPass
	{
		/// <summary>
		/// Pass data of this path's draws (not pooled: each draw executes before the next is filled).
		/// </summary>
		private DrawPassData _compatibilityDrawData;

		/// <summary>
		/// Before any pass of the camera executes (URP runs every enqueued pass's camera setup first): the shared chord
		/// table's pending GPU bakes, so they precede the light buffer's early draws as well as this pass's (once per camera:
		/// the point pass's setup may have recorded them).
		/// </summary>
		public override void OnCameraSetup(CommandBuffer cmd, ref RenderingData renderingData)
		{
			if (IsCreated == false)
				return;

			// For the table this camera draws.
			SwitchToSettledChordTable();
			_chordTable?.BakeOnGpu(cmd);
			_gradientTable?.BakeOnGpu(cmd);
		}

		/// <summary>
		/// Draws this camera's full-resolution lights: all of them without a light buffer, the small outside ones next to a
		/// Large Only buffer, none when every light goes through the buffer.
		/// </summary>
		/// <remarks>
		/// Unlike a render graph recording, <c>Execute</c> fills the command buffer right before it runs, so it waits for
		/// this camera's culling first and records nothing without visible lights.
		/// </remarks>
		public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
		{
			ref var cameraData = ref renderingData.cameraData;
			var camera = cameraData.camera;

			if (TryPrepareCamera(ref cameraData) == false || FinishCulling(camera) == null)
				return;

			if (_lightBufferPass != null && SplitsLargeLights == false)
				return;

			var cmd = CommandBufferPool.Get();
			DrawFullResolution(cmd, camera, _lightBufferPass != null ? DrawSet.Small : DrawSet.All);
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

			var sampler = SplitsLargeLights ? FulumaProfiling.DrawLowResolutionSampler : FulumaProfiling.DrawSampler;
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

		/// <summary>
		/// The lights of <paramref name="drawSet"/> onto the camera's targets, which URP binds for a pass that configures
		/// none: its color, and its depth for the outside pass's depth test.
		/// </summary>
		private void DrawFullResolution(CommandBuffer cmd, Camera camera, DrawSet drawSet)
		{
			var data = _compatibilityDrawData ??= new DrawPassData();
			FillPassData(data, lowResolution: false, camera, drawSet);

			using (new ProfilingScope(cmd, FulumaProfiling.DrawSampler))
				ExecuteDraws(new CommandBufferDrawCommands(cmd), data, null);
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

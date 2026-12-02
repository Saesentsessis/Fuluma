#if !UNITY_6000_3_OR_NEWER || (URP_COMPATIBILITY_MODE && !UNITY_6000_4_OR_NEWER)
#define FULUMA_COMPATIBILITY_PATH
#endif

#if FULUMA_COMPATIBILITY_PATH
using Saesentsessis.Fuluma.Profiling;
using Saesentsessis.Fuluma.Rendering.Lookup;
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
		/// The raster bake's temporary segments target.
		/// </summary>
		private static readonly int LookupSegmentsId = Shader.PropertyToID("_FulumaPointChordSegments");

		/// <summary>
		/// Pass data of this path's draws (not pooled: each draw executes before the next is filled).
		/// </summary>
		private DrawPassData _compatibilityDrawData;

		/// <summary>
		/// Before any pass of the camera executes (URP runs every enqueued pass's camera setup first, then this command
		/// buffer): the chord table's GPU bake when it needs one, so it precedes the light buffer's early draws as well as
		/// this pass's. Render targets set here don't disturb any pass: each binds its own when it executes.
		/// </summary>
		public override void OnCameraSetup(CommandBuffer cmd, ref RenderingData renderingData)
		{
			if (IsCreated == false)
				return;

			// This frame's settings and profile versions first: preparing the camera (which also refreshes) comes after this
			// bake.
			RefreshLookupTable();
			BakeOnGpu(cmd, _chordTable);
			BakeOnGpu(cmd, _gradientTable);
		}

		/// <summary>
		/// Records the GPU bakes one table holder still needs (the chord table, or the gradient table) into the camera's
		/// setup command buffer.
		/// </summary>
		private void BakeOnGpu(CommandBuffer cmd, PointLightChordTableHolder holder)
		{
			if (holder == null || holder.Table == null || holder.Baking == LookupTableBaking.CPU)
				return;

			// Recreates a render texture that lost its content (and asks for its bake).
			holder.BeforeCamera();
			if (holder.GpuBakePending == false)
				return;

			var table = (RenderTexture)holder.Table;
			var compute = holder.Baking == LookupTableBaking.PreferGPUCompute;
			var segmentsAllocated = false;

			using (new ProfilingScope(cmd, FulumaProfiling.PointLookupTableSampler))
			{
				for (var slice = 0; slice < holder.SliceCount; slice++)
				{
					if (holder.IsGpuBakePending(slice) == false)
						continue;

					var description = holder.Slice(slice);
					var curve = description.Source == LightProfileSource.Curve;
					if (description.Source == LightProfileSource.RawTable)
					{
						PointLightChordTableGpuBaker.Resample(cmd, holder.RasterMaterial, holder.Properties, table, slice,
							description.RawTexture);
					}
					else if (compute)
					{
						PointLightChordTableGpuBaker.BakeCompute(cmd, holder.Compute, table, slice, description.Model,
							holder.Curves, curve);
					}
					else
					{
						if (segmentsAllocated == false)
						{
							cmd.GetTemporaryRT(LookupSegmentsId, table.width, table.height, 0, FilterMode.Point,
								PointLightChordTableGpuBaker.SegmentsFormat);
							segmentsAllocated = true;
						}

						PointLightChordTableGpuBaker.BakeTriangle(cmd, holder.RasterMaterial, holder.Properties, LookupSegmentsId,
							table, slice, description.Model, holder.Curves, curve);
					}

					// URP executes this command buffer right after the camera's setups, before its passes.
					holder.MarkGpuBaked(slice);
				}
			}

			if (segmentsAllocated)
				cmd.ReleaseTemporaryRT(LookupSegmentsId);
		}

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

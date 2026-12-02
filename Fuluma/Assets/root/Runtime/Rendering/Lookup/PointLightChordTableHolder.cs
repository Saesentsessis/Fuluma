using System;
using Saesentsessis.Fuluma.Profiling;
using Saesentsessis.Rendering.Capabilities;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// Owns the chord table of one point light pass and keeps it baked for the requested size and light model, by the
	/// requested <see cref="LookupTableBaking"/> or the first fallback the device allows (<see cref="Baking"/>). Nothing is
	/// baked when a setting changes; the bake is deferred:
	/// <list type="bullet">
	/// <item>CPU: the jobs are scheduled at once and run on the worker threads; the first camera that draws completes them
	/// and uploads (<see cref="BeforeCamera"/>), so the main thread waits only for what's left.</item>
	/// <item>GPU: <see cref="GpuBakePending"/> asks the pass to record the bake into the frame before its draws (render
	/// graph compute or raster passes, or the Compatibility path's camera setup), then <see cref="MarkGpuBaked"/>.</item>
	/// </list>
	/// A render texture can lose its content (device loss, the Editor releasing it): <see cref="BeforeCamera"/> recreates it
	/// and bakes again, as HDRP does for its pre-integrated lookup textures.
	/// </summary>
	internal sealed class PointLightChordTableHolder : IDisposable
	{
		private readonly ComputeShader _compute;
		private readonly bool _kernelSupported;
		private readonly Material _rasterMaterial;
		private readonly MaterialPropertyBlock _properties = new();

		/// <summary>
		/// <see cref="Texture2D"/> for the CPU bake, <see cref="RenderTexture"/> for the GPU ones.
		/// </summary>
		private Texture _table;
		private RTHandle _handle;
		private int _rows;
		private LookupTableBaking _baking;
		private PointLightChordModel _model;
		private bool _gpuBakePending;

		/// <summary>
		/// The CPU bake in flight: its jobs and the values they write, uploaded by <see cref="BeforeCamera"/>.
		/// </summary>
		private JobHandle _cpuBake;
		private NativeArray<half> _cpuValues;

		/// <param name="compute">The compute bake (<see cref="PointLightChordTableGpuBaker.ComputeShaderName"/>); null: no
		/// compute path.</param>
		/// <param name="rasterShader">The full-screen triangle bake (<see cref="PointLightChordTableGpuBaker.ShaderName"/>);
		/// null: no raster path.</param>
		public PointLightChordTableHolder(ComputeShader compute, Shader rasterShader)
		{
			_compute = compute;
			_kernelSupported = PointLightChordTableGpuBaker.KernelSupported(compute);
			if (rasterShader != null && rasterShader.isSupported)
				_rasterMaterial = new Material(rasterShader) { hideFlags = HideFlags.HideAndDontSave };
		}

		/// <summary>
		/// The table the light shader samples, or null before the first <see cref="Update"/>. Its content may still be on
		/// the way (see the class remarks).
		/// </summary>
		public Texture Table => _table;

		/// <summary>
		/// <see cref="Table"/> as a render graph can import it (GPU bakes only, else null).
		/// </summary>
		public RTHandle Handle => _table is RenderTexture texture ? _handle ??= RTHandles.Alloc(texture) : null;

		/// <summary>
		/// What bakes the table (never a type the device can't do): <see cref="LookupTableBaking.PreferGPUCompute"/> means
		/// the compute shader.
		/// </summary>
		public LookupTableBaking Baking => _baking;

		/// <summary>
		/// The table's rows (columns are twice that).
		/// </summary>
		public int Rows => _rows;

		/// <summary>
		/// The light model the table is (or is being) baked for.
		/// </summary>
		public PointLightChordModel Model => _model;

		/// <summary>
		/// Whether a GPU bake must be recorded before the next draws that read <see cref="Table"/>.
		/// </summary>
		public bool GpuBakePending => _gpuBakePending;

		public ComputeShader Compute => _compute;

		public Material RasterMaterial => _rasterMaterial;

		/// <summary>
		/// The property block of the raster bake's draws.
		/// </summary>
		public MaterialPropertyBlock Properties => _properties;

		/// <summary>
		/// The baking type that runs for <paramref name="requested"/> on a device with <paramref name="capabilities"/>
		/// (<see cref="GpuCapabilities.Current"/> for this one), for a table of <paramref name="rows"/> rows: compute needs
		/// compute shaders, its kernel on this API and R16F random writes (as URP's own compute passes check), raster needs
		/// renderable R16F and R32F.
		/// </summary>
		public LookupTableBaking Resolve(LookupTableBaking requested, int rows, in GpuCapabilities capabilities)
		{
			if (requested == LookupTableBaking.CPU || capabilities.DeviceType == GraphicsDeviceType.Null)
				return LookupTableBaking.CPU;

			if (requested == LookupTableBaking.PreferGPUCompute && capabilities.SupportsComputeShaders && _kernelSupported
			    && PointLightChordTable.ColumnsFor(rows) <= PointLightChordTableGpuBaker.MaxComputeColumns
			    && SystemInfo.IsFormatSupported(GraphicsFormat.R16_SFloat, GraphicsFormatUsage.LoadStore))
				return LookupTableBaking.PreferGPUCompute;

			if (_rasterMaterial != null && SystemInfo.IsFormatSupported(GraphicsFormat.R16_SFloat, GraphicsFormatUsage.Render)
			    && SystemInfo.IsFormatSupported(PointLightChordTableGpuBaker.SegmentsFormat, GraphicsFormatUsage.Render))
				return LookupTableBaking.GPURaster;

			return LookupTableBaking.CPU;
		}

		/// <summary>
		/// Makes the table match the arguments: recreated when the size or the baking type changed, rebaked (deferred) when
		/// anything changed, untouched otherwise.
		/// </summary>
		public void Update(int rows, in PointLightChordModel model, LookupTableBaking requested)
		{
			rows = PointLightChordTable.ClampRows(rows);
			var baking = Resolve(requested, rows, GpuCapabilities.Current);

			var recreate = _table == null || _rows != rows || _baking != baking;
			if (recreate == false && _model == model)
				return;

			using var profilerScope = FulumaProfiling.PointLookupBake.Auto();

			CancelCpuBake();
			if (recreate)
			{
				DestroyTable();
				_table = baking == LookupTableBaking.CPU
					? PointLightChordTable.CreateTexture(rows)
					: PointLightChordTableGpuBaker.CreateTable(rows, randomWrite: baking == LookupTableBaking.PreferGPUCompute);

				_rows = rows;
				_baking = baking;
			}

			_model = model;
			if (baking == LookupTableBaking.CPU)
			{
				_cpuValues = new NativeArray<half>(_table.width * _table.height, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
				_cpuBake = PointLightChordTable.ScheduleBake(_table.height, _table.width, model, _cpuValues);
				JobHandle.ScheduleBatchedJobs();
				_gpuBakePending = false;
			}
			else
			{
				_gpuBakePending = true;
			}
		}

		/// <summary>
		/// Before a camera draws with the table: finishes and uploads a CPU bake in flight, and recreates and rebakes a
		/// render texture that lost its content.
		/// </summary>
		public void BeforeCamera()
		{
			if (_cpuValues.IsCreated)
			{
				using var profilerScope = FulumaProfiling.PointLookupBake.Auto();
				_cpuBake.Complete();
				PointLightChordTable.Upload((Texture2D)_table, _cpuValues);
				_cpuValues.Dispose();
			}

			if (_table is RenderTexture texture && texture.IsCreated() == false)
			{
				texture.Create();
				_gpuBakePending = true;
			}
		}

		/// <summary>
		/// The GPU bake recorded for <see cref="GpuBakePending"/> has run.
		/// </summary>
		public void MarkGpuBaked() => _gpuBakePending = false;

		public void Dispose()
		{
			CancelCpuBake();
			DestroyTable();
			CoreUtils.Destroy(_rasterMaterial);
		}

		/// <summary>
		/// Drops a CPU bake in flight without waiting for it: its jobs finish on the workers and its memory is freed after
		/// them (a slider dragged over many frames schedules a bake per change and never waits for the dropped ones).
		/// </summary>
		private void CancelCpuBake()
		{
			if (_cpuValues.IsCreated == false)
				return;

			_cpuValues.Dispose(_cpuBake);
			_cpuValues = default;
			_cpuBake = default;
		}

		private void DestroyTable()
		{
			// The handle doesn't own the texture (RTHandles.Alloc without ownership transfer).
			_handle?.Release();
			_handle = null;
			CoreUtils.Destroy(_table);
			_table = null;
			_gpuBakePending = false;
		}
	}
}

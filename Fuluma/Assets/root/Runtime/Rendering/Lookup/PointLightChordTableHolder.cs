using System;
using System.Collections.Generic;
using Saesentsessis.Fuluma.Profiling;
using Saesentsessis.Fuluma.Utils;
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
	/// Owns the chord table array of one point light pass, one slice per light profile (<see cref="PointLightChordSlice"/>:
	/// slice 0 is the feature's own Scattering settings), and keeps each slice baked for its description, by the requested
	/// <see cref="LookupTableBaking"/> or the first fallback the device allows (<see cref="Baking"/>). Nothing is baked when
	/// a setting changes; the bake is deferred, slice by slice:
	/// <list type="bullet">
	/// <item>CPU: a changed slice's jobs are scheduled at once and run on the worker threads; the first camera that draws
	/// completes them and uploads (<see cref="BeforeCamera"/>): through a one-slice staging array copied into place on the
	/// GPU, so the table keeps no CPU copy (<see cref="CopiesSlicesOnGpu"/>; otherwise into the readable array itself). A
	/// Raw Table slice is resampled from its texture on the main thread right away (the texture must be readable; else the
	/// slice bakes its model, with a warning).</item>
	/// <item>GPU: <see cref="IsGpuBakePending"/> asks the pass to record a slice's bake into the frame before its draws
	/// (render graph passes, or the Compatibility path's camera setup), then <see cref="MarkGpuBaked"/>.</item>
	/// </list>
	/// A change of size or baking type recreates the array and rebakes every slice. A change of slice count recreates it
	/// too, but copies every finished slice whose description is still wanted into its new place on the GPU (rebaked where
	/// the device can't copy textures, or where its bake hadn't finished); a changed slice rebakes alone, and a slice marked
	/// unused is never baked. A render texture that loses its content (device loss, the Editor releasing it) is recreated and rebaked by
	/// <see cref="BeforeCamera"/>, as HDRP does for its pre-integrated lookup textures.
	/// </summary>
	internal sealed class PointLightChordTableHolder : IDisposable
	{
		private const string UnreadableRawTableMessage =
			"Light profile '{0}': its raw table texture isn't readable, so the CPU lookup table bake can't use it; its slice uses the light model instead. Enable Read/Write in the texture's import settings, or use a GPU baking type.";

		// Unity 2022.3 names the format usages FormatUsage; Unity 6 GraphicsFormatUsage.
#if UNITY_6000_0_OR_NEWER
		private const GraphicsFormatUsage LoadStoreUsage = GraphicsFormatUsage.LoadStore;
		private const GraphicsFormatUsage RenderUsage = GraphicsFormatUsage.Render;
#else
		private const FormatUsage LoadStoreUsage = FormatUsage.LoadStore;
		private const FormatUsage RenderUsage = FormatUsage.Render;
#endif

		private readonly ComputeShader _compute;
		private readonly bool _kernelSupported;
		private readonly Material _rasterMaterial;
		private readonly MaterialPropertyBlock _properties = new();

		/// <summary>
		/// <see cref="Texture2DArray"/> for the CPU bake (not readable where <see cref="CopiesSlicesOnGpu"/>), an array
		/// <see cref="RenderTexture"/> for the GPU ones.
		/// </summary>
		private Texture _table;
		private RTHandle _handle;

		/// <summary>
		/// Curve profiles' radial profiles, one row per slice (<see cref="LightProfile.CurveSamples"/> wide), read by every
		/// bake type.
		/// </summary>
		private Texture2D _curves;
		private RTHandle _curvesHandle;

		private int _rows;
		private LookupTableBaking _baking;
		private PointLightChordSlice[] _slices = Array.Empty<PointLightChordSlice>();
		private bool[] _gpuPending = Array.Empty<bool>();

		/// <summary>
		/// Per slice: whether it holds a profile in use (unused slices are never baked), and whether its content is finished
		/// on the GPU (CPU bake uploaded, or GPU bake run), so a resize can copy it.
		/// </summary>
		private bool[] _used = Array.Empty<bool>();
		private bool[] _baked = Array.Empty<bool>();

		/// <summary>
		/// CPU bakes in flight: the slice, its values, the jobs writing them.
		/// </summary>
		private readonly List<(int slice, NativeArray<half2> values, JobHandle bake)> _cpuBakes = new();

		private readonly HashSet<LightProfile> _warnedUnreadable = new();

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
		/// Whether the CPU bake uploads a slice into a staging array and copies it into the table on the GPU
		/// (<c>Graphics.CopyTexture</c> between two texture arrays: basic copy support), so the table needs no CPU copy;
		/// without it (some OpenGL ES 3.0 devices) the table stays readable and slices are written into it.
		/// </summary>
		public static bool CopiesSlicesOnGpu => (SystemInfo.copyTextureSupport & CopyTextureSupport.Basic) != 0;

		/// <summary>
		/// The table array the light shader samples, or null before the first <see cref="Update"/>. Its content may still be
		/// on the way (see the class remarks).
		/// </summary>
		public Texture Table => _table;

		/// <summary>
		/// <see cref="Table"/> as a render graph can import it (GPU bakes only, else null).
		/// </summary>
		public RTHandle Handle => _table is RenderTexture texture ? _handle ??= RTHandles.Alloc(texture) : null;

		/// <summary>
		/// The radial profiles' texture, one row per slice, as the GPU bakes read it.
		/// </summary>
		public Texture2D Curves => _curves;

		/// <summary>
		/// <see cref="Curves"/> as a render graph can import it.
		/// </summary>
		public RTHandle CurvesHandle => _curves != null ? _curvesHandle ??= RTHandles.Alloc(_curves) : null;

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
		/// Slices in the array (0 while there is none).
		/// </summary>
		public int SliceCount => _table != null ? _slices.Length : 0;

		/// <summary>
		/// Whether slice <paramref name="slice"/> holds a profile in use.
		/// </summary>
		public bool IsUsed(int slice) => _used[slice];

		public ComputeShader Compute => _compute;

		public Material RasterMaterial => _rasterMaterial;

		/// <summary>
		/// The property block of the raster bake's draws.
		/// </summary>
		public MaterialPropertyBlock Properties => _properties;

		/// <summary>
		/// Whether any slice's GPU bake must be recorded before the next draws that read <see cref="Table"/>.
		/// </summary>
		public bool GpuBakePending => Array.IndexOf(_gpuPending, true) >= 0;

		/// <summary>
		/// Whether slice <paramref name="slice"/>'s GPU bake must be recorded.
		/// </summary>
		public bool IsGpuBakePending(int slice) => _gpuPending[slice];

		/// <summary>
		/// The description slice <paramref name="slice"/> is baked from.
		/// </summary>
		public PointLightChordSlice Slice(int slice) => _slices[slice];

		/// <summary>
		/// The baking type that runs for <paramref name="requested"/> on a device with <paramref name="capabilities"/>
		/// (<see cref="GpuCapabilities.Current"/> for this one), for a table of <paramref name="rows"/> rows: compute needs
		/// compute shaders, its kernel on this API and RG16F random writes (as URP's own compute passes check), raster needs
		/// renderable RG16F and R32F.
		/// </summary>
		public LookupTableBaking Resolve(LookupTableBaking requested, int rows, in GpuCapabilities capabilities)
		{
			if (requested == LookupTableBaking.CPU || capabilities.DeviceType == GraphicsDeviceType.Null)
				return LookupTableBaking.CPU;

			if (requested == LookupTableBaking.PreferGPUCompute && capabilities.SupportsComputeShaders && _kernelSupported
			    && PointLightChordTable.ColumnsFor(rows) <= PointLightChordTableGpuBaker.MaxComputeColumns
			    && SystemInfo.IsFormatSupported(GraphicsFormat.R16G16_SFloat, LoadStoreUsage))
				return LookupTableBaking.PreferGPUCompute;

			if (_rasterMaterial != null && SystemInfo.IsFormatSupported(GraphicsFormat.R16G16_SFloat, RenderUsage)
			    && SystemInfo.IsFormatSupported(PointLightChordTableGpuBaker.SegmentsFormat, RenderUsage))
				return LookupTableBaking.GPURaster;

			return LookupTableBaking.CPU;
		}

		/// <summary>
		/// <see cref="Update(int, ReadOnlySpan{PointLightChordSlice}, ReadOnlySpan{bool}, LookupTableBaking)"/> with every
		/// slice in use (at least one).
		/// </summary>
		public bool Update(int rows, ReadOnlySpan<PointLightChordSlice> slices, LookupTableBaking requested)
		{
			var count = math.max(1, slices.Length);
			var padded = new PointLightChordSlice[count];
			slices.CopyTo(padded);
			var used = new bool[count];
			Array.Fill(used, true);
			return Update(rows, padded, used, requested);
		}

		/// <summary>
		/// Makes the table array match the arguments: one slice per entry of <paramref name="slices"/> (none: no array at
		/// all), baked only where <paramref name="used"/> is set. Recreated when the size or baking type changed (every slice
		/// rebakes) or the slice count changed (finished slices still wanted are copied over); a slice whose description
		/// changed rebakes (deferred) alone; untouched otherwise.
		/// </summary>
		/// <returns>Whether <see cref="Table"/> is a new texture, or gone (materials must take it).</returns>
		public bool Update(int rows, ReadOnlySpan<PointLightChordSlice> slices, ReadOnlySpan<bool> used, LookupTableBaking requested)
		{
			rows = PointLightChordTable.ClampRows(rows);
			var baking = Resolve(requested, rows, GpuCapabilities.Current);
			var count = slices.Length;

			if (count == 0)
			{
				if (_table == null)
					return false;

				CancelCpuBakes();
				DestroyTextures();
				ResizeState(0);
				return true;
			}

			var resize = _table != null && _rows == rows && _baking == baking && _slices.Length != count;
			var recreate = _table == null || _rows != rows || _baking != baking || _slices.Length != count;
			if (recreate == false && slices.SequenceEqual(_slices) && used.SequenceEqual(_used))
				return false;

			using var profilerScope = FulumaProfiling.PointLookupBake.Auto();

			// A resize keeps the old array until its finished, still wanted slices are copied over.
			var oldTable = resize ? _table : null;
			var oldSlices = resize ? _slices : null;
			var oldBaked = resize ? _baked : null;
			if (recreate)
			{
				CancelCpuBakes();
				if (resize)
				{
					// Only the handles and curves: the old texture is still the copy source.
					_handle?.Release();
					_handle = null;
					_table = null;
					_curvesHandle?.Release();
					_curvesHandle = null;
					CoreUtils.Destroy(_curves);
					_curves = null;
				}
				else
				{
					DestroyTextures();
				}

				_rows = rows;
				_baking = baking;
				ResizeState(count);
				_table = baking == LookupTableBaking.CPU
					? CreateCpuTable(rows, count)
					: PointLightChordTableGpuBaker.CreateTable(rows, count, randomWrite: baking == LookupTableBaking.PreferGPUCompute);
				_curves = new Texture2D(LightProfile.CurveSamples, count, TextureFormat.RFloat, false, true)
				{
					name = "Fuluma Point Light Profile Curves",
					hideFlags = HideFlags.HideAndDontSave,
					filterMode = FilterMode.Point,
					wrapMode = TextureWrapMode.Clamp
				};
			}

			var curvesChanged = false;
			var copiedOnCpu = false;
			for (var slice = 0; slice < count; slice++)
			{
				var description = slices[slice];
				var isUsed = used[slice];
				if (recreate == false && description.Equals(_slices[slice]) && isUsed == _used[slice])
					continue;

				_slices[slice] = description;
				_used[slice] = isUsed;
				_baked[slice] = false;
				if (isUsed == false)
				{
					_gpuPending[slice] = false;
					continue;
				}

				if (description.Source == LightProfileSource.Curve)
				{
					WriteCurve(slice, description.Profile);
					curvesChanged = true;
				}

				if (oldTable != null && TryCopySlice(oldTable, oldSlices, oldBaked, description, slice, ref copiedOnCpu))
				{
					_baked[slice] = true;
					continue;
				}

				if (baking == LookupTableBaking.CPU)
					BakeOnCpu(slice);
				else
					_gpuPending[slice] = true;
			}

			if (copiedOnCpu)
				((Texture2DArray)_table).Apply(false, false);

			if (oldTable != null)
				CoreUtils.Destroy(oldTable);

			if (curvesChanged || recreate)
				_curves.Apply(false, false);

			if (baking == LookupTableBaking.CPU)
				JobHandle.ScheduleBatchedJobs();

			return recreate;
		}

		/// <summary>
		/// Before a camera draws with the table: finishes and uploads the CPU bakes in flight, and recreates and rebakes a
		/// render texture that lost its content.
		/// </summary>
		public void BeforeCamera()
		{
			if (_cpuBakes.Count > 0)
			{
				using var profilerScope = FulumaProfiling.PointLookupBake.Auto();
				var array = (Texture2DArray)_table;

				// Readable table: written in place. Otherwise each slice through a staging array, uploaded and copied on the GPU.
				var staging = array.isReadable ? null : PointLightChordTable.CreateTextureArray(_rows, 1);
				foreach (var (slice, values, bake) in _cpuBakes)
				{
					bake.Complete();
					if (staging == null)
					{
						array.SetPixelData(values, 0, slice);
					}
					else
					{
						staging.SetPixelData(values, 0, 0);
						staging.Apply(false, false);
						Graphics.CopyTexture(staging, 0, 0, array, slice, 0);
					}

					values.Dispose();
					_baked[slice] = true;
				}

				_cpuBakes.Clear();
				if (staging == null)
					array.Apply(false, false);
				else
					CoreUtils.Destroy(staging);
			}

			if (_table is RenderTexture texture && texture.IsCreated() == false)
			{
				texture.Create();
				for (var slice = 0; slice < _used.Length; slice++)
				{
					_gpuPending[slice] = _used[slice];
					_baked[slice] = false;
				}
			}
		}

		/// <summary>
		/// The GPU bake recorded for slice <paramref name="slice"/> has run.
		/// </summary>
		public void MarkGpuBaked(int slice)
		{
			_gpuPending[slice] = false;
			_baked[slice] = true;
		}

		public void Dispose()
		{
			CancelCpuBakes();
			DestroyTextures();
			CoreUtils.Destroy(_rasterMaterial);
		}

		/// <summary>
		/// The per-slice state arrays at <paramref name="count"/> slices, cleared.
		/// </summary>
		private void ResizeState(int count)
		{
			_slices = new PointLightChordSlice[count];
			_gpuPending = new bool[count];
			_used = new bool[count];
			_baked = new bool[count];
		}

		/// <summary>
		/// Copies a finished slice of <paramref name="oldTable"/> with the same description into slice
		/// <paramref name="slice"/> of the new table: on the GPU where the device copies textures, else between two
		/// readable CPU arrays (<paramref name="copiedOnCpu"/>: the new array needs an Apply). False when no such slice exists
		/// or it can't be copied (the caller bakes instead).
		/// </summary>
		private bool TryCopySlice(Texture oldTable, PointLightChordSlice[] oldSlices, bool[] oldBaked,
			in PointLightChordSlice description, int slice, ref bool copiedOnCpu)
		{
			var source = -1;
			for (var i = 0; i < oldSlices.Length; i++)
			{
				if (oldBaked[i] && oldSlices[i].Equals(description))
				{
					source = i;
					break;
				}
			}

			if (source < 0)
				return false;

			if (CopiesSlicesOnGpu)
			{
				Graphics.CopyTexture(oldTable, source, 0, _table, slice, 0);
				return true;
			}

			if (oldTable is Texture2DArray oldArray && oldArray.isReadable && _table is Texture2DArray newArray && newArray.isReadable)
			{
				newArray.SetPixelData(oldArray.GetPixelData<half2>(0, source), 0, slice);
				copiedOnCpu = true;
				return true;
			}

			return false;
		}

		/// <summary>
		/// The CPU bake's table: without its CPU copy where slices are copied in on the GPU (an upload of its initial,
		/// unbaked content drops it; every slice is baked before the first draw).
		/// </summary>
		private static Texture2DArray CreateCpuTable(int rows, int slices)
		{
			var array = PointLightChordTable.CreateTextureArray(rows, slices);
			if (CopiesSlicesOnGpu)
				array.Apply(false, makeNoLongerReadable: true);

			return array;
		}

		/// <summary>
		/// Schedules a slice's CPU bake, replacing one in flight; a Raw Table slice is resampled now.
		/// </summary>
		private void BakeOnCpu(int slice)
		{
			for (var i = _cpuBakes.Count - 1; i >= 0; i--)
			{
				if (_cpuBakes[i].slice != slice)
					continue;

				// Dropped without waiting: its jobs finish on the workers and free the memory after them.
				_cpuBakes[i].values.Dispose(_cpuBakes[i].bake);
				_cpuBakes.RemoveAt(i);
			}

			var description = _slices[slice];
			var columns = PointLightChordTable.ColumnsFor(_rows);
			var values = new NativeArray<half2>(_rows * columns, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);

			if (description.Source == LightProfileSource.RawTable)
			{
				var raw = description.Profile.RawTable;
				if (raw.isReadable)
				{
					ResampleOnCpu(raw, values, _rows, columns);
					_cpuBakes.Add((slice, values, default));
					return;
				}

				if (_warnedUnreadable.Add(description.Profile))
					Debug.LogWarning(StringUtils.PrependFulumaPrefix(string.Format(UnreadableRawTableMessage, description.Profile.name)),
						description.Profile);
			}

			NativeArray<float> curve = default;
			if (description.Source == LightProfileSource.Curve)
			{
				curve = new NativeArray<float>(LightProfile.CurveSamples, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
				NativeArray<float>.Copy(_curves.GetPixelData<float>(0), slice * LightProfile.CurveSamples, curve, 0, LightProfile.CurveSamples);
			}

			var bake = PointLightChordTable.ScheduleBake(_rows, columns, description.Model, values, curve);
			if (curve.IsCreated)
				bake = curve.Dispose(bake);

			_cpuBakes.Add((slice, values, bake));
		}

		/// <summary>
		/// A raw table resampled bilinearly into the table's size, texel centers to texel centers (the GPU's Resample pass),
		/// from its red channel (accumulated from -90 degrees); the second channel is the row's last value minus it. Not
		/// <c>GetPixelBilinear</c>: its coarse weights were 2% off where the table is steep.
		/// </summary>
		private static void ResampleOnCpu(Texture2D raw, NativeArray<half2> values, int rows, int columns)
		{
			var pixels = raw.GetPixels();
			var width = raw.width;
			var height = raw.height;

			for (var row = 0; row < rows; row++)
			{
				var y = (float)row / (rows - 1) * (height - 1);
				var y0 = math.min((int)y, math.max(height - 2, 0));
				var y1 = math.min(y0 + 1, height - 1);
				var ty = y - y0;
				var total = math.lerp(pixels[y0 * width + width - 1].r, pixels[y1 * width + width - 1].r, ty);

				for (var column = 0; column < columns; column++)
				{
					var x = (float)column / (columns - 1) * (width - 1);
					var x0 = math.min((int)x, math.max(width - 2, 0));
					var x1 = math.min(x0 + 1, width - 1);
					var tx = x - x0;

					var bottom = math.lerp(pixels[y0 * width + x0].r, pixels[y0 * width + x1].r, tx);
					var top = math.lerp(pixels[y1 * width + x0].r, pixels[y1 * width + x1].r, tx);
					var fromStart = math.lerp(bottom, top, ty);
					values[row * columns + column] = new half2(new half(fromStart), new half(total - fromStart));
				}
			}
		}

		private void WriteCurve(int slice, LightProfile profile)
		{
			Span<float> samples = stackalloc float[LightProfile.CurveSamples];
			profile.SampleRadialProfile(samples);
			var pixels = _curves.GetPixelData<float>(0);
			for (var i = 0; i < samples.Length; i++)
				pixels[slice * LightProfile.CurveSamples + i] = samples[i];
		}

		private void CancelCpuBakes()
		{
			foreach (var (_, values, bake) in _cpuBakes)
				values.Dispose(bake);

			_cpuBakes.Clear();
		}

		private void DestroyTextures()
		{
			// The handles don't own their textures (RTHandles.Alloc without ownership transfer).
			_handle?.Release();
			_handle = null;
			_curvesHandle?.Release();
			_curvesHandle = null;
			CoreUtils.Destroy(_table);
			_table = null;
			CoreUtils.Destroy(_curves);
			_curves = null;
		}
	}
}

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
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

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
#if UNITY_6000_5_OR_NEWER
	// Immutable: a one-element default slice list.
	[NoAutoStaticsCleanup]
#endif
	internal sealed class PointLightChordTableHolder : IDisposable
	{
		private const string UnsupportedRawTableMessage =
			"Light profile '{0}': its raw table's format ({1}) can't be read on the CPU, so the CPU lookup table bake can't use it; its slice uses the light model instead. Use a float format such as R32F (or 16-bit float, 8 or 16-bit normalized with red first), or a GPU baking type.";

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
		private readonly bool _colored;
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

		/// <summary>
		/// The one slice the test overload of <see cref="Update(int, ReadOnlySpan{PointLightChordSlice}, LookupTableBaking)"/>
		/// stands for an empty list with.
		/// </summary>
		private static readonly PointLightChordSlice[] DefaultSlice = new PointLightChordSlice[1];

		/// <summary>
		/// Per slice (<see cref="SliceFlags"/>): whether it holds a profile in use (unused slices are never baked), whether
		/// its GPU bake is pending, and whether its content is finished on the GPU (CPU bake uploaded, or GPU bake run), so a
		/// resize can copy it.
		/// </summary>
		private NativeList<byte> _flags;

		/// <summary>
		/// CPU bakes in flight: the slice, its values, the jobs writing them.
		/// </summary>
		private NativeList<CpuBake> _cpuBakes;

		private readonly HashSet<Texture2D> _warnedUnreadable = new();

		/// <param name="compute">The compute bake (<see cref="PointLightChordTableGpuBaker.ComputeShaderName"/>); null: no
		/// compute path.</param>
		/// <param name="rasterShader">The full-screen triangle bake (<see cref="PointLightChordTableGpuBaker.ShaderName"/>);
		/// null: no raster path.</param>
		/// <param name="colored">A colored table (<see cref="LookupTableKind.PointColored"/>): RGBA16F, the chord and the
		/// Blend-weighted integrals of each texel.</param>
		public PointLightChordTableHolder(ComputeShader compute, Shader rasterShader, bool colored = false)
		{
			_flags = new NativeList<byte>(4, Allocator.Persistent);
			_cpuBakes = new NativeList<CpuBake>(4, Allocator.Persistent);
			_compute = compute;
			_colored = colored;
			_kernelSupported = PointLightChordTableGpuBaker.KernelSupported(compute, colored);
			if (rasterShader != null && rasterShader.isSupported)
			{
				_rasterMaterial = new Material(rasterShader) { hideFlags = HideFlags.HideAndDontSave };
				if (colored)
					_rasterMaterial.EnableKeyword(PointLightChordTableGpuBaker.ColoredKeyword);
			}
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
		public bool IsUsed(int slice) => Has(slice, SliceFlags.Used);

		public ComputeShader Compute => _compute;

		/// <summary>
		/// Whether the table is colored (RGBA16F: chord RG, Blend-weighted BA).
		/// </summary>
		public bool Colored => _colored;

		/// <summary>
		/// Rows of <see cref="Curves"/> per slice: the chord's radial profile, and in a colored table the Blend-weighted one.
		/// </summary>
		private int CurveRowsPerSlice => _colored ? 2 : 1;

		public Material RasterMaterial => _rasterMaterial;

		/// <summary>
		/// The property block of the raster bake's draws.
		/// </summary>
		public MaterialPropertyBlock Properties => _properties;

		/// <summary>
		/// Whether any slice's GPU bake must be recorded before the next draws that read <see cref="Table"/>.
		/// </summary>
		public bool GpuBakePending
		{
			get
			{
				for (var slice = 0; slice < _flags.Length; slice++)
				{
					if (Has(slice, SliceFlags.Pending))
						return true;
				}

				return false;
			}
		}

		/// <summary>
		/// Whether slice <paramref name="slice"/>'s GPU bake must be recorded.
		/// </summary>
		public bool IsGpuBakePending(int slice) => Has(slice, SliceFlags.Pending);

		/// <summary>
		/// The description slice <paramref name="slice"/> is baked from.
		/// </summary>
		public PointLightChordSlice Slice(int slice) => _slices[slice];

		/// <summary>
		/// The baking type that runs for <paramref name="requested"/> on a device with <paramref name="capabilities"/>
		/// (<see cref="GpuCapabilities.Current"/> for this one), for a table of <paramref name="rows"/> rows: compute needs
		/// compute shaders, its kernel on this API and random writes to the table's format (RG16F, RGBA16F colored; as URP's
		/// own compute passes check), raster needs the table's format and the segments' (R32F, RG32F colored) renderable.
		/// </summary>
		public LookupTableBaking Resolve(LookupTableBaking requested, int rows, in GpuCapabilities capabilities)
		{
			if (requested == LookupTableBaking.CPU || capabilities.DeviceType == GraphicsDeviceType.Null)
				return LookupTableBaking.CPU;

			if (requested == LookupTableBaking.PreferGPUCompute && capabilities.SupportsComputeShaders && _kernelSupported
			    && PointLightChordTable.ColumnsFor(rows) <= PointLightChordTableGpuBaker.MaxComputeColumns
			    && SystemInfo.IsFormatSupported(PointLightChordTableGpuBaker.TableFormat(_colored), LoadStoreUsage))
				return LookupTableBaking.PreferGPUCompute;

			if (_rasterMaterial != null && SystemInfo.IsFormatSupported(PointLightChordTableGpuBaker.TableFormat(_colored), RenderUsage)
			    && SystemInfo.IsFormatSupported(PointLightChordTableGpuBaker.SegmentsFormatFor(_colored), RenderUsage))
				return LookupTableBaking.GPURaster;

			return LookupTableBaking.CPU;
		}

		/// <summary>
		/// <see cref="Update(int, ReadOnlySpan{PointLightChordSlice}, ReadOnlySpan{bool}, LookupTableBaking)"/> with every
		/// slice in use (at least one).
		/// </summary>
		public bool Update(int rows, ReadOnlySpan<PointLightChordSlice> slices, LookupTableBaking requested)
		{
			// A few slices (tests): flags on the stack; an empty list stands for one default slice.
			var count = math.max(1, slices.Length);
			Span<bool> used = stackalloc bool[count];
			used.Fill(true);
			return Update(rows, slices.Length > 0 ? slices : DefaultSlice, used, requested);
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
			if (recreate == false && slices.SequenceEqual(_slices) && UsedEquals(used))
				return false;

			using var profilerScope = FulumaProfiling.PointLookupBake.Auto();

			// A resize keeps the old array until its finished, still wanted slices are copied over.
			var oldTable = resize ? _table : null;
			var oldSlices = resize ? _slices : null;
			var oldFlags = resize ? _flags.ToArray(Allocator.Temp) : default;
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
					? CreateCpuTable(rows, count, _colored)
					: PointLightChordTableGpuBaker.CreateTable(rows, count, randomWrite: baking == LookupTableBaking.PreferGPUCompute, _colored);
				_curves = new Texture2D(LightProfile.CurveSamples, count * CurveRowsPerSlice, TextureFormat.RFloat, false, true)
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
				if (recreate == false && description.Equals(_slices[slice]) && isUsed == Has(slice, SliceFlags.Used))
					continue;

				_slices[slice] = description;
				_flags[slice] = isUsed ? (byte)SliceFlags.Used : (byte)0;
				if (isUsed == false)
					continue;

				if (description.UsesCurves)
				{
					WriteCurves(slice, description);
					curvesChanged = true;
				}

				if (oldTable != null && TryCopySlice(oldTable, oldSlices, oldFlags, description, slice, ref copiedOnCpu))
				{
					Set(slice, SliceFlags.Baked);
					continue;
				}

				if (baking == LookupTableBaking.CPU)
					BakeOnCpu(slice);
				else
					Set(slice, SliceFlags.Pending);
			}

			if (copiedOnCpu)
				((Texture2DArray)_table).Apply(false, false);

			if (oldTable != null)
				CoreUtils.Destroy(oldTable);

			if (oldFlags.IsCreated)
				oldFlags.Dispose();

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
			if (_cpuBakes.Length > 0)
			{
				using var profilerScope = FulumaProfiling.PointLookupBake.Auto();
				var array = (Texture2DArray)_table;

				// Readable table: written in place. Otherwise each slice through a staging array, uploaded and copied on the GPU.
				var staging = array.isReadable ? null : PointLightChordTable.CreateTextureArray(_rows, 1, _colored);
				foreach (var cpuBake in _cpuBakes)
				{
					cpuBake.Bake.Complete();
					if (staging == null)
					{
						array.SetPixelData(cpuBake.Values, 0, cpuBake.Slice);
					}
					else
					{
						staging.SetPixelData(cpuBake.Values, 0, 0);
						staging.Apply(false, false);
						Graphics.CopyTexture(staging, 0, 0, array, cpuBake.Slice, 0);
					}

					cpuBake.Values.Dispose();
					Set(cpuBake.Slice, SliceFlags.Baked);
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
				for (var slice = 0; slice < _flags.Length; slice++)
					_flags[slice] = Has(slice, SliceFlags.Used) ? (byte)(SliceFlags.Used | SliceFlags.Pending) : (byte)0;
			}
		}

		/// <summary>
		/// The GPU bake recorded for slice <paramref name="slice"/> has run.
		/// </summary>
		public void MarkGpuBaked(int slice)
		{
			_flags[slice] = (byte)((_flags[slice] & ~(int)SliceFlags.Pending) | (int)SliceFlags.Baked);
		}

		public void Dispose()
		{
			CancelCpuBakes();
			DestroyTextures();
			CoreUtils.Destroy(_rasterMaterial);
			if (_flags.IsCreated)
				_flags.Dispose();

			if (_cpuBakes.IsCreated)
				_cpuBakes.Dispose();
		}

		private bool Has(int slice, SliceFlags flag) => (_flags[slice] & (int)flag) != 0;

		private void Set(int slice, SliceFlags flag) => _flags[slice] = (byte)(_flags[slice] | (int)flag);

		private bool UsedEquals(ReadOnlySpan<bool> used)
		{
			if (used.Length != _flags.Length)
				return false;

			for (var slice = 0; slice < used.Length; slice++)
			{
				if (used[slice] != Has(slice, SliceFlags.Used))
					return false;
			}

			return true;
		}

		/// <summary>
		/// The per-slice state at <paramref name="count"/> slices, cleared.
		/// </summary>
		private void ResizeState(int count)
		{
			_slices = new PointLightChordSlice[count];
			_flags.Resize(count, NativeArrayOptions.ClearMemory);
			for (var slice = 0; slice < count; slice++)
				_flags[slice] = 0;
		}

		/// <summary>
		/// Copies a finished slice of <paramref name="oldTable"/> with the same description into slice
		/// <paramref name="slice"/> of the new table: on the GPU where the device copies textures, else between two
		/// readable CPU arrays (<paramref name="copiedOnCpu"/>: the new array needs an Apply). False when no such slice exists
		/// or it can't be copied (the caller bakes instead).
		/// </summary>
		private bool TryCopySlice(Texture oldTable, PointLightChordSlice[] oldSlices, NativeArray<byte> oldFlags,
			in PointLightChordSlice description, int slice, ref bool copiedOnCpu)
		{
			var source = -1;
			for (var i = 0; i < oldSlices.Length; i++)
			{
				if ((oldFlags[i] & (int)SliceFlags.Baked) != 0 && oldSlices[i].Equals(description))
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
				// Byte for byte (half2 or, colored, half4 texels).
				newArray.SetPixelData(oldArray.GetPixelData<byte>(0, source), 0, slice);
				copiedOnCpu = true;
				return true;
			}

			return false;
		}

		/// <summary>
		/// The CPU bake's table: without its CPU copy where slices are copied in on the GPU (an upload of its initial,
		/// unbaked content drops it; every slice is baked before the first draw).
		/// </summary>
		private static Texture2DArray CreateCpuTable(int rows, int slices, bool colored)
		{
			var array = PointLightChordTable.CreateTextureArray(rows, slices, colored);
			if (CopiesSlicesOnGpu)
				array.Apply(false, makeNoLongerReadable: true);

			return array;
		}

		/// <summary>
		/// Schedules a slice's CPU bake, replacing one in flight; a Raw Table slice is resampled now.
		/// </summary>
		private void BakeOnCpu(int slice)
		{
			for (var i = _cpuBakes.Length - 1; i >= 0; i--)
			{
				if (_cpuBakes[i].Slice != slice)
					continue;

				// Dropped without waiting: its jobs finish on the workers and free the memory after them.
				_cpuBakes[i].Values.Dispose(_cpuBakes[i].Bake);
				_cpuBakes.RemoveAtSwapBack(i);
			}

			var description = _slices[slice];
			var columns = PointLightChordTable.ColumnsFor(_rows);
			var texels = _rows * columns;
			if (_colored == false)
			{
				var values = new NativeArray<half2>(texels, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
				if (description.Source == LightProfileSource.RawTable && TryResampleOnCpu(description.Profile, description.RawTexture, values, columns))
				{
					_cpuBakes.Add(new CpuBake { Slice = slice, Values = values });
					return;
				}

				var bake = ScheduleIntegral(description, CurveRow(slice, gradient: false), values, columns);
				_cpuBakes.Add(new CpuBake { Slice = slice, Values = values, Bake = bake });
				return;
			}

			// Colored: both halves apart, then interleaved into the RGBA16F texels (two half2 each).
			var coloredValues = new NativeArray<half2>(2 * texels, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
			var chord = new NativeArray<half2>(texels, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
			var gradient = new NativeArray<half2>(texels, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
			JobHandle halves;
			if (description.Source == LightProfileSource.RawTable
			    && TryResampleOnCpu(description.Profile, description.RawTexture, chord, columns)
			    && TryResampleOnCpu(description.Profile, description.RawGradientTexture, gradient, columns))
			{
				halves = default;
			}
			else
			{
				// A Raw Table slice whose textures can't be read: both halves from the model (its Blend weight composed with
				// the model's window).
				var chordBake = ScheduleIntegral(description, description.Source == LightProfileSource.Curve ? CurveRow(slice, false) : -1, chord,
					columns);
				var gradientBake = ScheduleIntegral(description, CurveRow(slice, gradient: true), gradient, columns);
				halves = JobHandle.CombineDependencies(chordBake, gradientBake);
			}

			var interleave = new PointLightColoredInterleaveJob { Chord = chord, Gradient = gradient, Values = coloredValues }
				.ScheduleBatch(texels, 1024, halves);
			interleave = JobHandle.CombineDependencies(chord.Dispose(interleave), gradient.Dispose(interleave));
			_cpuBakes.Add(new CpuBake { Slice = slice, Values = coloredValues, Bake = interleave });
		}

		/// <summary>
		/// Row of <see cref="Curves"/> holding slice <paramref name="slice"/>'s chord (or, colored, Blend-weighted) radial weight.
		/// </summary>
		private int CurveRow(int slice, bool gradient) => slice * CurveRowsPerSlice + (gradient ? 1 : 0);

		/// <summary>
		/// Schedules one integral of a slice into <paramref name="values"/>: the model's window, or the radial weight in row
		/// <paramref name="curveRow"/> of <see cref="Curves"/> (-1: none; a non-colored slice reads its row only for a Curve
		/// profile).
		/// </summary>
		private JobHandle ScheduleIntegral(in PointLightChordSlice description, int curveRow, NativeArray<half2> values, int columns)
		{
			NativeArray<float> curve = default;
			if (curveRow >= 0 && (_colored || description.Source == LightProfileSource.Curve))
			{
				curve = new NativeArray<float>(LightProfile.CurveSamples, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
				NativeArray<float>.Copy(_curves.GetPixelData<float>(0), curveRow * LightProfile.CurveSamples, curve, 0, LightProfile.CurveSamples);
			}

			var bake = PointLightChordTable.ScheduleBake(_rows, columns, description.Model, values, curve);
			return curve.IsCreated ? curve.Dispose(bake) : bake;
		}

		/// <summary>
		/// A Raw Table profile's texture resampled into <paramref name="values"/> by a Burst job, straight from the texture's
		/// own pixel data (<see cref="PointLightRawTableResampleJob"/>). False, warned once per profile, when the texture
		/// isn't readable or its format can't be read on the CPU: the slice bakes the profile's model instead.
		/// </summary>
		private bool TryResampleOnCpu(LightProfile profile, Texture2D raw, NativeArray<half2> values, int columns)
		{
			if (raw.isReadable == false)
			{
				if (_warnedUnreadable.Add(raw))
					Debug.LogWarning(StringUtils.PrependFulumaPrefix(string.Format(UnreadableRawTableMessage, profile.name)), profile);

				return false;
			}

			if (PointLightRawTableResampleJob.TryLayout(raw.graphicsFormat, out var texel, out var stride) == false)
			{
				if (_warnedUnreadable.Add(raw))
					Debug.LogWarning(StringUtils.PrependFulumaPrefix(string.Format(UnsupportedRawTableMessage, profile.name, raw.graphicsFormat)),
						profile);

				return false;
			}

			new PointLightRawTableResampleJob
			{
				Source = raw.GetPixelData<byte>(0),
				Width = raw.width,
				Height = raw.height,
				Stride = stride,
				Format = texel,
				Rows = _rows,
				Columns = columns,
				Values = values
			}.Run();
			return true;
		}

		/// <summary>
		/// Slice <paramref name="slice"/>'s rows of <see cref="Curves"/>: a Curve profile's radial profile and, colored, the
		/// composed Blend weight.
		/// </summary>
		private void WriteCurves(int slice, in PointLightChordSlice description)
		{
			Span<float> samples = stackalloc float[LightProfile.CurveSamples];
			var pixels = _curves.GetPixelData<float>(0);
			if (description.Source == LightProfileSource.Curve)
			{
				description.SampleCurve(samples);
				samples.CopyTo(pixels.GetSubArray(CurveRow(slice, false) * LightProfile.CurveSamples, LightProfile.CurveSamples).AsSpan());
			}

			if (description.Colored)
			{
				description.SampleGradientCurve(samples);
				samples.CopyTo(pixels.GetSubArray(CurveRow(slice, true) * LightProfile.CurveSamples, LightProfile.CurveSamples).AsSpan());
			}
		}

		/// <summary>
		/// Finishes the CPU bakes in flight and drops their results, touching no texture (code unload: the textures may be
		/// destroyed already, and no job may outlive the code that owns its memory). Their slices stay pending.
		/// </summary>
		internal void CompleteCpuBakes()
		{
			foreach (var cpuBake in _cpuBakes)
			{
				cpuBake.Bake.Complete();
				cpuBake.Values.Dispose();
			}

			_cpuBakes.Clear();
		}

		private void CancelCpuBakes()
		{
			foreach (var cpuBake in _cpuBakes)
				cpuBake.Values.Dispose(cpuBake.Bake);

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

		/// <summary>
		/// Per-slice state bits (<see cref="_flags"/>).
		/// </summary>
		[Flags]
		private enum SliceFlags : byte
		{
			Used = 1,
			Pending = 2,
			Baked = 4
		}

		/// <summary>
		/// A CPU bake in flight: the slice, its values (half2 per texel, two per texel colored), the jobs writing them
		/// (default for a resample already done).
		/// </summary>
		private struct CpuBake
		{
			public int Slice;
			public NativeArray<half2> Values;
			public JobHandle Bake;
		}
	}
}

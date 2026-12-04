using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// How the point light chord lookup table (<see cref="PointLightChordTable"/>) is baked. Each value falls back to the next
	/// one when the device or the setup can't do it: compute, then raster, then CPU.
	/// </summary>
	public enum LookupTableBaking
	{
		/// <summary>
		/// A compute shader into the table texture (one dispatch, about 0.07 ms on a desktop GPU); where the device has no
		/// compute shaders, the raster path, else the CPU.
		/// </summary>
		[InspectorName("Prefer GPU Compute")]
		PreferGpuCompute = 0,

		/// <summary>
		/// Two draws of a full-screen triangle into the table texture (the path for devices without compute shaders, about
		/// 3x the compute cost); where the device can't render to the needed formats, the CPU.
		/// </summary>
		[InspectorName("GPU Raster")]
		GpuRaster = 1,

		/// <summary>
		/// A Burst job on the worker threads, then an upload (about 3 ms at 128 x 256). Works everywhere.
		/// </summary>
		[InspectorName("CPU")]
		Cpu = 2
	}
}

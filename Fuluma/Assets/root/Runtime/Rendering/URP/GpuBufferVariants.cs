using System;

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// The spot light shader's GPU buffer type variants a <see cref="GpuBufferType"/> setting can pick
	/// (<see cref="GpuBufferTypes.Reachable(GpuBufferType, UnityEngine.Rendering.GraphicsDeviceType, bool)"/>):
	/// structured buffers, or constant buffers in 16 or 64 KB windows.
	/// </summary>
	/// <remarks>
	/// Read it with bit tests, not <c>Enum.HasFlag</c> (it boxes).
	/// </remarks>
	[Flags]
	internal enum GpuBufferVariants
	{
		None = 0,

		/// <summary>
		/// Structured buffers (<see cref="GpuBufferStorage.Structured"/>).
		/// </summary>
		Structured = 1 << 0,

		/// <summary>
		/// Constant buffers in 16 KB windows (<see cref="GpuBufferStorage.Constant"/> on a device without the 64 KB window).
		/// </summary>
		Constant = 1 << 1,

		/// <summary>
		/// Constant buffers in 64 KB windows.
		/// </summary>
		LargeConstant = 1 << 2,

		All = Structured | Constant | LargeConstant
	}
}

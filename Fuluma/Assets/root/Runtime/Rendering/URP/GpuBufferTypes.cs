using UnityEngine.Rendering;

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// Resolves a <see cref="GpuBufferType"/> setting to the storage this device can use (design:
	/// <c>docs/dev/GpuBufferTypes.md</c> in the repository).
	/// </summary>
	internal static class GpuBufferTypes
	{
		/// <summary>
		/// Structured buffers the spot light vertex shader reads at most: visible indices, transforms, lights, clip box
		/// references, clip boxes.
		/// </summary>
		public const int StructuredBuffersNeeded = 5;

		/// <summary>
		/// The constant buffer window every device must bind (the OpenGL ES 3.0 minimum uniform block size).
		/// </summary>
		public const int ConstantWindowBytes = 16 * 1024;

		/// <summary>
		/// The large window, used where the device binds that much.
		/// </summary>
		public const int LargeConstantWindowBytes = 64 * 1024;

		/// <summary>
		/// Whether the constant buffer path exists yet. Until it does, constant buffers count as unsupported: Auto and
		/// PreferStructured use structured buffers or nothing, and Constant draws nothing.
		/// </summary>
		internal const bool ConstantBuffersImplemented = false;

		/// <summary>
		/// The storage <paramref name="requested"/> resolves to on a device with <paramref name="capabilities"/>; None
		/// without instancing or without any storage the setting allows.
		/// </summary>
		public static GpuBufferStorage Resolve(GpuBufferType requested, in GpuCapabilities capabilities)
			=> Resolve(requested, capabilities, ConstantBuffersImplemented);

		/// <summary>
		/// <see cref="Resolve(GpuBufferType, in GpuCapabilities)"/>, with the constant buffer path present or not (tests
		/// cover the whole rule before the path exists).
		/// </summary>
		internal static GpuBufferStorage Resolve(GpuBufferType requested, in GpuCapabilities capabilities, bool constantPathExists)
		{
			if (capabilities.SupportsInstancing == false)
				return GpuBufferStorage.None;

			var structured = SupportsStructured(capabilities);
			var constant = constantPathExists && SupportsConstant(capabilities);

			return requested switch
			{
				GpuBufferType.Constant => constant ? GpuBufferStorage.Constant : GpuBufferStorage.None,
				GpuBufferType.PreferStructured => Prefer(structured, constant, GpuBufferStorage.Structured),
				_ => Prefer(structured, constant,
					PrefersConstant(capabilities.DeviceType) ? GpuBufferStorage.Constant : GpuBufferStorage.Structured)
			};
		}

		/// <summary>
		/// Structured buffers in vertex shaders, as many as the spot light shader reads.
		/// </summary>
		public static bool SupportsStructured(in GpuCapabilities capabilities)
			=> capabilities.SupportsComputeShaders && capabilities.MaxComputeBufferInputsVertex >= StructuredBuffersNeeded;

		/// <summary>
		/// Constant buffers bound at an offset, with at least the 16 KB window.
		/// </summary>
		public static bool SupportsConstant(in GpuCapabilities capabilities)
			=> capabilities.SupportsSetConstantBuffer && capabilities.MaxConstantBufferSize >= ConstantWindowBytes
			                                          && capabilities.ConstantBufferOffsetAlignment > 0;

		/// <summary>
		/// The APIs <see cref="GpuBufferType.Auto"/> gives constant buffers first, as URP does for its own light data
		/// (<c>RenderingUtils.useStructuredBuffer</c>).
		/// </summary>
		public static bool PrefersConstant(GraphicsDeviceType deviceType)
			=> deviceType == GraphicsDeviceType.OpenGLES3 || deviceType == GraphicsDeviceType.OpenGLCore;

		private static GpuBufferStorage Prefer(bool structured, bool constant, GpuBufferStorage first)
		{
			if (first == GpuBufferStorage.Constant)
				return constant ? GpuBufferStorage.Constant : structured ? GpuBufferStorage.Structured : GpuBufferStorage.None;

			return structured ? GpuBufferStorage.Structured : constant ? GpuBufferStorage.Constant : GpuBufferStorage.None;
		}
	}
}

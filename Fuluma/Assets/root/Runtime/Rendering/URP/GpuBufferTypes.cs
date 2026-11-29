using Saesentsessis.Rendering.Capabilities;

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
		/// The storage <paramref name="requested"/> resolves to on a device with <paramref name="capabilities"/>; None
		/// without instancing or without any storage the setting allows.
		/// </summary>
		public static GpuBufferStorage Resolve(GpuBufferType requested, in GpuCapabilities capabilities)
		{
			if (capabilities.SupportsInstancing == false)
				return GpuBufferStorage.None;

			var structured = SupportsStructured(capabilities);
			var constant = SupportsConstant(capabilities);

			return requested switch
			{
				GpuBufferType.Constant => constant ? GpuBufferStorage.Constant : GpuBufferStorage.None,
				GpuBufferType.PreferStructured => Prefer(structured, constant, GpuBufferStorage.Structured),
				_ => Prefer(structured, constant,
					GpuCapabilities.UrpPrefersConstantBuffers(capabilities.DeviceType)
						? GpuBufferStorage.Constant
						: GpuBufferStorage.Structured)
			};
		}

		/// <summary>
		/// Structured buffers in vertex shaders, as many as the spot light shader reads.
		/// </summary>
		public static bool SupportsStructured(in GpuCapabilities capabilities)
			=> capabilities.SupportsStructuredBuffers(StructuredBuffersNeeded);

		/// <summary>
		/// Constant buffers bound at an offset, with at least the 16 KB window.
		/// </summary>
		public static bool SupportsConstant(in GpuCapabilities capabilities)
			=> capabilities.SupportsConstantBufferWindow(GpuCapabilities.MinimumConstantWindowBytes);

		/// <summary>
		/// Whether constant-buffer draws can bind the 64 KB window.
		/// </summary>
		public static bool SupportsLargeConstantWindow(in GpuCapabilities capabilities)
			=> capabilities.SupportsConstantBufferWindow(GpuCapabilities.LargeConstantWindowBytes);

		private static GpuBufferStorage Prefer(bool structured, bool constant, GpuBufferStorage first)
		{
			if (first == GpuBufferStorage.Constant)
				return constant ? GpuBufferStorage.Constant : structured ? GpuBufferStorage.Structured : GpuBufferStorage.None;

			return structured ? GpuBufferStorage.Structured : constant ? GpuBufferStorage.Constant : GpuBufferStorage.None;
		}
	}
}

using Saesentsessis.Rendering.Capabilities;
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

		/// <summary>
		/// The variants <paramref name="requested"/> can pick on some device of <paramref name="api"/>, by
		/// <see cref="GpuBufferApiSupport.Of"/>; what variant stripping must keep for that API.
		/// </summary>
		/// <param name="webGL">The WebGL build target (its OpenGL ES 3 is WebGL 2).</param>
		public static GpuBufferVariants Reachable(GpuBufferType requested, GraphicsDeviceType api, bool webGL)
			=> Reachable(requested, api, GpuBufferApiSupport.Of(api, webGL));

		/// <summary>
		/// The variants <paramref name="requested"/> can pick on <paramref name="api"/> with <paramref name="support"/>:
		/// <see cref="Resolve"/> itself, run for every device the support allows, so stripping can't drift from it.
		/// </summary>
		public static GpuBufferVariants Reachable(GpuBufferType requested, GraphicsDeviceType api, in GpuBufferApiSupport support)
		{
			var reachable = GpuBufferVariants.None;
			for (var structured = 0; structured < 2; structured++)
			{
				if (Allows(support.Structured, structured == 1) == false)
					continue;

				for (var constant = 0; constant < 2; constant++)
				{
					if (Allows(support.Constant, constant == 1) == false)
						continue;

					// The window size only matters with constant buffers.
					for (var large = 0; large < (constant == 1 ? 2 : 1); large++)
					{
						if (constant == 1 && Allows(support.LargeConstantWindow, large == 1) == false)
							continue;

						reachable |= VariantOf(requested, Device(api, structured == 1, constant == 1, large == 1));
					}
				}
			}

			return reachable;
		}

		/// <summary>
		/// The variant the pass draws with on a device with <paramref name="capabilities"/> (the window as the pass picks it).
		/// </summary>
		private static GpuBufferVariants VariantOf(GpuBufferType requested, in GpuCapabilities capabilities)
		{
			switch (Resolve(requested, capabilities))
			{
				case GpuBufferStorage.Structured:
					return GpuBufferVariants.Structured;
				case GpuBufferStorage.Constant:
					return SupportsLargeConstantWindow(capabilities) ? GpuBufferVariants.LargeConstant : GpuBufferVariants.Constant;
				default:
					return GpuBufferVariants.None;
			}
		}

		/// <summary>
		/// Whether an API with <paramref name="support"/> can have a device with (<paramref name="has"/>) or without it.
		/// </summary>
		private static bool Allows(ApiSupport support, bool has) => has ? support != ApiSupport.Never : support != ApiSupport.Always;

		/// <summary>
		/// A device of <paramref name="api"/> with instancing and just enough of each capability it has.
		/// </summary>
		private static GpuCapabilities Device(GraphicsDeviceType api, bool structured, bool constant, bool large)
		{
			var flags = GpuCapabilityFlags.Instancing
			            | (structured ? GpuCapabilityFlags.ComputeShaders : GpuCapabilityFlags.None)
			            | (constant ? GpuCapabilityFlags.SetConstantBuffer : GpuCapabilityFlags.None);
			var windowBytes = large ? GpuCapabilities.LargeConstantWindowBytes : GpuCapabilities.MinimumConstantWindowBytes;
			return new GpuCapabilities(api, flags, structured ? StructuredBuffersNeeded : 0, constant ? windowBytes : 0,
				constant ? 256 : 0);
		}

		private static GpuBufferStorage Prefer(bool structured, bool constant, GpuBufferStorage first)
		{
			if (first == GpuBufferStorage.Constant)
				return constant ? GpuBufferStorage.Constant : structured ? GpuBufferStorage.Structured : GpuBufferStorage.None;

			return structured ? GpuBufferStorage.Structured : constant ? GpuBufferStorage.Constant : GpuBufferStorage.None;
		}
	}
}

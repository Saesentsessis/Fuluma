using UnityEngine.Rendering;

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// What every device of a graphics API guarantees for <see cref="GpuBufferTypes.Resolve"/>: structured buffers in vertex
	/// shaders (as many as the spot light shader reads), constant buffers bound at offsets, and the 64 KB window. Variant
	/// stripping keeps the buffer types the setting can reach under these (design: <c>docs/dev/GpuBufferTypes.md</c> in the
	/// repository and ShaderWorks' <c>docs/dev/PerPlatformStripping.md</c>).
	/// </summary>
	/// <remarks>
	/// Only what an API's specification guarantees is <see cref="ApiSupport.Never"/> or <see cref="ApiSupport.Always"/>
	/// (the user's choice, 2026-11-28); everything else is <see cref="ApiSupport.Maybe"/>, and so is every API this table
	/// doesn't know, which keeps every variant.
	/// </remarks>
	internal readonly struct GpuBufferApiSupport
	{
		/// <summary>
		/// An API nothing is known about: every capability Maybe.
		/// </summary>
		public static GpuBufferApiSupport Unknown => new(ApiSupport.Maybe, ApiSupport.Maybe, ApiSupport.Maybe);

		/// <summary>
		/// The guarantees of <paramref name="api"/>. <paramref name="webGL"/>: the WebGL build target, whose OpenGL ES 3 is
		/// WebGL 2 (no storage buffers, uniform blocks always).
		/// </summary>
		public static GpuBufferApiSupport Of(GraphicsDeviceType api, bool webGL)
		{
			switch (api)
			{
				case GraphicsDeviceType.OpenGLES3:
					// WebGL 2 has no storage buffers and always has uniform blocks (16 KB minimum). OpenGL ES 3.0 has no
					// storage buffers, 3.1 has them in compute only (Mali has none in vertex shaders), and Unity reports no
					// constant buffer offsets on some 3.0 drivers (the S4's Adreno 320).
					return webGL
						? new GpuBufferApiSupport(ApiSupport.Never, ApiSupport.Always, ApiSupport.Maybe)
						: Unknown;
				case GraphicsDeviceType.OpenGLCore:
					// Uniform blocks since 3.1; storage buffers from 4.3 (macOS stops at 4.1).
					return new GpuBufferApiSupport(ApiSupport.Maybe, ApiSupport.Always, ApiSupport.Maybe);
				case GraphicsDeviceType.Vulkan:
					// Uniform buffers with dynamic offsets always, 16 KB minimum range; 4 storage buffers per stage minimum.
					return new GpuBufferApiSupport(ApiSupport.Maybe, ApiSupport.Always, ApiSupport.Maybe);
				case GraphicsDeviceType.Direct3D11:
					// Constant buffers are exactly 4096 rows (64 KB); feature level 10 hardware has no vertex structured buffers.
					return new GpuBufferApiSupport(ApiSupport.Maybe, ApiSupport.Always, ApiSupport.Always);
				case GraphicsDeviceType.Direct3D12:
					// Feature level 11 minimum: structured buffers in every stage, 64 KB constant buffer views.
					return new GpuBufferApiSupport(ApiSupport.Always, ApiSupport.Always, ApiSupport.Always);
				case GraphicsDeviceType.Metal:
					// Buffers in every stage; the window size Unity reports there is unverified.
					return new GpuBufferApiSupport(ApiSupport.Always, ApiSupport.Always, ApiSupport.Maybe);
#if UNITY_2023_1_OR_NEWER
				case GraphicsDeviceType.WebGPU:
					// 64 KB uniform bindings by default; compatibility mode may have no storage buffers in vertex shaders.
					return new GpuBufferApiSupport(ApiSupport.Maybe, ApiSupport.Always, ApiSupport.Always);
#endif
				default:
					// Switch, consoles and APIs added later: unknown, keep everything.
					return Unknown;
			}
		}

		/// <summary>
		/// Structured buffers in vertex shaders, at least <see cref="GpuBufferTypes.StructuredBuffersNeeded"/>.
		/// </summary>
		public readonly ApiSupport Structured;

		/// <summary>
		/// Constant buffers bound at offsets, with at least the 16 KB window.
		/// </summary>
		public readonly ApiSupport Constant;

		/// <summary>
		/// The 64 KB constant buffer window (only read where <see cref="Constant"/> isn't Never).
		/// </summary>
		public readonly ApiSupport LargeConstantWindow;

		public GpuBufferApiSupport(ApiSupport structured, ApiSupport constant, ApiSupport largeConstantWindow)
		{
			Structured = structured;
			Constant = constant;
			LargeConstantWindow = largeConstantWindow;
		}
	}
}

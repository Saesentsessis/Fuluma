namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// How the light data reaches the spot light shader (<see cref="FulumaRenderFeature.GpuBufferType"/>). The type in use
	/// is <see cref="FulumaRenderFeature.ActiveGpuBufferType"/>.
	/// </summary>
	public enum GpuBufferType
	{
		/// <summary>
		/// The faster type the device supports, by graphics API (URP's own rule for its light data): constant buffers on
		/// OpenGL ES 3, OpenGL Core and Switch, where they are usually faster even when structured buffers exist;
		/// structured buffers everywhere else. Each falls back to the other when the device doesn't support it.
		/// </summary>
		Auto = 0,

		/// <summary>
		/// Structured buffers (SSBOs) whenever the device supports them in vertex shaders, else constant buffers.
		/// </summary>
		PreferStructured = 1,

		/// <summary>
		/// Constant (uniform) buffers only, bound in windows of 16 or 64 KB: draws split every few hundred to two thousand
		/// lights, and a camera's clip boxes share one window. Nothing draws where the device doesn't support binding them.
		/// </summary>
		Constant = 2
	}
}

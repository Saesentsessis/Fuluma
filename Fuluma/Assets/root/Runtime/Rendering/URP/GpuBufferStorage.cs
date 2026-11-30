namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// The light data storage a <see cref="GpuBufferType"/> resolved to on this device
	/// (<see cref="FulumaRenderFeature.ActiveGpuBufferType"/>).
	/// </summary>
	public enum GpuBufferStorage
	{
		/// <summary>
		/// None: the device supports no storage the setting allows, or no instancing, or the pass isn't created. Nothing
		/// draws, and the pass logs why.
		/// </summary>
		None = 0,

		/// <summary>
		/// Structured buffers (SSBOs) read in the vertex shader.
		/// </summary>
		Structured = 1,

		/// <summary>
		/// Constant (uniform) buffers bound in windows per draw.
		/// </summary>
		Constant = 2
	}
}

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// Whether every device of a graphics API has a capability (<see cref="GpuBufferApiSupport"/>): only what the API's
	/// specification guarantees is <see cref="Never"/> or <see cref="Always"/>.
	/// </summary>
	internal enum ApiSupport
	{
		/// <summary>
		/// No device of the API has it.
		/// </summary>
		Never = 0,

		/// <summary>
		/// Some devices have it: only <c>SystemInfo</c> on the device tells.
		/// </summary>
		Maybe = 1,

		/// <summary>
		/// Every device of the API has it.
		/// </summary>
		Always = 2
	}
}

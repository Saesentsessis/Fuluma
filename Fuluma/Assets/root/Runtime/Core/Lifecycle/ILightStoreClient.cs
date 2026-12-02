namespace Saesentsessis.Fuluma.Core.Lifecycle
{
	/// <summary>
	/// Something that keeps lights registered in a <see cref="LightStore"/> and can register them again
	/// after the stores were released.
	/// </summary>
	internal interface ILightStoreClient
	{
		/// <summary>
		/// Re-registers if the current handle is dead. Must be a no-op when the registration is still alive.
		/// </summary>
		void RestoreRegistration();

		/// <summary>
		/// The client's place in <see cref="FulumaLifecycle"/>'s client list plus one (0: not in it), kept by the list:
		/// adding and removing a client are O(1), with no search.
		/// </summary>
		int LifecycleSlot { get; set; }
	}
}

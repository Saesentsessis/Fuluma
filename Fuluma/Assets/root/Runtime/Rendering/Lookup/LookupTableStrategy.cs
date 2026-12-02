namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// How the point light lookup table array grows and shrinks with the light profiles in use. The array holds one slice
	/// per profile some light uses (the render feature's Scattering settings count as one); a profile no light has used for
	/// the feature's Light Profile Release Delay loses its slice. Changing the slice count recreates the array: kept slices
	/// are copied over on the GPU (rebaked where the device can't copy textures), new ones are baked.
	/// </summary>
	public enum LookupTableStrategy
	{
		/// <summary>
		/// The slice count doubles when the array is full (1, 2, 4, 8, ...), and freed slices are kept for the next profiles,
		/// so lights picking new profiles rarely recreate the array. It shrinks, to the next power of two above the slices in
		/// use, only once a quarter or less of it is in use, so a light switching profiles back and forth at a boundary doesn't
		/// rebuild it each time. Up to about twice the memory of <see cref="LeastMemory"/>.
		/// </summary>
		FewerRebuilds = 0,

		/// <summary>
		/// The array holds exactly the slices in use: it is recreated whenever a profile gains its first light or loses its
		/// slice. The least memory, the most rebuilds.
		/// </summary>
		LeastMemory = 1
	}
}

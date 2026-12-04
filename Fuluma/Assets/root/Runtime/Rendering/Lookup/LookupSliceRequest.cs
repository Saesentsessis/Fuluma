using System.Collections.Generic;
using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// One slice a consumer needs.
	/// </summary>
	internal struct LookupSliceRequest
	{
		public LookupTable Table;

		/// <summary>
		/// Who asks (<see cref="LookupTableRegistry"/>'s consumer ID) and for what (the consumer's own index, e.g. a
		/// profile index): a slice with this one asker whose key changes is re-keyed and rebaked in place.
		/// </summary>
		public int Consumer;

		public int Role;
		public LookupSliceKey Key;

		/// <summary>
		/// The profile behind <see cref="Key"/> (null: the Scattering settings), for the slice's description.
		/// </summary>
		public LightProfile Profile;

		/// <summary>
		/// Seconds the slice is kept once nothing asks for it.
		/// </summary>
		public float ReleaseDelay;
	}
}

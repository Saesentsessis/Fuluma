using Saesentsessis.Fuluma.Rendering.Lookup;
using UnityEngine;

namespace Saesentsessis.Fuluma.Editor.Lookup
{
	/// <summary>
	/// One profile choice: the profile (null: none, the Scattering settings), the shown name and its preview (may be null).
	/// </summary>
	internal readonly struct LightProfileSearchEntry
	{
		public readonly LightProfile Profile;
		public readonly string Name;
		public readonly Texture2D Preview;

		public LightProfileSearchEntry(LightProfile profile, string name, Texture2D preview)
		{
			Profile = profile;
			Name = name;
			Preview = preview;
		}
	}
}

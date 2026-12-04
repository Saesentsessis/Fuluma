using System;
using System.Collections.Generic;
using UnityEditor.Experimental.GraphView;
using UnityEngine;

namespace Saesentsessis.Fuluma.Editor.Lookup
{
	/// <summary>
	/// One profile choice: the index a light stores, the shown name and its preview (may be null).
	/// </summary>
	internal readonly struct LightProfileSearchEntry
	{
		public readonly int Index;
		public readonly string Name;
		public readonly Texture2D Preview;

		public LightProfileSearchEntry(int index, string name, Texture2D preview)
		{
			Index = index;
			Name = name;
			Preview = preview;
		}
	}
}

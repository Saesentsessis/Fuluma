using System;
using System.Collections.Generic;
using Saesentsessis.Fuluma.Rendering.Lookup;
using UnityEditor.Experimental.GraphView;
using UnityEngine;

namespace Saesentsessis.Fuluma.Editor.Lookup
{
	/// <summary>
	/// The light profile picker's searchable list (Unity's search window, as Add Component uses): one entry per profile
	/// asset, each with its table preview as the icon. Picking one calls back with that profile (null: none).
	/// </summary>
	/// <remarks>
	/// One instance per field, reused: <see cref="Set"/> before each <c>SearchWindow.Open</c>.
	/// </remarks>
	internal sealed class LightProfileSearchWindow : ScriptableObject, ISearchWindowProvider
	{
		private static readonly GUIContent Header = new("Light Profile");

		private LightProfileSearchEntry[] _entries = Array.Empty<LightProfileSearchEntry>();
		private Action<LightProfile> _picked;

		/// <summary>
		/// The entries to list and what a pick calls.
		/// </summary>
		public LightProfileSearchWindow Set(LightProfileSearchEntry[] entries, Action<LightProfile> picked)
		{
			_entries = entries ?? Array.Empty<LightProfileSearchEntry>();
			_picked = picked;
			return this;
		}

		List<SearchTreeEntry> ISearchWindowProvider.CreateSearchTree(SearchWindowContext context)
		{
			var tree = new List<SearchTreeEntry>(_entries.Length + 1) { new SearchTreeGroupEntry(Header) };
			for (var i = 0; i < _entries.Length; i++)
				tree.Add(new SearchTreeEntry(new GUIContent(_entries[i].Name, _entries[i].Preview)) { level = 1, userData = i });

			return tree;
		}

		bool ISearchWindowProvider.OnSelectEntry(SearchTreeEntry searchTreeEntry, SearchWindowContext context)
		{
			if (searchTreeEntry.userData is not int index || index < 0 || index >= _entries.Length)
				return false;

			_picked?.Invoke(_entries[index].Profile);
			return true;
		}
	}
}

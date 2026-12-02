using System;
using System.Collections.Generic;
using UnityEditor.Experimental.GraphView;
using UnityEngine;

namespace Saesentsessis.Fuluma.Editor.Lookup
{
	/// <summary>
	/// The light profile picker's searchable list (Unity's search window, as Add Component uses): one entry per profile,
	/// each with its table preview as the icon and its profile index as the entry's data. Picking one calls back with that
	/// index.
	/// </summary>
	/// <remarks>
	/// One instance per drawer, reused: <see cref="Set"/> before each <c>SearchWindow.Open</c>.
	/// </remarks>
	internal sealed class LightProfileSearchWindow : ScriptableObject, ISearchWindowProvider
	{
		private static readonly GUIContent Header = new("Light Profile");

		private Entry[] _entries = Array.Empty<Entry>();
		private Action<int> _picked;

		/// <summary>
		/// The entries to list (copied by the caller: the drawer refills its own list while the window is open) and what
		/// a pick calls.
		/// </summary>
		public LightProfileSearchWindow Set(Entry[] entries, Action<int> picked)
		{
			_entries = entries ?? Array.Empty<Entry>();
			_picked = picked;
			return this;
		}

		List<SearchTreeEntry> ISearchWindowProvider.CreateSearchTree(SearchWindowContext context)
		{
			var tree = new List<SearchTreeEntry>(_entries.Length + 1) { new SearchTreeGroupEntry(Header) };
			foreach (var entry in _entries)
				tree.Add(new SearchTreeEntry(new GUIContent(entry.Name, entry.Preview)) { level = 1, userData = entry.Index });

			return tree;
		}

		bool ISearchWindowProvider.OnSelectEntry(SearchTreeEntry searchTreeEntry, SearchWindowContext context)
		{
			if (searchTreeEntry.userData is not int index)
				return false;

			_picked?.Invoke(index);
			return true;
		}

		/// <summary>
		/// One profile choice: the index a light stores, the shown name and its preview (may be null).
		/// </summary>
		internal readonly struct Entry
		{
			public readonly int Index;
			public readonly string Name;
			public readonly Texture2D Preview;

			public Entry(int index, string name, Texture2D preview)
			{
				Index = index;
				Name = name;
				Preview = preview;
			}
		}
	}
}

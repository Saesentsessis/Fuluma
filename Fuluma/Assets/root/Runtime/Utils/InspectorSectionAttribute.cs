using System;

namespace Saesentsessis.Fuluma.Utils
{
	/// <summary>
	/// Starts a foldable section of an Inspector drawn by the Editor's sectioned editor (the render feature's, for one) at the
	/// field it marks: that field and the ones after it, up to the next section, go under one header. Not a <c>PropertyAttribute</c>, so it
	/// draws nothing by itself (a <c>[Header]</c> would repeat the section's title inside it).
	/// </summary>
	[AttributeUsage(AttributeTargets.Field)]
	internal sealed class InspectorSectionAttribute : Attribute
	{
		public InspectorSectionAttribute(string title, bool expandedByDefault = false)
		{
			Title = title;
			ExpandedByDefault = expandedByDefault;
		}

		/// <summary>
		/// The section's header.
		/// </summary>
		public string Title { get; }

		/// <summary>
		/// Whether the section is open until the user folds it.
		/// </summary>
		public bool ExpandedByDefault { get; }
	}
}

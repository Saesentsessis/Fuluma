namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// The classes <see cref="LightClassJob{TLight}"/> orders a region by: every clip class (<see cref="ClipClasses"/>),
	/// each split by the light profile's flag (point lights: a two-color gradient; spot lights: profiled).
	/// </summary>
	internal static class LightClasses
	{
		/// <summary>
		/// Unflagged and flagged.
		/// </summary>
		public const int FlagCount = 2;

		public const int Count = ClipClasses.Count * FlagCount;

		/// <summary>
		/// A class's position in a region: clip class first, then unflagged (0) before flagged (1).
		/// </summary>
		public static int Key(int clipClass, bool flagged) => clipClass * FlagCount + (flagged ? 1 : 0);
	}
}

namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// The classes <see cref="LightClassJob{TLight}"/> orders a region by: every clip class (<see cref="ClipClasses"/>),
	/// each split by the light profile's flag. Point lights: 0 monochrome, 1 two-color gradient. Spot lights:
	/// 0 unprofiled, <see cref="Profiled"/>, <see cref="ProfiledTwoColor"/>.
	/// </summary>
	internal static class LightClasses
	{
		/// <summary>
		/// Flag values per clip class.
		/// </summary>
		public const int FlagCount = 3;

		public const int Count = ClipClasses.Count * FlagCount;

		/// <summary>
		/// Spot lights' flags: profiled (drawn through the lookup table), and profiled with a two-color gradient.
		/// </summary>
		public const int Profiled = 1;
		public const int ProfiledTwoColor = 2;

		/// <summary>
		/// A class's position in a region: clip class first, then the flag (0 first).
		/// </summary>
		public static int Key(int clipClass, int flag) => clipClass * FlagCount + flag;

		/// <summary>
		/// <see cref="Key(int, int)"/> with flag 0 or 1.
		/// </summary>
		public static int Key(int clipClass, bool flagged) => Key(clipClass, flagged ? 1 : 0);
	}
}

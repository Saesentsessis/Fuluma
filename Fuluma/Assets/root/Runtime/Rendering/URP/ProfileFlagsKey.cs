using System;

namespace Saesentsessis.Fuluma.Rendering.URP
{
	/// <summary>
	/// Everything a light pass's per-slot profile classes and remap are computed from: while a camera's key equals the
	/// last one, the pass skips its loops over the store's profile slots.
	/// </summary>
	/// <remarks>
	/// The store's usage key covers which slots the light type uses, its table version which object each slot holds,
	/// <see cref="Lookup.LightProfile.ChangeCount"/> every profile edit (colors, curves, anisotropy) and destroy, the
	/// table layouts which slices exist (a class waiting for its slice), the pass's settings the rest.
	/// </remarks>
	internal struct ProfileFlagsKey : IEquatable<ProfileFlagsKey>
	{
		/// <summary>
		/// The store's <c>SpotLightProfileUsageKey</c> or <c>PointLightProfileUsageKey</c>.
		/// </summary>
		public long Usage;

		/// <summary>
		/// The store's <c>ProfileTableVersion</c> and <c>ProfileSlotRange</c>.
		/// </summary>
		public int TableVersion;
		public int SlotRange;

		/// <summary>
		/// <see cref="Lookup.LightProfile.ChangeCount"/>.
		/// </summary>
		public int ProfileChanges;

		/// <summary>
		/// The layout versions of the chord and colored tables the pass draws through (-1 without one).
		/// </summary>
		public int ChordLayout;
		public int ColoredLayout;

		/// <summary>
		/// The pass's own settings that change the classes or the slices: its profile bits, the falloff, the color space.
		/// </summary>
		public int Settings;

		public readonly bool Equals(ProfileFlagsKey other)
			=> Usage == other.Usage && TableVersion == other.TableVersion && SlotRange == other.SlotRange &&
			   ProfileChanges == other.ProfileChanges && ChordLayout == other.ChordLayout &&
			   ColoredLayout == other.ColoredLayout && Settings == other.Settings;

		public override readonly bool Equals(object obj) => obj is ProfileFlagsKey other && Equals(other);

		public override readonly int GetHashCode()
			=> HashCode.Combine(Usage, TableVersion, SlotRange, ProfileChanges, ChordLayout, ColoredLayout, Settings);
	}
}

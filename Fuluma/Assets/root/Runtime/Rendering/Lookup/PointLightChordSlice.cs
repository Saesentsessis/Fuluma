using System;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// What one slice of the point light chord table array is baked from: the light model (always: the anisotropy and,
	/// for now, the render feature's falloff and lamp), and the <see cref="LightProfile"/> it stands for, if any, with the
	/// profile's version when the slice was described (a changed profile rebakes its slice).
	/// </summary>
	internal readonly struct PointLightChordSlice : IEquatable<PointLightChordSlice>
	{
		public readonly PointLightChordModel Model;

		/// <summary>
		/// The profile, or null for the feature's own Scattering settings (slice 0, and list entries left empty).
		/// </summary>
		public readonly LightProfile Profile;

		public readonly int ProfileVersion;

		public PointLightChordSlice(in PointLightChordModel model, LightProfile profile)
		{
			Model = model;
			Profile = profile;
			ProfileVersion = profile != null ? profile.Version : 0;
		}

		/// <summary>
		/// What the slice is really baked from: the profile's source, or the model when there is no profile or a Raw
		/// Table profile has no texture.
		/// </summary>
		public LightProfileSource Source
		{
			get
			{
				if (Profile == null)
					return LightProfileSource.Model;

				var source = Profile.Source;
				return source == LightProfileSource.RawTable && Profile.RawTable == null ? LightProfileSource.Model : source;
			}
		}

		public bool Equals(PointLightChordSlice other)
			=> Model == other.Model && ReferenceEquals(Profile, other.Profile) && ProfileVersion == other.ProfileVersion;

		public override bool Equals(object obj) => obj is PointLightChordSlice other && Equals(other);

		public override int GetHashCode() => HashCode.Combine(Model, Profile != null ? Profile.GetHashCode() : 0, ProfileVersion);
	}
}

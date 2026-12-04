using System;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Utils;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// Which slice of a table (<see cref="LookupTable"/>): the light profile's identity (<see cref="UnityObjectId.None"/>:
	/// a feature's Scattering settings) and the model its slice is baked for. Consumers asking for equal keys share the
	/// slice. A profile's edits (its version) are not part of it: they rebake the slice in place.
	/// </summary>
	internal readonly struct LookupSliceKey : IEquatable<LookupSliceKey>
	{
		public readonly UnityObjectId Profile;
		public readonly float Anisotropy;
		public readonly DistanceFalloff Falloff;
		public readonly LampGlare Glare;

		public LookupSliceKey(UnityObjectId profile, float anisotropy, DistanceFalloff falloff, LampGlare glare)
		{
			Profile = profile;
			Anisotropy = PointLightChordTable.ClampAnisotropy(anisotropy);
			Falloff = falloff;
			Glare = glare;
		}

		public bool Equals(LookupSliceKey other)
			=> Profile == other.Profile && Anisotropy == other.Anisotropy && Falloff == other.Falloff && Glare == other.Glare;

		public override bool Equals(object obj) => obj is LookupSliceKey other && Equals(other);

		public override int GetHashCode() => HashCode.Combine(Profile, Anisotropy, (int)Falloff, (int)Glare);

		public override string ToString() => $"{(Profile.IsNone ? "settings" : "profile")} g {Anisotropy}, {Falloff}, {Glare}";
	}
}

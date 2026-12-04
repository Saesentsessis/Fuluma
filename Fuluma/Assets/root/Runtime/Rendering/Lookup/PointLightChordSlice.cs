using System;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// What one slice of the point light chord table array is baked from: the light model (always: the anisotropy and,
	/// for now, the render feature's falloff and lamp), and the <see cref="LightProfile"/> it stands for, if any, with the
	/// profile's versions of what the slice is baked from when it was described (a change there rebakes the slice; the
	/// profile's colors are no part of it).
	/// </summary>
	internal readonly struct PointLightChordSlice : IEquatable<PointLightChordSlice>
	{
		public readonly PointLightChordModel Model;

		/// <summary>
		/// The profile, or null for the feature's own Scattering settings (slice 0, and list entries left empty).
		/// </summary>
		public readonly LightProfile Profile;

		/// <summary>
		/// The profile's <see cref="LightProfile.TableVersion"/>.
		/// </summary>
		public readonly int ProfileVersion;

		/// <summary>
		/// A colored slice's <see cref="LightProfile.GradientVersion"/> (0 for a chord slice).
		/// </summary>
		public readonly int GradientVersion;

		/// <summary>
		/// A slice of the colored table array (<see cref="LookupTableKind.PointColored"/>, a profile with a two-color gradient):
		/// the chord integral (RG) and the integral with the profile's Blend weight inside it (BA), from the profile's source
		/// and the composed radial weight (<see cref="LightProfile.SampleGradientWeight"/>), or from its two raw tables.
		/// </summary>
		public readonly bool Colored;

		public PointLightChordSlice(in PointLightChordModel model, LightProfile profile, bool colored = false)
		{
			Model = model;
			Profile = profile;
			ProfileVersion = profile != null ? profile.TableVersion : 0;
			Colored = colored && profile != null;
			GradientVersion = Colored ? profile.GradientVersion : 0;
		}

		/// <summary>
		/// What the slice is really baked from: the profile's source, or the model when there is no profile or a Raw
		/// Table profile has no texture. A colored slice is resampled (<see cref="LightProfileSource.RawTable"/>) only when its
		/// profile has both raw tables; otherwise its chord half integrates the model or the curve, its Blend-weighted half the
		/// composed weight.
		/// </summary>
		public LightProfileSource Source
		{
			get
			{
				if (Profile == null)
					return LightProfileSource.Model;

				var source = Profile.Source;
				if (source != LightProfileSource.RawTable)
					return source;

				return Profile.RawTable == null || (Colored && Profile.RawGradientTable == null) ? LightProfileSource.Model : source;
			}
		}

		/// <summary>
		/// Whether an integrated slice needs its rows of the curves texture: a Curve profile's radial profile, and every
		/// colored slice's composed Blend weight.
		/// </summary>
		public bool UsesCurves => Source == LightProfileSource.Curve || (Colored && Source != LightProfileSource.RawTable);

		/// <summary>
		/// The texture a <see cref="LightProfileSource.RawTable"/> slice resamples: the profile's raw table.
		/// </summary>
		public UnityEngine.Texture2D RawTexture => Profile != null ? Profile.RawTable : null;

		/// <summary>
		/// A colored <see cref="LightProfileSource.RawTable"/> slice's second texture: the profile's raw gradient table.
		/// </summary>
		public UnityEngine.Texture2D RawGradientTexture => Colored ? Profile.RawGradientTable : null;

		/// <summary>
		/// A <see cref="LightProfileSource.Curve"/> slice's radial weight: the profile's curve.
		/// </summary>
		public void SampleCurve(Span<float> destination) => Profile.SampleRadialProfile(destination);

		/// <summary>
		/// A colored slice's Blend-weighted radial weight (<see cref="LightProfile.SampleGradientWeight"/>).
		/// </summary>
		public void SampleGradientCurve(Span<float> destination) => Profile.SampleGradientWeight(destination, Model);

		public bool Equals(PointLightChordSlice other)
			=> Model == other.Model && ReferenceEquals(Profile, other.Profile) && ProfileVersion == other.ProfileVersion &&
			   Colored == other.Colored && GradientVersion == other.GradientVersion;

		public override bool Equals(object obj) => obj is PointLightChordSlice other && Equals(other);

		public override int GetHashCode()
			=> HashCode.Combine(Model, Profile != null ? Profile.GetHashCode() : 0, ProfileVersion, Colored, GradientVersion);
	}
}

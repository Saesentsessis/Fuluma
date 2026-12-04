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
		/// A gradient slice's <see cref="LightProfile.GradientVersion"/> (0 for a chord slice).
		/// </summary>
		public readonly int GradientVersion;

		/// <summary>
		/// A slice of the gradient table array (<see cref="LightProfileColorMode.TwoColorGradient"/>): the integral with the
		/// profile's Blend weight inside it, from the composed radial weight (<see cref="LightProfile.SampleGradientWeight"/>)
		/// or the profile's <see cref="LightProfile.RawGradientTable"/>.
		/// </summary>
		public readonly bool Gradient;

		public PointLightChordSlice(in PointLightChordModel model, LightProfile profile, bool gradient = false)
		{
			Model = model;
			Profile = profile;
			ProfileVersion = profile != null ? profile.TableVersion : 0;
			Gradient = gradient && profile != null;
			GradientVersion = Gradient ? profile.GradientVersion : 0;
		}

		/// <summary>
		/// What the slice is really baked from: the profile's source, or the model when there is no profile or a Raw
		/// Table profile has no texture. A gradient slice is a Curve bake of the composed weight, or its Raw Table profile's
		/// gradient texture.
		/// </summary>
		public LightProfileSource Source
		{
			get
			{
				if (Profile == null)
					return LightProfileSource.Model;

				var source = Profile.Source;
				if (Gradient)
					return source == LightProfileSource.RawTable && Profile.RawGradientTable != null ? LightProfileSource.RawTable : LightProfileSource.Curve;

				return source == LightProfileSource.RawTable && Profile.RawTable == null ? LightProfileSource.Model : source;
			}
		}

		/// <summary>
		/// The texture a <see cref="LightProfileSource.RawTable"/> slice resamples: the profile's raw table, or its gradient
		/// table for a gradient slice.
		/// </summary>
		public UnityEngine.Texture2D RawTexture => Profile == null ? null : Gradient ? Profile.RawGradientTable : Profile.RawTable;

		/// <summary>
		/// A <see cref="LightProfileSource.Curve"/> slice's radial weight: the profile's curve, or the gradient's composed
		/// weight (<see cref="LightProfile.SampleGradientWeight"/>).
		/// </summary>
		public void SampleCurve(Span<float> destination)
		{
			if (Gradient)
				Profile.SampleGradientWeight(destination, Model);
			else
				Profile.SampleRadialProfile(destination);
		}

		public bool Equals(PointLightChordSlice other)
			=> Model == other.Model && ReferenceEquals(Profile, other.Profile) && ProfileVersion == other.ProfileVersion &&
			   Gradient == other.Gradient && GradientVersion == other.GradientVersion;

		public override bool Equals(object obj) => obj is PointLightChordSlice other && Equals(other);

		public override int GetHashCode()
			=> HashCode.Combine(Model, Profile != null ? Profile.GetHashCode() : 0, ProfileVersion, Gradient, GradientVersion);
	}
}

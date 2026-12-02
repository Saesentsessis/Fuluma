using System;
using Saesentsessis.Fuluma.Rendering.URP;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// What a point light chord table is baked for (<see cref="PointLightChordTable"/>): the feature's scattering
	/// settings that change the integral. Equal models give the same table, so the table is rebaked only when this changes.
	/// </summary>
	internal readonly struct PointLightChordModel : IEquatable<PointLightChordModel>
	{
		/// <summary>
		/// Henyey-Greenstein's mean cosine, 0 (isotropic) to <see cref="PointLightChordTable.MaxAnisotropy"/>.
		/// </summary>
		public readonly float Anisotropy;

		public readonly DistanceFalloff Falloff;
		public readonly LampGlare Glare;

		/// <summary>
		/// The table's column layout (<see cref="PointLightLookupAccuracy"/>).
		/// </summary>
		public readonly PointLightLookupAccuracy Columns;

		/// <param name="anisotropy">Clamped to 0 to <see cref="PointLightChordTable.MaxAnisotropy"/>.</param>
		/// <param name="columns"><see cref="Columns"/>.</param>
		public PointLightChordModel(float anisotropy, DistanceFalloff falloff, LampGlare glare,
			PointLightLookupAccuracy columns = PointLightLookupAccuracy.FastAngleColumns)
		{
			Anisotropy = PointLightChordTable.ClampAnisotropy(anisotropy);
			Falloff = falloff;
			Glare = glare;
			Columns = columns;
		}

		/// <summary>
		/// URP's falloff window (1 - (d^2/r^2)^2)^2 instead of the range-scaled (1 - d^2/r^2)^2.
		/// </summary>
		public bool UnityFalloff => Falloff == DistanceFalloff.Unity;

		/// <summary>
		/// The point lamp (no source radius) instead of the lamp padded by FULUMA_SOURCE_RADIUS.
		/// </summary>
		public bool PointLamp => Glare == LampGlare.Point;

		public static bool operator ==(PointLightChordModel left, PointLightChordModel right) => left.Equals(right);

		public static bool operator !=(PointLightChordModel left, PointLightChordModel right) => left.Equals(right) == false;

		public bool Equals(PointLightChordModel other)
			=> Anisotropy == other.Anisotropy && Falloff == other.Falloff && Glare == other.Glare && Columns == other.Columns;

		public override bool Equals(object obj) => obj is PointLightChordModel other && Equals(other);

		public override int GetHashCode() => HashCode.Combine(Anisotropy, (int)Falloff, (int)Glare, (int)Columns);

		public override string ToString() => $"g {Anisotropy}, {Falloff} falloff, {Glare} glare, {Columns}";
	}
}

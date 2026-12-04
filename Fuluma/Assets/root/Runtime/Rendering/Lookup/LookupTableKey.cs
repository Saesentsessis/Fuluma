using System;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// Which table of the registry (<see cref="LookupTableRegistry"/>): consumers with equal keys share one texture. The
	/// baking type is not part of it (it doesn't change the content): it is the table's policy, the best any consumer asks
	/// for.
	/// </summary>
	internal readonly struct LookupTableKey : IEquatable<LookupTableKey>
	{
		public readonly LookupTableKind Kind;

		/// <summary>
		/// Rows (clamped, <see cref="PointLightChordTable.ClampRows"/>); columns are twice that.
		/// </summary>
		public readonly int Rows;

		/// <summary>
		/// The column layout (<see cref="PointLightLookupAccuracy"/>).
		/// </summary>
		public readonly PointLightLookupAccuracy Columns;

		public LookupTableKey(LookupTableKind kind, int rows, PointLightLookupAccuracy columns)
		{
			Kind = kind;
			Rows = PointLightChordTable.ClampRows(rows);
			Columns = columns;
		}

		public bool Equals(LookupTableKey other) => Kind == other.Kind && Rows == other.Rows && Columns == other.Columns;

		public override bool Equals(object obj) => obj is LookupTableKey other && Equals(other);

		public override int GetHashCode() => HashCode.Combine((int)Kind, Rows, (int)Columns);

		public override string ToString() => $"{Kind} {Rows} rows, {Columns}";
	}
}

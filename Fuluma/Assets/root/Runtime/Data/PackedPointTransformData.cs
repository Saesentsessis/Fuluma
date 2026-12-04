using System;
using System.Runtime.InteropServices;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Data
{
	/// <summary>
	/// GPU layout of one fake point light's placement: world position and range. A point light needs no direction, so the
	/// range takes the place <see cref="PackedTransformData"/> gives a spot light's axis; the record is also the light's
	/// bounding sphere.
	/// </summary>
	[StructLayout(LayoutKind.Sequential, Size = Size)]
	internal struct PackedPointTransformData : IEquatable<PackedPointTransformData>
	{
		/// <summary>
		/// Size of the struct in bytes, on the CPU and the GPU.
		/// </summary>
		public const int Size = 16;

		/// <summary>
		/// World position of the light.
		/// </summary>
		public float3 Position;     // 12 B

		/// <summary>
		/// Range in world units (<see cref="PointLightData.Range"/>).
		/// </summary>
		public float Range;         //  4 B

		/// <inheritdoc/>
		public bool Equals(PackedPointTransformData other)
		{
			return Position.Equals(other.Position) && Range.Equals(other.Range);
		}

		/// <inheritdoc/>
		public override bool Equals(object obj)
		{
			return obj is PackedPointTransformData other && Equals(other);
		}

		/// <inheritdoc/>
		public override int GetHashCode()
		{
			return HashCode.Combine(Position, Range);
		}
	}
}

using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace Saesentsessis.Fuluma.Data
{
	/// <summary>
	/// Authoring parameters of one fake point light. Packed into <see cref="PackedPointLightData"/> (color and intensity)
	/// and <see cref="PackedPointTransformData"/> (position and range) for the GPU.
	/// </summary>
	[Serializable, StructLayout(LayoutKind.Sequential)]
	public struct PointLightData : IEquatable<PointLightData>
	{
		/// <summary>
		/// Sensible starting values (C# structs can't have field initializers).
		/// </summary>
		public static PointLightData Default => new()
		{
			Color = new Color32(255, 255, 255, 255),
			Intensity = 1f,
			Range = 5f
		};

		/// <summary>
		/// Light color. Alpha is an extra 0..1 intensity multiplier.
		/// </summary>
		[Tooltip("Light color. Alpha is an extra 0..1 intensity multiplier.")]
		public Color32 Color;

		/// <summary>
		/// HDR brightness, stored as a half on the GPU.
		/// </summary>
		[Tooltip("HDR brightness (stored as a half on the GPU).")]
		[Min(0f)] public float Intensity;

		/// <summary>
		/// Range: distance from the light at which it fades to zero and the volume ends.
		/// </summary>
		[Tooltip("Range: distance from the light at which it fades to zero and the volume ends.")]
		[Min(0f)] public float Range;

		public bool Equals(PointLightData other)
		{
			return Color.Equals(other.Color) && Intensity.Equals(other.Intensity) && Range.Equals(other.Range);
		}

		public override bool Equals(object obj)
		{
			return obj is PointLightData other && Equals(other);
		}

		public override int GetHashCode()
		{
			return HashCode.Combine(Color, Intensity, Range);
		}

		public static bool operator ==(PointLightData left, PointLightData right)
		{
			return left.Equals(right);
		}

		public static bool operator !=(PointLightData left, PointLightData right)
		{
			return !left.Equals(right);
		}
	}
}

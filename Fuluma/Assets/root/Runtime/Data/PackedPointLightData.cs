using System;
using System.Runtime.InteropServices;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Data
{
	/// <summary>
	/// GPU layout of one fake point light's parameters (its range lives in <see cref="PackedPointTransformData"/>).
	/// </summary>
	/// <remarks>
	/// 4 + 2 + 2 = 8 B. Radiance = rgb * <see cref="Intensity"/> * (a / 255).
	/// </remarks>
	[StructLayout(LayoutKind.Sequential, Size = Size)]
	internal struct PackedPointLightData : IEquatable<PackedPointLightData>
	{
		/// <summary>
		/// Size of the struct in bytes, on the CPU and the GPU.
		/// </summary>
		public const int Size = 8;

		/// <summary>
		/// RGBA8 in raw <see cref="UnityEngine.Color32"/> byte order: R in the lowest byte (0xAABBGGRR). A is an
		/// intensity multiplier.
		/// </summary>
		public uint PackedColor;    //  4 B

		/// <summary>
		/// HDR brightness.
		/// </summary>
		public half Intensity;      //  2 B

		/// <summary>
		/// Unused, 0. Kept for a softness setting (an inner radius as a fraction of the range), still being designed.
		/// </summary>
		public half Reserved;       //  2 B

		/// <inheritdoc/>
		public bool Equals(PackedPointLightData other)
		{
			return PackedColor == other.PackedColor && Intensity.value == other.Intensity.value
			                                       && Reserved.value == other.Reserved.value;
		}

		/// <inheritdoc/>
		public override bool Equals(object obj)
		{
			return obj is PackedPointLightData other && Equals(other);
		}

		/// <inheritdoc/>
		public override int GetHashCode()
		{
			return HashCode.Combine(PackedColor, Intensity.value, Reserved.value);
		}
	}
}

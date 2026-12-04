using System;
using System.Runtime.InteropServices;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Data
{
	/// <summary>
	/// GPU layout of one fake point light's parameters (its range lives in <see cref="PackedPointTransformData"/>).
	/// </summary>
	/// <remarks>
	/// 4 + 2 + 2 + 4 + 4 = 16 B (the last 8 B spare, for authoring data still to come; the constant-buffer records carry
	/// the clip box references there). Radiance = rgb *
	/// <see cref="Intensity"/> * (a / 255).
	/// </remarks>
	[StructLayout(LayoutKind.Sequential, Size = Size)]
	internal struct PackedPointLightData : IEquatable<PackedPointLightData>, IProfiledLightData
	{
		/// <summary>
		/// Size of the struct in bytes, on the CPU and the GPU.
		/// </summary>
		public const int Size = 16;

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
		/// The light's profile: its slice of the chord lookup table array (<see cref="PointLightData.Profile"/>). Next to
		/// <see cref="Intensity"/>, so the last 8 B stay free in one piece.
		/// </summary>
		public ushort Profile;      //  2 B

		/// <summary>
		/// Unused, 0: room for authoring data. The constant-buffer records put the light's clip box references here
		/// (<c>PointLightRecords</c>), so authoring data added here must move them.
		/// </summary>
		public uint Spare0;         //  4 B

		/// <summary>
		/// Unused, 0, like <see cref="Spare0"/>.
		/// </summary>
		public uint Spare1;         //  4 B

		ushort IProfiledLightData.Profile => Profile;

		/// <inheritdoc/>
		public bool Equals(PackedPointLightData other)
		{
			return PackedColor == other.PackedColor && Intensity.value == other.Intensity.value && Profile == other.Profile
			       && Spare0 == other.Spare0 && Spare1 == other.Spare1;
		}

		/// <inheritdoc/>
		public override bool Equals(object obj)
		{
			return obj is PackedPointLightData other && Equals(other);
		}

		/// <inheritdoc/>
		public override int GetHashCode()
		{
			return HashCode.Combine(PackedColor, Intensity.value, Profile, Spare0, Spare1);
		}
	}
}

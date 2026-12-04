using System.Runtime.InteropServices;

namespace Saesentsessis.Fuluma.Data
{
	/// <summary>
	/// The authoring data of one light of any type, in shared memory: as large as the largest member (every member starts
	/// at offset 0). It doesn't record which member is in use: the caller knows the light's type (its
	/// <see cref="Core.LightHandle"/>'s, or its own), and reading another member reinterprets the same bytes.
	/// </summary>
	/// <remarks>
	/// A new light type adds its data struct as one more field at offset 0 and an implicit conversion. Every member must be
	/// unmanaged (no references), as the explicit layout requires.
	/// </remarks>
	[StructLayout(LayoutKind.Explicit)]
	public struct UnionLightData
	{
		/// <summary>
		/// The data of a spot light (<see cref="Core.FakeLightType.Spot"/>).
		/// </summary>
		[FieldOffset(0)] public SpotLightData Spot;

		/// <summary>
		/// The data of a point light (<see cref="Core.FakeLightType.Point"/>).
		/// </summary>
		[FieldOffset(0)] public PointLightData Point;

		public static implicit operator UnionLightData(SpotLightData spot) => new() { Spot = spot };

		public static implicit operator UnionLightData(PointLightData point) => new() { Point = point };
	}
}

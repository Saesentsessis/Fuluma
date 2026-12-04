using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Unity.Mathematics;
using UnityEngine;

namespace Saesentsessis.Fuluma.Data
{
	/// <summary>
	/// World placement of a fake light or clip box: position and rotation, no scale. Packed into
	/// <see cref="PackedTransformData"/> for the GPU.
	/// </summary>
	[Serializable, StructLayout(LayoutKind.Sequential)]
	public struct Placement
	{
		/// <summary>
		/// The current world position and rotation of <paramref name="transform"/>.
		/// </summary>
		internal static Placement From(Transform transform)
		{
			transform.GetPositionAndRotation(out var position, out var rotation);
			return new Placement { Position = position, Rotation = rotation };
		}

		/// <summary>
		/// World position (the apex of a spot light).
		/// </summary>
		[Tooltip("World position (the apex of a spot light).")]
		public Vector3 Position;

		// Pads Position to 16 bytes.
		private float _padding;

		/// <summary>
		/// World rotation. A spot light shines along its +z axis; its roll around that axis is ignored. Normalized by the
		/// store while <c>ENABLE_FULUMA_ROTATION_NORMALIZATION</c> is defined (the default; Tools > Saesentsessis > Fuluma >
		/// Normalize Rotations): a rotation built by hand, interpolated without normalizing or read from saved data may not
		/// be unit length, and a longer or shorter quaternion turns the light's axis (and a clip box's) the wrong way.
		/// </summary>
		[Tooltip("World rotation. A spot light shines along its +z axis; roll around that axis is ignored.")]
		public Quaternion Rotation;

		/// <summary>
		/// Local-to-world matrix of the placement (unit scale).
		/// </summary>
		internal readonly float4x4 ToMatrix() => float4x4.TRS(Position, UnitRotation, new float3(1f));

		/// <summary>
		/// <see cref="Rotation"/> as the store uses it, for the GPU and for culling alike: normalized while
		/// <c>ENABLE_FULUMA_ROTATION_NORMALIZATION</c> is defined (a zero rotation becomes the identity, +z), else as given
		/// (the caller guarantees unit length). One rsqrt per placement written to the store, and per dynamic spot light per
		/// frame (<c>PackDynamicTransformsJob</c>).
		/// </summary>
		internal readonly quaternion UnitRotation
		{
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get
			{
#if ENABLE_FULUMA_ROTATION_NORMALIZATION
				return math.normalizesafe((quaternion)Rotation, quaternion.identity);
#else
				return Rotation;
#endif
			}
		}
	}
}
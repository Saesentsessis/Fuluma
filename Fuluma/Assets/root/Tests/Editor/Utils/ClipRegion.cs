using Saesentsessis.Fuluma.Data;
using Unity.Mathematics;
using UnityEngine;

namespace Saesentsessis.Fuluma.Tests.Editor.Utils
{
	/// <summary>
	/// A clipped light's region for the brute-force references, as the shader defines it: inside any keep box (anywhere
	/// when there is none) and outside every subtract box, with each box packed exactly as the store packs it.
	/// </summary>
	/// <remarks>
	/// The boxes are packed once, when the region is made: the references test millions of points per comparison, and
	/// packing per point (a matrix inverse each) made the clip box render tests take 6 to 32 s each. Unmanaged, so the
	/// Burst brute-force jobs (<see cref="BruteForceGlow"/>) use the very same test. <c>default</c> is the unlimited region.
	/// </remarks>
	internal readonly struct ClipRegion
	{
		/// <summary>
		/// Boxes a light can reference (<c>PackedClipBoxReferences</c> holds four).
		/// </summary>
		public const int MaxBoxes = 4;

		private readonly PackedClipBoxData _box0, _box1, _box2, _box3;

		/// <summary>
		/// Bit i set: box i is a keep box (else a subtract box).
		/// </summary>
		private readonly int _keepMask;

		private readonly int _count;

		private ClipRegion(PackedClipBoxData box0, PackedClipBoxData box1, PackedClipBoxData box2, PackedClipBoxData box3,
			int keepMask, int count)
		{
			_box0 = box0;
			_box1 = box1;
			_box2 = box2;
			_box3 = box3;
			_keepMask = keepMask;
			_count = count;
		}

		/// <summary>
		/// The region of a light referencing <paramref name="boxes"/> (at most <see cref="MaxBoxes"/>; none: unlimited).
		/// </summary>
		public static ClipRegion From((Matrix4x4 placement, ClipBoxData box, ClipBoxRole role)[] boxes)
		{
			if (boxes == null || boxes.Length == 0)
				return default;

			Debug.Assert(boxes.Length <= MaxBoxes, $"A light references at most {MaxBoxes} clip boxes.");

			var packed = new PackedClipBoxData[MaxBoxes];
			var keepMask = 0;
			for (var i = 0; i < boxes.Length; i++)
			{
				packed[i] = boxes[i].box.Pack(boxes[i].placement);
				if (boxes[i].role == ClipBoxRole.Keep)
					keepMask |= 1 << i;
			}

			return new ClipRegion(packed[0], packed[1], packed[2], packed[3], keepMask, boxes.Length);
		}

		/// <summary>
		/// Whether the region has boxes at all (otherwise every point is in it).
		/// </summary>
		public bool IsClipped => _count > 0;

		/// <summary>
		/// Whether <paramref name="point"/> (world space) lies in the light's region.
		/// </summary>
		public bool Contains(float3 point)
		{
			var hasKeep = false;
			var inKeep = false;

			for (var i = 0; i < _count; i++)
			{
				var inside = Box(i).Contains(point);
				if ((_keepMask & (1 << i)) != 0)
				{
					hasKeep = true;
					inKeep |= inside;
				}
				else if (inside)
				{
					return false;
				}
			}

			return hasKeep == false || inKeep;
		}

		private PackedClipBoxData Box(int index) => index switch
		{
			0 => _box0,
			1 => _box1,
			2 => _box2,
			_ => _box3
		};
	}
}

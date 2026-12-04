using Saesentsessis.Fuluma.Data;

namespace Saesentsessis.Fuluma.Rendering.Culling
{
	/// <summary>
	/// The clip classes lights draw by, each with the shader variant made for it, in this order: no clip boxes, one box,
	/// one keep and one subtract box, two keep boxes, two subtract boxes, then the rest (three or four boxes). Culling orders
	/// each visible-light region by class (<see cref="LightClassJob{TLight}"/>).
	/// </summary>
	internal static class ClipClasses
	{
		public const int NoBoxes = 0;
		public const int OneBox = 1;
		public const int KeepMinusSubtract = 2;
		public const int TwoKeeps = 3;
		public const int TwoSubtracts = 4;
		public const int General = 5;
		public const int Count = 6;

		/// <summary>
		/// The clip class (<see cref="NoBoxes"/> to <see cref="General"/>) of a light with these references. References are
		/// packed from slot 0 on (removals compact them), so an unused slot ends the list.
		/// </summary>
		public static int Of(in PackedClipBoxReferences references)
		{
			var first = references.Slots01 & 0xFFFFu;
			var second = references.Slots01 >> 16;

			if (first == PackedClipBoxReferences.None)
				return NoBoxes;

			if (second == PackedClipBoxReferences.None)
				return OneBox;

			if ((references.Slots23 & 0xFFFFu) != PackedClipBoxReferences.None)
				return General;

			var subtracts = ((first & PackedClipBoxReferences.SubtractBit) != 0 ? 1 : 0)
			                + ((second & PackedClipBoxReferences.SubtractBit) != 0 ? 1 : 0);
			return subtracts == 0 ? TwoKeeps : subtracts == 1 ? KeepMinusSubtract : TwoSubtracts;
		}
	}
}

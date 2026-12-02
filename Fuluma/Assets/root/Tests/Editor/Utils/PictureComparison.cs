using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Tests.Editor.Utils
{
	/// <summary>
	/// Numbers that compare two rendered light contributions of the same size.
	/// </summary>
	internal static class PictureComparison
	{
		/// <summary>
		/// The sum of every pixel's luminance: the picture's total glow.
		/// </summary>
		public static double TotalGlow(LightContribution picture)
		{
			var total = 0.0;
			for (var y = 0; y < picture.Size; y++)
			for (var x = 0; x < picture.Size; x++)
				total += TestImages.Luminance(picture.Pixel(x, y));

			return total;
		}

		/// <summary>
		/// The sum over every pixel and color channel of the absolute difference, weighted like luminance: comparable
		/// with <see cref="TotalGlow"/>, but differences of opposite sign in two channels don't cancel.
		/// </summary>
		public static double AbsoluteDifference(LightContribution a, LightContribution b)
		{
			var total = 0.0;
			for (var y = 0; y < a.Size; y++)
			for (var x = 0; x < a.Size; x++)
			{
				var pa = a.Pixel(x, y);
				var pb = b.Pixel(x, y);
				total += 0.2126 * math.abs(pa.r - pb.r) + 0.7152 * math.abs(pa.g - pb.g) + 0.0722 * math.abs(pa.b - pb.b);
			}

			return total;
		}

		/// <summary>
		/// <see cref="AbsoluteDifference"/> as a fraction of the reference's <see cref="TotalGlow"/> (0 when both pictures
		/// are black; infinite when only the reference is).
		/// </summary>
		public static double RelativeDifference(LightContribution reference, LightContribution test)
		{
			var difference = AbsoluteDifference(reference, test);
			var glow = TotalGlow(reference);
			if (glow > 0.0)
				return difference / glow;

			return difference > 0.0 ? double.PositiveInfinity : 0.0;
		}
	}
}

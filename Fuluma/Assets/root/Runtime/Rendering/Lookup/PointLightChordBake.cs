using Unity.Collections;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// The steps every CPU bake of the chord table (<see cref="PointLightChordTable"/>) shares; one Burst job per column
	/// layout holds only that layout's span, its x-to-u mapping and its walk along the nodes
	/// (<see cref="PointLightAngleColumnsBakeJob"/>, <see cref="PointLightAsinhColumnsBakeJob"/>,
	/// <see cref="PointLightLogColumnsBakeJob"/>, <see cref="PointLightSqrtColumnsBakeJob"/>).
	/// </summary>
	/// <remarks>
	/// A row is the cumulative integral of window^2 * Henyey-Greenstein phase over the airlight angle
	/// (<see cref="PointLightChordIntegrand"/>), from the chord's start to each column (x), and from its end (y: the row's
	/// total minus x, subtracted in double before the rounding to half). Double precision, integrated in the column
	/// coordinate x (-1 to 1): the integrand times dphi/dx, Simpson's rule with <see cref="SegmentIntervals"/> intervals
	/// between neighbouring columns. Checked against a fine reference up to g = 0.9 (<c>PointLightChordTableTests</c>).
	/// </remarks>
	internal static class PointLightChordBake
	{
		/// <summary>
		/// Simpson intervals per column segment (FULUMA_SEGMENT_INTERVALS in the GPU bake).
		/// </summary>
		public const int SegmentIntervals = 32;

		/// <summary>
		/// The step in x between two nodes of a row of <paramref name="columns"/> columns.
		/// </summary>
		public static double NodeStep(int columns) => 2.0 / (columns - 1) / SegmentIntervals;

		/// <summary>
		/// The intervals of a whole row: one more node than this, the first at x = -1, the last at x = 1, x = 0 at half.
		/// </summary>
		public static int Intervals(int columns) => (columns - 1) * SegmentIntervals;

		/// <summary>
		/// x at node <paramref name="node"/> (from the node's index, not summed steps: no drift), at most 1.
		/// </summary>
		public static double NodeX(int node, double step) => math.min(-1.0 + node * step, 1.0);

		/// <summary>
		/// Integrates one row along <paramref name="walk"/> (one value per node, from x = -1) and writes its two channels.
		/// </summary>
		public static void IntegrateRow<TWalk>(ref TWalk walk, in PointLightChordIntegrand integrand, NativeArray<half2> table, int row,
			int columns)
			where TWalk : struct, IPointLightChordColumnWalk
		{
			var step = NodeStep(columns);

			// The row's cumulative values in double, for the second channel once the total is known.
			var cumulatives = new NativeArray<double>(columns, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
			var cumulative = 0.0;
			cumulatives[0] = 0.0;

			var previous = walk.Next(integrand);
			for (var column = 1; column < columns; column++)
			{
				var sum = previous;
				for (var node = 1; node <= SegmentIntervals; node++)
				{
					var value = walk.Next(integrand);
					sum += value * (node == SegmentIntervals ? 1.0 : (node & 1) == 1 ? 4.0 : 2.0);
					previous = value;
				}

				cumulative += sum * step / 3.0;
				cumulatives[column] = cumulative;
			}

			for (var column = 0; column < columns; column++)
			{
				var fromStart = cumulatives[column];
				table[row * columns + column] = new half2(new half((float)fromStart), new half((float)(cumulative - fromStart)));
			}
		}

		/// <summary>
		/// A row without glow: a chord layout's ray grazing the sphere (the last row) has no chord.
		/// </summary>
		public static void ClearRow(NativeArray<half2> table, int row, int columns)
		{
			for (var column = 0; column < columns; column++)
				table[row * columns + column] = default;
		}
	}
}

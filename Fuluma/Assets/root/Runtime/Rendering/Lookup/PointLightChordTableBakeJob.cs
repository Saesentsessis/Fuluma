using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// Bakes the point light chord table (<see cref="PointLightChordTable"/>), one row per iteration: the cumulative
	/// integral of window^2 * Henyey-Greenstein phase over the airlight angle, from -90 degrees to each column's angle.
	/// </summary>
	/// <remarks>
	/// Double precision, Simpson's rule over the segment between two neighbouring columns, with the nodes and weights of
	/// <see cref="PointLightChordTableNodesJob"/> (shared by every row), four nodes at a time. The columns are uniform in
	/// tan(phi / 2), so a segment of the default table is under 0.025 rad. Checked against a 4000-interval reference up to
	/// g = 0.9 (<c>PointLightChordTableTests</c>).
	/// </remarks>
	[BurstCompile]
	internal struct PointLightChordTableBakeJob : IJobParallelFor
	{
		public int Columns;
		public int Rows;
		public PointLightChordModel Model;

		[ReadOnly] public NativeArray<double4> Tangents;
		[ReadOnly] public NativeArray<double4> Weights;

		/// <summary>
		/// Row-major, <see cref="Columns"/> per row; each iteration writes its own row.
		/// </summary>
		[NativeDisableParallelForRestriction, WriteOnly] public NativeArray<half> Table;

		public void Execute(int row)
		{
			var distance = PointLightChordTable.RowToDistance(row, Rows);
			var h2 = distance * distance;

			// The same padding as the shader (FulumaMakePointConstants), in range units.
			var paddedH2 = Model.PointLamp
				? math.max(h2, PointLightChordTable.PointLampMinH * PointLightChordTable.PointLampMinH)
				: h2 + PointLightChordTable.SourceRadius * PointLightChordTable.SourceRadius;
			var paddedH = math.sqrt(paddedH2);

			double g = Model.Anisotropy;
			var phase = new double3(1.0 - g * g, 1.0 + g * g, 2.0 * g);
			var unityFalloff = Model.UnityFalloff;
			var henyeyGreenstein = g > 0.0;

			var cumulative = 0.0;
			Table[row * Columns] = half.zero;

			for (var column = 1; column < Columns; column++)
			{
				var start = (column - 1) * PointLightChordTableNodesJob.VectorsPerSegment;
				var sum = double4.zero;
				for (var vector = 0; vector < PointLightChordTableNodesJob.VectorsPerSegment; vector++)
				{
					var s = paddedH * Tangents[start + vector];
					var d2 = h2 + s * s;
					var window = math.saturate(1.0 - math.select(d2, d2 * d2, unityFalloff));
					var value = window * window;

					if (henyeyGreenstein)
					{
						// x^1.5 as x * sqrt(x): a general pow costs several times as much.
						var cosine = -s * math.rsqrt(math.max(d2, 1e-24));
						var denominator = phase.y - phase.z * cosine;
						value *= phase.x / (denominator * math.sqrt(denominator));
					}

					sum += Weights[start + vector] * value;
				}

				cumulative += math.csum(sum);
				Table[row * Columns + column] = new half((float)cumulative);
			}
		}
	}
}

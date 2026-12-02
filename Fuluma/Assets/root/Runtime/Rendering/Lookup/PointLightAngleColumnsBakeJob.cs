using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// Bakes the chord table's angle columns (<see cref="PointLightLookupAccuracy.FastAngleColumns"/>), one row per
	/// iteration: x = tan(phi / 2), the same for every row. Shared steps: <see cref="PointLightChordBake"/>.
	/// </summary>
	[BurstCompile]
	internal struct PointLightAngleColumnsBakeJob : IJobParallelFor
	{
		public int Columns;
		public int Rows;
		public PointLightChordModel Model;

		/// <summary>
		/// A <see cref="LightProfileSource.Curve"/> profile's radial profile (<see cref="PointLightChordIntegrand"/>), or
		/// empty.
		/// </summary>
		[ReadOnly] public NativeArray<float> Curve;

		[NativeDisableParallelForRestriction, WriteOnly] public NativeArray<half2> Table;

		public PointLightAngleColumnsBakeJob(int rows, int columns, in PointLightChordModel model, NativeArray<float> curve,
			NativeArray<half2> table)
		{
			Columns = columns;
			Rows = rows;
			Model = model;
			Curve = curve;
			Table = table;
		}

		/// <summary>
		/// u = tan(phi) = 2x / (1 - x^2) at <paramref name="x"/> = tan(phi / 2), and dphi/dx = 2 / (1 + x^2); false at
		/// x = +-1 (phi = +-90 degrees: u is infinite, past the sphere).
		/// </summary>
		public static bool ToU(double x, out double u, out double dPhiDx)
		{
			dPhiDx = 2.0 / (1.0 + x * x);
			var denominator = 1.0 - x * x;
			u = denominator > 0.0 ? 2.0 * x / denominator : 0.0;
			return denominator > 0.0;
		}

		/// <summary>
		/// x = tan(phi / 2) of <paramref name="u"/> = tan(phi), without trigonometry.
		/// </summary>
		public static double ToColumn(double u) => u / (1.0 + math.sqrt(1.0 + u * u));

		public void Execute(int row)
		{
			var integrand = new PointLightChordIntegrand(PointLightChordTable.RowToDistance(row, Rows), Model, Curve);
			var walk = new Walk(PointLightChordBake.NodeStep(Columns));
			PointLightChordBake.IntegrateRow(ref walk, integrand, Table, row, Columns);
		}

		private struct Walk : IPointLightChordColumnWalk
		{
			private readonly double _step;
			private int _node;

			public Walk(double step)
			{
				_step = step;
				_node = 0;
			}

			public double Next(in PointLightChordIntegrand integrand)
			{
				var x = PointLightChordBake.NodeX(_node++, _step);
				return ToU(x, out var u, out var dPhiDx) ? integrand.Evaluate(u, dPhiDx) : 0.0;
			}
		}
	}
}

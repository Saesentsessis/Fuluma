using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// Bakes the chord table's asinh columns (<see cref="PointLightLookupAccuracy.AccurateChordColumns"/>), one row per
	/// iteration: each row spans its own chord, u = k sinh(x span), span = asinh(u_b / k), u_b the sphere's edge,
	/// k = <see cref="PointLightChordTable.ColumnSoftness"/>. Shared steps: <see cref="PointLightChordBake"/>.
	/// </summary>
	/// <remarks>
	/// sinh and cosh of x * span from one exp per row and a geometric recurrence: no transcendental per node.
	/// </remarks>
	[BurstCompile]
	internal struct PointLightAsinhColumnsBakeJob : IJobParallelFor
	{
		/// <summary>
		/// The row's column span from its edge u_b (<see cref="PointLightChordTable.ChordEdge"/>): asinh(u_b / k).
		/// </summary>
		public static double Span(double edge) => PointLightChordTable.Asinh(edge / PointLightChordTable.ColumnSoftness);

		/// <summary>
		/// u = k sinh(x span), and dphi/dx = k span cosh(x span) / (1 + u^2).
		/// </summary>
		public static double ToU(double x, double span, out double dPhiDx)
		{
			const double k = PointLightChordTable.ColumnSoftness;
			var u = k * math.sinh(x * span);
			dPhiDx = k * span * math.cosh(x * span) / (1.0 + u * u);
			return u;
		}

		/// <summary>
		/// x = asinh(u / k) / span, clamped to -1 to 1.
		/// </summary>
		public static double ToColumn(double u, double span)
			=> span > 0.0 ? math.clamp(PointLightChordTable.Asinh(u / PointLightChordTable.ColumnSoftness) / span, -1.0, 1.0) : 0.0;

		public int Columns;
		public int Rows;
		public PointLightChordModel Model;

		/// <summary>
		/// A <see cref="LightProfileSource.Curve"/> profile's radial profile (<see cref="PointLightChordIntegrand"/>), or
		/// empty.
		/// </summary>
		[ReadOnly] public NativeArray<float> Curve;

		[NativeDisableParallelForRestriction, WriteOnly] public NativeArray<half2> Table;

		public PointLightAsinhColumnsBakeJob(int rows, int columns, in PointLightChordModel model, NativeArray<float> curve,
			NativeArray<half2> table)
		{
			Columns = columns;
			Rows = rows;
			Model = model;
			Curve = curve;
			Table = table;
		}

		public void Execute(int row)
		{
			var h = PointLightChordTable.RowToDistance(row, Rows);
			var span = Span(PointLightChordTable.ChordEdge(h, Model.PointLamp));
			if (span <= 0.0)
			{
				PointLightChordBake.ClearRow(Table, row, Columns);
				return;
			}

			var walk = new Walk(span, PointLightChordBake.NodeStep(Columns));
			PointLightChordBake.IntegrateRow(ref walk, new PointLightChordIntegrand(h, Model, Curve), Table, row, Columns);
		}

		/// <summary>
		/// e = exp(x span) and its inverse, from x = -1, one step's factor per node.
		/// </summary>
		private struct Walk : IPointLightChordColumnWalk
		{
			private readonly double _halfKSpan;
			private readonly double _step;
			private readonly double _stepInverse;
			private double _e;
			private double _eInverse;

			public Walk(double span, double step)
			{
				_halfKSpan = 0.5 * PointLightChordTable.ColumnSoftness * span;
				_step = math.exp(step * span);
				_stepInverse = 1.0 / _step;
				_e = math.exp(-span);
				_eInverse = 1.0 / _e;
			}

			public double Next(in PointLightChordIntegrand integrand)
			{
				var u = 0.5 * PointLightChordTable.ColumnSoftness * (_e - _eInverse);
				var value = integrand.Evaluate(u, _halfKSpan * (_e + _eInverse) / (1.0 + u * u));
				_e *= _step;
				_eInverse *= _stepInverse;
				return value;
			}
		}
	}
}

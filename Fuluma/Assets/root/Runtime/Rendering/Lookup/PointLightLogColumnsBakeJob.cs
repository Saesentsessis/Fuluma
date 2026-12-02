using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// Bakes the chord table's log columns (<see cref="PointLightLookupAccuracy.LogChordColumns"/>), one row per
	/// iteration: each row spans its own chord, u = sign(x) k (exp(|x| span) - 1), span = log(1 + u_b / k), u_b the
	/// sphere's edge, k = <see cref="PointLightChordTable.ColumnSoftness"/>. Shared steps:
	/// <see cref="PointLightChordBake"/>.
	/// </summary>
	/// <remarks>
	/// exp(|x| span) from one exp per row and a geometric recurrence (shrinking up to x = 0, a node, then growing): no
	/// transcendental per node.
	/// </remarks>
	[BurstCompile]
	internal struct PointLightLogColumnsBakeJob : IJobParallelFor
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

		public PointLightLogColumnsBakeJob(int rows, int columns, in PointLightChordModel model, NativeArray<float> curve,
			NativeArray<half2> table)
		{
			Columns = columns;
			Rows = rows;
			Model = model;
			Curve = curve;
			Table = table;
		}

		/// <summary>
		/// The row's column span from its edge u_b (<see cref="PointLightChordTable.ChordEdge"/>): log(1 + u_b / k).
		/// </summary>
		public static double Span(double edge) => math.log(1.0 + edge / PointLightChordTable.ColumnSoftness);

		/// <summary>
		/// u = sign(x) k (exp(|x| span) - 1), and dphi/dx = k span exp(|x| span) / (1 + u^2).
		/// </summary>
		public static double ToU(double x, double span, out double dPhiDx)
		{
			const double k = PointLightChordTable.ColumnSoftness;
			var grow = math.exp(math.abs(x) * span);
			var u = math.sign(x) * k * (grow - 1.0);
			dPhiDx = k * span * grow / (1.0 + u * u);
			return u;
		}

		/// <summary>
		/// x = sign(u) log(1 + |u| / k) / span, clamped to -1 to 1.
		/// </summary>
		public static double ToColumn(double u, double span)
			=> span > 0.0
				? math.clamp(math.sign(u) * math.log(1.0 + math.abs(u) / PointLightChordTable.ColumnSoftness) / span, -1.0, 1.0)
				: 0.0;

		public void Execute(int row)
		{
			var h = PointLightChordTable.RowToDistance(row, Rows);
			var span = Span(PointLightChordTable.ChordEdge(h, Model.PointLamp));
			if (span <= 0.0)
			{
				PointLightChordBake.ClearRow(Table, row, Columns);
				return;
			}

			var walk = new Walk(span, PointLightChordBake.NodeStep(Columns), PointLightChordBake.Intervals(Columns) / 2);
			PointLightChordBake.IntegrateRow(ref walk, new PointLightChordIntegrand(h, Model, Curve), Table, row, Columns);
		}

		/// <summary>
		/// grow = exp(|x| span), from x = -1: one step's inverse per node up to x = 0 (node <c>middle</c>), then one step.
		/// </summary>
		private struct Walk : IPointLightChordColumnWalk
		{
			private readonly double _kSpan;
			private readonly double _step;
			private readonly double _stepInverse;
			private readonly int _middle;
			private double _grow;
			private int _node;

			public Walk(double span, double step, int middle)
			{
				_kSpan = PointLightChordTable.ColumnSoftness * span;
				_step = math.exp(step * span);
				_stepInverse = 1.0 / _step;
				_middle = middle;
				_grow = math.exp(span);
				_node = 0;
			}

			public double Next(in PointLightChordIntegrand integrand)
			{
				var before = _node < _middle;
				var u = (before ? -PointLightChordTable.ColumnSoftness : PointLightChordTable.ColumnSoftness) * (_grow - 1.0);
				var value = integrand.Evaluate(u, _kSpan * _grow / (1.0 + u * u));
				_grow *= before ? _stepInverse : _step;
				_node++;
				return value;
			}
		}
	}
}

using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// Bakes the chord table's sqrt columns (<see cref="PointLightLookupAccuracy.SqrtChordColumns"/>), one row per
	/// iteration: each row spans its own chord, u = sign(x) u_b x^2 (x = sqrt(s / half chord)), u_b the sphere's edge.
	/// Shared steps: <see cref="PointLightChordBake"/>.
	/// </summary>
	[BurstCompile]
	internal struct PointLightSqrtColumnsBakeJob : IJobParallelFor
	{
		/// <summary>
		/// The row's column span: its edge u_b itself (<see cref="PointLightChordTable.ChordEdge"/>).
		/// </summary>
		public static double Span(double edge) => edge;

		/// <summary>
		/// u = sign(x) span x^2, and dphi/dx = 2 span |x| / (1 + u^2).
		/// </summary>
		public static double ToU(double x, double span, out double dPhiDx)
		{
			var u = math.sign(x) * span * x * x;
			dPhiDx = 2.0 * span * math.abs(x) / (1.0 + u * u);
			return u;
		}

		/// <summary>
		/// x = sign(u) sqrt(|u| / span), clamped to -1 to 1.
		/// </summary>
		public static double ToColumn(double u, double span)
			=> span > 0.0 ? math.clamp(math.sign(u) * math.sqrt(math.abs(u) / span), -1.0, 1.0) : 0.0;

		public int Columns;
		public int Rows;
		public PointLightChordModel Model;

		/// <summary>
		/// A <see cref="LightProfileSource.Curve"/> profile's radial profile (<see cref="PointLightChordIntegrand"/>), or
		/// empty.
		/// </summary>
		[ReadOnly] public NativeArray<float> Curve;

		[NativeDisableParallelForRestriction, WriteOnly] public NativeArray<half2> Table;

		public PointLightSqrtColumnsBakeJob(int rows, int columns, in PointLightChordModel model, NativeArray<float> curve,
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

		private struct Walk : IPointLightChordColumnWalk
		{
			private readonly double _span;
			private readonly double _step;
			private int _node;

			public Walk(double span, double step)
			{
				_span = span;
				_step = step;
				_node = 0;
			}

			public double Next(in PointLightChordIntegrand integrand)
			{
				var u = ToU(PointLightChordBake.NodeX(_node++, _step), _span, out var dPhiDx);
				return integrand.Evaluate(u, dPhiDx);
			}
		}
	}
}

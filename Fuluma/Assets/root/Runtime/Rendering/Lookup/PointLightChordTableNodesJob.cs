using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// The integration nodes every row of a chord table shares (<see cref="PointLightChordTableBakeJob"/>): per column
	/// segment, tan(phi) of its Simpson nodes and their weights (step / 3 x 1, 4, 2, ..., 4, 1), padded with zero weights to
	/// <see cref="VectorsPerSegment"/> <c>double4</c>s. Only the angle axis is in them, so they are computed once per bake
	/// instead of once per row, and the rows need no trigonometry.
	/// </summary>
	[BurstCompile]
	internal struct PointLightChordTableNodesJob : IJob
	{
		/// <summary>
		/// Simpson intervals per column segment (even); <c>FULUMA_SEGMENT_INTERVALS</c> in the GPU bake.
		/// </summary>
		public const int SegmentIntervals = 32;

		/// <summary>
		/// <c>double4</c>s per segment: <see cref="SegmentIntervals"/> + 1 nodes, padded to a multiple of 4.
		/// </summary>
		public const int VectorsPerSegment = (SegmentIntervals + 1 + 3) / 4;

		public int Columns;

		/// <summary>
		/// tan(phi) of the nodes; (Columns - 1) x <see cref="VectorsPerSegment"/>, segment j - 1 between columns j - 1 and j.
		/// </summary>
		[WriteOnly] public NativeArray<double4> Tangents;

		/// <summary>
		/// The nodes' Simpson weights, laid out as <see cref="Tangents"/>; 0 for the padding.
		/// </summary>
		[WriteOnly] public NativeArray<double4> Weights;

		public void Execute()
		{
			var previousPhi = PointLightChordTable.ColumnToAngle(0, Columns);
			for (var column = 1; column < Columns; column++)
			{
				var phi = PointLightChordTable.ColumnToAngle(column, Columns);
				var step = (phi - previousPhi) / SegmentIntervals;
				var start = (column - 1) * VectorsPerSegment;

				for (var vector = 0; vector < VectorsPerSegment; vector++)
				{
					double4 tangents = default;
					double4 weights = default;
					for (var lane = 0; lane < 4; lane++)
					{
						var node = vector * 4 + lane;
						if (node > SegmentIntervals)
							continue;

						// At +-90 degrees tan is huge and finite: the window is 0 there.
						tangents[lane] = math.tan(previousPhi + node * step);
						var simpson = node == 0 || node == SegmentIntervals ? 1.0 : (node & 1) == 1 ? 4.0 : 2.0;
						weights[lane] = simpson * step / 3.0;
					}

					Tangents[start + vector] = tangents;
					Weights[start + vector] = weights;
				}

				previousPhi = phi;
			}
		}
	}
}

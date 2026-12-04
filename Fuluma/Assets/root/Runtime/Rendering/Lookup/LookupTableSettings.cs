using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// A render feature's Lookup Table settings, as a consumer pass needs them (<see cref="LookupTableRegistry"/>): which
	/// table (rows, column layout), how it is baked and with which shaders, how slices come and go.
	/// </summary>
	internal readonly struct LookupTableSettings
	{
		public readonly int Rows;
		public readonly PointLightLookupAccuracy Columns;
		public readonly LookupTableBaking Baking;
		public readonly LookupTableStrategy Strategy;

		/// <summary>
		/// Seconds a slice nothing asks for is kept.
		/// </summary>
		public readonly float ReleaseDelay;

		public readonly ComputeShader Compute;
		public readonly Shader RasterShader;

		public LookupTableSettings(int rows, PointLightLookupAccuracy columns, LookupTableBaking baking, LookupTableStrategy strategy,
			float releaseDelay, ComputeShader compute, Shader rasterShader)
		{
			Rows = PointLightChordTable.ClampRows(rows);
			Columns = columns;
			Baking = baking;
			Strategy = strategy;
			ReleaseDelay = releaseDelay;
			Compute = compute;
			RasterShader = rasterShader;
		}
	}
}

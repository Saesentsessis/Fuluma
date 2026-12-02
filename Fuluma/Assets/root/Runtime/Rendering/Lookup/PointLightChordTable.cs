using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// The point light's pre-integrated chord table, which every point light draws through: for a ray
	/// at distance h from the lamp, <c>Q(h, phi)</c> = the integral of window^2 * phase over the airlight angle from -90
	/// degrees to phi, in units of the light's range (one table serves every range). A chord's glow is
	/// <c>scale / H * (Q(h, phi1) - Q(h, phi0))</c>: two fetches. Study: docs/dev/LookupTextures.md.
	/// </summary>
	/// <remarks>
	/// Two channels: R accumulates from -90 degrees, G from +90 degrees (G = the row's total - R). The shader subtracts in
	/// the channel whose values are smaller at that chord: a small difference of two large 16-bit values loses its digits
	/// (a camera inside a forward-scattering light looking away from the lamp saw rings and black pixels where R alone
	/// was 10-1000% off; see docs/dev/LookupTextures.md, "Two-sided table").
	/// </remarks>
	/// <remarks>
	/// Axes: row = sqrt(h / range) (uniform; dense near the lamp, where the glow changes fastest). Columns, x from -1 to 1
	/// (<see cref="ColumnToU"/>), in one of four layouts (<see cref="PointLightLookupAccuracy"/>, the model's
	/// <see cref="PointLightChordModel.Columns"/>), each baked by its own job (<see cref="PointLightChordBake"/>):
	/// <list type="bullet">
	/// <item>Angle columns (Fast): x = tan(phi / 2), the same for every row; the shader needs no transcendental per ray
	/// (<c>sinPhi / (1 + cosPhi)</c>). They crowd the outer half of rays passing near the lamp into 2-3 columns, so a
	/// camera inside a light looking away from it sees rings (90% off at 128 rows, the camera at 0.8 of the range).</item>
	/// <item>Chord columns: each row spans its own chord through the sphere, u = s / H the position along the ray in
	/// lamp-padded units, u_b the sphere's edge (<see cref="ChordEdge"/>), k = <see cref="ColumnSoftness"/>. Asinh
	/// (Accurate): x = asinh(u / k) / asinh(u_b / k). Log: x = sign(u) log(1 + |u| / k) / log(1 + u_b / k). Sqrt:
	/// x = sign(u) sqrt(|u| / u_b). Costs and accuracy: docs/dev/LookupTextures.md, "Per-row chord columns".</item>
	/// </list>
	/// RG16F, bilinear, clamp. The size is set by the rows; the table is always twice as wide. The constants here must
	/// match <c>FulumaLightConstants.hlsl</c>; the GPU bake (<c>FulumaPointChordTableIntegrand.hlsl</c>) and the shader
	/// repeat this file's axes.
	/// </remarks>
#if UNITY_6000_5_OR_NEWER
	// Immutable: constants.
	[NoAutoStaticsCleanup]
#endif
	internal static class PointLightChordTable
	{
		/// <summary>
		/// Rows of the default table: 128 rows x 256 columns (128 KB as RG16F).
		/// </summary>
		public const int Rows = 128;

		/// <summary>
		/// Columns of the default table (<see cref="ColumnsFor"/> of <see cref="Rows"/>).
		/// </summary>
		public const int Columns = 2 * Rows;

		public const int MinRows = 8;
		public const int MaxRows = 512;

		/// <summary>
		/// Largest Henyey-Greenstein mean cosine baked, as <c>FulumaSpotLightRenderPass.PhaseConstants</c> clamps it for the
		/// closed form.
		/// </summary>
		public const float MaxAnisotropy = 0.99f;

		/// <summary>
		/// FULUMA_SOURCE_RADIUS (FulumaLightConstants.hlsl): the lamp size in range units.
		/// </summary>
		public const double SourceRadius = 0.02;

		/// <summary>
		/// FULUMA_POINT_LAMP_MIN_H (FulumaLightConstants.hlsl).
		/// </summary>
		public const double PointLampMinH = 1.0e-4;

		/// <summary>
		/// FULUMA_POINT_CHORD_COLUMN_SOFTNESS (FulumaLightConstants.hlsl): k of the columns' asinh(u / k), in lamp-padded
		/// units (H). Of 0.25-8, 0.25 keeps random chords as accurate as tan(phi / 2) columns at 64 and 128 rows (larger k
		/// thins the columns at the closest point, where Henyey-Greenstein's phase turns: k 8 was 9x worse at g 0.6) and
		/// cuts a camera inside the light looking away from 90% to 2.2% off (128 rows, camera at 0.8 of the range).
		/// </summary>
		public const double ColumnSoftness = 0.25;

		/// <summary>
		/// The table's columns for a number of rows.
		/// </summary>
		public static int ColumnsFor(int rows) => 2 * rows;

		/// <summary>
		/// <paramref name="rows"/> limited to the supported range.
		/// </summary>
		public static int ClampRows(int rows) => math.clamp(rows, MinRows, MaxRows);

		/// <summary>
		/// <paramref name="anisotropy"/> limited to what the bakes take, 0 to <see cref="MaxAnisotropy"/>.
		/// </summary>
		public static float ClampAnisotropy(float anisotropy) => math.clamp(anisotropy, 0f, MaxAnisotropy);

		/// <summary>
		/// What the shader needs to address a table of <paramref name="rows"/> rows (texel centers): xy = column scale and
		/// offset, zw = row scale and offset, so <c>coordinate * scale + offset</c> for a coordinate in [0, 1].
		/// </summary>
		public static Vector4 ShaderScale(int rows)
		{
			var columns = ColumnsFor(rows);
			return new Vector4((columns - 1f) / columns, 0.5f / columns, (rows - 1f) / rows, 0.5f / rows);
		}

		/// <summary>
		/// The distance from the lamp (in range units) of a row.
		/// </summary>
		public static double RowToDistance(int row, int rows)
		{
			var coordinate = (double)row / (rows - 1);
			return coordinate * coordinate;
		}

		/// <summary>
		/// H at distance <paramref name="h"/> from the lamp (range units): padded by the lamp size, or kept above the point
		/// lamp's minimum, as the shader pads a ray.
		/// </summary>
		public static double PaddedH(double h, bool pointLamp)
			=> pointLamp ? math.max(h, PointLampMinH) : math.sqrt(h * h + SourceRadius * SourceRadius);

		/// <summary>
		/// u_b = sqrt(1 - h^2) / H: where a ray at distance <paramref name="h"/> from the lamp leaves the sphere, in u = s / H
		/// (0 for a ray grazing it, the last row).
		/// </summary>
		public static double ChordEdge(double h, bool pointLamp) => math.sqrt(math.max(1.0 - h * h, 0.0)) / PaddedH(h, pointLamp);

		/// <summary>
		/// A row's column span in a chord layout (each layout's bake job's <c>Span</c>); 0 for the angle columns and for a ray
		/// grazing the sphere (the last row).
		/// </summary>
		public static double ColumnSpan(double h, bool pointLamp, PointLightLookupAccuracy columns)
		{
			var edge = ChordEdge(h, pointLamp);
			return columns switch
			{
				PointLightLookupAccuracy.AccurateChordColumns => PointLightAsinhColumnsBakeJob.Span(edge),
				PointLightLookupAccuracy.LogChordColumns => PointLightLogColumnsBakeJob.Span(edge),
				PointLightLookupAccuracy.SqrtChordColumns => PointLightSqrtColumnsBakeJob.Span(edge),
				_ => 0.0
			};
		}

		/// <summary>
		/// The column coordinate x (-1 to 1) of a column.
		/// </summary>
		public static double ColumnToX(int column, int columns) => (double)column / (columns - 1) * 2.0 - 1.0;

		/// <summary>
		/// u = s / H at column coordinate <paramref name="x"/> in a row with column span <paramref name="span"/>
		/// (<see cref="ColumnSpan"/>), and dphi/dx there (phi = atan u): each layout's bake job's <c>ToU</c>. Angle columns at
		/// x = +-1: u = +-<see cref="double.MaxValue"/> (past the sphere).
		/// </summary>
		public static double ColumnToU(double x, double span, PointLightLookupAccuracy columns, out double dPhiDx)
		{
			switch (columns)
			{
				case PointLightLookupAccuracy.AccurateChordColumns:
					return PointLightAsinhColumnsBakeJob.ToU(x, span, out dPhiDx);
				case PointLightLookupAccuracy.LogChordColumns:
					return PointLightLogColumnsBakeJob.ToU(x, span, out dPhiDx);
				case PointLightLookupAccuracy.SqrtChordColumns:
					return PointLightSqrtColumnsBakeJob.ToU(x, span, out dPhiDx);
				default:
					return PointLightAngleColumnsBakeJob.ToU(x, out var u, out dPhiDx) ? u : math.sign(x) * double.MaxValue;
			}
		}

		/// <summary>
		/// The column coordinate x (-1 to 1, clamped) of u = s / H in a row with column span <paramref name="span"/>: each
		/// layout's bake job's <c>ToColumn</c>.
		/// </summary>
		public static double UToColumn(double u, double span, PointLightLookupAccuracy columns)
			=> columns switch
			{
				PointLightLookupAccuracy.AccurateChordColumns => PointLightAsinhColumnsBakeJob.ToColumn(u, span),
				PointLightLookupAccuracy.LogChordColumns => PointLightLogColumnsBakeJob.ToColumn(u, span),
				PointLightLookupAccuracy.SqrtChordColumns => PointLightSqrtColumnsBakeJob.ToColumn(u, span),
				_ => PointLightAngleColumnsBakeJob.ToColumn(u)
			};

		/// <summary>
		/// asinh, odd and without cancellation for negative arguments.
		/// </summary>
		public static double Asinh(double v)
		{
			var a = math.abs(v);
			var result = math.log(a + math.sqrt(a * a + 1.0));
			return v < 0.0 ? -result : result;
		}

		/// <summary>
		/// An empty table texture of <paramref name="rows"/> rows (clamped) for <see cref="Bake"/>: RG16F, bilinear, clamped,
		/// readable. The caller destroys it.
		/// </summary>
		public static Texture2D CreateTexture(int rows)
		{
			rows = ClampRows(rows);
			return new Texture2D(ColumnsFor(rows), rows, TextureFormat.RGHalf, false, true)
			{
				name = "Fuluma Point Light Chord Table",
				hideFlags = HideFlags.HideAndDontSave,
				filterMode = FilterMode.Bilinear,
				wrapMode = TextureWrapMode.Clamp
			};
		}

		/// <summary>
		/// An empty table array of <paramref name="rows"/> rows (clamped) and <paramref name="slices"/> slices, one per light
		/// profile: RG16F, bilinear, clamped, readable. The caller destroys it.
		/// </summary>
		public static Texture2DArray CreateTextureArray(int rows, int slices)
		{
			rows = ClampRows(rows);
			return new Texture2DArray(ColumnsFor(rows), rows, math.max(1, slices), TextureFormat.RGHalf, false, true)
			{
				name = "Fuluma Point Light Chord Table",
				hideFlags = HideFlags.HideAndDontSave,
				filterMode = FilterMode.Bilinear,
				wrapMode = TextureWrapMode.Clamp
			};
		}

		/// <summary>
		/// A new, filled table texture (<see cref="CreateTexture"/> + <see cref="Bake"/>). The caller destroys it.
		/// </summary>
		public static Texture2D Create(in PointLightChordModel model, int rows = Rows)
		{
			var texture = CreateTexture(rows);
			Bake(texture, model);
			return texture;
		}

		/// <summary>
		/// Fills <paramref name="texture"/> (its size is the table's) for <paramref name="model"/> now: the bake jobs on the
		/// worker threads, waited for, then the upload. The pass bakes without waiting instead
		/// (<see cref="PointLightChordTableHolder"/>).
		/// </summary>
		public static void Bake(Texture2D texture, in PointLightChordModel model)
		{
			var table = BakeData(texture.height, texture.width, model, Allocator.TempJob);
			try
			{
				Upload(texture, table);
			}
			finally
			{
				table.Dispose();
			}
		}

		/// <summary>
		/// Copies baked values (from <see cref="ScheduleBake"/>, completed) into <paramref name="texture"/> and uploads them.
		/// </summary>
		public static void Upload(Texture2D texture, NativeArray<half2> table)
		{
			texture.SetPixelData(table, 0);
			texture.Apply(false, false);
		}

		/// <summary>
		/// The table's values (row-major, <paramref name="columns"/> per row; x from -90 degrees, y from +90), baked and waited for. Any size works (the
		/// shader addresses it through <see cref="ShaderScale"/>); the caller disposes it.
		/// </summary>
		internal static NativeArray<half2> BakeData(int rows, int columns, in PointLightChordModel model, Allocator allocator,
			NativeArray<float> curve = default)
		{
			var table = new NativeArray<half2>(rows * columns, allocator, NativeArrayOptions.UninitializedMemory);
			ScheduleBake(rows, columns, model, table, curve).Complete();
			return table;
		}

		/// <summary>
		/// Schedules the bake of <paramref name="table"/> (rows x columns, row-major): the rows in parallel, by the model's
		/// column layout's job (<see cref="PointLightChordBake"/>). An own empty curve is freed by the jobs
		/// themselves (persistent memory: the pass may complete the bake frames later).
		/// </summary>
		/// <param name="curve">A <see cref="LightProfileSource.Curve"/> profile's radial profile
		/// (<see cref="LightProfile.CurveSamples"/> samples) in place of the falloff window, or default. It must stay valid
		/// until the bake completes.</param>
		internal static JobHandle ScheduleBake(int rows, int columns, in PointLightChordModel model, NativeArray<half2> table,
			NativeArray<float> curve = default, JobHandle dependsOn = default)
		{
			// No curve: an empty array of its own, freed after the bake (a job can't take an unallocated one).
			var ownCurve = curve.IsCreated == false;
			if (ownCurve)
				curve = new NativeArray<float>(0, Allocator.Persistent);

			var handle = model.Columns switch
			{
				PointLightLookupAccuracy.AccurateChordColumns
					=> new PointLightAsinhColumnsBakeJob(rows, columns, model, curve, table).Schedule(rows, 1, dependsOn),
				PointLightLookupAccuracy.LogChordColumns
					=> new PointLightLogColumnsBakeJob(rows, columns, model, curve, table).Schedule(rows, 1, dependsOn),
				PointLightLookupAccuracy.SqrtChordColumns
					=> new PointLightSqrtColumnsBakeJob(rows, columns, model, curve, table).Schedule(rows, 1, dependsOn),
				_ => new PointLightAngleColumnsBakeJob(rows, columns, model, curve, table).Schedule(rows, 1, dependsOn)
			};

			return ownCurve ? curve.Dispose(handle) : handle;
		}
	}
}

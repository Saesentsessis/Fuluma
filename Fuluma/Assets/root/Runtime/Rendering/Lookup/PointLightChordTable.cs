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
	/// The point light's pre-integrated chord table (shader keyword <c>_FULUMA_LUT</c>, Henyey-Greenstein only): for a ray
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
	/// Axes: row = sqrt(h / range) (uniform; dense near the lamp, where the glow changes fastest), column =
	/// tan(phi / 2) mapped from [-1, 1] to [0, 1] (<c>sinPhi / (1 + cosPhi)</c> in the shader: no trigonometry). RG16F,
	/// bilinear, clamp. The size is set by the rows; the table is always twice as wide (the angle axis needs about twice
	/// the rows' resolution). The constants here must match <c>FulumaLightConstants.hlsl</c>; the GPU bake
	/// (<c>FulumaPointChordTableIntegrand.hlsl</c>) repeats this file's axes.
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
		/// The airlight angle of a column, -pi/2 to pi/2.
		/// </summary>
		public static double ColumnToAngle(int column, int columns)
			=> 2.0 * math.atan((double)column / (columns - 1) * 2.0 - 1.0);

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
		/// Schedules the bake of <paramref name="table"/> (rows x columns, row-major): the shared nodes
		/// (<see cref="PointLightChordTableNodesJob"/>), then the rows in parallel (<see cref="PointLightChordTableBakeJob"/>).
		/// The nodes are freed by the jobs themselves (persistent memory: the pass may complete the bake frames later).
		/// </summary>
		/// <param name="curve">A <see cref="LightProfileSource.Curve"/> profile's radial profile
		/// (<see cref="LightProfile.CurveSamples"/> samples) in place of the falloff window, or default. It must stay valid
		/// until the bake completes.</param>
		internal static JobHandle ScheduleBake(int rows, int columns, in PointLightChordModel model, NativeArray<half2> table,
			NativeArray<float> curve = default, JobHandle dependsOn = default)
		{
			var nodeCount = (columns - 1) * PointLightChordTableNodesJob.VectorsPerSegment;
			var tangents = new NativeArray<double4>(nodeCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
			var weights = new NativeArray<double4>(nodeCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);

			// No curve: an empty array of its own, freed with the nodes (a job can't take an unallocated one).
			var ownCurve = curve.IsCreated == false;
			if (ownCurve)
				curve = new NativeArray<float>(0, Allocator.Persistent);

			var handle = new PointLightChordTableNodesJob { Columns = columns, Tangents = tangents, Weights = weights }
				.Schedule(dependsOn);

			handle = new PointLightChordTableBakeJob
			{
				Columns = columns,
				Rows = rows,
				Model = model,
				Tangents = tangents,
				Weights = weights,
				Curve = curve,
				Table = table
			}.Schedule(rows, 1, handle);

			var disposed = JobHandle.CombineDependencies(tangents.Dispose(handle), weights.Dispose(handle));
			return ownCurve ? JobHandle.CombineDependencies(disposed, curve.Dispose(handle)) : disposed;
		}
	}
}

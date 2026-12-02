using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.URP;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Tests.Editor.Utils
{
#if UNITY_6000_5_OR_NEWER
	// The verification flag: whether this domain's Burst code was checked against Mono (code changes reload the domain).
	[NoAutoStaticsCleanup]
#endif
	/// <summary>
	/// References for the point light chord table (<see cref="PointLightChordTable"/>), in range units: the integral a
	/// table value stands for, by a fine Simpson rule, and the bilinear lookup the GPU does on the table's half data. As in
	/// docs/dev/Scripts/PointLight/point_lut.py.
	/// </summary>
	/// <remarks>
	/// Built like <see cref="BruteForceGlow"/>: <see cref="Integral"/> is the specification, run in Mono when called
	/// directly; the batch overload runs the very same function in Burst jobs over every chord, checked against Mono on a
	/// fixed set of chords before its first batch (<see cref="VerifyBurstMatchesManaged"/>).
	/// </remarks>
	internal static class ChordTableReference
	{
		/// <summary>
		/// Simpson intervals over one chord.
		/// </summary>
		public const int Intervals = 4000;

		private static bool s_verified;

		/// <summary>
		/// The bake's light model from the tests' flags.
		/// </summary>
		public static PointLightChordModel Model(float anisotropy, bool unityFalloff = false, bool pointLamp = false,
			PointLightLookupAccuracy columns = PointLightLookupAccuracy.FastAngleColumns)
			=> new(anisotropy, unityFalloff ? DistanceFalloff.Unity : DistanceFalloff.RangeScaled, pointLamp ? LampGlare.Point : LampGlare.None,
				columns);

		/// <summary>
		/// H^2 of a ray at distance <paramref name="h"/>: padded by the lamp size, or kept above the point lamp's minimum.
		/// </summary>
		public static double PaddedH2(double h, bool pointLamp)
			=> pointLamp
				? math.max(h * h, PointLightChordTable.PointLampMinH * PointLightChordTable.PointLampMinH)
				: h * h + PointLightChordTable.SourceRadius * PointLightChordTable.SourceRadius;

		/// <summary>
		/// A chord's integral from a table's RG16F data as the shader takes it (FulumaPointChordDifference): two lookups,
		/// the difference in the channel with the smaller values at the chord.
		/// </summary>
		public static double Chord(NativeArray<half2> data, double h, double phi0, double phi1, int rows = PointLightChordTable.Rows,
			int columns = PointLightChordTable.Columns, bool pointLamp = false,
			PointLightLookupAccuracy layout = PointLightLookupAccuracy.FastAngleColumns)
		{
			var near = Lookup(data, h, phi0, rows, columns, pointLamp, layout);
			var far = Lookup(data, h, phi1, rows, columns, pointLamp, layout);
			return far.x < near.y ? far.x - near.x : near.y - far.y;
		}

		/// <summary>
		/// Bilinear lookup in a table's RG16F data, as the GPU does it (texel centers, clamped): x accumulated from the
		/// chord's start, y from its end, in either column layout (<see cref="PointLightChordTable.ColumnToU"/>).
		/// </summary>
		public static double2 Lookup(NativeArray<half2> data, double h, double phi, int rows = PointLightChordTable.Rows,
			int columns = PointLightChordTable.Columns, bool pointLamp = false,
			PointLightLookupAccuracy layout = PointLightLookupAccuracy.FastAngleColumns)
		{
			var row = math.sqrt(h) * (rows - 1);
			var span = PointLightChordTable.ColumnSpan(h, pointLamp, layout);
			var column = (PointLightChordTable.UToColumn(math.tan(phi), span, layout) * 0.5 + 0.5) * (columns - 1);

			var r0 = math.clamp((int)math.floor(row), 0, rows - 2);
			var c0 = math.clamp((int)math.floor(column), 0, columns - 2);
			var tr = row - r0;
			var tc = column - c0;

			double2 At(int r, int c) => (float2)data[r * columns + c];
			return At(r0, c0) * (1 - tr) * (1 - tc) + At(r0 + 1, c0) * tr * (1 - tc) + At(r0, c0 + 1) * (1 - tr) * tc + At(r0 + 1, c0 + 1) * tr * tc;
		}

		// ---------- The specification: one chord ----------

		/// <summary>
		/// The integral of window^2 * phase over [phi0, phi1] at distance h, composite Simpson with <see cref="Intervals"/>
		/// intervals.
		/// </summary>
		public static double Integral(double h, double phi0, double phi1, double g, bool unityFalloff, bool pointLamp)
		{
			var paddedH = math.sqrt(PaddedH2(h, pointLamp));
			var step = (phi1 - phi0) / Intervals;
			var sum = Integrand(phi0, h, paddedH, g, unityFalloff) + Integrand(phi1, h, paddedH, g, unityFalloff);
			for (var i = 1; i < Intervals; i++)
				sum += Integrand(phi0 + i * step, h, paddedH, g, unityFalloff) * ((i & 1) == 1 ? 4.0 : 2.0);

			return sum * step / 3.0;
		}

		// ---------- Batch: the same function in Burst, one chord per job index ----------

		/// <summary>
		/// <see cref="Integral"/> of every chord (x = h, y = phi0, z = phi1), in parallel.
		/// </summary>
		public static double[] Integrals(IReadOnlyList<double3> chords, double g, bool unityFalloff, bool pointLamp)
		{
			if (s_verified == false)
			{
				VerifyBurstMatchesManaged();
				s_verified = true;
			}

			return Run(chords, g, unityFalloff, pointLamp);
		}

		/// <summary>
		/// Runs a fixed set of chords through Mono and through the Burst jobs and fails the calling test when a result
		/// differs by more than <see cref="BruteForceGlow.MaxBurstRelativeDifference"/>. Returns a one-line summary.
		/// </summary>
		public static string VerifyBurstMatchesManaged()
		{
			var chords = new[]
			{
				new double3(0.0, -1.5, 1.5), new double3(1e-3, -0.3, 0.2), new double3(0.2, -1.2, -0.4), new double3(0.6, 0.1, 1.4),
				new double3(0.95, -1.57, 1.57)
			};

			var worst = 0.0;
			foreach (var (g, unityFalloff, pointLamp) in new[] { (0.0, false, false), (0.8, false, false), (0.6, true, false), (0.6, false, true) })
			{
				var burst = Run(chords, g, unityFalloff, pointLamp);
				for (var i = 0; i < chords.Length; i++)
				{
					var mono = Integral(chords[i].x, chords[i].y, chords[i].z, g, unityFalloff, pointLamp);
					var difference = math.abs(burst[i] - mono);
					var relative = difference / math.max(math.abs(mono), 1e-12);
					if (difference > 1e-12 && relative > BruteForceGlow.MaxBurstRelativeDifference)
						Assert.Fail($"The Burst chord reference drifted from the managed one: chord {i}, g {g}: Burst {burst[i]:R}, Mono {mono:R}.");

					worst = math.max(worst, difference > 1e-12 ? relative : 0.0);
				}
			}

			return $"{chords.Length * 4} chords, worst relative difference between Burst and Mono {worst:E2}";
		}

		private static double Integrand(double phi, double h, double paddedH, double g, bool unityFalloff)
		{
			var s = paddedH * math.tan(phi);
			var d2 = h * h + s * s;
			var window = unityFalloff ? math.saturate(1.0 - d2 * d2) : math.saturate(1.0 - d2);
			var phase = g > 0.0
				? (1.0 - g * g) / math.pow(1.0 + g * g - 2.0 * g * (-s / math.sqrt(math.max(d2, 1e-24))), 1.5)
				: 1.0;
			return window * window * phase;
		}

		private static double[] Run(IReadOnlyList<double3> chords, double g, bool unityFalloff, bool pointLamp)
		{
			using var nativeChords = new NativeArray<double3>(System.Linq.Enumerable.ToArray(chords), Allocator.TempJob);
			using var integrals = new NativeArray<double>(chords.Count, Allocator.TempJob);

			new IntegralJob { Chords = nativeChords, Anisotropy = g, UnityFalloff = unityFalloff, PointLamp = pointLamp, Integrals = integrals }
				.Schedule(chords.Count, 16).Complete();

			return integrals.ToArray();
		}

		[BurstCompile(CompileSynchronously = true, FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.High)]
		private struct IntegralJob : IJobParallelFor
		{
			[ReadOnly] public NativeArray<double3> Chords;
			public double Anisotropy;
			public bool UnityFalloff;
			public bool PointLamp;
			[WriteOnly] public NativeArray<double> Integrals;

			public void Execute(int index)
			{
				var chord = Chords[index];
				Integrals[index] = Integral(chord.x, chord.y, chord.z, Anisotropy, UnityFalloff, PointLamp);
			}
		}
	}
}

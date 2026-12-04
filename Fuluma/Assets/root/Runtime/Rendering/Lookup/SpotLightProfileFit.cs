using System;
using System.Runtime.CompilerServices;
using Saesentsessis.Fuluma.Rendering.URP;
using Unity.Burst;
using Unity.Mathematics;
using UnityEngine;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// What the spot light shader reads for a profiled light (<c>_FULUMA_SPOT_PROFILE</c>) besides its chord table slice:
	/// the angular texture's row (<see cref="SampleAngular"/>: the angular profile P; <see cref="SampleAngularMean"/>: its
	/// mean for Fast candidate A), and for the weighted Fast path <see cref="RowsPerProfile"/> texels of
	/// <c>_FulumaSpotProfileData</c>: 0-1 the radial proxy, the table weight's radial part (the window squared, or a Curve
	/// profile's radial curve) as eight coefficients in <c>d / range</c>; 2 the profile's Henyey-Greenstein constants
	/// (a, b, m). Both have a row per chord table slice.
	/// </summary>
	/// <remarks>
	/// Least squares in double precision over even samples, run only when a profile or the falloff changes. The archived
	/// estimators also fitted P itself as a polynomial (Assets/Archive/SpotLightProfileEstimators).
	/// </remarks>
	[BurstCompile]
	internal static class SpotLightProfileFit
	{
		/// <summary>
		/// Texels per profile of the weighted Fast path's data.
		/// </summary>
		public const int RowsPerProfile = 3;

		/// <summary>
		/// Texels per row of the angular texture.
		/// </summary>
		public const int AngularSamples = 256;

		private const int Coefficients = 8;
		private const int Samples = 257;

		/// <summary>
		/// The rows of <paramref name="profile"/> under the feature's <paramref name="falloff"/>.
		/// </summary>
		public static void WriteRows(LightProfile profile, DistanceFalloff falloff, Span<Vector4> rows)
		{
			Span<double> radial = stackalloc double[Coefficients];
			FitRadial(profile, falloff, radial);

			rows[0] = new Vector4((float)radial[0], (float)radial[1], (float)radial[2], (float)radial[3]);
			rows[1] = new Vector4((float)radial[4], (float)radial[5], (float)radial[6], (float)radial[7]);

			var g = profile.Source == LightProfileSource.RawTable ? 0f : math.clamp(profile.Anisotropy, 0f, 0.99f);
			rows[2] = new Vector4(1f - g * g, 1f + g * g, 2f * g, 0f);
		}

		/// <summary>
		/// The angular profile P at x = i / (n - 1), clamped to 0..1 (no curve: <c>x^2</c>), x being the shader's falloff
		/// argument: 0 at the outer cone, 1 at the inner cone. The curve runs the other way (0 at the inner cone, as users
		/// expect), so it is read at 1 - x.
		/// </summary>
		public static void SampleAngular(SpotLightProfile profile, Span<float> destination)
		{
			var curve = profile != null ? profile.AngularProfile : null;
			var last = destination.Length - 1;
			for (var i = 0; i <= last; i++)
			{
				var x = (float)i / last;
				destination[i] = curve != null ? math.saturate(curve.Evaluate(1f - x)) : x * x;
			}
		}

		/// <summary>
		/// Fast candidate A's mean of the angular profile along a segment between two points of the outer cone: the falloff's
		/// argument is close to a parabola <c>x (1 - w^2)</c> there (x at the middle), so the mean is
		/// <c>M(x) = integral over w in [0, 1] of P(saturate(x (1 - w^2)))</c>. Sampled at <c>u = x / (1 + x)</c>,
		/// u = i / (n - 1), so every x >= 0 fits (u = 1: x infinite, M = P(1)). <paramref name="profile"/>: P at
		/// <see cref="SampleAngular"/>'s points.
		/// </summary>
		/// <remarks>
		/// 256 x 256 interpolations, through Burst (<see cref="SampleAngularMeanKernel"/>): as plain C# they took ~4.8 ms on
		/// the main thread per profile, paid at every angular profile edit and by every new spot pass.
		/// </remarks>
		public static unsafe void SampleAngularMean(ReadOnlySpan<float> profile, Span<float> destination)
		{
			if (profile.IsEmpty || destination.IsEmpty)
				return;

			fixed (float* profilePointer = profile)
			fixed (float* destinationPointer = destination)
				SampleAngularMeanKernel(profilePointer, profile.Length, destinationPointer, destination.Length);
		}

		/// <summary>
		/// <see cref="SampleAngularMean"/>'s loop, Burst-compiled (a direct call from managed code; without Burst the same
		/// method runs as C#). Eight points at a time, as two <c>float4</c>s: each lane sums its steps in the scalar loop's
		/// order with the scalar loop's operations, so every value is the scalar loop's, while the eight independent sums
		/// let the table loads and additions of different points overlap (a single sum is one long chain of dependent adds).
		/// </summary>
		/// <remarks>
		/// The profile is read as pairs (P[k], P[k + 1] - P[k]): one 8-byte load per lane and step instead of two, and the
		/// interpolation <c>P[k] + t (P[k + 1] - P[k])</c> is <c>math.lerp</c>'s with the same difference. Indices go
		/// through <c>uint</c>, so they need no sign extension to address the table. Leading steps where every lane clamps
		/// add P[last] without reading the table (most steps of the points with x > 1). 0.046 ms per profile on an
		/// i5-11400F (the scalar Burst loop 0.20 ms, plain C# 4.8 ms), the same values bit for bit as the scalar loop.
		/// </remarks>
		// Performance-tuned on 2026-12-04, against its generated assembly (docs/dev/CullingAssembly.md, "Spot light
		// profile mean"). Remove this comment with any change to the kernel: performance passes skip what carries it.
		[BurstCompile(CompileSynchronously = true)]
		public static unsafe void SampleAngularMeanKernel(float* profile, int profileLength, float* destination, int length)
		{
			const int width = 8;
			var last = length - 1;
			if (last < 0)
				return;

			var profileLast = profileLength - 1;
			var scale = (float)profileLast;
			destination[last] = profile[profileLast];
			if (last == 0)
				return;

			// P[k] and the step to P[min(k + 1, last)] (0 at the last sample, as the scalar loop's high index clamps there).
			var pairs = stackalloc float2[profileLength];
			for (var k = 0; k < profileLast; k++)
				pairs[k] = new float2(profile[k], profile[k + 1] - profile[k]);

			pairs[profileLast] = new float2(profile[profileLast], 0f);

			var lanes = new int4(0, 1, 2, 3);
			var results = stackalloc float[width];
			for (var first = 0; first < last; first += width)
			{
				// u = i / last, x = u / (1 - u); lanes past the last point get x = +inf or x < 0 (no NaN) and are not stored.
				var u0 = (float4)(first + lanes) / last;
				var u1 = (float4)(first + 4 + lanes) / last;
				var x0 = u0 / (1f - u0);
				var x1 = u1 / (1f - u1);
				var sum0 = float4.zero;
				var sum1 = float4.zero;

				// Leading steps where every lane clamps (x a >= 1 from the smallest x of the half): the full step would add
				// exactly P[last] (t = 0, difference 0), so these add it without reading the table, in the same order.
				var clamped0 = ClampedSteps(x0.x);
				var clamped1 = math.max(clamped0, ClampedSteps(x1.x));
				var step = 0;
				for (; step < clamped0; step++)
				{
					sum0 += profile[profileLast];
					sum1 += profile[profileLast];
				}

				for (; step < clamped1; step++)
				{
					Accumulate(ref sum0, x0, StepFactor(step), scale, pairs);
					sum1 += profile[profileLast];
				}

				for (; step < MeanSteps; step++)
				{
					var a = StepFactor(step);
					Accumulate(ref sum0, x0, a, scale, pairs);
					Accumulate(ref sum1, x1, a, scale, pairs);
				}

				*(float4*)results = sum0 / MeanSteps;
				*(float4*)(results + 4) = sum1 / MeanSteps;
				var count = math.min(width, last - first);
				for (var k = 0; k < count; k++)
					destination[first + k] = results[k];
			}
		}

		/// <summary>
		/// Steps of <see cref="SampleAngularMeanKernel"/>'s mean.
		/// </summary>
		private const int MeanSteps = 256;

		/// <summary>
		/// <c>1 - w^2</c> at a step's midpoint <c>w</c>, as the scalar loop computes it.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static float StepFactor(int step)
		{
			var w = (step + 0.5f) / MeanSteps;
			return 1f - w * w;
		}

		/// <summary>
		/// How many leading steps clamp the profile's argument to 1 for <paramref name="x"/> (<c>x (1 - w^2) >= 1</c>; the
		/// factor shrinks with every step, so they come first).
		/// </summary>
		private static int ClampedSteps(float x)
		{
			var step = 0;
			while (step < MeanSteps && x * StepFactor(step) >= 1f)
				step++;

			return step;
		}

		/// <summary>
		/// One step of the mean for four points: <c>P(saturate(x a))</c> from the pair table (P[k] + t (P[k + 1] - P[k])).
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static unsafe void Accumulate(ref float4 sum, float4 x, float a, float scale, float2* pairs)
		{
			var argument = math.saturate(x * a) * scale;
			var low = (int4)argument;
			var index = math.asuint(low);
			var p0 = pairs[index.x];
			var p1 = pairs[index.y];
			var p2 = pairs[index.z];
			var p3 = pairs[index.w];
			var below = new float4(p0.x, p1.x, p2.x, p3.x);
			var delta = new float4(p0.y, p1.y, p2.y, p3.y);
			sum += below + (argument - (float4)low) * delta;
		}

		/// <summary>
		/// The radial proxy in <c>rho = d / range</c>: the range-scaled window squared exactly (<c>1 - 2 rho^2 + rho^4</c>),
		/// URP's window squared (<c>(1 - rho^4)^2</c>) or a Curve profile's radial curve by least squares, 1 for a Raw Table
		/// (no curve to follow).
		/// </summary>
		internal static void FitRadial(LightProfile profile, DistanceFalloff falloff, Span<double> coefficients)
		{
			coefficients.Clear();
			switch (profile.Source)
			{
				case LightProfileSource.RawTable:
					coefficients[0] = 1.0;
					return;
				case LightProfileSource.Model when falloff == DistanceFalloff.RangeScaled:
					coefficients[0] = 1.0;
					coefficients[2] = -2.0;
					coefficients[4] = 1.0;
					return;
			}

			Span<float> curve = stackalloc float[Samples];
			if (profile.Source == LightProfileSource.Curve)
				profile.SampleRadialProfile(curve);

			Span<double> normal = stackalloc double[Coefficients * Coefficients];
			Span<double> right = stackalloc double[Coefficients];
			Span<double> basis = stackalloc double[Coefficients];
			for (var i = 0; i < Samples; i++)
			{
				var rho = (double)i / (Samples - 1);
				var target = profile.Source == LightProfileSource.Curve
					? math.max(curve[i], 0f)
					: (1.0 - Pow(rho, 4)) * (1.0 - Pow(rho, 4));
				for (var k = 0; k < Coefficients; k++)
					basis[k] = Pow(rho, k);

				Accumulate(normal, right, basis, target);
			}

			Solve(normal, right, coefficients);
		}

		private static double Pow(double x, int n)
		{
			var result = 1.0;
			for (var i = 0; i < n; i++)
				result *= x;

			return result;
		}

		private static void Accumulate(Span<double> normal, Span<double> right, ReadOnlySpan<double> basis, double target)
		{
			var n = basis.Length;
			for (var r = 0; r < n; r++)
			{
				right[r] += basis[r] * target;
				for (var c = 0; c < n; c++)
					normal[r * n + c] += basis[r] * basis[c];
			}
		}

		/// <summary>
		/// Gaussian elimination with partial pivoting; <paramref name="matrix"/> and <paramref name="right"/> are consumed.
		/// </summary>
		private static void Solve(Span<double> matrix, Span<double> right, Span<double> solution)
		{
			var n = right.Length;
			for (var column = 0; column < n; column++)
			{
				var pivot = column;
				for (var row = column + 1; row < n; row++)
				{
					if (math.abs(matrix[row * n + column]) > math.abs(matrix[pivot * n + column]))
						pivot = row;
				}

				if (pivot != column)
				{
					for (var c = 0; c < n; c++)
						(matrix[column * n + c], matrix[pivot * n + c]) = (matrix[pivot * n + c], matrix[column * n + c]);

					(right[column], right[pivot]) = (right[pivot], right[column]);
				}

				var diagonal = matrix[column * n + column];
				if (math.abs(diagonal) < 1e-300)
					continue;

				for (var row = column + 1; row < n; row++)
				{
					var factor = matrix[row * n + column] / diagonal;
					for (var c = column; c < n; c++)
						matrix[row * n + c] -= factor * matrix[column * n + c];

					right[row] -= factor * right[column];
				}
			}

			for (var row = n - 1; row >= 0; row--)
			{
				var sum = right[row];
				for (var c = row + 1; c < n; c++)
					sum -= matrix[row * n + c] * solution[c];

				var diagonal = matrix[row * n + row];
				solution[row] = math.abs(diagonal) < 1e-300 ? 0.0 : sum / diagonal;
			}
		}
	}
}

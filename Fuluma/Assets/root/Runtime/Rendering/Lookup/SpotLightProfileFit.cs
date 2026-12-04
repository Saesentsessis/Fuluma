using System;
using Saesentsessis.Fuluma.Rendering.URP;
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
		public static void SampleAngularMean(ReadOnlySpan<float> profile, Span<float> destination)
		{
			const int steps = 256;
			var last = destination.Length - 1;
			var profileLast = profile.Length - 1;
			for (var i = 0; i <= last; i++)
			{
				if (i == last)
				{
					destination[i] = profile[profileLast];
					continue;
				}

				var u = (float)i / last;
				var x = u / (1f - u);
				var sum = 0f;
				for (var step = 0; step < steps; step++)
				{
					var w = (step + 0.5f) / steps;
					var argument = math.saturate(x * (1f - w * w)) * profileLast;
					var low = (int)argument;
					var high = math.min(low + 1, profileLast);
					sum += math.lerp(profile[low], profile[high], argument - low);
				}

				destination[i] = sum / steps;
			}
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

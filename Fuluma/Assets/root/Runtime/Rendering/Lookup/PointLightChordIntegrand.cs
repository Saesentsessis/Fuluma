using Unity.Collections;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// One row's integrand of the chord table (<see cref="PointLightChordBake"/>): the radial weight (falloff window, or a
	/// Curve profile) times the Henyey-Greenstein phase, at u = s / H along a ray at distance h from the lamp.
	/// </summary>
	internal readonly struct PointLightChordIntegrand
	{
		private readonly double _h2;
		private readonly double _paddedH;
		private readonly double3 _phase;
		private readonly bool _unityFalloff;
		private readonly bool _henyeyGreenstein;
		private readonly bool _useCurve;
		private readonly NativeArray<float> _curve;

		/// <param name="h">The row's distance from the lamp (range units).</param>
		/// <param name="curve">A <see cref="LightProfileSource.Curve"/> profile's radial profile, sampled evenly over the
		/// distance 0 to 1 (range units), in place of the falloff window; empty: the window.</param>
		public PointLightChordIntegrand(double h, in PointLightChordModel model, NativeArray<float> curve)
		{
			_h2 = h * h;
			_paddedH = PointLightChordTable.PaddedH(h, model.PointLamp);
			double g = model.Anisotropy;
			_phase = new double3(1.0 - g * g, 1.0 + g * g, 2.0 * g);
			_unityFalloff = model.UnityFalloff;
			_henyeyGreenstein = g > 0.0;
			_useCurve = curve.Length > 1;
			_curve = curve;
		}

		/// <summary>
		/// The radial weight times the phase times <paramref name="dPhiDx"/> at <paramref name="u"/> = s / H.
		/// </summary>
		public double Evaluate(double u, double dPhiDx)
		{
			var s = _paddedH * u;
			var d2 = _h2 + s * s;

			double value;
			if (_useCurve)
			{
				value = CurveAt(math.sqrt(d2));
			}
			else
			{
				var window = math.saturate(1.0 - (_unityFalloff ? d2 * d2 : d2));
				value = window * window;
			}

			if (_henyeyGreenstein)
			{
				// x^1.5 as x * sqrt(x): a general pow costs several times as much.
				var cosine = -s * math.rsqrt(math.max(d2, 1e-24));
				var denominator = _phase.y - _phase.z * cosine;
				value *= _phase.x / (denominator * math.sqrt(denominator));
			}

			return value * dPhiDx;
		}

		private double CurveAt(double distance)
		{
			if (distance >= 1.0)
				return 0.0;

			var last = _curve.Length - 1;
			var position = distance * last;
			var i0 = math.min((int)position, last - 1);
			var t = position - i0;
			return _curve[i0] + (_curve[i0 + 1] - _curve[i0]) * t;
		}
	}
}

using System;
using System.Diagnostics;
using NUnit.Framework;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// <see cref="SpotLightProfileFit.SampleAngularMean"/>: the Burst kernel against the plain loop it replaced, and what it
	/// costs (benchmark: <c>FULUMA_BENCHMARK</c>).
	/// </summary>
	public class SpotLightProfileFitTests
	{
		private static readonly AnimationCurve[] Curves =
		{
			null,
			AnimationCurve.Linear(0f, 1f, 1f, 0f),
			AnimationCurve.EaseInOut(0f, 1f, 1f, 0f),
			new(new Keyframe(0f, 1f), new Keyframe(0.3f, 0.2f), new Keyframe(0.6f, 0.9f), new Keyframe(1f, 0f))
		};

		/// <summary>
		/// The mean as the shader's Fast path expects it: the plain loop, in managed code.
		/// </summary>
		private static void ReferenceMean(float[] profile, float[] destination)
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

		private static float[] Angular(AnimationCurve curve, int samples)
		{
			var profile = ScriptableObject.CreateInstance<SpotLightProfile>();
			try
			{
				profile.AngularProfile = curve;
				var angular = new float[samples];
				SpotLightProfileFit.SampleAngular(curve != null ? profile : null, angular);
				return angular;
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		[Test]
		public void SampleAngularMean_MatchesThePlainLoop([Values(1, 2, 7, 8, 9, 256)] int length,
			[Values(2, 256)] int profileLength)
		{
			foreach (var curve in Curves)
			{
				var angular = Angular(curve, profileLength);
				var means = new float[length];
				var reference = new float[length];
				SpotLightProfileFit.SampleAngularMean(angular, means);
				ReferenceMean(angular, reference);
				for (var i = 0; i < length; i++)
					Assert.AreEqual(reference[i], means[i], 1e-6f, $"Mean {i} of {length}, {profileLength} profile samples.");
			}
		}

		[Test]
		public void Benchmark_SampleAngularMean()
		{
			if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FULUMA_BENCHMARK")))
				Assert.Ignore("Set FULUMA_BENCHMARK=1 to run the benchmark.");

			var angular = Angular(Curves[3], SpotLightProfileFit.AngularSamples);
			var means = new float[SpotLightProfileFit.AngularSamples];

			double Time(Action action)
			{
				for (var i = 0; i < 3; i++)
					action();

				var samples = new double[21];
				var watch = new Stopwatch();
				for (var i = 0; i < samples.Length; i++)
				{
					watch.Restart();
					action();
					samples[i] = watch.Elapsed.TotalMilliseconds;
				}

				Array.Sort(samples);
				return samples[samples.Length / 2];
			}

			var vector = Time(() => SpotLightProfileFit.SampleAngularMean(angular, means));
			var managed = Time(() => ReferenceMean(angular, means));
			TestContext.WriteLine($"BENCHMARK SampleAngularMean (256 x 256): Burst {vector:F4} ms, the plain loop in managed code " +
			                      $"{managed:F4} ms, {SystemInfo.processorType}");
		}
	}
}

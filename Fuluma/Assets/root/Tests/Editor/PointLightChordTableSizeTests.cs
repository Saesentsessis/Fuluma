using System.Linq;
using NUnit.Framework;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Unity.Collections;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Accuracy of the chord table at other sizes than the shipped 128 x 256 (CPU bake, the GPU's bilinear lookup emulated on
	/// the half data): the numbers behind docs/dev/LookupTextures.md, logged, not asserted (each size's own accuracy is
	/// the user's trade-off). Same random chords as <see cref="PointLightChordTableTests"/>.
	/// </summary>
	public class PointLightChordTableSizeTests
	{
		private const int Rays = 3000;

		[TestCase(32, 64)]
		[TestCase(64, 128)]
		[TestCase(96, 192)]
		[TestCase(128, 256)]
		[TestCase(256, 256)]
		public void Accuracy_BySize(int rows, int columns)
		{
			foreach (var g in new[] { 0f, 0.3f, 0.6f, 0.8f, 0.9f })
			{
				var random = new Unity.Mathematics.Random(1);
				var chords = new double3[Rays];
				for (var i = 0; i < Rays; i++)
				{
					var h = math.min(math.pow(random.NextDouble(), 2.0), 0.999);
					var a = random.NextDouble(-math.PI_DBL * 0.5, math.PI_DBL * 0.5);
					var b = random.NextDouble(-math.PI_DBL * 0.5, math.PI_DBL * 0.5);
					chords[i] = new double3(h, math.min(a, b), math.max(a, b));
				}

				var references = ChordTableReference.Integrals(chords, g, false, false);
				var away = InsideLookingAwayChords();
				var awayReferences = ChordTableReference.Integrals(away, g, false, false);

				foreach (PointLightLookupAccuracy layout in System.Enum.GetValues(typeof(PointLightLookupAccuracy)))
				{
					var data = PointLightChordTable.BakeData(rows, columns, ChordTableReference.Model(g, columns: layout), Allocator.TempJob);
					try
					{
						TestContext.WriteLine($"{rows} x {columns} g {g} {layout}: {Errors(data, chords, references, rows, columns, layout)}; "
						                      + $"inside looking away: {Errors(data, away, awayReferences, rows, columns, layout)}");
					}
					finally
					{
						data.Dispose();
					}
				}
			}
		}

		/// <summary>
		/// A camera inside the light at 0.8 of its range looking away from the lamp: rays from 0 to 85 degrees off the outward
		/// radial, each from the camera to the sphere (the case that showed rings with the angle columns).
		/// </summary>
		private static double3[] InsideLookingAwayChords()
		{
			const double camera = 0.8;
			const int count = 400;
			var chords = new double3[count];
			for (var i = 0; i < count; i++)
			{
				var angle = math.radians(85.0) * i / (count - 1);
				var h = camera * math.sin(angle);
				var paddedH = math.sqrt(ChordTableReference.PaddedH2(h, false));
				chords[i] = new double3(h, math.atan(camera * math.cos(angle) / paddedH), math.atan(math.sqrt(1.0 - h * h) / paddedH));
			}

			return chords;
		}

		/// <summary>
		/// Lookup errors over <paramref name="chords"/>: in percent of the brightest ray (mean / p99 / max), and relative to
		/// each ray's own glow for rays of at least 1% of the brightest (mean / p99 / max).
		/// </summary>
		private static string Errors(NativeArray<half2> data, double3[] chords, double[] references, int rows, int columns,
			PointLightLookupAccuracy layout)
		{
			var count = chords.Length;
			var errors = new double[count];
			var truths = new double[count];
			for (var i = 0; i < count; i++)
			{
				var (h, phi0, phi1) = (chords[i].x, chords[i].y, chords[i].z);
				var lookup = ChordTableReference.Chord(data, h, phi0, phi1, rows, columns, layout: layout);
				var paddedH = math.sqrt(ChordTableReference.PaddedH2(h, false));
				errors[i] = math.abs(lookup - references[i]) / paddedH;
				truths[i] = references[i] / paddedH;
			}

			var peak = truths.Max();
			var sorted = errors.OrderBy(e => e).ToArray();
			var relatives = Enumerable.Range(0, count).Where(i => truths[i] > 0.01 * peak).Select(i => errors[i] / truths[i]).OrderBy(e => e)
				.ToArray();
			return $"% of the brightest ray mean {errors.Average() / peak * 100:F3} / p99 {sorted[(int)(0.99 * (count - 1))] / peak * 100:F3} / "
			       + $"max {sorted[count - 1] / peak * 100:F3}, relative to the ray mean {relatives.Average() * 100:F2} / p99 "
			       + $"{relatives[(int)(0.99 * (relatives.Length - 1))] * 100:F2} / max {relatives[relatives.Length - 1] * 100:F2} %";
		}
	}
}

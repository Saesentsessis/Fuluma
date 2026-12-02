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
				var data = PointLightChordTable.BakeData(rows, columns, ChordTableReference.Model(g), Allocator.TempJob);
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

				var errors = new double[Rays];
				var truths = new double[Rays];
				for (var i = 0; i < Rays; i++)
				{
					var (h, phi0, phi1) = (chords[i].x, chords[i].y, chords[i].z);
					var lookup = ChordTableReference.Lookup(data, h, phi1, rows, columns) - ChordTableReference.Lookup(data, h, phi0, rows, columns);
					var paddedH = math.sqrt(ChordTableReference.PaddedH2(h, false));
					errors[i] = math.abs(lookup - references[i]) / paddedH;
					truths[i] = references[i] / paddedH;
				}

				var peak = truths.Max();
				var sortedErrors = errors.OrderBy(e => e).ToArray();

				// Relative to the ray's own glow, rays at least 1% of the peak (the docs' second metric).
				var relatives = Enumerable.Range(0, Rays).Where(i => truths[i] > 0.01 * peak).Select(i => errors[i] / truths[i]).OrderBy(e => e).ToArray();
				TestContext.WriteLine($"{rows} x {columns} g {g}: % of the brightest ray mean {errors.Average() / peak * 100:F3} / p99 "
				                      + $"{sortedErrors[(int)(0.99 * (Rays - 1))] / peak * 100:F3} / max {sortedErrors[Rays - 1] / peak * 100:F3}; "
				                      + $"relative to the ray mean {relatives.Average() * 100:F2} / p99 {relatives[(int)(0.99 * (relatives.Length - 1))] * 100:F2} %");

				data.Dispose();
			}
		}
	}
}

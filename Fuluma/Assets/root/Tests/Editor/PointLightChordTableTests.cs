using System;
using System.Linq;
using NUnit.Framework;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// The point light chord table (<see cref="PointLightChordTable"/>) against a fine reference, as in
	/// docs/dev/Scripts/PointLight/point_lut.py: random chords (h and both ends anywhere), the bilinear lookup the GPU does on
	/// the R16F data, the error in percent of the brightest ray of the sample.
	/// </summary>
	public class PointLightChordTableTests
	{
		private const int Rays = 1500;

		[Test]
		public void Create_MakesAnR16FTableOfTheDocumentedSize()
		{
			var table = PointLightChordTable.Create(ChordTableReference.Model(0.6f));
			try
			{
				Assert.AreEqual(TextureFormat.RHalf, table.format);
				Assert.AreEqual(PointLightChordTable.Columns, table.width);
				Assert.AreEqual(PointLightChordTable.Rows, table.height);
				Assert.AreEqual(FilterMode.Bilinear, table.filterMode);
				Assert.AreEqual(TextureWrapMode.Clamp, table.wrapMode);

				// Q starts at 0 on the left (-90 degrees) and grows to the chord's whole integral on the right.
				var data = table.GetPixelData<half>(0);
				// Plain comparisons per texel; the message is formatted only on a failure.
				for (var row = 0; row < table.height; row++)
				{
					if ((float)data[row * table.width] != 0f)
						Assert.Fail($"Row {row} doesn't start at 0: {(float)data[row * table.width]}.");

					for (var column = 1; column < table.width; column++)
					{
						if ((float)data[row * table.width + column] < (float)data[row * table.width + column - 1])
							Assert.Fail($"Texel ({row}, {column}) is below its left neighbour.");
					}
				}
			}
			finally
			{
				Object.DestroyImmediate(table);
			}
		}

		// Row 0 (h = 0, padded by the lamp size), isotropic: the row's last texel is the whole chord's integral.
		[Test]
		public void Bake_Isotropic_RowTotalMatchesTheReference()
		{
			var table = PointLightChordTable.Create(ChordTableReference.Model(0f));
			try
			{
				var data = table.GetPixelData<half>(0);
				var total = (double)(float)data[table.width - 1];
				var reference = ChordTableReference.Integral(0.0, -math.PI_DBL * 0.5, math.PI_DBL * 0.5, 0.0, false, false);
				Assert.AreEqual(reference, total, reference * 2e-3);
			}
			finally
			{
				Object.DestroyImmediate(table);
			}
		}

		[TestCase(0f, false, false, 0.1f, 0.2f, TestName = "Bake_MatchesTheReference(isotropic)")]
		[TestCase(0.3f, false, false, 0.1f, 0.2f, TestName = "Bake_MatchesTheReference(g 0.3)")]
		[TestCase(0.6f, false, false, 0.2f, 0.4f, TestName = "Bake_MatchesTheReference(g 0.6)")]
		[TestCase(0.8f, false, false, 0.4f, 0.9f, TestName = "Bake_MatchesTheReference(g 0.8)")]
		[TestCase(0.9f, false, false, 0.6f, 1.6f, TestName = "Bake_MatchesTheReference(g 0.9)")]
		[TestCase(0.6f, true, false, 0.2f, 0.4f, TestName = "Bake_MatchesTheReference(unity falloff)")]
		[TestCase(0.6f, false, true, 0.2f, 0.4f, TestName = "Bake_MatchesTheReference(point lamp)")]
		public void Bake_MatchesTheReference(float anisotropy, bool unityFalloff, bool pointLamp, float p99Limit, float maxLimit)
		{
			var table = PointLightChordTable.Create(ChordTableReference.Model(anisotropy, unityFalloff, pointLamp));
			try
			{
				var data = table.GetPixelData<half>(0);
				var random = new Unity.Mathematics.Random(1);

				// The random chords first (same sequence as before), then every reference integral in one batch.
				var chords = new Unity.Mathematics.double3[Rays];
				for (var i = 0; i < Rays; i++)
				{
					// The point lamp squeezes the whole radial profile into the last ~1e-2 rad of the angle axis (its H is 1e-4): rays
					// within ~2e-3 range of the lamp are not resolved by the table (docs/dev/LookupTextures.md).
					var h = math.clamp(math.pow(random.NextDouble(), 2.0), pointLamp ? 2e-3 : 0.0, 0.999);
					var a = random.NextDouble(-math.PI_DBL * 0.5, math.PI_DBL * 0.5);
					var b = random.NextDouble(-math.PI_DBL * 0.5, math.PI_DBL * 0.5);
					chords[i] = new Unity.Mathematics.double3(h, math.min(a, b), math.max(a, b));
				}

				var references = ChordTableReference.Integrals(chords, anisotropy, unityFalloff, pointLamp);

				var errors = new double[Rays];
				var truths = new double[Rays];
				var relatives = new double[Rays];
				for (var i = 0; i < Rays; i++)
				{
					var (h, phi0, phi1) = (chords[i].x, chords[i].y, chords[i].z);
					var truth = references[i];
					var lookup = ChordTableReference.Lookup(data, h, phi1) - ChordTableReference.Lookup(data, h, phi0);
					var paddedH = math.sqrt(ChordTableReference.PaddedH2(h, pointLamp));
					errors[i] = math.abs(lookup - truth) / paddedH;
					truths[i] = truth / paddedH;
					relatives[i] = math.abs(lookup - truth) / math.max(truth, 1e-12);
				}

				var worst = Array.IndexOf(errors, errors.Max());
				TestContext.WriteLine($"worst ray: h {chords[worst].x:G4}, glow {truths[worst]:G4}, relative error {relatives[worst]:P2}");

				var peak = truths.Max();
				var sorted = errors.OrderBy(e => e).ToArray();
				var p99 = sorted[(int)(0.99 * (Rays - 1))] / peak * 100.0;
				var max = sorted[Rays - 1] / peak * 100.0;
				TestContext.WriteLine($"g {anisotropy}, unity {unityFalloff}, point lamp {pointLamp}: error % of the brightest ray: "
				                      + $"mean {errors.Average() / peak * 100.0:F3}, p99 {p99:F3}, max {max:F3}");

				Assert.Less(p99, p99Limit);
				Assert.Less(max, maxLimit);
			}
			finally
			{
				Object.DestroyImmediate(table);
			}
		}

		/// <summary>
		/// The batch reference (Burst) gives what the specification gives in Mono (see <see cref="BruteForceGlowTests"/>).
		/// </summary>
		[Test]
		public void Reference_BurstMatchesManaged()
		{
			TestContext.WriteLine(ChordTableReference.VerifyBurstMatchesManaged());
		}

		[Test]
		public void Bake_IsDeterministicAndFollowsTheModel()
		{
			var table = PointLightChordTable.Create(ChordTableReference.Model(0.3f));
			try
			{
				var before = table.GetPixelData<half>(0).ToArray();
				PointLightChordTable.Bake(table, ChordTableReference.Model(0.3f));
				CollectionAssert.AreEqual(before.Select(v => (float)v), table.GetPixelData<half>(0).ToArray().Select(v => (float)v), "Baking the same model twice.");

				PointLightChordTable.Bake(table, ChordTableReference.Model(0.8f));
				CollectionAssert.AreNotEqual(before.Select(v => (float)v), table.GetPixelData<half>(0).ToArray().Select(v => (float)v));
			}
			finally
			{
				Object.DestroyImmediate(table);
			}
		}
	}
}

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
		public void Create_MakesAnRG16FTableOfTheDocumentedSize()
		{
			var table = PointLightChordTable.Create(ChordTableReference.Model(0.6f));
			try
			{
				Assert.AreEqual(TextureFormat.RGHalf, table.format);
				Assert.AreEqual(PointLightChordTable.Columns, table.width);
				Assert.AreEqual(PointLightChordTable.Rows, table.height);
				Assert.AreEqual(FilterMode.Bilinear, table.filterMode);
				Assert.AreEqual(TextureWrapMode.Clamp, table.wrapMode);

				// R starts at 0 on the left (-90 degrees) and grows to the chord's whole integral on the right; G mirrors it
				// (0 on the right), and the two add up to the row's total.
				var data = table.GetPixelData<half2>(0);
				// Plain comparisons per texel; the message is formatted only on a failure.
				for (var row = 0; row < table.height; row++)
				{
					var first = (float2)data[row * table.width];
					var last = (float2)data[row * table.width + table.width - 1];
					if (first.x != 0f || last.y != 0f)
						Assert.Fail($"Row {row} doesn't start (R) and end (G) at 0: {first.x}, {last.y}.");

					var total = last.x;
					for (var column = 0; column < table.width; column++)
					{
						var texel = (float2)data[row * table.width + column];
						if (column > 0)
						{
							var left = (float2)data[row * table.width + column - 1];
							if (texel.x < left.x || texel.y > left.y)
								Assert.Fail($"Texel ({row}, {column}): R below or G above its left neighbour.");
						}

						if (math.abs(texel.x + texel.y - total) > 2e-3f * total + 1e-7f)
							Assert.Fail($"Texel ({row}, {column}): R + G = {texel.x + texel.y}, the row's total is {total}.");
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
				var data = table.GetPixelData<half2>(0);
				var total = (double)(float)data[table.width - 1].x;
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
		[TestCase(0f, false, false, 0.1f, 0.2f, PointLightLookupAccuracy.AccurateChordColumns, TestName = "Bake_MatchesTheReference(asinh columns, isotropic)")]
		[TestCase(0.8f, false, false, 0.4f, 0.9f, PointLightLookupAccuracy.AccurateChordColumns, TestName = "Bake_MatchesTheReference(asinh columns, g 0.8)")]
		[TestCase(0.6f, true, false, 0.2f, 0.4f, PointLightLookupAccuracy.AccurateChordColumns, TestName = "Bake_MatchesTheReference(asinh columns, unity falloff)")]
		[TestCase(0.6f, false, true, 0.2f, 0.4f, PointLightLookupAccuracy.AccurateChordColumns, TestName = "Bake_MatchesTheReference(asinh columns, point lamp)")]
		[TestCase(0f, false, false, 0.1f, 0.2f, PointLightLookupAccuracy.LogChordColumns, TestName = "Bake_MatchesTheReference(log columns, isotropic)")]
		[TestCase(0.8f, false, false, 0.4f, 0.9f, PointLightLookupAccuracy.LogChordColumns, TestName = "Bake_MatchesTheReference(log columns, g 0.8)")]
		[TestCase(0.6f, false, true, 0.2f, 0.4f, PointLightLookupAccuracy.LogChordColumns, TestName = "Bake_MatchesTheReference(log columns, point lamp)")]
		[TestCase(0f, false, false, 0.1f, 0.2f, PointLightLookupAccuracy.SqrtChordColumns, TestName = "Bake_MatchesTheReference(sqrt columns, isotropic)")]
		[TestCase(0.8f, false, false, 0.4f, 0.9f, PointLightLookupAccuracy.SqrtChordColumns, TestName = "Bake_MatchesTheReference(sqrt columns, g 0.8)")]
		[TestCase(0.6f, false, true, 1.0f, 1.0f, PointLightLookupAccuracy.SqrtChordColumns, TestName = "Bake_MatchesTheReference(sqrt columns, point lamp)")]
		public void Bake_MatchesTheReference(float anisotropy, bool unityFalloff, bool pointLamp, float p99Limit, float maxLimit,
			PointLightLookupAccuracy layout = PointLightLookupAccuracy.FastAngleColumns)
		{
			var table = PointLightChordTable.Create(ChordTableReference.Model(anisotropy, unityFalloff, pointLamp, layout));
			try
			{
				var data = table.GetPixelData<half2>(0);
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
					var lookup = ChordTableReference.Chord(data, h, phi0, phi1, pointLamp: pointLamp, layout: layout);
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
		/// Each layout job's x-to-u mapping and its inverse agree, and its dphi/dx is the derivative of atan(u): the bake
		/// integrates through one, the shader and the references look up through the other.
		/// </summary>
		[Test]
		public void Columns_MappingsAreInversesWithTheirDerivative(
			[Values(PointLightLookupAccuracy.FastAngleColumns, PointLightLookupAccuracy.AccurateChordColumns,
				PointLightLookupAccuracy.LogChordColumns, PointLightLookupAccuracy.SqrtChordColumns)] PointLightLookupAccuracy layout,
			[Values(0.0, 0.3, 0.9)] double h)
		{
			var span = PointLightChordTable.ColumnSpan(h, false, layout);
			for (var i = 1; i < 40; i++)
			{
				var x = -0.975 + i * 0.05 - 0.0125;
				var u = PointLightChordTable.ColumnToU(x, span, layout, out var dPhiDx);
				Assert.AreEqual(x, PointLightChordTable.UToColumn(u, span, layout), 1e-9, $"x {x}, u {u}");

				const double step = 1e-6;
				var numeric = (math.atan(PointLightChordTable.ColumnToU(x + step, span, layout, out _))
				               - math.atan(PointLightChordTable.ColumnToU(x - step, span, layout, out _))) / (2.0 * step);
				Assert.AreEqual(numeric, dPhiDx, 1e-5 * math.max(1.0, math.abs(numeric)), $"dphi/dx at x {x}");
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
				static float[] Values(Texture2D texture) => texture.GetPixelData<half2>(0).ToArray().SelectMany(v => new[] { (float)v.x, (float)v.y }).ToArray();

				var before = Values(table);
				PointLightChordTable.Bake(table, ChordTableReference.Model(0.3f));
				CollectionAssert.AreEqual(before, Values(table), "Baking the same model twice.");

				PointLightChordTable.Bake(table, ChordTableReference.Model(0.8f));
				CollectionAssert.AreNotEqual(before, Values(table));
			}
			finally
			{
				Object.DestroyImmediate(table);
			}
		}
	}
}

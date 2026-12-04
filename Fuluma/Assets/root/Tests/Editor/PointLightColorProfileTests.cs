using System;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Point light profiles with a two-color gradient (<see cref="LightProfileColorMode.TwoColorGradient"/>): the glow's
	/// color is the core color mixed into the edge color by the Blend curve over the distance from the lamp, exact along
	/// every ray through a second lookup table (the Blend-weighted integral). Checked per channel against a brute-force
	/// integral, against the monochrome light where the colors make them equal, with Raw Table profiles and clip boxes, and
	/// for culling's split: colored lights draw apart, monochrome lights keep their variant.
	/// </summary>
	public class PointLightColorProfileTests
	{
		private const int Size = 48;
		private const float Range = 4f;
		private static readonly Vector3 LightPosition = new(0.5f, -0.3f, 1.5f);

		private static LightProfile Profile(LightProfileSource source, float anisotropy, Color core, Color edge,
			AnimationCurve blend = null)
		{
			var profile = ScriptableObject.CreateInstance<LightProfile>();
			profile.Source = source;
			profile.Anisotropy = anisotropy;

			// The Curve source reproduces the range-scaled window, so both sources share the reference's radial weight.
			var curve = new AnimationCurve();
			for (var i = 0; i <= 64; i++)
			{
				var x = i / 64f;
				curve.AddKey(new Keyframe(x, (1f - x * x) * (1f - x * x)));
			}

			profile.RadialProfile = curve;
			profile.ColorMode = LightProfileColorMode.TwoColorGradient;
			profile.CoreColor = core;
			profile.EdgeColor = edge;
			profile.ColorBlend = blend ?? AnimationCurve.EaseInOut(0f, 0f, 1f, 1f);
			return profile;
		}

		/// <summary>
		/// One white point light with <paramref name="profiles"/>[profile - 1] (0: the Scattering settings), rendered.
		/// </summary>
		private static LightContribution Render(LightProfile[] profiles, ushort profile, LookupTableBaking baking,
			Vector3? position = null, bool keepBox = false, Action<RenderScene> extraLights = null,
			Action<FulumaPointLightRenderPass> afterLitRender = null) => Render(profiles, profile, baking, out _, position, keepBox,
			extraLights, afterLitRender);

		/// <param name="rays">Every pixel's view ray (row by row), for a reference.</param>
		private static LightContribution Render(LightProfile[] profiles, ushort profile, LookupTableBaking baking, out Ray[] rays,
			Vector3? position = null, bool keepBox = false, Action<RenderScene> extraLights = null,
			Action<FulumaPointLightRenderPass> afterLitRender = null,
			PointLightLookupAccuracy accuracy = PointLightLookupAccuracy.SqrtChordColumns, bool colors = true)
		{
			using var scene = new RenderScene(1, Size);
			scene.UseProfileFeatures(true, true, true, colors);
			scene.SetCamera(Vector3.zero, Vector3.forward);
			scene.UseScattering(ScatteringPhase.Isotropic, 0f, DistanceFalloff.RangeScaled, LampGlare.None);
			scene.UsePointLightLookupTable(PointLightChordTable.Rows, baking);
			scene.UsePointLightLookupAccuracy(accuracy);
			scene.UsePointLightProfiles(profiles);

			var data = RenderScene.DefaultTestPointLight();
			data.Range = Range;
			var at = position ?? LightPosition;
			if (keepBox)
			{
				var box = scene.AddClipBox(Matrix4x4.Translate(at), new ClipBoxData { Size = Vector3.one * (2.5f * Range) });
				scene.UseClipBoxes(true, FulumaSpotLightRenderPass.MinClipBoxPieces);
				scene.AddPointLight(at, data, profile, ClipBoxReference.Keep(box));
			}
			else
			{
				scene.AddPointLight(at, data, profile);
			}

			extraLights?.Invoke(scene);
			rays = new Ray[Size * Size];
			for (var y = 0; y < Size; y++)
			for (var x = 0; x < Size; x++)
				rays[y * Size + x] = scene.PixelRay(x, y);

			return scene.RenderLightContribution(() => afterLitRender?.Invoke(scene.Feature.PointLightRenderPass));
		}

		/// <summary>
		/// The colored glow along one pixel's ray by brute force (midpoint rule over the chord, double): the shader's model
		/// (range-scaled window, isotropic or Henyey-Greenstein, lamp size 2% of the range) with the profile's color mix
		/// at every step. White light of intensity 1.
		/// </summary>
		private static double3 BruteForce(Ray ray, LightProfile profile)
		{
			var origin = (double3)(float3)(ray.origin - LightPosition);
			var direction = math.normalize((double3)(float3)ray.direction);
			double r = Range;
			var g = (double)profile.Anisotropy;
			var core = Linear(profile.CoreColor);
			var edge = Linear(profile.EdgeColor);

			var tClosest = -math.dot(origin, direction);
			var closest = origin + direction * tClosest;
			var h2 = math.dot(closest, closest);
			if (h2 >= r * r)
				return 0.0;

			var half = math.sqrt(r * r - h2);
			var near = math.max(tClosest - half, 0.0);
			var far = tClosest + half;
			if (far <= near)
				return 0.0;

			var paddedH2 = h2 + 0.02 * 0.02 * r * r;
			const int steps = 4000;
			var ds = (far - near) / steps;
			var sum = double3.zero;
			for (var i = 0; i < steps; i++)
			{
				var s = near + (i + 0.5) * ds - tClosest;
				var d2 = h2 + s * s;
				var x = math.sqrt(d2) / r;
				var window = math.saturate(1.0 - x * x);
				var phase = 1.0;
				if (g > 0.0)
				{
					var cos = -s / math.sqrt(math.max(d2, 1e-24));
					phase = (1.0 - g * g) / math.pow(1.0 + g * g - 2.0 * g * cos, 1.5);
				}

				var blend = math.saturate((double)profile.ColorBlend.Evaluate((float)x));
				sum += (core + (edge - core) * blend) * (window * window * phase / (paddedH2 + s * s) * ds);
			}

			return sum * r / (4.0 * math.PI_DBL);
		}

		private static double3 Linear(Color color)
		{
			var linear = QualitySettings.activeColorSpace == ColorSpace.Linear ? color.linear : color;
			return new double3(linear.r, linear.g, linear.b);
		}

		private static double3 Rgb(Color pixel) => new(pixel.r, pixel.g, pixel.b);

		/// <summary>
		/// Every channel of <paramref name="rendered"/> against <paramref name="expected"/> on a grid of pixels: the worst
		/// relative error where a channel is at least 2% of its brightest pixel (fainter ones within 1% of it), and the
		/// channel totals.
		/// </summary>
		private static void AssertClose(LightContribution rendered, Func<int, int, double3> expected, double tolerance,
			double totalTolerance, string what)
		{
			var brightest = double3.zero;
			for (var y = 1; y < Size; y += 3)
			for (var x = 1; x < Size; x += 3)
				brightest = math.max(brightest, expected(x, y));

			Assert.Greater(math.cmax(brightest), 0.0, $"{what}: the light should be in view.");

			var worst = 0.0;
			var worstText = "";
			var compared = 0;
			double3 renderedTotal = 0.0, expectedTotal = 0.0;
			for (var y = 1; y < Size; y += 3)
			for (var x = 1; x < Size; x += 3)
			{
				var reference = expected(x, y);
				var value = Rgb(rendered.Pixel(x, y));
				renderedTotal += value;
				expectedTotal += reference;
				for (var channel = 0; channel < 3; channel++)
				{
					if (brightest[channel] <= 0.0)
						continue;

					if (reference[channel] < 0.02 * brightest[channel])
					{
						if (math.abs(value[channel] - reference[channel]) >= 0.01 * brightest[channel])
							Assert.Fail($"{what}: pixel ({x}, {y}) channel {channel}: {value[channel]:G5} vs {reference[channel]:G5}.");

						continue;
					}

					compared++;
					var error = math.abs(value[channel] / reference[channel] - 1.0);
					if (error > worst)
					{
						worst = error;
						worstText = $"({x}, {y}) channel {channel}: {value[channel]:G5} vs {reference[channel]:G5}";
					}
				}
			}

			var totalError = math.cmax(math.abs(renderedTotal / math.max(expectedTotal, 1e-30) - 1.0));
			TestContext.WriteLine($"{what}: {compared} channel samples compared, worst {worst:P2} at {worstText}, totals {totalError:P3}");
			Assert.Greater(compared, 60, $"{what}: the light should cover many pixels.");
			Assert.Less(worst, tolerance, $"{what}: worst pixel {worstText}");
			Assert.Less(totalError, totalTolerance, $"{what}: channel totals");
			Assert.AreEqual(0, rendered.BadPixelCount, $"{what}: NaN, infinite or negative pixels.");
		}

		[SetUp]
		public void SetUp() => GpuRequirement.IgnoreUnlessFakeLightsDraw();

		/// <summary>
		/// A warm core blending into a cool edge, Model and Curve sources, isotropic and forward-scattering, each baking
		/// type: every channel within a few percent of the brute force.
		/// </summary>
		[Test]
		public void Render_TwoColorGradient_MatchesBruteForce(
			[Values(LightProfileSource.Model, LightProfileSource.Curve)] LightProfileSource source,
			[Values(0f, 0.6f)] float anisotropy,
			[Values(LookupTableBaking.Cpu, LookupTableBaking.PreferGpuCompute, LookupTableBaking.GpuRaster)] LookupTableBaking baking)
		{
			var profile = Profile(source, anisotropy, new Color(1f, 0.45f, 0.1f), new Color(0.15f, 0.4f, 1f));
			try
			{
				var rendered = Render(new[] { profile }, 1, baking, out var rays, afterLitRender: pass =>
				{
					Assert.IsNotNull(pass.ColoredTable, "A colored profile in use has a gradient table.");
					Assert.GreaterOrEqual(pass.ColoredSliceOfProfile(profile), 0, "The colored profile has a gradient slice.");
					Assert.AreEqual(-1, pass.ColoredSliceOfProfile(0), "The Scattering settings never do.");
					Assert.IsTrue(pass.LastCullingPartitionedByProfile, "Culling orders the lights by color.");
				});

				AssertClose(rendered, (x, y) => BruteForce(rays[y * Size + x], profile), anisotropy > 0f ? 0.04 : 0.03, 0.015,
					$"{source} g {anisotropy} {baking}");
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		/// <summary>
		/// The gradient table follows the accurate chord columns too: a colored light against the brute force with them.
		/// </summary>
		[Test]
		public void Render_TwoColorGradient_AccurateChordColumns_MatchesBruteForce(
			[Values(LookupTableBaking.Cpu, LookupTableBaking.PreferGpuCompute)] LookupTableBaking baking)
		{
			var profile = Profile(LightProfileSource.Model, 0.6f, new Color(1f, 0.45f, 0.1f), new Color(0.15f, 0.4f, 1f));
			try
			{
				var rendered = Render(new[] { profile }, 1, baking, out var rays,
					accuracy: PointLightLookupAccuracy.AccurateChordColumns);
				AssertClose(rendered, (x, y) => BruteForce(rays[y * Size + x], profile), 0.04, 0.015, $"chord columns {baking}");
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		/// <summary>
		/// With the same core and edge color the gradient changes nothing but the tint: the colored light equals the
		/// monochrome one (the same profile without color) times that color, whatever the Blend curve.
		/// </summary>
		[Test]
		public void Render_TwoColorGradient_SameColors_EqualsTintedMonochrome()
		{
			var tint = new Color(0.9f, 0.5f, 0.2f);
			var colored = Profile(LightProfileSource.Model, 0.4f, tint, tint, AnimationCurve.Linear(0f, 1f, 1f, 0f));
			var monochrome = Profile(LightProfileSource.Model, 0.4f, Color.white, Color.white);
			monochrome.ColorMode = LightProfileColorMode.None;
			try
			{
				var coloredGlow = Render(new[] { colored }, 1, LookupTableBaking.PreferGpuCompute);
				var plain = Render(new[] { monochrome }, 1, LookupTableBaking.PreferGpuCompute);
				var linear = Linear(tint);
				AssertClose(coloredGlow, (x, y) => Rgb(plain.Pixel(x, y)) * linear, 0.005, 0.002, "same colors");
			}
			finally
			{
				Object.DestroyImmediate(colored);
				Object.DestroyImmediate(monochrome);
			}
		}

		/// <summary>
		/// Point Light Profile Colors off: a two-color profile draws monochrome, its own chord integral in the light's color
		/// (what the same profile without color draws), through the chord table, not ordered by color.
		/// </summary>
		[Test]
		public void Render_ProfileColorsOff_TwoColorProfileDrawsMonochrome()
		{
			var colored = Profile(LightProfileSource.Model, 0.4f, new Color(1f, 0.45f, 0.1f), new Color(0.15f, 0.4f, 1f));
			var monochrome = Profile(LightProfileSource.Model, 0.4f, Color.white, Color.white);
			monochrome.ColorMode = LightProfileColorMode.None;
			try
			{
				var degraded = Render(new[] { colored }, 1, LookupTableBaking.PreferGpuCompute, out _, colors: false,
					afterLitRender: pass =>
					{
						Assert.AreEqual(-1, pass.ColoredSliceOfProfile(colored), "No gradient slice with the colors off.");
						Assert.GreaterOrEqual(pass.SliceOfProfile(colored), 0, "Its chord slice.");
						Assert.IsFalse(pass.LastCullingPartitionedByProfile, "Not ordered by color.");
					});
				var plain = Render(new[] { monochrome }, 1, LookupTableBaking.PreferGpuCompute);
				Assert.Greater(plain.MaxLuminance, 0f);
				AssertClose(degraded, (x, y) => Rgb(plain.Pixel(x, y)), 0.005, 0.002, "colors off");
			}
			finally
			{
				Object.DestroyImmediate(colored);
				Object.DestroyImmediate(monochrome);
			}
		}

		/// <summary>
		/// A Raw Table profile colors with its gradient table: given the monochrome table as both tables (Blend 1
		/// everywhere), black core and a tinted edge draw the monochrome glow in the edge color; without the gradient table
		/// it draws uncolored.
		/// </summary>
		[Test]
		public void Render_TwoColorGradient_RawTables_UseTheGradientTable([Values(LookupTableBaking.Cpu, LookupTableBaking.PreferGpuCompute)]
			LookupTableBaking baking)
		{
			var table = PointLightChordTable.Create(ChordTableReference.Model(0.5f, columns: RenderScene.LookupAccuracy), PointLightChordTable.Rows);
			var edgeColor = new Color(0.2f, 0.7f, 1f);
			var raw = Profile(LightProfileSource.RawTable, 0.5f, Color.black, edgeColor);
			raw.RawTable = table;
			raw.RawGradientTable = table;
			var monochrome = Profile(LightProfileSource.Model, 0.5f, Color.white, Color.white);
			monochrome.ColorMode = LightProfileColorMode.None;
			try
			{
				var plain = Render(new[] { monochrome }, 1, baking);
				var colored = Render(new[] { raw }, 1, baking);
				var edge = Linear(edgeColor);
				AssertClose(colored, (x, y) => Rgb(plain.Pixel(x, y)) * edge, 0.01, 0.005, "raw gradient table");

				// Without its gradient table the profile isn't colored: the monochrome glow, untinted.
				raw.RawGradientTable = null;
				Assert.IsFalse(raw.HasTwoColorGradient);
				var uncolored = Render(new[] { raw }, 1, baking);
				AssertClose(uncolored, (x, y) => Rgb(plain.Pixel(x, y)), 0.01, 0.005, "raw table without a gradient table");
			}
			finally
			{
				Object.DestroyImmediate(raw);
				Object.DestroyImmediate(monochrome);
				Object.DestroyImmediate(table);
			}
		}

		/// <summary>
		/// A keep box around the whole light changes nothing: the colored clip variants integrate both tables piece by
		/// piece like the unclipped one.
		/// </summary>
		[Test]
		public void Render_TwoColorGradient_WithAKeepBox_MatchesUnclipped()
		{
			var profile = Profile(LightProfileSource.Model, 0.5f, new Color(1f, 0.3f, 0.3f), new Color(0.3f, 1f, 0.6f));
			try
			{
				var unclipped = Render(new[] { profile }, 1, LookupTableBaking.PreferGpuCompute);
				var clipped = Render(new[] { profile }, 1, LookupTableBaking.PreferGpuCompute, keepBox: true, afterLitRender: pass =>
				{
					Assert.IsTrue(pass.LastCullingPartitionedByClipClass, "The light draws with a clip variant.");
					Assert.IsTrue(pass.LastCullingPartitionedByProfile, "The colored one.");
				});
				AssertClose(clipped, (x, y) => Rgb(unclipped.Pixel(x, y)), 0.005, 0.002, "keep box");
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		/// <summary>
		/// Colored and monochrome lights in one scene draw apart (culling orders each region by color) and add up to each
		/// drawn alone; a scene whose profiles have no color isn't ordered by color at all.
		/// </summary>
		[Test]
		public void Render_MixedProfiles_ColoredLightsDrawApart_AndMonochromeScenesAreNotOrdered()
		{
			var colored = Profile(LightProfileSource.Model, 0.3f, new Color(1f, 0.6f, 0.2f), new Color(0.2f, 0.3f, 1f));
			var other = new Vector3(-1.2f, 0.4f, 3f);
			void AddMonochrome(RenderScene scene)
			{
				var data = RenderScene.DefaultTestPointLight();
				data.Range = Range;
				scene.AddPointLight(other, data);
			}

			try
			{
				var both = Render(new[] { colored }, 1, LookupTableBaking.PreferGpuCompute, extraLights: AddMonochrome,
					afterLitRender: pass => Assert.IsTrue(pass.LastCullingPartitionedByProfile));
				var coloredAlone = Render(new[] { colored }, 1, LookupTableBaking.PreferGpuCompute);
				var monochromeAlone = Render(new[] { colored }, 0, LookupTableBaking.PreferGpuCompute, position: other);
				AssertClose(both, (x, y) => Rgb(coloredAlone.Pixel(x, y)) + Rgb(monochromeAlone.Pixel(x, y)), 0.005, 0.002,
					"mixed scene");

				// No profile with color: no ordering by color, no colored draws.
				colored.ColorMode = LightProfileColorMode.None;
				Render(new[] { colored }, 1, LookupTableBaking.PreferGpuCompute, extraLights: AddMonochrome,
					afterLitRender: pass => Assert.IsFalse(pass.LastCullingPartitionedByProfile));
			}
			finally
			{
				Object.DestroyImmediate(colored);
			}
		}
	}
}

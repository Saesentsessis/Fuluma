using System;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.Culling;
using Saesentsessis.Fuluma.Rendering.Lookup;
using Saesentsessis.Fuluma.Rendering.Proxy;
using Saesentsessis.Fuluma.Rendering.URP;
using Saesentsessis.Fuluma.Tests.Editor.Utils;
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// Spot light profiles with a two-color gradient (<see cref="LightProfileColorMode.TwoColorGradient"/>): every table
	/// read of the profiled estimator also reads the gradient table (the Blend-weighted integral), so each channel gets the
	/// monochrome profile's estimate of its own integral. Checked per channel against a brute force, against the monochrome
	/// light where the colors make them equal (Accurate and Fast LODs), with a keep box, and for culling's three-way split.
	/// </summary>
	public class SpotLightColorProfileTests
	{
		private const int Size = 48;
		private static readonly Vector3 LightPosition = new(-3f, 0f, 6f);
		private static readonly Vector3 LightDirection = Vector3.right;

		[SetUp]
		public void SetUp() => GpuRequirement.IgnoreUnlessFakeLightsDraw();

		/// <summary>
		/// A Spot Light Profile with Henyey-Greenstein <paramref name="anisotropy"/>, the angular profile
		/// <c>x^angularPower</c> over the falloff's argument (its curve runs from the inner cone, so it holds
		/// <c>(1 - t)^angularPower</c>), and a two-color gradient (none when <paramref name="core"/> is null).
		/// </summary>
		private static SpotLightProfile Profile(float anisotropy, float angularPower, Color? core, Color edge = default,
			AnimationCurve blend = null)
		{
			var profile = ScriptableObject.CreateInstance<SpotLightProfile>();
			profile.Source = LightProfileSource.Model;
			profile.Anisotropy = anisotropy;

			var curve = new AnimationCurve();
			for (var i = 0; i <= 64; i++)
			{
				var t = i / 64f;
				curve.AddKey(new Keyframe(t, math.pow(1f - t, angularPower)));
			}

			for (var i = 0; i < curve.length; i++)
				curve.SmoothTangents(i, 0f);

			profile.AngularProfile = curve;
			if (core != null)
			{
				profile.ColorMode = LightProfileColorMode.TwoColorGradient;
				profile.CoreColor = core.Value;
				profile.EdgeColor = edge;
				profile.ColorBlend = blend ?? AnimationCurve.EaseInOut(0f, 0f, 1f, 1f);
			}

			return profile;
		}

		/// <summary>
		/// One white spot light with <paramref name="profiles"/>[profile - 1], rendered; every LOD at
		/// <paramref name="quality"/>.
		/// </summary>
		private static LightContribution Render(LightProfile[] profiles, ushort profile, out Ray[] rays,
			LightQuality quality = LightQuality.Accurate, bool keepBox = false, Action<RenderScene> extraLights = null,
			Action<FulumaSpotLightRenderPass> afterLitRender = null, Vector3? position = null)
		{
			var descriptor = ScriptableObject.CreateInstance<SpotLightProxyArrayDescriptor>();
			descriptor.SetLods(new[]
			{
				new SpotLightProxyDescriptor(0.25f, quality, 16, 12, 9, 7, 4),
				new SpotLightProxyDescriptor(0f, quality, 10, 7, 4)
			});

			try
			{
				using var scene = new RenderScene(size: Size);
				scene.SetCamera(Vector3.zero, Vector3.forward);
				scene.UseScattering(ScatteringPhase.Isotropic, 0f, DistanceFalloff.RangeScaled, LampGlare.None);
				scene.UseProxyDescriptor(descriptor);
				scene.UseSpotLightProfiles(profiles);

				var data = RenderScene.DefaultTestLight();
				data.Profile = profile;
				var rotation = Quaternion.LookRotation(LightDirection);
				var at = position ?? LightPosition;
				if (keepBox)
				{
					var box = scene.AddClipBox(Matrix4x4.Translate(at), new ClipBoxData { Size = Vector3.one * (2.5f * data.Range) });
					scene.UseClipBoxes(true, FulumaSpotLightRenderPass.MinClipBoxPieces);
					scene.AddLight(at, rotation, data, ClipBoxReference.Keep(box));
				}
				else
				{
					scene.AddLight(at, rotation, data);
				}

				extraLights?.Invoke(scene);
				rays = new Ray[Size * Size];
				for (var y = 0; y < Size; y++)
				for (var x = 0; x < Size; x++)
					rays[y * Size + x] = scene.PixelRay(x, y);

				return scene.RenderLightContribution(() => afterLitRender?.Invoke(scene.Feature.SpotLightRenderPass));
			}
			finally
			{
				Object.DestroyImmediate(descriptor);
			}
		}

		private static LightContribution Render(LightProfile[] profiles, ushort profile, LightQuality quality = LightQuality.Accurate,
			bool keepBox = false, Action<RenderScene> extraLights = null, Action<FulumaSpotLightRenderPass> afterLitRender = null,
			Vector3? position = null)
			=> Render(profiles, profile, out _, quality, keepBox, extraLights, afterLitRender, position);

		/// <summary>
		/// The colored glow along one ray by brute force (midpoint rule over 30 units, double): range-scaled window, lamp
		/// size 2% of the range, the profile's phase, the angular falloff <c>x^angularPower</c> and the color mix at every
		/// step. White light of intensity 1, the default test light's cone.
		/// </summary>
		private static double3 BruteForce(Ray ray, SpotLightProfile profile, float angularPower)
		{
			var light = new BruteForceGlow.SpotLight(LightPosition, LightDirection, RenderScene.DefaultTestLight());
			var origin = (double3)(float3)ray.origin;
			var direction = math.normalize((double3)(float3)ray.direction);
			var apex = (double3)light.Apex;
			var axis = (double3)light.Axis;
			double range = light.Range;
			var g = (double)profile.Anisotropy;
			var core = Linear(profile.CoreColor);
			var edge = Linear(profile.EdgeColor);
			var epsilon2 = 0.02 * 0.02 * range * range;

			const int steps = 20000;
			const double length = 30.0;
			var dt = length / steps;
			var sum = double3.zero;
			for (var i = 0; i < steps; i++)
			{
				var toPoint = origin + direction * ((i + 0.5) * dt) - apex;
				var d2 = math.dot(toPoint, toPoint);
				var axial = math.dot(toPoint, axis);
				if (d2 > range * range || axial <= 0.0)
					continue;

				var d = math.sqrt(d2);
				var x = math.saturate((axial / d - light.CosOuter) * light.AngleScale);
				if (x <= 0.0)
					continue;

				var window = math.saturate(1.0 - d2 / (range * range));
				var phase = 1.0;
				if (g > 0.0)
				{
					var cos = math.dot(toPoint, -direction) / d;
					phase = (1.0 - g * g) / math.pow(1.0 + g * g - 2.0 * g * cos, 1.5);
				}

				var blend = math.saturate((double)profile.ColorBlend.Evaluate((float)(d / range)));
				sum += (core + (edge - core) * blend) * (window * window * phase * math.pow(x, angularPower) / (d2 + epsilon2) * dt);
			}

			return sum * range / (4.0 * math.PI_DBL);
		}

		private static double3 Linear(Color color)
		{
			var linear = QualitySettings.activeColorSpace == ColorSpace.Linear ? color.linear : color;
			return new double3(linear.r, linear.g, linear.b);
		}

		private static double3 Rgb(Color pixel) => new(pixel.r, pixel.g, pixel.b);

		/// <summary>
		/// Every channel of <paramref name="rendered"/> against <paramref name="expected"/> on a grid of pixels: the worst
		/// relative error where a channel is at least 5% of its brightest pixel (fainter ones within 2% of it), the mean, and
		/// the channel totals.
		/// </summary>
		private static void AssertClose(LightContribution rendered, Func<int, int, double3> expected, double tolerance,
			double meanTolerance, double totalTolerance, string what)
		{
			var brightest = double3.zero;
			for (var y = 1; y < Size; y += 3)
			for (var x = 1; x < Size; x += 3)
				brightest = math.max(brightest, expected(x, y));

			Assert.Greater(math.cmax(brightest), 0.0, $"{what}: the light should be in view.");

			var worst = 0.0;
			var errorSum = 0.0;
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

					if (reference[channel] < 0.05 * brightest[channel])
					{
						if (math.abs(value[channel] - reference[channel]) >= 0.02 * brightest[channel])
							Assert.Fail($"{what}: pixel ({x}, {y}) channel {channel}: {value[channel]:G5} vs {reference[channel]:G5}.");

						continue;
					}

					compared++;
					var error = math.abs(value[channel] / reference[channel] - 1.0);
					errorSum += error;
					if (error > worst)
					{
						worst = error;
						worstText = $"({x}, {y}) channel {channel}: {value[channel]:G5} vs {reference[channel]:G5}";
					}
				}
			}

			var totalError = math.cmax(math.abs(renderedTotal / math.max(expectedTotal, 1e-30) - 1.0));
			var mean = compared > 0 ? errorSum / compared : 0.0;
			TestContext.WriteLine($"ACCURACY {what}: {compared} channel samples, worst {worst:P2} at {worstText}, mean {mean:P2}, " +
			                      $"totals {totalError:P3}");
			Assert.Greater(compared, 30, $"{what}: the light should cover many pixels.");
			Assert.Less(worst, tolerance, $"{what}: worst pixel {worstText}");
			Assert.Less(mean, meanTolerance, $"{what}: mean");
			Assert.Less(totalError, totalTolerance, $"{what}: channel totals");
			Assert.AreEqual(0, rendered.BadPixelCount, $"{what}: NaN, infinite or negative pixels.");
		}

		/// <summary>
		/// A warm core blending into a cool edge, isotropic and forward-scattering, default and linear penumbras: every
		/// channel within the profiled estimator's accuracy of the brute force (monochrome: worst 3.4%, mean 1.1%).
		/// </summary>
		[TestCase(0f, 2f)]
		[TestCase(0.7f, 2f)]
		[TestCase(0.5f, 1f)]
		public void Render_TwoColorGradient_MatchesBruteForce(float anisotropy, float angularPower)
		{
			var profile = Profile(anisotropy, angularPower, new Color(1f, 0.55f, 0.2f), new Color(0.2f, 0.45f, 1f));
			try
			{
				var rendered = Render(new LightProfile[] { profile }, 1, out var rays, afterLitRender: pass =>
				{
					Assert.IsTrue(pass.ProfilesDrawing);
					Assert.GreaterOrEqual(pass.GradientSliceOfProfile(1), 0, "The profile has a gradient slice.");
					var material = pass.StaticMaterial(LightQuality.Accurate, ClipClasses.NoBoxes, LightClasses.ProfiledTwoColor);
					Assert.IsNotNull(material, "No two-color material drew.");
					Assert.IsTrue(material.IsKeywordEnabled("_FULUMA_SPOT_PROFILE_2COLOR"));
					Assert.IsFalse(material.IsKeywordEnabled("_FULUMA_SPOT_PROFILE"));
				});
				AssertClose(rendered, (x, y) => BruteForce(rays[y * Size + x], profile, angularPower), 0.06, 0.02, 0.03,
					$"g {anisotropy}, x^{angularPower}");
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		/// <summary>
		/// With a Blend of 1 everywhere the gradient integral equals the chord integral, so the colored light is the
		/// monochrome one tinted by the edge color: exercises the gradient table reads and differences on their own, at
		/// Accurate and Fast LODs.
		/// </summary>
		[TestCase(LightQuality.Accurate)]
		[TestCase(LightQuality.Fast)]
		public void Render_TwoColorGradient_BlendOne_EqualsEdgeTintedMonochrome(LightQuality quality)
		{
			var edge = new Color(0.3f, 0.6f, 1f);
			var colored = Profile(0.6f, 1f, new Color(1f, 0.2f, 0.2f), edge, AnimationCurve.Constant(0f, 1f, 1f));
			var monochrome = Profile(0.6f, 1f, null);
			try
			{
				var tinted = Render(new LightProfile[] { colored }, 1, quality);
				var plain = Render(new LightProfile[] { monochrome }, 1, quality);
				var edgeLinear = Linear(edge);
				AssertClose(tinted, (x, y) => Rgb(plain.Pixel(x, y)) * edgeLinear, 0.01, 0.005, 0.005, $"blend 1, {quality}");
			}
			finally
			{
				Object.DestroyImmediate(colored);
				Object.DestroyImmediate(monochrome);
			}
		}

		/// <summary>
		/// A keep box around the whole light changes nothing: the colored clip variants integrate both tables piece by piece
		/// like the unclipped one.
		/// </summary>
		[Test]
		public void Render_TwoColorGradient_WithAKeepBox_MatchesUnclipped()
		{
			var profile = Profile(0.5f, 2f, new Color(1f, 0.3f, 0.3f), new Color(0.3f, 1f, 0.6f));
			try
			{
				var unclipped = Render(new LightProfile[] { profile }, 1);
				var clipped = Render(new LightProfile[] { profile }, 1, keepBox: true, afterLitRender: pass =>
				{
					var material = pass.StaticMaterial(LightQuality.Accurate, ClipClasses.OneBox, LightClasses.ProfiledTwoColor);
					Assert.IsNotNull(material, "The light draws with the one-box two-color variant.");
				});
				AssertClose(clipped, (x, y) => Rgb(unclipped.Pixel(x, y)), 0.01, 0.003, 0.003, "keep box");
			}
			finally
			{
				Object.DestroyImmediate(profile);
			}
		}

		/// <summary>
		/// Unprofiled, monochrome profiled and colored lights in one scene draw in their own classes and add up to each
		/// drawn alone.
		/// </summary>
		[Test]
		public void Render_MixedProfiles_AddUp()
		{
			var colored = Profile(0.3f, 2f, new Color(1f, 0.6f, 0.2f), new Color(0.2f, 0.3f, 1f));
			var monochrome = Profile(0.3f, 1f, null);
			var profiles = new LightProfile[] { colored, monochrome };
			var second = new Vector3(-3f, 1.5f, 8f);
			var third = new Vector3(-3f, -1.5f, 5f);

			void AddOthers(RenderScene scene)
			{
				var data = RenderScene.DefaultTestLight();
				data.Profile = 2;
				scene.AddLight(second, Quaternion.LookRotation(LightDirection), data);
				scene.AddLight(third, Quaternion.LookRotation(LightDirection), RenderScene.DefaultTestLight());
			}

			try
			{
				var all = Render(profiles, 1, extraLights: AddOthers, afterLitRender: pass =>
				{
					Assert.IsTrue(pass.Culler.PartitionedByProfile);
					Assert.IsNotNull(pass.StaticMaterial(LightQuality.Accurate, ClipClasses.NoBoxes, LightClasses.ProfiledTwoColor));
					Assert.IsNotNull(pass.StaticMaterial(LightQuality.Accurate, ClipClasses.NoBoxes, LightClasses.Profiled));
				});
				var coloredAlone = Render(profiles, 1);
				var monochromeAlone = Render(profiles, 2, position: second);
				var unprofiledAlone = Render(profiles, 0, position: third);
				AssertClose(all,
					(x, y) => Rgb(coloredAlone.Pixel(x, y)) + Rgb(monochromeAlone.Pixel(x, y)) + Rgb(unprofiledAlone.Pixel(x, y)),
					0.01, 0.003, 0.003, "mixed scene");
			}
			finally
			{
				Object.DestroyImmediate(colored);
				Object.DestroyImmediate(monochrome);
			}
		}
	}
}

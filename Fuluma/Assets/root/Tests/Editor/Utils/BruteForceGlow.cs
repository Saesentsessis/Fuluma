using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Data;
using Saesentsessis.Fuluma.Rendering.URP;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Fuluma.Tests.Editor.Utils
{
#if UNITY_6000_5_OR_NEWER
	// The verification flag: whether this domain's Burst code was checked against Mono (code changes reload the domain).
	[NoAutoStaticsCleanup]
#endif
	/// <summary>
	/// The brute-force references the render tests compare the shaders with: the light model integrated numerically
	/// along a view ray (midpoint rule), for spot lights, point lights and the point light shader's unit light.
	/// </summary>
	/// <remarks>
	/// Each integral is one static function, the specification. Called from managed code it runs in Mono; the batch
	/// entry points (the overloads taking every ray) run
	/// the very same function in Burst jobs over every ray in parallel, tens of times faster. Before the first batch, the
	/// Burst results are checked against Mono on a fixed set of rays covering every light model, clip regions, inside and
	/// outside rays (<see cref="VerifyBurstMatchesManaged"/>, also a test of its own), so the fast path can't drift from
	/// the specification. Strict float mode keeps Burst from reordering the sums.
	/// </remarks>
	internal static class BruteForceGlow
	{
		/// <summary>
		/// Largest relative difference allowed between the Burst and the Mono result of one ray (on top of a tiny absolute
		/// floor for rays without glow). Both run the same code in strict float mode; only <c>pow</c> may round differently.
		/// </summary>
		public const double MaxBurstRelativeDifference = 1e-5;

		private const int SpotSteps = 40000;
		private const float SpotMaxDistance = 30f;
		private const int PointSteps = 20000;

		private static bool s_verified;

		/// <summary>
		/// A spot light as the spot reference reads it: apex, unit axis and the packed light's range and angles, and the
		/// penumbra's shape: the angular profile <c>x^AngularPower</c> (2: the default, spot lights without a profile).
		/// </summary>
		public readonly struct SpotLight
		{
			public readonly float3 Apex;
			public readonly float3 Axis;
			public readonly float Range;
			public readonly float CosOuter;
			public readonly float AngleScale;
			public readonly float AngularPower;

			public SpotLight(float3 apex, float3 axis, in SpotLightData data, float angularPower = 2f)
			{
				var packed = data.Pack();
				Apex = apex;
				Axis = axis;
				Range = packed.Range;
				CosOuter = packed.CosOuter;
				AngleScale = (float)packed.AngleScale;
				AngularPower = angularPower;
			}
		}

		/// <summary>
		/// A point light as the point reference reads it (white, intensity 1).
		/// </summary>
		public readonly struct PointLight
		{
			public readonly float3 Position;
			public readonly double Range;

			/// <summary>
			/// Henyey-Greenstein's g; 0: isotropic.
			/// </summary>
			public readonly double Anisotropy;

			public readonly bool UnityFalloff;
			public readonly bool PointLamp;

			public PointLight(float3 position, double range, double anisotropy, bool unityFalloff, bool pointLamp)
			{
				Position = position;
				Range = range;
				Anisotropy = anisotropy;
				UnityFalloff = unityFalloff;
				PointLamp = pointLamp;
			}
		}

		// ---------- The specification: one ray ----------

		/// <summary>
		/// Numerical integral of the spot light's inverse-square model along a ray, as the shader defines it: window
		/// saturate(1 - d^2/r^2)^2 / (d^2 + e^2) with e = 2% of the range, normalized by range / (4 pi), times the angular
		/// falloff saturate((cos - cosOuter) * angleScale)^2, inside the range sphere. <paramref name="model"/> picks the
		/// variants: URP's window (1 - (d^2/r^2)^2)^2 without the range scale and 1 / (4 pi), a point lamp (e = 0), and
		/// Henyey-Greenstein's phase relative to isotropic scattering. 40000 steps over the first 30 units of the ray.
		/// </summary>
		/// <param name="direction">Unit ray direction.</param>
		/// <param name="region">Only points in it count (a clipped light's region); default: all.</param>
		public static float Spot(float3 origin, float3 direction, in SpotLight light, in LightModel model, in ClipRegion region)
		{
			var range = light.Range;
			var epsilon = model.Glare == LampGlare.None ? 0.02f * range : 0f;

			const float step = SpotMaxDistance / SpotSteps;
			var total = 0.0;

			for (var i = 0; i < SpotSteps; i++)
			{
				var t = (i + 0.5f) * step;
				var point = origin + direction * t;
				var toPoint = point - light.Apex;
				var d2 = math.dot(toPoint, toPoint);
				var axial = math.dot(toPoint, light.Axis);
				if (d2 > range * range || axial <= 0f)
					continue;

				if (region.IsClipped && region.Contains(point) == false)
					continue;

				var distance = math.sqrt(d2);
				var cosAngle = axial / distance;
				var falloff = math.saturate((cosAngle - light.CosOuter) * light.AngleScale);
				if (falloff <= 0f)
					continue;

				var angular = light.AngularPower == 2f ? falloff * falloff : math.pow(falloff, light.AngularPower);
				var rangeFraction = d2 / (range * range);
				var window = model.Falloff == DistanceFalloff.Unity
					? math.saturate(1f - rangeFraction * rangeFraction)
					: math.saturate(1f - rangeFraction);

				// Light leaves the lamp toward the point and scatters back along the ray.
				var phase = model.PhaseRelativeToIsotropic(math.dot(toPoint, -direction) / distance);
				total += (double)window * window / (d2 + epsilon * epsilon) * angular * phase * step;
			}

			return (float)(model.Falloff == DistanceFalloff.Unity ? total : total * range * 0.25 / math.PI);
		}

		/// <summary>
		/// The point light's glow along a ray by brute force (midpoint rule in s, 20000 steps over the chord in front of the
		/// ray's origin): the shader's model for a white light of intensity 1.
		/// </summary>
		/// <param name="direction">Unit ray direction.</param>
		/// <param name="region">Only points in it count (a clipped light's region); default: all.</param>
		public static double Point(float3 origin, float3 direction, in PointLight light, in ClipRegion region)
			=> PointRelative((double3)(origin - light.Position), math.normalize((double3)direction), light.Range,
				light.Anisotropy, light.UnityFalloff, light.PointLamp, region, origin, direction);

		/// <summary>
		/// The single-ray Point overload with the ray given relative to the light, in
		/// double precision (the point light shader's unit light: range 1 at the origin).
		/// </summary>
		public static double PointRelative(double3 origin, double3 direction, double range, double g, bool unityFalloff,
			bool pointLamp)
			=> PointRelative(origin, direction, range, g, unityFalloff, pointLamp, default, float3.zero, float3.zero);

		/// <param name="worldOrigin">The ray in world space, for the clip region only.</param>
		private static double PointRelative(double3 origin, double3 direction, double r, double g, bool unityFalloff,
			bool pointLamp, in ClipRegion region, float3 worldOrigin, float3 worldDirection)
		{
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

			// The lamp size pads h (FULUMA_SOURCE_RADIUS), or keeps it above FULUMA_POINT_LAMP_MIN_H for a point lamp.
			var paddedH2 = pointLamp ? math.max(h2, 1e-8 * r * r) : h2 + 0.02 * 0.02 * r * r;

			var ds = (far - near) / PointSteps;
			var sum = 0.0;
			for (var i = 0; i < PointSteps; i++)
			{
				var t = near + (i + 0.5) * ds;
				var s = t - tClosest;
				if (region.IsClipped && region.Contains(worldOrigin + worldDirection * (float)t) == false)
					continue;

				var d2 = h2 + s * s;
				var x = d2 / (r * r);
				var window = unityFalloff ? math.saturate(1.0 - x * x) : math.saturate(1.0 - x);
				var phase = 1.0;
				if (g > 0.0)
				{
					var cos = -s / math.sqrt(math.max(d2, 1e-24));
					phase = (1.0 - g * g) / math.pow(1.0 + g * g - 2.0 * g * cos, 1.5);
				}

				sum += window * window * phase / (paddedH2 + s * s) * ds;
			}

			return unityFalloff ? sum : sum * r / (4.0 * math.PI_DBL);
		}

		// ---------- Batches: the same functions in Burst, one ray per job index ----------

		/// <summary>
		/// The single-ray overload for every ray, in parallel.
		/// </summary>
		public static float[] Spot(IReadOnlyList<Ray> rays, in SpotLight light, in LightModel model, in ClipRegion region)
		{
			VerifyOnce();
			return RunSpot(rays, light, model, region);
		}

		/// <summary>
		/// The single-ray Point overload for every ray, in parallel.
		/// </summary>
		public static double[] Point(IReadOnlyList<Ray> rays, in PointLight light, in ClipRegion region)
		{
			VerifyOnce();
			return RunPoint(rays, light, region);
		}

		/// <summary>
		/// The single-ray overload for every origin and direction, in
		/// parallel.
		/// </summary>
		public static double[] PointRelative(IReadOnlyList<double3> origins, IReadOnlyList<double3> directions, double range,
			double g, bool unityFalloff, bool pointLamp)
		{
			VerifyOnce();
			return RunPointRelative(origins, directions, range, g, unityFalloff, pointLamp);
		}

		// ---------- Verification ----------

		/// <summary>
		/// Runs a fixed set of rays through Mono and through the Burst jobs and fails the calling test when any result
		/// differs by more than <see cref="MaxBurstRelativeDifference"/>. Returns a one-line summary.
		/// </summary>
		public static string VerifyBurstMatchesManaged()
		{
			var worst = 0.0;
			var rays = 0;

			foreach (var (light, model, region, spotRays) in SpotCases())
			{
				var burst = RunSpot(spotRays, light, model, region);
				for (var i = 0; i < spotRays.Length; i++)
				{
					var mono = Spot(spotRays[i].origin, spotRays[i].direction, light, model, region);
					worst = math.max(worst, Check(mono, burst[i], $"spot ray {i}, model {model.Phase}/{model.Falloff}/{model.Glare}"));
					rays++;
				}
			}

			foreach (var (light, region, pointRays) in PointCases())
			{
				var burst = RunPoint(pointRays, light, region);
				for (var i = 0; i < pointRays.Length; i++)
				{
					var mono = Point(pointRays[i].origin, pointRays[i].direction, light, region);
					worst = math.max(worst, Check(mono, burst[i], $"point ray {i}, g {light.Anisotropy}"));
					rays++;
				}
			}

			var origins = new[] { new double3(0.0, 0.0, -3.0), new double3(0.0, 0.0, -0.5), new double3(0.2, -0.1, -0.4) };
			var directions = new[]
			{
				math.normalize(new double3(0.1, 0.05, 1.0)), math.normalize(new double3(-0.3, 0.2, 1.0)),
				math.normalize(new double3(0.0, 0.0, 1.0))
			};

			foreach (var (g, unityFalloff, pointLamp) in new[] { (0.0, false, false), (0.3, false, false), (0.0, true, false), (0.0, false, true) })
			{
				var burst = RunPointRelative(origins, directions, 1.0, g, unityFalloff, pointLamp);
				for (var i = 0; i < origins.Length; i++)
				{
					var mono = PointRelative(origins[i], directions[i], 1.0, g, unityFalloff, pointLamp);
					worst = math.max(worst, Check(mono, burst[i], $"unit point ray {i}, g {g}"));
					rays++;
				}
			}

			return $"{rays} rays, worst relative difference between Burst and Mono {worst:E2} (Burst compilation " +
			       $"{(BurstCompiler.IsEnabled ? "on" : "off")})";
		}

		private static void VerifyOnce()
		{
			if (s_verified)
				return;

			VerifyBurstMatchesManaged();
			s_verified = true;
		}

		private static double Check(double mono, double burst, string what)
		{
			var difference = math.abs(burst - mono);
			var relative = difference / math.max(math.abs(mono), 1e-12);
			if (difference > 1e-12 && relative > MaxBurstRelativeDifference)
				Assert.Fail($"The Burst brute force drifted from the managed one: {what}: Burst {burst:R}, Mono {mono:R}.");

			return difference > 1e-12 ? relative : 0.0;
		}

		/// <summary>
		/// Spot lights with every light model, a clip region (keep minus subtract), rays from outside, from inside the cone
		/// and missing it.
		/// </summary>
		private static IEnumerable<(SpotLight, LightModel, ClipRegion, Ray[])> SpotCases()
		{
			var data = new SpotLightData { Color = new Color32(255, 255, 255, 255), Intensity = 1f, Range = 5f, InnerAngleDegrees = 30f, OuterAngleDegrees = 60f };
			var light = new SpotLight(new float3(0f, -2.5f, 6f), new float3(0f, 1f, 0f), data);
			var rays = new[]
			{
				new Ray(Vector3.zero, new Vector3(0.05f, 0f, 1f)), new Ray(Vector3.zero, new Vector3(-0.2f, -0.3f, 1f)),
				new Ray(new Vector3(0f, -1f, 6f), new Vector3(0.3f, 0.1f, 1f)), new Ray(Vector3.zero, new Vector3(0f, 1f, 0.2f))
			};

			var region = ClipRegion.From(new[]
			{
				(Matrix4x4.TRS(new Vector3(0f, -1f, 6f), Quaternion.Euler(0f, 20f, 0f), Vector3.one), new ClipBoxData { Size = new Vector3(4f, 3f, 4f) }, ClipBoxRole.Keep),
				(Matrix4x4.TRS(new Vector3(0.3f, -1f, 6f), Quaternion.identity, Vector3.one), new ClipBoxData { Size = new Vector3(0.5f, 4f, 0.5f) }, ClipBoxRole.Subtract)
			});

			yield return (light, default, default, rays);
			yield return (light, new LightModel(ScatteringPhase.HenyeyGreenstein, 0.7f, DistanceFalloff.RangeScaled, LampGlare.None), default, rays);
			yield return (light, new LightModel(ScatteringPhase.Isotropic, 0f, DistanceFalloff.Unity, LampGlare.Point), default, rays);
			yield return (light, default, region, rays);
		}

		/// <summary>
		/// Point lights isotropic and Henyey-Greenstein, Unity falloff, a point lamp, a clip region; rays from outside, from
		/// inside and missing.
		/// </summary>
		private static IEnumerable<(PointLight, ClipRegion, Ray[])> PointCases()
		{
			var position = new float3(0f, 0.3f, 6f);
			var rays = new[]
			{
				new Ray(Vector3.zero, new Vector3(0.02f, 0.05f, 1f)), new Ray(Vector3.zero, new Vector3(0.3f, -0.2f, 1f)),
				new Ray(new Vector3(0f, 0.5f, 5.5f), new Vector3(0.1f, 0.1f, 1f)), new Ray(Vector3.zero, new Vector3(1f, 0f, 0.1f))
			};

			var region = ClipRegion.From(new[]
			{
				(Matrix4x4.TRS(new Vector3(0f, 0f, 6f), Quaternion.Euler(10f, 0f, 0f), Vector3.one), new ClipBoxData { Size = new Vector3(3f, 2f, 3f) }, ClipBoxRole.Keep),
				(Matrix4x4.TRS(new Vector3(0.4f, 0f, 6f), Quaternion.identity, Vector3.one), new ClipBoxData { Size = new Vector3(0.6f, 3f, 0.6f) }, ClipBoxRole.Subtract)
			});

			yield return (new PointLight(position, 3.0, 0.0, false, false), default, rays);
			yield return (new PointLight(position, 3.0, 0.3, false, false), default, rays);
			yield return (new PointLight(position, 3.0, 0.0, true, true), default, rays);
			yield return (new PointLight(position, 3.0, 0.0, false, false), region, rays);
		}

		// ---------- Jobs ----------

		private static float[] RunSpot(IReadOnlyList<Ray> rays, in SpotLight light, in LightModel model, in ClipRegion region)
		{
			using var origins = Origins(rays);
			using var directions = Directions(rays);
			using var glow = new NativeArray<float>(rays.Count, Allocator.TempJob);

			new SpotJob { Origins = origins, Directions = directions, Light = light, Model = model, Region = region, Glow = glow }
				.Schedule(rays.Count, 1).Complete();

			return glow.ToArray();
		}

		private static double[] RunPoint(IReadOnlyList<Ray> rays, in PointLight light, in ClipRegion region)
		{
			using var origins = Origins(rays);
			using var directions = Directions(rays);
			using var glow = new NativeArray<double>(rays.Count, Allocator.TempJob);

			new PointJob { Origins = origins, Directions = directions, Light = light, Region = region, Glow = glow }
				.Schedule(rays.Count, 1).Complete();

			return glow.ToArray();
		}

		private static double[] RunPointRelative(IReadOnlyList<double3> origins, IReadOnlyList<double3> directions, double range,
			double g, bool unityFalloff, bool pointLamp)
		{
			using var nativeOrigins = new NativeArray<double3>(System.Linq.Enumerable.ToArray(origins), Allocator.TempJob);
			using var nativeDirections = new NativeArray<double3>(System.Linq.Enumerable.ToArray(directions), Allocator.TempJob);
			using var glow = new NativeArray<double>(origins.Count, Allocator.TempJob);

			new PointRelativeJob
			{
				Origins = nativeOrigins, Directions = nativeDirections, Range = range, Anisotropy = g, UnityFalloff = unityFalloff,
				PointLamp = pointLamp, Glow = glow
			}.Schedule(origins.Count, 1).Complete();

			return glow.ToArray();
		}

		private static NativeArray<float3> Origins(IReadOnlyList<Ray> rays)
		{
			var array = new NativeArray<float3>(rays.Count, Allocator.TempJob);
			for (var i = 0; i < rays.Count; i++)
				array[i] = rays[i].origin;
			return array;
		}

		private static NativeArray<float3> Directions(IReadOnlyList<Ray> rays)
		{
			var array = new NativeArray<float3>(rays.Count, Allocator.TempJob);
			for (var i = 0; i < rays.Count; i++)
				array[i] = rays[i].direction;
			return array;
		}

		[BurstCompile(CompileSynchronously = true, FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.High)]
		private struct SpotJob : IJobParallelFor
		{
			[ReadOnly] public NativeArray<float3> Origins;
			[ReadOnly] public NativeArray<float3> Directions;
			public SpotLight Light;
			public LightModel Model;
			public ClipRegion Region;
			[WriteOnly] public NativeArray<float> Glow;

			public void Execute(int index) => Glow[index] = Spot(Origins[index], Directions[index], Light, Model, Region);
		}

		[BurstCompile(CompileSynchronously = true, FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.High)]
		private struct PointJob : IJobParallelFor
		{
			[ReadOnly] public NativeArray<float3> Origins;
			[ReadOnly] public NativeArray<float3> Directions;
			public PointLight Light;
			public ClipRegion Region;
			[WriteOnly] public NativeArray<double> Glow;

			public void Execute(int index) => Glow[index] = Point(Origins[index], Directions[index], Light, Region);
		}

		[BurstCompile(CompileSynchronously = true, FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.High)]
		private struct PointRelativeJob : IJobParallelFor
		{
			[ReadOnly] public NativeArray<double3> Origins;
			[ReadOnly] public NativeArray<double3> Directions;
			public double Range;
			public double Anisotropy;
			public bool UnityFalloff;
			public bool PointLamp;
			[WriteOnly] public NativeArray<double> Glow;

			public void Execute(int index)
				=> Glow[index] = PointRelative(Origins[index], Directions[index], Range, Anisotropy, UnityFalloff, PointLamp);
		}
	}
}

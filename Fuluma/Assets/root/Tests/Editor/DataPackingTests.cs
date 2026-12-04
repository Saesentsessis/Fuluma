using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Fuluma.Core;
using Saesentsessis.Fuluma.Data;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;
using UnityEngine;

namespace Saesentsessis.Fuluma.Tests.Editor
{
	/// <summary>
	/// The packed (GPU) forms of the authoring data, checked on the CPU through the same Burst kernels the store packs
	/// with. No graphics device needed.
	/// </summary>
	public class DataPackingTests
	{
		/// <summary>
		/// Largest angle allowed between the direction the shader decodes and the one culling uses. The packing keeps
		/// 16 bits of azimuth (one step = 360 / 65535 = 0.00549 degrees) and 16 of elevation (0.00275 degrees), both
		/// rounded, so a direction can be up to half a step off in each: sqrt(0.00275^2 + 0.00137^2) = 0.00307 degrees.
		/// 0.0035 leaves room for float32 rounding in the axis and atan2 (a float32 replica measured 0.00307 worst over
		/// 400k random rotations, 0.00139 near the poles). Truncating (0.00614) or an asin elevation (0.03 near the poles)
		/// fails it.
		/// </summary>
		private const float MaxDirectionErrorDegrees = 0.0035f;

		/// <summary>
		/// Seed of the random directions around the poles.
		/// </summary>
		private const int PoleSeed = 1201;

		/// <summary>
		/// The shader's decode (<c>FulumaDecodePolarDirection</c> in FulumaSpotLightInput.hlsl), in double precision so
		/// only the packing's own error is measured.
		/// </summary>
		private static double3 DecodeDirection(uint packed)
		{
			var azimuth = ((packed >> 16) / 65535.0 * 2.0 - 1.0) * math.PI_DBL;
			var elevation = ((packed & 0xFFFF) / 65535.0 * 2.0 - 1.0) * (0.5 * math.PI_DBL);
			return new double3(math.cos(elevation) * math.sin(azimuth), math.sin(elevation), math.cos(elevation) * math.cos(azimuth));
		}

		/// <summary>
		/// Degrees between two unit vectors, accurate for tiny angles (acos of a dot product isn't).
		/// </summary>
		private static double AngleDegrees(double3 a, double3 b)
			=> math.degrees(2.0 * math.asin(math.min(1.0, 0.5 * math.length(math.normalize(a) - math.normalize(b)))));

		/// <summary>
		/// Directions spread evenly over the sphere (a Fibonacci spiral), then the ones the polar form is weakest at: both
		/// poles and their surroundings (azimuth undefined, asin steepest), and the back seam where azimuth jumps from
		/// +180 to -180 degrees.
		/// </summary>
		private static IEnumerable<Vector3> Directions()
		{
			const int count = 20000;
			var golden = math.PI_DBL * (3.0 - math.sqrt(5.0));

			for (var i = 0; i < count; i++)
			{
				var y = 1.0 - 2.0 * (i + 0.5) / count;
				var radius = math.sqrt(1.0 - y * y);
				var angle = golden * i;
				yield return new Vector3((float)(math.cos(angle) * radius), (float)y, (float)(math.sin(angle) * radius));
			}

			yield return Vector3.up;
			yield return Vector3.down;
			yield return Vector3.forward;
			yield return Vector3.back;
			yield return Vector3.left;
			yield return Vector3.right;

			foreach (var offset in new[] { 1e-1f, 1e-2f, 1e-3f, 1e-4f, 1e-5f })
			{
				// Around the poles.
				yield return new Vector3(offset, 1f, 0f).normalized;
				yield return new Vector3(0f, 1f, -offset).normalized;
				yield return new Vector3(-offset, -1f, offset).normalized;

				// Either side of the seam, at several elevations.
				yield return new Vector3(offset, 0f, -1f).normalized;
				yield return new Vector3(-offset, 0f, -1f).normalized;
				yield return new Vector3(offset, 0.7f, -1f).normalized;
				yield return new Vector3(-offset, -0.7f, -1f).normalized;
			}

			// Lamps pointing almost straight down or up (ceiling and floor lights): 2000 directions from 0.0006 to 3
			// degrees off each pole.
			var random = new System.Random(PoleSeed);
			for (var i = 0; i < 2000; i++)
			{
				var offPole = math.pow(10.0, -5.0 + 3.7 * random.NextDouble());
				var around = 2.0 * math.PI_DBL * random.NextDouble();
				var y = math.cos(offPole) * (i % 2 == 0 ? -1.0 : 1.0);
				yield return new Vector3((float)(math.sin(offPole) * math.cos(around)), (float)y, (float)(math.sin(offPole) * math.sin(around)));
			}
		}

		/// <summary>
		/// A light's direction exists twice: packed into 32 bits of azimuth and elevation for the shader, and as a plain
		/// vector in the culling record. For directions all over the sphere (rolled around their axis, which must not
		/// matter), at both poles and across the azimuth seam, the direction the shader decodes must be the one culling
		/// uses, and both must be the rotation's forward axis. Guards the two encodings drifting apart (a light culled
		/// where it is drawn, or drawn pointing elsewhere than its gizmo): nothing else exercises
		/// <c>QuaternionUtils</c>' packing directly.
		/// </summary>
		[Test]
		public void PackedDirection_MatchesTheCullingDirection_OverTheWholeSphere()
		{
			var light = SpotLightData.Default;
			var worst = 0.0;
			var worstDirection = Vector3.zero;
			var worstCulling = 0.0;
			var worstAwayFromThePoles = 0.0;
			var index = 0;

			foreach (var direction in Directions())
			{
				// Roll around the axis is not part of a spot light's direction.
				var roll = Quaternion.AngleAxis(index++ * 37f % 360f, Vector3.forward);
				var rotation = Quaternion.FromToRotation(Vector3.forward, direction) * roll;
				var placement = new Placement { Position = new Vector3(1f, 2f, 3f), Rotation = rotation };

				PackingKernels.PlaceNewSpotLight(placement, light, out _, out var transform, out var culling, out _);

				var expected = (double3)(float3)(rotation * Vector3.forward);
				var cullingDirection = (double3)culling.DirectionCosOuter.xyz;
				var decoded = DecodeDirection(transform.PackedDirection);

				Assert.AreEqual(1.0, math.length(cullingDirection), 1e-5, $"Direction {direction}: the culling direction isn't a unit vector.");

				var cullingError = AngleDegrees(cullingDirection, expected);
				worstCulling = math.max(worstCulling, cullingError);
				Assert.Less(cullingError, 1e-3, $"Direction {direction}: the culling direction is off the rotation's forward axis.");

				var error = AngleDegrees(decoded, cullingDirection);
				if (math.abs(direction.y) < 0.999f)
					worstAwayFromThePoles = math.max(worstAwayFromThePoles, error);

				if (error > worst)
				{
					worst = error;
					worstDirection = direction;
				}
			}

			TestContext.WriteLine($"DIRECTION PACKING {index} directions: worst packed-vs-culling angle {worst:F5} degrees at " +
			                      $"({worstDirection.x:F6}, {worstDirection.y:F6}, {worstDirection.z:F6}), {worstAwayFromThePoles:F5} degrees " +
			                      $"more than 2.6 degrees away from the poles; worst culling-vs-rotation angle {worstCulling:F6} degrees");
			Assert.Less(worst, MaxDirectionErrorDegrees,
				$"The shader's direction and the culling direction differ by {worst} degrees at ({worstDirection.x:F7}, " +
				$"{worstDirection.y:F7}, {worstDirection.z:F7}) (pole seed {PoleSeed}); away from the poles the worst is " +
				$"{worstAwayFromThePoles} degrees.");
		}

		// ---------- Rotations that aren't unit quaternions ----------

		/// <summary>
		/// A <see cref="Placement"/> made without a rotation (<c>new Placement { Position = p }</c>) carries the all-zero
		/// quaternion. It must mean "no rotation": the packed direction and the culling direction are both +z, the
		/// culling direction a unit vector.
		/// <para>Guards the easiest mistake with the API producing a light that is drawn one way and culled another, or a
		/// NaN direction.</para>
		/// </summary>
		[Test]
		public void Placement_WithoutARotation_PointsForwardForCullingAndTheShader()
		{
			var placement = new Placement { Position = new Vector3(1f, 2f, 3f) };
			PackingKernels.PlaceNewSpotLight(placement, SpotLightData.Default, out _, out var transform, out var culling, out var sphere);

			var forward = new double3(0.0, 0.0, 1.0);
			Assert.Less(AngleDegrees(DecodeDirection(transform.PackedDirection), forward), MaxDirectionErrorDegrees, "The packed direction.");
			Assert.Less(math.distance((double3)culling.DirectionCosOuter.xyz, forward), 1e-6, "The culling direction.");
			Assert.IsTrue(math.all(math.isfinite(sphere)), "The culling sphere.");
		}

		/// <summary>
		/// A rotation that isn't a unit quaternion (typed into an Inspector, built by hand, accumulated without
		/// normalizing) still names one direction: its normalized form's forward axis. The culling record must hold that
		/// direction as a unit vector, and the shader's packed direction must agree with it, whatever the quaternion's
		/// length. The bounding sphere is built from the culling direction, so a direction of length 5 puts the sphere
		/// five times too far along the axis.
		/// <para>Guards a visible light being culled (and one that is drawn pointing elsewhere than culling thinks)
		/// when a placement's rotation isn't normalized. <c>Placement.Rotation</c> is a public, serializable field. The
		/// store normalizes it while <c>ENABLE_FULUMA_ROTATION_NORMALIZATION</c> is defined (the default); without the
		/// define the test is skipped.</para>
		/// </summary>
		[Test]
		public void Placement_WithAnUnnormalizedRotation_GivesCullingAUnitDirectionTheShaderAgreesWith(
			[Values(0.25f, 0.5f, 2f, 5f)] float length)
		{
#if !ENABLE_FULUMA_ROTATION_NORMALIZATION
			Assert.Ignore("ENABLE_FULUMA_ROTATION_NORMALIZATION is off: the caller guarantees unit rotations.");
#endif
			var worstLength = 0.0;
			var worstCulling = 0.0;
			var worstPacked = 0.0;
			var worstSphere = 0.0;
			var random = new System.Random(808);

			for (var i = 0; i < 200; i++)
			{
				var unit = Quaternion.Euler((float)random.NextDouble() * 360f, (float)random.NextDouble() * 360f, (float)random.NextDouble() * 360f);
				var scaled = new Quaternion(unit.x * length, unit.y * length, unit.z * length, unit.w * length);
				var position = new Vector3(1f, 2f, 3f);

				PackingKernels.PlaceNewSpotLight(new Placement { Position = position, Rotation = scaled }, SpotLightData.Default, out _,
					out var transform, out var culling, out var sphere);
				PackingKernels.PlaceNewSpotLight(new Placement { Position = position, Rotation = unit }, SpotLightData.Default, out _, out _,
					out _, out var unitSphere);

				var expected = (double3)(float3)(unit * Vector3.forward);
				var cullingDirection = (double3)culling.DirectionCosOuter.xyz;

				worstLength = math.max(worstLength, math.abs(math.length(cullingDirection) - 1.0));
				worstCulling = math.max(worstCulling, AngleDegrees(cullingDirection, expected));
				worstPacked = math.max(worstPacked, AngleDegrees(DecodeDirection(transform.PackedDirection), expected));
				worstSphere = math.max(worstSphere, math.distance(sphere, unitSphere));
			}

			TestContext.WriteLine($"UNNORMALIZED ROTATION length {length}: culling direction length off by {worstLength:F4}, culling direction " +
			                      $"{worstCulling:F4} degrees off, packed direction {worstPacked:F4} degrees off, culling sphere {worstSphere:F4} " +
			                      "units from the unit rotation's");
			Assert.Less(worstLength, 1e-4, "The culling direction isn't a unit vector.");
			Assert.Less(worstCulling, 1e-3, "The culling direction isn't the normalized rotation's forward axis.");
			Assert.Less(worstPacked, MaxDirectionErrorDegrees, "The packed direction isn't the normalized rotation's forward axis.");
			Assert.Less(worstSphere, 1e-3, "The culling sphere differs from the unit rotation's.");
		}

		// ---------- Spot light data ----------

		/// <summary>
		/// What the shader gets from a spot light's angles: the cosine of the outer half-angle (clamped to 0 to 89.9
		/// degrees) and 1 / (cos inner - cos outer) as a 16-bit float, capped at 10000 when the two angles (nearly)
		/// coincide. Whatever the authored angles are (outer beyond the limit, inner beyond outer, negative, both equal,
		/// a cone of a hundredth of a degree), both must be finite, the cosine within its range and the scale positive
		/// and at most 10000; ordinary angles must give the plain formula.
		/// <para>Guards an infinite or NaN angle scale reaching the shader (it multiplies every pixel of the light), and
		/// a cone wider than the proxy mesh was fitted for.</para>
		/// </summary>
		[TestCase(20f, 30f)]
		[TestCase(0f, 30f)]
		[TestCase(30f, 30f)]
		[TestCase(40f, 30f)]
		[TestCase(-10f, 30f)]
		[TestCase(10f, -30f)]
		[TestCase(0f, 0f)]
		[TestCase(0.005f, 0.01f)]
		[TestCase(100f, 179.8f)]
		[TestCase(179.8f, 179.8f)]
		[TestCase(170f, 200f)]
		[TestCase(500f, 1000f)]
		[TestCase(179.79f, 179.8f)]
		public void Pack_SpotLight_ClampsAngles_AndKeepsAngleScaleFinite(float innerDegrees, float outerDegrees)
		{
			var data = SpotLightData.Default;
			data.InnerAngleDegrees = innerDegrees;
			data.OuterAngleDegrees = outerDegrees;
			PackingKernels.PackSpotLight(data, out var packed);

			var cosLimit = math.cos(math.radians(SpotLightData.MaxOuterHalfAngleDegrees));
			var scale = (float)packed.AngleScale;

			Assert.IsTrue(math.isfinite(packed.CosOuter), "The outer cosine isn't finite.");
			Assert.GreaterOrEqual(packed.CosOuter, cosLimit - 1e-6f, "The outer half-angle is beyond 89.9 degrees.");
			Assert.LessOrEqual(packed.CosOuter, 1f, "The outer cosine is above 1.");
			Assert.IsTrue(math.isfinite(scale), "The angle scale isn't finite.");
			Assert.Greater(scale, 0f, "The angle scale isn't positive.");
			Assert.LessOrEqual(scale, 10000f, "The angle scale is above its cap.");

			// The plain formula, with the clamps the summary names; 1 - cos is a half (11 significant bits, rounded toward
			// zero), the scale too.
			var outer = math.clamp(outerDegrees * 0.5f, 0f, SpotLightData.MaxOuterHalfAngleDegrees);
			var inner = math.clamp(innerDegrees * 0.5f, 0f, outer);
			var expectedOneMinusCos = 1.0 - math.cos(math.radians((double)outer));
			var oneMinusCos = (double)(float)packed.OneMinusCosOuter;

			// Built from the decoded outer value, so the inner cone the shader rebuilds is the data's.
			var expectedScale = 1f / math.max(1e-4f, (float)(oneMinusCos - (1.0 - math.cos(math.radians((double)inner)))));

			Assert.LessOrEqual(oneMinusCos, expectedOneMinusCos + 1e-9, "1 - cos(outer) rounds toward zero: never a wider cone.");
			Assert.AreEqual(expectedOneMinusCos, oneMinusCos, expectedOneMinusCos * 1e-3 + 1e-7, "1 - cos(outer).");
			Assert.AreEqual(expectedScale, scale, expectedScale * 2e-3f, "The angle scale.");
		}

		/// <summary>
		/// 1 - cos(outer) in a half keeps every cone's angles: the outer half-angle decodes within 0.02 degrees (and never
		/// wider), narrow cones within 0.001 degrees (a half cosine would turn a 1 degree half-angle into 0), and the inner
		/// cone the shader rebuilds from the angle scale lands on the data's within the scale's own half precision.
		/// </summary>
		[TestCase(1f, 2f)]
		[TestCase(3f, 4f)]
		[TestCase(6f, 10f)]
		[TestCase(20f, 30f)]
		[TestCase(60f, 90f)]
		[TestCase(100f, 120f)]
		[TestCase(150f, 170f)]
		[TestCase(176f, 179.8f)]
		public void Pack_SpotLight_KeepsTheConeAngles(float innerDegrees, float outerDegrees)
		{
			var data = SpotLightData.Default;
			data.InnerAngleDegrees = innerDegrees;
			data.OuterAngleDegrees = outerDegrees;
			PackingKernels.PackSpotLight(data, out var packed);

			var outer = outerDegrees * 0.5;
			var decodedOuter = math.degrees(math.acos((double)packed.CosOuter));
			Assert.LessOrEqual(decodedOuter, outer + 1e-6, "Never wider.");
			Assert.AreEqual(outer, decodedOuter, outer < 5.0 ? 1e-3 : 0.02, "The outer half-angle.");

			var cosInner = packed.CosOuter + 1.0 / (float)packed.AngleScale;
			var decodedInner = math.degrees(math.acos(math.min(cosInner, 1.0)));
			var inner = innerDegrees * 0.5;
			Assert.AreEqual(inner, decodedInner, math.max(0.01, (outer - inner) * 2e-3), "The inner half-angle.");
		}

		/// <summary>
		/// Non-finite angles (a NaN from a bad animation curve, an infinity) must not reach the shader either: the packed
		/// cosine and scale stay finite and in range.
		/// <para>Guards one bad value turning every pixel a light covers into NaN.</para>
		/// </summary>
		[TestCase(float.NaN, 30f)]
		[TestCase(20f, float.NaN)]
		[TestCase(float.NaN, float.NaN)]
		[TestCase(float.PositiveInfinity, float.PositiveInfinity)]
		[TestCase(float.NegativeInfinity, 30f)]
		public void Pack_SpotLight_NonFiniteAngles_StayFinite(float innerDegrees, float outerDegrees)
		{
			var data = SpotLightData.Default;
			data.InnerAngleDegrees = innerDegrees;
			data.OuterAngleDegrees = outerDegrees;
			PackingKernels.PackSpotLight(data, out var packed);

			var scale = (float)packed.AngleScale;
			Assert.IsTrue(math.isfinite(packed.CosOuter), $"The outer cosine is {packed.CosOuter}.");
			Assert.IsTrue(packed.CosOuter >= 0f && packed.CosOuter <= 1f, $"The outer cosine is {packed.CosOuter}.");
			Assert.IsTrue(math.isfinite(scale) && scale > 0f && scale <= 10000f, $"The angle scale is {scale}.");
		}

		/// <summary>
		/// The GPU stores a light's intensity as a 16-bit half, whose largest finite value is 65504: anything above
		/// rounds to infinity, and the shader's 0 x infinity turns every black color channel into NaN. The intensity must
		/// therefore be clamped to [0, 65504] before it is packed, a NaN packed as 0 (dark), for both light types, through
		/// <c>PackIntensity</c>, both <c>Pack</c>s and the Burst packing kernel the store uses.
		/// <para>Guards NaN pixels from a light whose intensity a script drives too high (a flash, a division by a small
		/// number), and a negative or NaN intensity reaching the shader.</para>
		/// </summary>
		[TestCase(1e6f, 65504f)]
		[TestCase(float.PositiveInfinity, 65504f)]
		[TestCase(float.MaxValue, 65504f)]
		[TestCase(65504f, 65504f)]
		[TestCase(65520f, 65504f)]
		[TestCase(float.NaN, 0f)]
		[TestCase(-1f, 0f)]
		[TestCase(float.NegativeInfinity, 0f)]
		[TestCase(0f, 0f)]
		[TestCase(2.5f, 2.5f)]
		public void Pack_Intensity_IsClampedToWhatAHalfHolds(float intensity, float expected)
		{
			Assert.AreEqual(65504f, DataExtensions.MaxIntensity, "The largest finite half.");
			Assert.AreEqual(expected, (float)DataExtensions.PackIntensity(intensity), "PackIntensity.");

			var spot = SpotLightData.Default;
			spot.Intensity = intensity;
			Assert.AreEqual(expected, (float)spot.Pack().Intensity, "A spot light's Pack.");
			PackingKernels.PackSpotLight(spot, out var packedSpot);
			Assert.AreEqual(expected, (float)packedSpot.Intensity, "The spot packing kernel.");

			var point = PointLightData.Default;
			point.Intensity = intensity;
			Assert.AreEqual(expected, (float)point.Pack().Intensity, "A point light's Pack.");

			// And through the store, as the culling data sees it: dark exactly when the packed intensity is 0.
			var store = ScriptableObject.CreateInstance<LightStore>();
			try
			{
				var spotHandle = store.AddSpotLight(new Placement { Position = Vector3.zero, Rotation = Quaternion.identity }, spot);
				var pointHandle = store.AddPointLight(new float3(0f, 0f, 0f), point);
				Assert.AreEqual(expected, (float)store.GetSpotLights(LightTransformMode.Static)[0].Intensity, "The stored spot light.");
				Assert.AreEqual(expected, (float)store.GetPointLights(LightTransformMode.Static)[0].Intensity, "The stored point light.");
				Assert.IsTrue(store.Contains(spotHandle) && store.Contains(pointHandle));
			}
			finally
			{
				Object.DestroyImmediate(store);
			}
		}

		/// <summary>
		/// Culling tests each spot light's bounding sphere first, so the sphere must contain the whole lit volume: the
		/// cone of the outer half-angle capped by the range sphere. For half-angles from half a degree to the 89.9-degree
		/// limit (both sides of 45 degrees, where the sphere's formula changes) and random apexes and directions, every
		/// sampled point of the cone's side, its rim and its cap must be inside, and the sphere must be tight: the rim
		/// lies on it.
		/// <para>Guards a sphere that is too small for some angle (a visible light culled when only its rim or cap is in
		/// view), and one that is needlessly large (lights never culled).</para>
		/// </summary>
		[Test]
		public void BoundingSphere_EnclosesTheCappedCone_AtEveryAngle(
			[Values(0.5f, 5f, 20f, 44f, 44.99f, 45f, 45.01f, 46f, 60f, 80f, 89f, 89.9f)] float halfAngleDegrees)
		{
			var random = new System.Random(4545);
			var halfAngle = math.radians(halfAngleDegrees);
			var cosOuter = math.cos(halfAngle);
			var worstOutside = 0.0;
			var worstRimGap = 0.0;

			for (var i = 0; i < 20; i++)
			{
				var apex = new float3((float)random.NextDouble() * 20f - 10f, (float)random.NextDouble() * 20f - 10f, (float)random.NextDouble() * 20f - 10f);
				var rotation = Quaternion.Euler((float)random.NextDouble() * 360f, (float)random.NextDouble() * 360f, (float)random.NextDouble() * 360f);
				var axis = (float3)(rotation * Vector3.forward);
				var range = 0.5f + (float)random.NextDouble() * 20f;

				var sphere = new SpotLightCullingData(apex, axis, range, cosOuter).BoundingSphere();
				Assert.Greater(sphere.w, 0f);

				double Outside(float3 point) => (math.distance((double3)point, (double3)sphere.xyz) - sphere.w) / range;

				// The apex, the cap's tip, and for 16 directions around the axis: the cone's side, the rim and the cap.
				worstOutside = math.max(worstOutside, Outside(apex));
				worstOutside = math.max(worstOutside, Outside(apex + axis * range));

				for (var a = 0; a < 16; a++)
				{
					var around = Quaternion.AngleAxis(a * 22.5f, Vector3.forward);
					for (var p = 1; p <= 8; p++)
					{
						var polar = halfAngle * p / 8f;
						var direction = (float3)(rotation * (around * new Vector3(math.sin(polar), 0f, math.cos(polar))));

						// On the range sphere (the cap; at p = 8 the rim) and halfway along the ray.
						var onCap = Outside(apex + direction * range);
						worstOutside = math.max(worstOutside, onCap);
						worstOutside = math.max(worstOutside, Outside(apex + direction * (0.5f * range)));

						if (p == 8)
							worstRimGap = math.max(worstRimGap, math.abs(onCap));
					}
				}
			}

			TestContext.WriteLine($"BOUNDING SPHERE half-angle {halfAngleDegrees}: farthest sample {worstOutside:E2} ranges outside, rim " +
			                      $"{worstRimGap:E2} ranges from the sphere");
			Assert.Less(worstOutside, 1e-4, "A point of the lit volume lies outside the bounding sphere (in ranges).");
			Assert.Less(worstRimGap, 1e-3, "The rim isn't on the bounding sphere: the sphere isn't the smallest one.");
		}

		// ---------- Layouts ----------

		/// <summary>
		/// The packed structs are uploaded byte for byte and read by HLSL structs (and, on the constant-buffer path, as
		/// rows of four 32-bit words): their sizes and the offset of every field are part of the shader's contract, as is
		/// the byte order of the color.
		/// <para>Guards a field reordered, resized or padded in C# without the shaders following: nothing fails to
		/// compile, the lights just draw with each other's numbers.</para>
		/// </summary>
		[Test]
		public void PackedStructs_HaveTheShaderLayout()
		{
			static void Layout<T>(int size, params (string field, int offset)[] fields) where T : struct
			{
				Assert.AreEqual(size, Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf<T>(), $"{typeof(T).Name}: size.");
				foreach (var (field, offset) in fields)
				{
					var info = typeof(T).GetField(field);
					Assert.IsNotNull(info, $"{typeof(T).Name}.{field} is gone or no longer public.");
					Assert.AreEqual(offset, Unity.Collections.LowLevel.Unsafe.UnsafeUtility.GetFieldOffset(info), $"{typeof(T).Name}.{field}: offset.");
				}
			}

			Layout<PackedTransformData>(16, ("Position", 0), ("PackedDirection", 12));
			Layout<PackedSpotLightData>(16, ("PackedColor", 0), ("Range", 4), ("OneMinusCosOuter", 8), ("Profile", 10), ("AngleScale", 12), ("Intensity", 14));
			Layout<PackedPointTransformData>(16, ("Position", 0), ("Range", 12));
			Layout<PackedPointLightData>(16, ("PackedColor", 0), ("Intensity", 4), ("Profile", 6), ("Spare0", 8), ("Spare1", 12));
			Layout<PackedClipBoxData>(48, ("Row0", 0), ("Row1", 16), ("Row2", 32));
			Layout<PackedClipBoxReferences>(8, ("Slots01", 0), ("Slots23", 4));
			Layout<SpotLightCullingData>(32, ("PositionRange", 0), ("DirectionCosOuter", 16));

			Assert.AreEqual(PackedTransformData.Size, 16);
			Assert.AreEqual(PackedSpotLightData.Size, 16);
			Assert.AreEqual(PackedPointTransformData.Size, 16);
			Assert.AreEqual(PackedPointLightData.Size, 16);
			Assert.AreEqual(PackedClipBoxData.Size, 48);
			Assert.AreEqual(PackedClipBoxReferences.Size, 8);
			Assert.AreEqual(SpotLightCullingData.Size, 32);

			// Colors: red in the lowest byte, alpha in the highest, for both light types.
			var spot = SpotLightData.Default;
			spot.Color = new Color32(1, 2, 3, 4);
			PackingKernels.PackSpotLight(spot, out var packedSpot);
			Assert.AreEqual(0x04030201u, packedSpot.PackedColor);

			PackingKernels.PlaceNewPointLight(float3.zero, new PointLightData { Color = new Color32(1, 2, 3, 4), Intensity = 1f, Range = 1f },
				out var packedPoint, out _, out _);
			Assert.AreEqual(0x04030201u, packedPoint.PackedColor);

			// Clip box references: slot 0 in the low 16 bits of the first word, slot 3 in the high 16 of the second.
			var references = PackedClipBoxReferences.Empty;
			references[0] = 0x1111;
			references[1] = 0x2222;
			references[2] = 0x3333;
			references[3] = 0x4444;
			Assert.AreEqual(0x22221111u, references.Slots01);
			Assert.AreEqual(0x44443333u, references.Slots23);
		}

		/// <summary>
		/// The union is as large as its largest member, and each member reads back what was written to it.
		/// </summary>
		[Test]
		public void UnionLightData_IsTheLargestMembersSize_AndKeepsEachMember()
		{
			var spotSize = UnsafeUtility.SizeOf<SpotLightData>();
			var pointSize = UnsafeUtility.SizeOf<PointLightData>();
			Assert.AreEqual(math.max(spotSize, pointSize), UnsafeUtility.SizeOf<UnionLightData>());

			var spot = SpotLightData.Default;
			spot.Range = 7f;
			spot.InnerAngleDegrees = 11f;
			UnionLightData union = spot;
			Assert.AreEqual(spot, union.Spot);

			var point = PointLightData.Default;
			point.Range = 3f;
			point.Intensity = 2f;
			union = point;
			Assert.AreEqual(point, union.Point);

			union.Point.Intensity = 4f;
			Assert.AreEqual(4f, union.Point.Intensity, "A member is assignable in place.");
		}
	}
}

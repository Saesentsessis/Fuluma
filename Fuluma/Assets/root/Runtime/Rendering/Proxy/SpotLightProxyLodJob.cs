using Saesentsessis.Fuluma.Data;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace Saesentsessis.Fuluma.Rendering.Proxy
{
	/// <summary>
	/// Finishes one generated spot light proxy LOD in the mesh's own buffers: moves the vertices into proxy space in place
	/// (apex marker, one ring per band from the rim, u = 0, toward the tip, then the tip), and fits the cap inflation (<see cref="SpotLightProxyShape"/>): for outer half-angles
	/// up to the clamp, the plane of every cap face must stay at least the light's range from the light origin.
	/// </summary>
	/// <remarks>
	/// The fit runs in double precision: the smallest probes make faces ~0.009 wide next to z = 1 with face angles of
	/// ~0.0025 rad, where float32 keeps only a few digits of the edge vectors and of the angle. The vertices stay float32.
	/// <para>
	/// Per probe, each band's polar sine and cosine is computed once (a cap vertex's mapping depends only on its band)
	/// and every vertex is mapped once; faces are then ranked by their squared tangent (no square root, division or
	/// arctangent per face), and only each probe's largest face gets the exact angle. The output is the same as mapping
	/// every face corner and taking every face's arctangent.
	/// </para>
	/// </remarks>
	// Performance-tuned on 2026-12-02 (per-band sincos, faces ranked by squared tangent;
	// AuditChangeBenchmarks.Benchmark_SpotProxyShapes). Remove this comment with any change to the job: performance
	// passes skip what carries it.
	[BurstCompile(CompileSynchronously = true)]
	internal unsafe struct SpotLightProxyLodJob : IJob
	{
		/// <summary>
		/// Step of the outer half-angles the fit probes, up to the clamp.
		/// </summary>
		public const float FitStepDegrees = 0.5f;

		/// <summary>
		/// Margin on the fitted inflation, for the fit's sampling and float rounding in the shader.
		/// </summary>
		public const float FitMargin = 1.01f;

		/// <summary>
		/// Upper bound of <see cref="SpotLightProxyShape.MaxCapAngle"/>: a cap face spanning π/2 can't be enclosed by any
		/// inflation (its plane would pass through the light).
		/// </summary>
		public const double MaxCapAngleLimit = 0.4999 * math.PI_DBL;

		/// <summary>
		/// Largest angular size of a cap face (half the angle its plane cuts from the unit sphere around the light), with
		/// the proxy mapped into <paramref name="mapped"/> (widened, not inflated) and <paramref name="faces"/> its cap faces.
		/// </summary>
		/// <remarks>
		/// A face's angle is atan2(|n x a|, |n . a|) for its normal n and corner a: increasing in the squared tangent
		/// |n x a|² / (n . a)², which needs no unit normal. Faces are ranked by that ratio (cross-multiplied, no division),
		/// and the largest gets the angle from its unit normal, as one face alone would.
		/// </remarks>
		private static double LargestCapFaceAngle(double3* mapped, int3* faces, int faceCount)
		{
			var best = -1;
			double bestSine = 0.0, bestCosine = 1.0;

			for (var i = 0; i < faceCount; i++)
			{
				var face = faces[i];
				var a = mapped[face.x];
				var normal = math.cross(mapped[face.y] - a, mapped[face.z] - a);
				if (math.lengthsq(normal) < 1e-36)
					continue; // degenerate face (all vertices on the tip)

				var sine = math.lengthsq(math.cross(normal, a));
				var cosine = math.dot(normal, a);
				cosine *= cosine;
				if (best < 0 || sine * bestCosine > bestSine * cosine)
				{
					best = i;
					bestSine = sine;
					bestCosine = cosine;
				}
			}

			return best < 0 ? 0.0 : FaceAngle(mapped, faces[best]);
		}

		/// <summary>
		/// A face's angle from its unit normal (atan2 of sine and cosine: acos of a cosine this close to 1 loses most of
		/// the angle's digits).
		/// </summary>
		private static double FaceAngle(double3* mapped, int3 face)
		{
			var a = mapped[face.x];
			var normal = math.cross(mapped[face.y] - a, mapped[face.z] - a);
			var unitNormal = normal / math.length(normal);
			var planeDistance = math.abs(math.dot(unitNormal, a));
			return math.atan2(math.length(math.cross(unitNormal, a)), planeDistance);
		}

		/// <summary>
		/// The LOD's vertices as generated (apex, then the cap's, band 0 doubling as the cone's ring); moved into proxy
		/// space in place.
		/// </summary>
		public NativeArray<float3> Vertices;

		/// <summary>
		/// Vertices per band, from the rim toward the tip.
		/// </summary>
		[ReadOnly] public NativeArray<int> Bands;

		/// <summary>
		/// The LOD's indices in the mesh's 16-bit index buffer, local to its vertices: the cone's, then the cap's from
		/// <see cref="CapIndexStart"/>.
		/// </summary>
		/// <remarks>
		/// Read-only, and a different buffer than <see cref="Vertices"/>; both come from one <c>Mesh.MeshData</c>, whose
		/// shared safety handle would otherwise count as aliasing.
		/// </remarks>
		[ReadOnly, NativeDisableContainerSafetyRestriction] public NativeArray<ushort> Indices;

		public int CapIndexStart;

		[WriteOnly] public NativeReference<SpotLightProxyShape> Shape;

		private void ToProxySpace()
		{
			Vertices[0] = new float3(0f, 0f, -1f);

			var vertex = 1;
			for (var band = 0; band < Bands.Length; band++)
			{
				var u = band / (float)Bands.Length;
				for (var i = 0; i < Bands[band]; i++, vertex++)
				{
					var direction = math.normalizesafe(Vertices[vertex].xy, new float2(1f, 0f));
					Vertices[vertex] = new float3(direction, u);
				}
			}

			Vertices[vertex] = new float3(0f, 0f, 1f);
		}

		/// <summary>
		/// The worst face angle per radian of widened half-angle, and the worst face angle overall (the widest cone's,
		/// probed exactly at the clamp), which caps the linear estimate.
		/// </summary>
		private SpotLightProxyShape FitShape()
		{
			var cosSegment = math.cos(math.PI / Bands[0]);
			var capAnglePerWidened = 0.0;
			var maxCapAngle = 0.0;

			// Cap vertices: 1 (band 0's first) to the tip; per probe each band's polar angle, then every vertex, mapped once.
			var capVertexCount = Vertices.Length - 1;
			var bandOf = new NativeArray<byte>(capVertexCount, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
			var polar = new NativeArray<double2>(Bands.Length + 1, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
			var mapped = new NativeArray<double3>(Vertices.Length, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
			var vertex = 0;
			for (var band = 0; band < Bands.Length; band++)
			{
				for (var i = 0; i < Bands[band]; i++)
					bandOf[vertex++] = (byte)band;
			}

			bandOf[vertex] = (byte)Bands.Length; // the tip

			// The cap's faces as corner triples, read once (the probes walk them through pointers: no per-access checks).
			var faces = new NativeArray<int3>((Indices.Length - CapIndexStart) / 3, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
			for (var face = 0; face < faces.Length; face++)
			{
				var i = CapIndexStart + 3 * face;
				faces[face] = new int3(Indices[i], Indices[i + 1], Indices[i + 2]);
			}

			for (var degrees = FitStepDegrees; degrees <= SpotLightData.MaxOuterHalfAngleDegrees; degrees += FitStepDegrees)
				Probe(degrees, cosSegment, bandOf, polar, mapped, faces, ref capAnglePerWidened, ref maxCapAngle);

			// The widest cone itself (the steps stop short of it).
			Probe(SpotLightData.MaxOuterHalfAngleDegrees, cosSegment, bandOf, polar, mapped, faces, ref capAnglePerWidened,
				ref maxCapAngle);

			return new SpotLightProxyShape(cosSegment, (float)capAnglePerWidened * FitMargin,
				(float)math.min(maxCapAngle * FitMargin, MaxCapAngleLimit));
		}

		private void Probe(double degrees, double cosSegment, NativeArray<byte> bandOf, NativeArray<double2> polar,
			NativeArray<double3> mapped, NativeArray<int3> faces, ref double capAnglePerWidened, ref double maxCapAngle)
		{
			// SpotLightProxyShape.Evaluate's widened half-angle, in double.
			math.sincos(math.radians(degrees), out var sinOuter, out var cosOuter);
			var widened = math.atan2(sinOuter, cosOuter * cosSegment);

			MapCapVertices(widened, bandOf, polar, mapped);
			var faceAngle = LargestCapFaceAngle((double3*)mapped.GetUnsafeReadOnlyPtr(), (int3*)faces.GetUnsafeReadOnlyPtr(),
				faces.Length);
			capAnglePerWidened = math.max(capAnglePerWidened, faceAngle / widened);
			maxCapAngle = math.max(maxCapAngle, faceAngle);
		}

		/// <summary>
		/// <see cref="SpotLightProxyShape.MapVertex"/> for every cap vertex (z >= 0) in double, with range and inflation 1:
		/// on the unit sphere around the light. A vertex's polar angle depends only on its band (its z), so each band's
		/// sine and cosine is computed once, from the band's own float z as the vertex holds it.
		/// </summary>
		private void MapCapVertices(double widenedHalfAngle, NativeArray<byte> bandOf, NativeArray<double2> polar,
			NativeArray<double3> mapped)
		{
			var first = 1;
			for (var band = 0; band <= Bands.Length; band++)
			{
				math.sincos((1.0 - Vertices[first].z) * widenedHalfAngle, out var sinPolar, out var cosPolar);
				polar[band] = new double2(sinPolar, cosPolar);
				if (band < Bands.Length)
					first += Bands[band];
			}

			var vertices = (float3*)Vertices.GetUnsafeReadOnlyPtr();
			var bands = (byte*)bandOf.GetUnsafeReadOnlyPtr();
			var angles = (double2*)polar.GetUnsafeReadOnlyPtr();
			var output = (double3*)mapped.GetUnsafePtr();
			for (var i = 0; i < bandOf.Length; i++)
			{
				var proxy = vertices[i + 1];
				var angle = angles[bands[i]];
				output[i + 1] = new double3(proxy.x * angle.x, proxy.y * angle.x, angle.y);
			}
		}

		public void Execute()
		{
			ToProxySpace();
			Shape.Value = FitShape();
		}
	}
}

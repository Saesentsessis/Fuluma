#ifndef FULUMA_POINT_LIGHT_SCATTERING_INCLUDED
#define FULUMA_POINT_LIGHT_SCATTERING_INCLUDED

// In-scattering of a fake point light along a view ray: the spot light's model (FulumaSpotLightScattering.hlsl) without the
// angular falloff, integrated over the ray's chord through the light's sphere, clipped at the scene depth.
// Study and decision: docs/dev/PointLightModel.md in the repository.
//
// With h the ray line's distance from the lamp, H^2 = h^2 + e^2 (e: the lamp size, FULUMA_SOURCE_RADIUS * range; the point
// lamp keeps H >= FULUMA_POINT_LAMP_MIN_H * range instead) and s = t - tClosest = H tan(phi) (the airlight angle),
// ds / (d^2 + e^2) = dphi / H exactly, so
//   glow = scale / H * integral of window(d)^2 * phase dphi,   d^2 = h^2 + s^2,
// scale = range / (4 pi) (or 1 for URP's falloff, _FULUMA_FALLOFF_UNITY).
//
// Isotropic: the window is a polynomial in u = tan(phi), and the integral of u^(2k) dphi has a closed form, so the whole
// integral is exact (FulumaPointWindowIntegral): no samples. In float32 it stays within 1e-6 of the exact value, also for
// rays passing 1e-4 of the range from a point lamp.
//
// Henyey-Greenstein: the closed form plus a Gauss-Legendre estimate of window^2 * (phase - 1) over the chord in phi, 5 nodes
// (Accurate) or 3 (Fast, _FULUMA_ONE_SAMPLE). The samples carry only the phase's deviation from isotropic, so the error
// shrinks with g: about 0.2% mean / 1% at the 99th percentile at g = 0.3 with 5 nodes, 2.4% / 6% at g = 0.6; from g = 0.8
// every few-node rule is ~20% off (the peak is too narrow).
//
// Lookup table (_FULUMA_LUT; docs/dev/LookupTextures.md): Q(h, phi), the cumulative integral of window^2 * phase from -90
// degrees, baked on the CPU or GPU (PointLightChordTableHolder.cs) into a table array, one slice per light profile (slice
// 0: the feature's scattering settings, isotropic too). A piece of the chord is Q(far) - Q(near): two bilinear fetches,
// whatever the phase, and the closed form and the deviation quadrature are not compiled. The fetches' coordinates need
// only the ray (h^2) and the chord end (u = tan(phi)), so the fragment program issues them as early as it can and uses the
// values last (see FulumaPointLightGlow).

#if defined(_FULUMA_LUT)
#define FULUMA_POINT_LUT

// The drawn light's slice of the table array, set once per fragment (FulumaPointLightGlow) before any table fetch: the
// clipped paths build their constants deep inside, where the varyings aren't at hand.
static float s_FulumaPointChordSlice;
#endif

struct FulumaPointRay
{
    float tClosest;     // t of the ray point closest to the lamp
    float h2;           // squared distance of the ray line from the lamp
};

// rayToLight: ray origin minus light position.
FulumaPointRay FulumaMakePointRay(float3 rayToLight, float3 rayDirection)
{
    FulumaPointRay ray;
    ray.tClosest = -dot(rayToLight, rayDirection);

    // From the closest point itself rather than |o|^2 - tc^2: no cancellation of two large squares far from the light.
    float3 closest = rayToLight + rayDirection * ray.tClosest;
    ray.h2 = dot(closest, closest);
    return ray;
}

// The range window's square at squared distance d2 (inverseRange2 = 1 / range^2).
float FulumaPointWindowSquared(float d2, float inverseRange2)
{
#if defined(_FULUMA_FALLOFF_UNITY)
    float range2 = d2 * inverseRange2;
    float window = saturate(1.0 - range2 * range2);
#else
    float window = saturate(1.0 - d2 * inverseRange2);
#endif
    return window * window;
}

// Integral of window^2 dphi over [u0, u1] in closed form; dphi = phi1 - phi0. a = h^2 / range^2, b = H^2 / range^2, so
// d^2 / range^2 = a + b u^2.
float FulumaPointWindowIntegral(float u0, float u1, float dphi, float a, float b)
{
    float du = u1 - u0;

#if defined(_FULUMA_FALLOFF_UNITY)
    // (1 - (a + b u^2)^2)^2 = (p0 + p1 u^2 + p2 u^4)^2 = sum c_k u^(2k), and integral of u^(2k) dphi
    // J_k = (u1^(2k-1) - u0^(2k-1)) / (2k - 1) - J_(k-1), J_0 = dphi.
    float p0 = 1.0 - a * a;
    float p1 = -2.0 * a * b;
    float p2 = -b * b;

    float u0Squared = u0 * u0;
    float u1Squared = u1 * u1;
    float u0Cubed = u0Squared * u0;
    float u1Cubed = u1Squared * u1;
    float u0Fifth = u0Cubed * u0Squared;
    float u1Fifth = u1Cubed * u1Squared;

    float j1 = du - dphi;
    float j2 = (u1Cubed - u0Cubed) * (1.0 / 3.0) - j1;
    float j3 = (u1Fifth - u0Fifth) * 0.2 - j2;
    float j4 = (u1Fifth * u1Squared - u0Fifth * u0Squared) * (1.0 / 7.0) - j3;

    return p0 * p0 * dphi + 2.0 * p0 * p1 * j1 + (p1 * p1 + 2.0 * p0 * p2) * j2 + 2.0 * p1 * p2 * j3 + p2 * p2 * j4;
#else
    // (A - B u^2)^2 with A = 1 - a, B = b: (A + B)^2 dphi - (2AB + B^2) du + B^2 (u1^3 - u0^3) / 3.
    float A = 1.0 - a;
    float B = b;
    float du3 = du * (u1 * u1 + u1 * u0 + u0 * u0);
    return (A + B) * (A + B) * dphi - (2.0 * A * B + B * B) * du + B * B * du3 * (1.0 / 3.0);
#endif
}

#if defined(_FULUMA_PHASE_HG)
// window^2 * (phase - 1) at offset s from the closest point: the phase's deviation from isotropic.
float FulumaPointPhaseDeviation(FulumaPointRay ray, float s, float inverseRange2)
{
    float d2 = ray.h2 + s * s;
    float inverseD = rsqrt(max(d2, 1.0e-12));
    return FulumaPointWindowSquared(d2, inverseRange2) * (FulumaPhaseHG(-s * inverseD, _FulumaPhase.xyz) - 1.0);
}

// tan(center +- delta) from their tangents.
float2 FulumaTanPlusMinus(float tanCenter, float tanDelta)
{
    return float2((tanCenter + tanDelta) / (1.0 - tanCenter * tanDelta), (tanCenter - tanDelta) / (1.0 + tanCenter * tanDelta));
}

// Gauss-Legendre in phi of the phase deviation over [phi0, phi1] (halfWidth, tanCenter: the interval's half width and the
// tangent of its center), times the half width: 5 nodes, or 3 with _FULUMA_ONE_SAMPLE.
float FulumaPointPhaseQuadrature(FulumaPointRay ray, float H, float halfWidth, float tanCenter, float inverseRange2)
{
#if defined(_FULUMA_ONE_SAMPLE)
    float2 outer = H * FulumaTanPlusMinus(tanCenter, tan(0.7745966692 * halfWidth)); // sqrt(3/5)
    float sum = (8.0 / 9.0) * FulumaPointPhaseDeviation(ray, H * tanCenter, inverseRange2)
              + (5.0 / 9.0) * (FulumaPointPhaseDeviation(ray, outer.x, inverseRange2)
                               + FulumaPointPhaseDeviation(ray, outer.y, inverseRange2));
#else
    float2 inner = H * FulumaTanPlusMinus(tanCenter, tan(0.5384693101 * halfWidth));
    float2 outer = H * FulumaTanPlusMinus(tanCenter, tan(0.9061798459 * halfWidth));
    float sum = 0.5688888889 * FulumaPointPhaseDeviation(ray, H * tanCenter, inverseRange2)
              + 0.4786286705 * (FulumaPointPhaseDeviation(ray, inner.x, inverseRange2)
                                + FulumaPointPhaseDeviation(ray, inner.y, inverseRange2))
              + 0.2369268851 * (FulumaPointPhaseDeviation(ray, outer.x, inverseRange2)
                                + FulumaPointPhaseDeviation(ray, outer.y, inverseRange2));
#endif
    return sum * halfWidth;
}
#endif

// atan2(y, x) for y >= 0, in [0, pi], with the 5-term polynomial FXC's own atan2 uses (FulumaAtan2NonNegativeY's 4 terms,
// ~1e-4 rad, were magnified to 1.3-1.5% by the closed form's cancellation; measured 2026-11-30), without the general
// atan2's sign handling.
float FulumaPointAtan2NonNegativeY(float y, float x)
{
    float ax = abs(x);
    float r = min(ax, y) / max(max(ax, y), 1.0e-30);
    float r2 = r * r;
    float p = r * (0.999866 + r2 * (-0.3302995 + r2 * (0.180141 + r2 * (-0.085133 + r2 * 0.0208351))));
    p = y > ax ? HALF_PI - p : p;
    return x < 0.0 ? PI - p : p;
}

// The light's scale without the 1 / H every ray adds: range / (4 pi), or 1 for URP's falloff. Per light: the vertex stage
// folds it into the radiance.
float FulumaPointLightScale(float range)
{
    // The chord table holds the window but not this scale: the falloff keyword stays on with the table too.
#if defined(_FULUMA_FALLOFF_UNITY)
    return 1.0;
#else
    return range * (0.25 / PI);
#endif
}

// What every piece of one ray shares: the padded distance H from the lamp and the range terms. The pieces' integrals are
// multiplied by inverseH (and the light's scale, FulumaPointLightScale).
struct FulumaPointConstants
{
    float inverseH;
    float H;
    float inverseRange2;
    float a;        // h^2 / range^2
    float b;        // H^2 / range^2
#if defined(FULUMA_POINT_LUT)
    float tableRow; // the chord table's texture row for this ray
    float tableSlice; // the light's slice of the table array
#endif
};

// inverseRange2: 1 / range^2 (per light, from the vertex stage).
FulumaPointConstants FulumaMakePointConstants(FulumaPointRay ray, float range2, float inverseRange2)
{
    // The lamp keyword stays on with the chord table too (the table's rows are baked with the same padding).
#if defined(_FULUMA_POINT_LAMP)
    float paddedH2 = max(ray.h2, FULUMA_POINT_LAMP_MIN_H * FULUMA_POINT_LAMP_MIN_H * range2);
#else
    float paddedH2 = ray.h2 + FULUMA_SOURCE_RADIUS * FULUMA_SOURCE_RADIUS * range2;
#endif

    FulumaPointConstants constants;
    constants.inverseH = rsqrt(paddedH2);
    constants.H = paddedH2 * constants.inverseH;
    constants.inverseRange2 = inverseRange2;
    constants.a = ray.h2 * inverseRange2;
    constants.b = paddedH2 * inverseRange2;
#if defined(FULUMA_POINT_LUT)
    // Rows are uniform in sqrt(h / range) = a^(1/4), at texel centers.
    constants.tableRow = sqrt(sqrt(constants.a)) * _FulumaPointChordScale.z + _FulumaPointChordScale.w;
    constants.tableSlice = s_FulumaPointChordSlice;
#endif
    return constants;
}

#if defined(FULUMA_POINT_LUT)
// Q at the ray's t from the chord table (_FulumaPointChordTable, FulumaPointLightInput.hlsl): one fetch, x accumulated from
// -90 degrees, y from +90 (FulumaPointChordDifference). tan(phi / 2) = sin / (1 + cos) with cos = rsqrt(1 + u^2), sin = u cos, from u = tan(phi). The
// level is explicit (0), so the fetch can sit anywhere, in a branch or loop, and a compiler may hoist it freely.
float2 FulumaSamplePointChordTable(FulumaPointRay ray, FulumaPointConstants constants, float t)
{
    float u = (t - ray.tClosest) * constants.inverseH;
    float cosPhi = rsqrt(1.0 + u * u);
    float tanHalf = u * cosPhi * rcp(1.0 + cosPhi);
    float column = (0.5 * tanHalf + 0.5) * _FulumaPointChordScale.x + _FulumaPointChordScale.y;
    return SAMPLE_TEXTURE2D_ARRAY_LOD(_FulumaPointChordTable, sampler_FulumaPointChordTable, float2(column, constants.tableRow),
        constants.tableSlice, 0.0).rg;
}

// The chord's integral from its two fetches (qNear at the nearer end): the difference in the channel whose values are
// smaller there. A small difference of two large 16-bit values loses its digits; with the smaller end it stays near the
// table's own accuracy (a camera inside a forward-scattering light looking away from the lamp: from -90 degrees alone,
// 10-1000% off; PointLightChordTable).
float FulumaPointChordDifference(float2 qNear, float2 qFar)
{
    return qFar.x < qNear.y ? qFar.x - qNear.x : qNear.y - qFar.y;
}
#endif

// The integral of window^2 * phase dphi over the ray from t = near to t = far (near < far, both inside the sphere),
// before the scale.
float FulumaPointPiece(FulumaPointRay ray, FulumaPointConstants constants, float near, float far)
{
#if defined(FULUMA_POINT_LUT)
    // Both fetches first, the difference when both are in.
    float2 qNear = FulumaSamplePointChordTable(ray, constants, near);
    float2 qFar = FulumaSamplePointChordTable(ray, constants, far);
    return FulumaPointChordDifference(qNear, qFar);
#else
    float u0 = (near - ray.tClosest) * constants.inverseH;
    float u1 = (far - ray.tClosest) * constants.inverseH;

    // u1 >= u0 (far > near): the angle is in [0, pi], without the general atan2's sign handling.
    float dphi = FulumaPointAtan2NonNegativeY(u1 - u0, 1.0 + u0 * u1);

    float integral = FulumaPointWindowIntegral(u0, u1, dphi, constants.a, constants.b);

#if defined(_FULUMA_PHASE_HG)
    // The center's tangent without trigonometry: tan((phi0 + phi1) / 2) = (sin0 + sin1) / (cos0 + cos1).
    float cos0 = rsqrt(1.0 + u0 * u0);
    float cos1 = rsqrt(1.0 + u1 * u1);
    float tanCenter = (u0 * cos0 + u1 * cos1) / (cos0 + cos1);
    integral += FulumaPointPhaseQuadrature(ray, constants.H, 0.5 * dphi, tanCenter, constants.inverseRange2);
#endif

    return integral;
#endif
}

// The glow of one light (before its radiance and FulumaPointLightScale) along the ray from t = near to t = far
// (near < far, both inside the sphere).
float FulumaPointLightScattering(FulumaPointRay ray, float range2, float inverseRange2, float near, float far)
{
    FulumaPointConstants constants = FulumaMakePointConstants(ray, range2, inverseRange2);
    return FulumaPointPiece(ray, constants, near, far) * constants.inverseH;
}

#if defined(FULUMA_CLIP_BOXES_INCLUDED)
// The glow along at most two pieces of the ray (the one- and two-box variants; an empty piece has end <= start), each
// integrated exactly (isotropic) on its own. One copy of the integration in a loop, as for spot lights: flattened ifs
// integrated empty pieces too (a keep box's second piece always is).
float FulumaPointLightScatteringTwoPieces(FulumaPointRay ray, float range2, float inverseRange2, float2 firstPiece,
    float2 secondPiece)
{
    FulumaPointConstants constants = FulumaMakePointConstants(ray, range2, inverseRange2);

    float value = 0.0;
    float2 piece = firstPiece;

    UNITY_LOOP
    for (uint i = 0; i < 2; i++)
    {
        if (piece.y > piece.x)
            value += FulumaPointPiece(ray, constants, piece.x, piece.y);

        piece = secondPiece;
    }

    return value * constants.inverseH;
}

// The same for three pieces (two subtract boxes).
float FulumaPointLightScatteringThreePieces(FulumaPointRay ray, float range2, float inverseRange2, float2 firstPiece,
    float2 secondPiece, float2 thirdPiece)
{
    FulumaPointConstants constants = FulumaMakePointConstants(ray, range2, inverseRange2);

    float value = 0.0;
    float2 piece = firstPiece;

    UNITY_LOOP
    for (uint i = 0; i < 3; i++)
    {
        if (piece.y > piece.x)
            value += FulumaPointPiece(ray, constants, piece.x, piece.y);

        piece = i == 0 ? secondPiece : thirdPiece;
    }

    return value * constants.inverseH;
}

// The glow along the parts of [near, far] in the light's region (the general variant: up to four boxes), walked
// breakpoint by breakpoint as for spot lights (FulumaSpotLightScatteringClipped): at most pieceLimit pieces, past which
// the last one stays open over the gaps.
float FulumaPointLightScatteringClipped(FulumaPointRay ray, float range2, float inverseRange2, FulumaClipIntervals clip,
    float near, float far, uint pieceLimit)
{
    FulumaPointConstants constants = FulumaMakePointConstants(ray, range2, inverseRange2);

    float value = 0.0;
    float t = near;
    bool open = false;
    float pieceStart = near;
    float lastInside = near;
    uint closed = 0;

    UNITY_LOOP
    for (uint step = 0; step < 2 * FULUMA_CLIP_BOX_SLOTS + 1 && t < far; step++)
    {
        float next = FulumaClipNextBreakpoint(clip, t, far);
        bool inside = FulumaClipInside(clip, 0.5 * (t + next));

        if (inside)
        {
            pieceStart = open ? pieceStart : t;
            open = true;
            lastInside = next;
        }

        bool final = next >= far;
        if (open && ((inside == false && closed + 1 < pieceLimit) || final))
        {
            value += FulumaPointPiece(ray, constants, pieceStart, lastInside);
            closed++;
            open = false;
        }

        t = next;
    }

    return value * constants.inverseH;
}
#endif

#endif // FULUMA_POINT_LIGHT_SCATTERING_INCLUDED

#ifndef FULUMA_SPOT_LIGHT_SCATTERING_INCLUDED
#define FULUMA_SPOT_LIGHT_SCATTERING_INCLUDED

#include "../ShaderLibrary/Intersections.hlsl"

// A ray's glow integral: one value, or with a two-color gradient (_FULUMA_SPOT_PROFILE_2COLOR) a pair (x: the chord table's,
// y: the gradient table's, the same integral with the profile's Blend weight inside it); the glow is then
// core * x + (edge - core) * y (FulumaSpotGlowColor). A table read is the chord table's two sides, or both tables'.
#if defined(_FULUMA_SPOT_PROFILE_2COLOR)
#define FULUMA_SPOT_VALUE float2
#define FULUMA_SPOT_TABLE_SAMPLE float4
#else
#define FULUMA_SPOT_VALUE float
#define FULUMA_SPOT_TABLE_SAMPLE float2
#endif

// In-scattering of a fake spot light along a view ray: the integral of distanceFalloff(d) * angularFalloff along the part
// of the ray inside the light's volume, clipped at the scene depth.
//
// The ray is split at the inner cone into three segments (outer entry -> inner entry -> inner exit -> outer exit; a
// penumbra-only ray is one segment), each integrated with a 3-point Gauss-Legendre rule in the airlight angle (see below).
//
// Distance falloff: inverse square with a small source size e, times a range window, normalized so it matches a smooth
// falloff at a quarter-range offset (hotter core):
//   f(d) = (1 - d^2/r^2)^2 / (d^2 + e^2) * r / (4 pi), e = FULUMA_SOURCE_RADIUS * r
// _FULUMA_FALLOFF_UNITY: URP's own attenuation instead, in world units, without the range scale and without isotropic
// scattering's 1 / (4 pi), so intensity means what a Unity Light's does:
//   f(d) = (1 - (d^2/r^2)^2)^2 / (d^2 + e^2)
// Lamp glare Point (_FulumaPhase.w = 0): a point lamp, e = 0 (h is only kept above FULUMA_POINT_LAMP_MIN_H * r so 1 / h
// stays finite): the glow of rays passing the lamp grows without bound.
// Angular falloff: saturate((cos - cosOuter) * angleScale)^2. The inner cone comes from the packed data:
// angleScale = 1 / (cosInner - cosOuter), so cosInner = cosOuter + 1 / angleScale.
// Phase function: 1 / (4 pi) above is isotropic scattering. _FULUMA_PHASE_HG multiplies each sample by Henyey-Greenstein's
// phase relative to isotropic, FulumaSpotPhase. Its angle needs no extra state: light leaves the lamp toward the sample
// (direction p / d) and scatters back along the ray, so cos = dot(p / d, -ray) = -s / d.
//
// Removed alternatives (other sampling schemes, a reference raymarch, smooth-window and linear falloffs) are archived in
// Assets/Archive/SpotLightSampling, with what was learned from each.

// FULUMA_SOURCE_RADIUS and FULUMA_POINT_LAMP_MIN_H: ../ShaderLibrary/FulumaLightCommon.hlsl.

#if defined(_FULUMA_PHASE_HG)
// Henyey-Greenstein relative to isotropic scattering, with this material's constants (FulumaPhaseHG).
float FulumaSpotPhase(float cosScatter)
{
    return FulumaPhaseHG(cosScatter, _FulumaPhase.xyz);
}
#endif

// ---------------------------------------------------------------------------------------------------------------------
// Ray relative to the light

// Everything the samples need is scalar: a point at s = t - tClosest along the ray is the closest point plus s times
// the (unit) ray direction, which is perpendicular to it, so
//   distance^2 = h^2 + s^2,   height along the axis = axialClosest + s * axialSlope.
struct FulumaSpotRay
{
    float tClosest;         // t of the ray point closest to the light origin
    float h2;               // squared distance of the ray line from the light origin
    float axialClosest;     // height of that closest point along the light axis
    float axialSlope;       // dot(ray direction, light axis): height gained per unit of t
};

// rayToLight: ray origin minus light origin; coneRay: the same ray's dot products (FulumaMakeConeRayRelative).
FulumaSpotRay FulumaMakeSpotRay(float3 rayToLight, float3 rayDirection, FulumaConeRay coneRay)
{
    FulumaSpotRay ray;
    ray.tClosest = -coneRay.rayDirectionRayToCone;

    // From the closest point itself rather than |o|^2 - tc^2: no cancellation of two large squares when the camera is
    // far from the light.
    float3 closest = rayToLight + rayDirection * ray.tClosest;
    ray.h2 = dot(closest, closest);

    ray.axialClosest = coneRay.rayToConeAxialDot + ray.tClosest * coneRay.directionDot;
    ray.axialSlope = coneRay.directionDot;
    return ray;
}

// ---------------------------------------------------------------------------------------------------------------------
// Gauss-Legendre quadrature of the full model (distance falloff x angular falloff) on each
// segment, in the airlight angle phi rather than in t.
//
// With t - tc = H tan(phi), H^2 = h^2 + e^2, the measure becomes dt = D / H dphi (D = s^2 + H^2), so
//   integral f(d) angular dt = (1 / H) integral f(d) D angular dphi.
// For the inverse-square falloff f D is exactly the range window (smooth, bounded).
// The segments already end at every kink of the integrand (inner and outer cone, cap), so a 3-point rule per segment is
// close to exact. Measured in float32 against brute force (Python, 145 rays incl. side, along-the-beam, inside and
// behind-apex views): worst 2.5-7% per ray for 60/30, 30/20 and 8/4 degree cones; in render tests within ~1-2% per pixel.
// No large terms are subtracted, so narrow cones are as accurate as wide ones.
//
// Why not a closed form: the exact antiderivatives exist (all terms are s^n D^(m/2)), and in float64 they matched brute
// force to 1e-4. In float32 the expansion of (cos - cosOuter)^2 into three large, nearly cancelling terms broke down:
// up to 64% error at the edges of a 60 degree cone and over 1000x for narrow cones (k^2 up to 3e5).

//
// Per sample the integrand is f(d) D angular. For this falloff D = s^2 + h^2 + e^2 = d^2 + e^2 cancels f's denominator,
// leaving window(d)^2 * angular * r / (4 pi): no division per sample.
//
// The nodes are placed without per-node trigonometry. With u = tan(phi) = (t - tc) / H at the segment ends (no trig):
//   half width   = atan2(u1 - u0, 1 + u0 u1) / 2           (tangent of a difference; correct up to pi)
//   center node  = tan((phi0 + phi1) / 2) = (sin0 + sin1) / (cos0 + cos1), cos = 1 / sqrt(1 + u^2), sin = u cos
//   outer nodes  = tan(center +- delta) = (tc +- td) / (1 -+ tc td), td = tan(sqrt(3/5) * half width)
// So one atan2 and one tan per segment instead of two atan and three tan. Same nodes, same result.
//
// A 1-point rule (one sample per segment) was tried as a cheap shader: ~18% faster, but up to 90% off with seams along
// the silhouettes. Archived in Assets/Archive/SpotLightSampling.

// A trig-free node placement (Gauss-Legendre in u with psi = 2 atan(q u), q = tan(h/2)) was A/B tested on 2026-11-18:
// ~2% faster on the RTX 3060, slightly less accurate, because its roots and divisions load the same slow XU pipe as the
// trig it removes. Archived in Assets/Archive/SpotLightSampling with the numbers.

// Per-light constants of the samples.
struct FulumaSpotSampleConstants
{
    float h;                // padded distance of the ray line from the light origin: sqrt(h^2 + e^2)
    float inverseRange2;
    float angleScale;
    float falloffBias;      // cosOuter * angleScale: the angular falloff is saturate(cos * angleScale - falloffBias)
    float slice;            // _FULUMA_SPOT_PROFILE: the light's chord table slice
#if defined(_FULUMA_SPOT_PROFILE)
    // The light's slice's rows (FulumaSpotLightRenderPass.UploadProfileData): its row of the angular texture, and for the
    // weighted Fast path the radial proxy coefficients, the phase constants and 1 / range.
    float4 radialLow;
    float4 radialHigh;
    float4 profilePhase;
    float inverseRange;
    float angularRow;       // the slice's row of the angular texture (v coordinate)
    float gradientSlice;    // _FULUMA_SPOT_PROFILE_2COLOR: the profile's gradient table slice (-1: none)
#endif
};

// s: the sample's offset from the closest point along the ray. Scalar throughout (see FulumaSpotRay).
float FulumaSpotSampleValue(FulumaSpotRay ray, float s, FulumaSpotSampleConstants constants, bool insideInnerCone)
{
    float d2 = ray.h2 + s * s;

#if defined(_FULUMA_FALLOFF_UNITY)
    float range2 = d2 * constants.inverseRange2;
    float window = saturate(1.0 - range2 * range2);
#else
    float window = saturate(1.0 - d2 * constants.inverseRange2);
#endif
    float value = window * window;

    // insideInnerCone is a literal at every call: without a phase function the inner samples never compute it.
    float inverseD = rsqrt(max(d2, 1.0e-12));

    if (!insideInnerCone)
    {
        float cosAngle = (ray.axialClosest + s * ray.axialSlope) * inverseD;
        float falloff = saturate(cosAngle * constants.angleScale - constants.falloffBias);
        value *= falloff * falloff;
    }

#if defined(_FULUMA_PHASE_HG)
    value *= FulumaSpotPhase(-s * inverseD);
#endif

    return value;
}

// A segment end in the airlight angle: u = tan(phi) = (t - tClosest) / H, and cos(phi) = 1 / sqrt(1 + u^2). Ends shared
// by two segments are computed once.
struct FulumaSpotSegmentEnd
{
    float u;
    float cosPhi;
};

FulumaSpotSegmentEnd FulumaMakeSpotSegmentEnd(FulumaSpotRay ray, float t, float inverseH)
{
    FulumaSpotSegmentEnd end;
    end.u = (t - ray.tClosest) * inverseH;
    end.cosPhi = rsqrt(1.0 + end.u * end.u);
    return end;
}

// The segment's integral times H (the caller applies 1 / H once for all segments).
float FulumaSpotQuadratureSegment(FulumaSpotRay ray, FulumaSpotSegmentEnd start, FulumaSpotSegmentEnd end,
    FulumaSpotSampleConstants constants, bool insideInnerCone)
{
    // One exit point (no early return): keeps FXC from flagging "potentially uninitialized" variables after unrolling.
    float result = 0.0;

    // Empty when the scene depth cut it away (both ends clipped to the same t).
    UNITY_BRANCH
    if (end.u > start.u)
    {
        float u0 = start.u;
        float u1 = end.u;

        // Gauss-Legendre in phi: nodes at the center and +-sqrt(3/5) of the half width.
        float halfWidth = 0.5 * atan2(u1 - u0, 1.0 + u0 * u1);
        float tanCenter = (u0 * start.cosPhi + u1 * end.cosPhi) / (start.cosPhi + end.cosPhi);
        float tanDelta = tan(0.7745966692 * halfWidth); // sqrt(3/5)
        const float3 weights = float3(5.0 / 9.0, 8.0 / 9.0, 5.0 / 9.0);

        // Sample offsets s = H tan(phi) of the three nodes.
        float3 offsets = constants.h * float3(
            (tanCenter - tanDelta) / (1.0 + tanCenter * tanDelta),
            tanCenter,
            (tanCenter + tanDelta) / (1.0 - tanCenter * tanDelta));

        float sum = 0.0;

        UNITY_UNROLL
        for (int i = 0; i < 3; i++)
            sum += weights[i] * FulumaSpotSampleValue(ray, offsets[i], constants, insideInnerCone);

        result = sum * halfWidth;
    }

    return result;
}

// Per-light and per-ray constants, shared by every segment and sample. inverseH: 1 / sqrt(h^2 + e^2).
FulumaSpotSampleConstants FulumaMakeSpotSampleConstants(FulumaSpotRay ray, FulumaSpotLight light, out float inverseH)
{
    // h^2 + (source radius * range)^2, or for a point lamp (padding 0) h^2 kept above (FULUMA_POINT_LAMP_MIN_H * range)^2,
    // which the padded lamp never reaches.
    float range2 = light.range * light.range;
    float paddedH2 = max(ray.h2 + _FulumaPhase.w * range2, FULUMA_POINT_LAMP_MIN_H * FULUMA_POINT_LAMP_MIN_H * range2);
    inverseH = rsqrt(paddedH2);

    FulumaSpotSampleConstants constants;
    constants.h = paddedH2 * inverseH;
    constants.inverseRange2 = rcp(range2);
    constants.angleScale = light.angleScale;
    constants.falloffBias = light.cosOuter * light.angleScale;
    constants.slice = light.slice;
#if defined(_FULUMA_SPOT_PROFILE)
    int row = (int)light.slice;
    constants.radialLow = _FulumaSpotProfileData.Load(int3(0, row, 0));
    constants.radialHigh = _FulumaSpotProfileData.Load(int3(1, row, 0));
    constants.profilePhase = _FulumaSpotProfileData.Load(int3(2, row, 0));
    constants.inverseRange = rcp(light.range);
    constants.angularRow = (light.slice + 0.5) * _FulumaSpotProfileParams.y;
    constants.gradientSlice = light.gradientSlice;
#endif
    return constants;
}

// The quadrature's sum times this is the glow: 1 / H from the change of variable, then the falloff's scale: range / (4 pi)
// (isotropic scattering's 1 / (4 pi); a phase function's shape is in the samples), or 1 for Unity's attenuation.
float FulumaSpotScale(FulumaSpotLight light, float inverseH)
{
#if defined(_FULUMA_FALLOFF_UNITY)
    return inverseH;
#else
    return inverseH * light.range * (0.25 / PI);
#endif
}

#if defined(FULUMA_SPOT_CHORD_TABLE)
// The chord table: Q(h, phi) is the integral of the point light's integrand, window(d)^2 * phase, over the airlight angle
// up to phi, with the same padding of h (FulumaPointLightScattering.hlsl, PointLightChordTable.cs), so a difference of two
// fetches along a ray is the same quantity as FulumaSpotQuadratureSegment's with the angular falloff 1: the caller scales
// it by FulumaSpotScale. Sqrt columns: x = sqrt(|s| / sqrt(r^2 - h^2)).

// The ray's row of the table and its column addressing (one per ray, shared by every fetch along it).
struct FulumaSpotTableRow
{
    float row;
    float columnScale;
    float center;
};

FulumaSpotTableRow FulumaMakeSpotTableRow(FulumaSpotRay ray, FulumaSpotSampleConstants constants)
{
    // Rows uniform in sqrt(h / range), at texel centers; the volume lies inside the range sphere, so h < range.
    FulumaSpotTableRow tableRow;
    tableRow.row = sqrt(sqrt(ray.h2 * constants.inverseRange2)) * _FulumaSpotChordScale.z + _FulumaSpotChordScale.w;
    float halfChord = sqrt(max(rcp(constants.inverseRange2) - ray.h2, 1.0e-12));
    tableRow.columnScale = 0.5 * _FulumaSpotChordScale.x * rsqrt(halfChord);
    tableRow.center = 0.5 * _FulumaSpotChordScale.x + _FulumaSpotChordScale.y;
    return tableRow;
}

// The table coordinates of t along the ray (every table of the chord layout: chord, gradient).
float2 FulumaSpotTableUV(FulumaSpotRay ray, FulumaSpotTableRow tableRow, float t)
{
    float s = t - ray.tClosest;
    float w = sqrt(abs(s));
    return float2((s < 0.0 ? -w : w) * tableRow.columnScale + tableRow.center, tableRow.row);
}

// Q at t along the ray in slice slice (both sides of the two-sided table).
float2 FulumaSpotChordAt(FulumaSpotRay ray, FulumaSpotTableRow tableRow, float t, float slice)
{
    return SAMPLE_TEXTURE2D_ARRAY_LOD(_FulumaSpotChordTable, sampler_FulumaSpotChordTable,
        FulumaSpotTableUV(ray, tableRow, t), slice, 0.0).rg;
}

// The integral between two fetches q0 (nearer) and q1: the difference in the channel whose values are smaller
// (FulumaPointChordDifference), never negative.
float FulumaSpotChordDifference(float2 q0, float2 q1)
{
    return max(q1.x < q0.y ? q1.x - q0.x : q0.y - q1.y, 0.0);
}
#endif

#if defined(_FULUMA_SPOT_INNER_TABLE)
// The inner cone's segment [t0, t1] (t0 <= t1) of an unprofiled light from the Scattering settings' slice: the angular
// falloff is 1 there, so the integral is Q(h, phi1) - Q(h, phi0).
float FulumaSpotInnerTableSegment(FulumaSpotRay ray, FulumaSpotSampleConstants constants, float t0, float t1)
{
    FulumaSpotTableRow tableRow = FulumaMakeSpotTableRow(ray, constants);
    float value = FulumaSpotChordDifference(FulumaSpotChordAt(ray, tableRow, t0, _FulumaSpotChordSlice),
        FulumaSpotChordAt(ray, tableRow, t1, _FulumaSpotChordSlice));
    return t1 > t0 ? value : 0.0;
}
#endif

#if defined(_FULUMA_SPOT_PROFILE)
// Measurement switch (temporary, until per-device overrides): Fast LODs of profiled lights as one table difference times
// the weighted Gauss-Legendre mean of P (defined) or times the profile's mean M(x) along the segment (candidate A).
#define FULUMA_SPOT_PROFILE_FAST_WEIGHTED

// Measurement switch (temporary): two-color Accurate reads the gradient table only at the penumbra parts' ends (defined) or
// at every chord table read.
#define FULUMA_SPOT_GRADIENT_AT_PART_ENDS

// Profiled spot lights (_FULUMA_SPOT_PROFILE; docs/dev/LookupTextures.md, "Spot light profiles"): the chord table slice of
// the light's profile gives the integral of the table weight (window(d)^2 * phase, or the profile's radial curve * phase)
// between any two points of the ray exactly (two fetches); only the angular profile P(x) is estimated, read from the
// profile's row of the angular texture. Estimators that evaluate P in ALU cost more on phones than the fetches they save
// (archived: Assets/Archive/SpotLightProfileEstimators).

// A profiled light's table read at t: the chord table in its slice and, with a two-color gradient, the gradient table at the
// same coordinates in its gradient slice (0 without one).
FULUMA_SPOT_TABLE_SAMPLE FulumaSpotTableAt(FulumaSpotRay ray, FulumaSpotTableRow tableRow, float t,
    FulumaSpotSampleConstants constants)
{
    float2 uv = FulumaSpotTableUV(ray, tableRow, t);
    float2 chord = SAMPLE_TEXTURE2D_ARRAY_LOD(_FulumaSpotChordTable, sampler_FulumaSpotChordTable, uv, constants.slice, 0.0).rg;
#if defined(_FULUMA_SPOT_PROFILE_2COLOR)
    float2 gradient = SAMPLE_TEXTURE2D_ARRAY_LOD(_FulumaSpotGradientTable, sampler_FulumaSpotChordTable, uv,
        max(constants.gradientSlice, 0.0), 0.0).rg;
    return float4(chord, constants.gradientSlice < 0.0 ? 0.0 : gradient);
#else
    return chord;
#endif
}

// The integral between two reads q0 (nearer) and q1, per table.
FULUMA_SPOT_VALUE FulumaSpotTableDifference(FULUMA_SPOT_TABLE_SAMPLE q0, FULUMA_SPOT_TABLE_SAMPLE q1)
{
#if defined(_FULUMA_SPOT_PROFILE_2COLOR)
    return float2(FulumaSpotChordDifference(q0.xy, q1.xy), FulumaSpotChordDifference(q0.zw, q1.zw));
#else
    return FulumaSpotChordDifference(q0, q1);
#endif
}

// The angular falloff's argument x = (cos - cosOuter) * angleScale at offset s from the ray's closest point.
float FulumaSpotFalloffArgument(FulumaSpotRay ray, FulumaSpotSampleConstants constants, float s)
{
    float inverseD = rsqrt(max(ray.h2 + s * s, 1.0e-12));
    return (ray.axialClosest + s * ray.axialSlope) * inverseD * constants.angleScale - constants.falloffBias;
}

// The profile's row of the angular texture at u in [0, 1] (texel centers): R the profile P at x = u, G the Fast mean M at
// u = x / (1 + x).
float2 FulumaSpotAngularTable(float u, FulumaSpotSampleConstants constants)
{
    const float scale = (FULUMA_SPOT_ANGULAR_SAMPLES - 1.0) / FULUMA_SPOT_ANGULAR_SAMPLES;
    const float bias = 0.5 / FULUMA_SPOT_ANGULAR_SAMPLES;
    return SAMPLE_TEXTURE2D_LOD(_FulumaSpotAngularTable, sampler_FulumaSpotAngularTable,
        float2(saturate(u) * scale + bias, constants.angularRow), 0.0).rg;
}

// The angular profile at the falloff's argument x: P(saturate(x)), 1 inside the inner cone for a curve ending at 1.
float FulumaSpotAngularProfile(float x, FulumaSpotSampleConstants constants)
{
    return FulumaSpotAngularTable(x, constants).r;
}

// A penumbra part [t0, t1] (q0, q1: the table there; f0, f1: the angular profile there) in two halves split at its middle
// in phi, each its table integral times Simpson's mean of P (ends, quarter point in phi, middle). Empty parts cost nothing
// past the branch.
FULUMA_SPOT_VALUE FulumaSpotPenumbra(FulumaSpotRay ray, FulumaSpotSampleConstants constants, FulumaSpotTableRow tableRow,
    float t0, float t1, FULUMA_SPOT_TABLE_SAMPLE q0, FULUMA_SPOT_TABLE_SAMPLE q1, float f0, float f1)
{
    FULUMA_SPOT_VALUE result = 0.0;

    UNITY_BRANCH
    if (t1 > t0)
    {
        // The middle point in the airlight angle phi (s = h tan phi), where the 1 / d^2 weight is even (rays passing near
        // the lamp): tan of the middle angle = (sin0 + sin1) / (cos0 + cos1); the quarter points likewise.
        float2 u = float2(t0 - ray.tClosest, t1 - ray.tClosest) * rcp(constants.h);
        float2 cosPhi = rsqrt(1.0 + u * u);
        float sMiddle = constants.h * dot(u, cosPhi) / (cosPhi.x + cosPhi.y);
        float uMiddle = sMiddle * rcp(constants.h);
        float cosMiddle = rsqrt(1.0 + uMiddle * uMiddle);
        float2 sQuarter = constants.h * (u * cosPhi + uMiddle * cosMiddle) / (cosPhi + cosMiddle);

        float fMiddle = FulumaSpotAngularProfile(FulumaSpotFalloffArgument(ray, constants, sMiddle), constants);
        float fQuarter0 = FulumaSpotAngularProfile(FulumaSpotFalloffArgument(ray, constants, sQuarter.x), constants);
        float fQuarter1 = FulumaSpotAngularProfile(FulumaSpotFalloffArgument(ray, constants, sQuarter.y), constants);
#if defined(_FULUMA_SPOT_PROFILE_2COLOR) && defined(FULUMA_SPOT_GRADIENT_AT_PART_ENDS)
        // The gradient table only at the part's ends: both halves take the part's gradient-to-chord ratio (the mean blend
        // over the part), so the middle reads the chord table alone.
        float2 chordMiddle = FulumaSpotChordAt(ray, tableRow, ray.tClosest + sMiddle, constants.slice);
        float x = (FulumaSpotChordDifference(q0.xy, chordMiddle) * (f0 + 4.0 * fQuarter0 + fMiddle)
                 + FulumaSpotChordDifference(chordMiddle, q1.xy) * (fMiddle + 4.0 * fQuarter1 + f1)) * (1.0 / 6.0);
        float chordPart = FulumaSpotChordDifference(q0.xy, q1.xy);
        float gradientPart = FulumaSpotChordDifference(q0.zw, q1.zw);
        result = float2(x, x * (chordPart > 0.0 ? saturate(gradientPart / chordPart) : 0.0));
#else
        FULUMA_SPOT_TABLE_SAMPLE qMiddle = FulumaSpotTableAt(ray, tableRow, ray.tClosest + sMiddle, constants);
        result = (FulumaSpotTableDifference(q0, qMiddle) * (f0 + 4.0 * fQuarter0 + fMiddle)
                + FulumaSpotTableDifference(qMiddle, q1) * (fMiddle + 4.0 * fQuarter1 + f1)) * (1.0 / 6.0);
#endif
    }

    return result;
}

// The piece [near, far] as near -> A -> B -> far, one formula for every ray so the glow is continuous where rays start
// touching the inner cone: a ray through the inner cone splits at its ends (A, B: [innerNear, innerFar] clamped to the
// piece; the profile at x = 1 there) and takes the inner part from the table exactly; a ray that misses it splits at the
// point where it comes closest to the light's axis (A = B: the falloff's peak, where a ray grazing the inner cone touches
// it; B's fetch is A's). Each penumbra part in Simpson halves (FulumaSpotPenumbra). Up to six table and nine angular
// fetches; a miss saves a table fetch, an empty part (camera inside the inner cone, behind the light) its whole work.
FULUMA_SPOT_VALUE FulumaSpotProfiledPiece(FulumaSpotRay ray, FulumaSpotSampleConstants constants, float near, float far,
    float innerNear, float innerFar, bool innerHit)
{
    float pieceInnerNear = clamp(innerNear, near, far);
    float pieceInnerFar = clamp(innerFar, near, far);
    innerHit = innerHit && pieceInnerFar > pieceInnerNear;

    // The angle to the axis is smallest where d/ds [(a + s b) / sqrt(h^2 + s^2)] = 0: s = b h^2 / a (a = axialClosest,
    // b = axialSlope; for a <= 0 the angle keeps shrinking toward the end the ray climbs to).
    float sPeak = ray.axialClosest > 1.0e-6 * sqrt(ray.h2 + 1.0e-12)
        ? ray.axialSlope * ray.h2 / ray.axialClosest
        : (ray.axialSlope >= 0.0 ? far : near) - ray.tClosest;
    float tPeak = clamp(ray.tClosest + sPeak, near, far);

    float a = innerHit ? pieceInnerNear : tPeak;
    float b = innerHit ? pieceInnerFar : tPeak;

    FulumaSpotTableRow tableRow = FulumaMakeSpotTableRow(ray, constants);
    FULUMA_SPOT_TABLE_SAMPLE qNear = FulumaSpotTableAt(ray, tableRow, near, constants);
    FULUMA_SPOT_TABLE_SAMPLE qA = FulumaSpotTableAt(ray, tableRow, a, constants);
    FULUMA_SPOT_TABLE_SAMPLE qFar = FulumaSpotTableAt(ray, tableRow, far, constants);
    FULUMA_SPOT_TABLE_SAMPLE qB = qA;
    FULUMA_SPOT_VALUE inner = 0.0;

    UNITY_BRANCH
    if (innerHit)
    {
        qB = FulumaSpotTableAt(ray, tableRow, b, constants);
        inner = FulumaSpotTableDifference(qA, qB);
    }

    float xInner = innerHit ? 1.0 : FulumaSpotFalloffArgument(ray, constants, tPeak - ray.tClosest);
    float fInner = FulumaSpotAngularProfile(xInner, constants);
    float fNear = FulumaSpotAngularProfile(FulumaSpotFalloffArgument(ray, constants, near - ray.tClosest), constants);
    float fFar = FulumaSpotAngularProfile(FulumaSpotFalloffArgument(ray, constants, far - ray.tClosest), constants);
    return FulumaSpotPenumbra(ray, constants, tableRow, near, a, qNear, qA, fNear, fInner) + inner
         + FulumaSpotPenumbra(ray, constants, tableRow, b, far, qB, qFar, fInner, fFar);
}

#if defined(FULUMA_SPOT_PROFILE_FAST_WEIGHTED)
// Horner's rule over eight coefficients (c0..c3 in low, c4..c7 in high).
float FulumaSpotPolynomial8(float4 low, float4 high, float v)
{
    return ((((((high.w * v + high.z) * v + high.y) * v + high.x) * v + low.w) * v + low.z) * v + low.y) * v + low.x;
}

// The table's weight at offset s, up to a constant: the radial proxy (a degree 7 polynomial in d / range: the profile's
// window^2 or radial curve) times the profile's phase. Only ratios of it are used.
float FulumaSpotTableWeight(FulumaSpotRay ray, FulumaSpotSampleConstants constants, float s)
{
    float d2 = ray.h2 + s * s;
    float inverseD = rsqrt(max(d2, 1.0e-12));
    float rho = min(d2 * inverseD * constants.inverseRange, 1.0);
    float radial = max(FulumaSpotPolynomial8(constants.radialLow, constants.radialHigh, rho), 0.0);
    return radial * FulumaPhaseHG(-s * inverseD, constants.profilePhase.xyz);
}

// Fast LODs of profiled lights: the piece [near, far]'s table integral (two fetches) times the mean of P weighted by the
// table's own weight at the three Gauss-Legendre nodes in phi (as FulumaSpotQuadratureSegment places them), over the whole
// piece: no inner-cone split, so nothing to be discontinuous at.
FULUMA_SPOT_VALUE FulumaSpotProfiledOneSample(FulumaSpotRay ray, FulumaSpotSampleConstants constants, float near, float far)
{
    FULUMA_SPOT_VALUE result = 0.0;

    UNITY_BRANCH
    if (far > near)
    {
        FulumaSpotTableRow tableRow = FulumaMakeSpotTableRow(ray, constants);
        FULUMA_SPOT_VALUE difference = FulumaSpotTableDifference(FulumaSpotTableAt(ray, tableRow, near, constants),
            FulumaSpotTableAt(ray, tableRow, far, constants));

        float inverseH = rcp(constants.h);
        float u0 = (near - ray.tClosest) * inverseH;
        float u1 = (far - ray.tClosest) * inverseH;
        float cos0 = rsqrt(1.0 + u0 * u0);
        float cos1 = rsqrt(1.0 + u1 * u1);
        float halfWidth = 0.5 * FulumaAtan2NonNegativeY(u1 - u0, 1.0 + u0 * u1);
        float tanCenter = (u0 * cos0 + u1 * cos1) / (cos0 + cos1);
        float tanDelta = tan(0.7745966692 * halfWidth); // sqrt(3/5)
        float3 offsets = constants.h * float3(
            (tanCenter - tanDelta) / (1.0 + tanCenter * tanDelta),
            tanCenter,
            (tanCenter + tanDelta) / (1.0 - tanCenter * tanDelta));
        const float3 nodeWeights = float3(5.0, 8.0, 5.0);

        float numerator = 0.0;
        float denominator = 0.0;

        UNITY_UNROLL
        for (int i = 0; i < 3; i++)
        {
            float w = nodeWeights[i] * FulumaSpotTableWeight(ray, constants, offsets[i]);
            numerator += w * FulumaSpotAngularProfile(FulumaSpotFalloffArgument(ray, constants, offsets[i]), constants);
            denominator += w;
        }

        result = difference * numerator / max(denominator, 1.0e-30);
    }

    return result;
}
#else
// Fast LODs of profiled lights (candidate A): the piece [near, far]'s table integral (two fetches) times the angular
// profile's mean M(x) along it, x being the falloff's argument at its middle in phi (as FulumaSpotOneSample's sample; the
// mean assumes both ends on the outer cone). M is stored at u = x / (1 + x).
FULUMA_SPOT_VALUE FulumaSpotProfiledOneSample(FulumaSpotRay ray, FulumaSpotSampleConstants constants, float near, float far)
{
    float2 u = float2(near - ray.tClosest, far - ray.tClosest) * rcp(constants.h);
    float2 cosPhi = rsqrt(1.0 + u * u);
    float sMiddle = constants.h * dot(u, cosPhi) / (cosPhi.x + cosPhi.y);
    float x = max(FulumaSpotFalloffArgument(ray, constants, sMiddle), 0.0);
    float mean = FulumaSpotAngularTable(x / (1.0 + x), constants).g;

    FulumaSpotTableRow tableRow = FulumaMakeSpotTableRow(ray, constants);
    FULUMA_SPOT_TABLE_SAMPLE qNear = FulumaSpotTableAt(ray, tableRow, near, constants);
    FULUMA_SPOT_TABLE_SAMPLE qFar = FulumaSpotTableAt(ray, tableRow, far, constants);
    return FulumaSpotTableDifference(qNear, qFar) * mean;
}
#endif
#endif

// The inner cone's segment between two segment ends: the table or the quadrature.
float FulumaSpotInnerSegment(FulumaSpotRay ray, FulumaSpotSegmentEnd start, FulumaSpotSegmentEnd end,
    FulumaSpotSampleConstants constants, float t0, float t1)
{
#if defined(_FULUMA_SPOT_INNER_TABLE)
    return FulumaSpotInnerTableSegment(ray, constants, t0, t1);
#else
    return FulumaSpotQuadratureSegment(ray, start, end, constants, true);
#endif
}

FULUMA_SPOT_VALUE FulumaSpotQuadrature(FulumaSpotRay ray, float tScene, FulumaSpotLight light,
    float outerNear, float outerFar, float innerNear, float innerFar, bool innerHit)
{
    float inverseH;
    FulumaSpotSampleConstants constants = FulumaMakeSpotSampleConstants(ray, light, inverseH);

    // Segment ends clipped at the scene depth (callers guarantee tScene > outerNear).
    FulumaSpotSegmentEnd first = FulumaMakeSpotSegmentEnd(ray, outerNear, inverseH);
    FulumaSpotSegmentEnd last = FulumaMakeSpotSegmentEnd(ray, min(outerFar, tScene), inverseH);

    FULUMA_SPOT_VALUE value;

    // A penumbra-only ray is one segment: its angular falloff peaks smoothly inside, no kink to split at.
#if defined(_FULUMA_SPOT_PROFILE)
    // Profiled: the table penumbra (FulumaSpotProfiledPiece; it clamps the inner cone to the piece).
    value = FulumaSpotProfiledPiece(ray, constants, outerNear, min(outerFar, tScene), innerNear, innerFar, innerHit);
#else
    UNITY_BRANCH
    if (!innerHit)
    {
        value = FulumaSpotQuadratureSegment(ray, first, last, constants, false);
    }
    else
    {
        float innerNearT = min(innerNear, tScene);
        float innerFarT = min(innerFar, tScene);
        FulumaSpotSegmentEnd innerFirst = FulumaMakeSpotSegmentEnd(ray, innerNearT, inverseH);
        FulumaSpotSegmentEnd innerLast = FulumaMakeSpotSegmentEnd(ray, innerFarT, inverseH);

        value = FulumaSpotQuadratureSegment(ray, first, innerFirst, constants, false)
              + FulumaSpotInnerSegment(ray, innerFirst, innerLast, constants, innerNearT, innerFarT)
              + FulumaSpotQuadratureSegment(ray, innerLast, last, constants, false);
    }
#endif

    return value * FulumaSpotScale(light, inverseH);
}

// ---------------------------------------------------------------------------------------------------------------------

// Whole-ray glow of one light. rayToLight: ray origin minus light origin; coneRay: the ray's dot products against the
// light (FulumaMakeConeRayRelative); tScene: distance along the ray to the first opaque surface.
FULUMA_SPOT_VALUE FulumaSpotLightScattering(float3 rayToLight, float3 rayDirection, FulumaConeRay coneRay, float tScene,
    FulumaSpotLight light, float outerNear, float outerFar, float innerNear, float innerFar, bool innerHit)
{
    FulumaSpotRay ray = FulumaMakeSpotRay(rayToLight, rayDirection, coneRay);
    return FulumaSpotQuadrature(ray, tScene, light, outerNear, outerFar, innerNear, innerFar, innerHit);
}

// One piece [near, far] of the ray inside the light's region (clip boxes), split where it crosses the inner cone's
// [innerNear, innerFar] (clamped to the piece). The caller scales the sum like FulumaSpotQuadrature does.
float FulumaSpotQuadraturePiece(FulumaSpotRay ray, FulumaSpotSampleConstants constants, float inverseH,
    float near, float far, float innerNear, float innerFar, bool innerHit)
{
    FulumaSpotSegmentEnd first = FulumaMakeSpotSegmentEnd(ray, near, inverseH);
    FulumaSpotSegmentEnd last = FulumaMakeSpotSegmentEnd(ray, far, inverseH);

    float value;

    UNITY_BRANCH
    if (!innerHit)
    {
        value = FulumaSpotQuadratureSegment(ray, first, last, constants, false);
    }
    else
    {
        float innerNearT = clamp(innerNear, near, far);
        float innerFarT = clamp(innerFar, near, far);
        FulumaSpotSegmentEnd innerFirst = FulumaMakeSpotSegmentEnd(ray, innerNearT, inverseH);
        FulumaSpotSegmentEnd innerLast = FulumaMakeSpotSegmentEnd(ray, innerFarT, inverseH);

        value = FulumaSpotQuadratureSegment(ray, first, innerFirst, constants, false)
              + FulumaSpotInnerSegment(ray, innerFirst, innerLast, constants, innerNearT, innerFarT)
              + FulumaSpotQuadratureSegment(ray, innerLast, last, constants, false);
    }

    return value;
}

// ---------------------------------------------------------------------------------------------------------------------
// One sample per segment (_FULUMA_ONE_SAMPLE, LightQuality.Fast; docs/dev/CheapSpotLight.md).
//
// The whole segment [near, far] (no split at the inner cone) is one sample at its midpoint in the airlight angle:
//   integral ~ (1 / H) (phi1 - phi0) window(d)^2 profile(x) phase,
// with x = (cos - cosOuter) * angleScale the angular falloff's argument at the sample. Between two ends on the outer cone
// the argument is close to a parabola in phi, 0 at both ends and x in the middle, so the angular falloff saturate(x)^2
// is replaced by its mean along that parabola (FulumaSpotFalloffProfile): no inner cone, no seam at it. Ends that are not
// on the cone (scene depth, clip box faces, a camera inside the cone) break that assumption: the glow there is too dim
// (up to ~33% next to a depth cut, smoothly; 23-40% overall from inside the cone).

// Mean of saturate(x (1 - w^2))^2 over w in [0, 1]. Below x = 1 it is 8/15 x^2; above, the clamped part
// w < w1 = sqrt(1 - 1/x) counts 1. Branch-free.
float FulumaSpotFalloffProfile(float x)
{
    x = max(x, 0.0);
    float w1 = sqrt(saturate(1.0 - rcp(max(x, 1.0))));
    float w2 = w1 * w1;
    float primitive = w1 * (1.0 - w2 * (2.0 / 3.0) + w2 * w2 * 0.2);
    return w1 + x * x * ((8.0 / 15.0) - primitive);
}

// The segment [near, far]'s integral times H with one sample (near <= far). The caller scales it like
// FulumaSpotQuadrature does (FulumaSpotScale).
float FulumaSpotOneSample(FulumaSpotRay ray, FulumaSpotSampleConstants constants, float inverseH, float near, float far)
{
    FulumaSpotSegmentEnd start = FulumaMakeSpotSegmentEnd(ray, near, inverseH);
    FulumaSpotSegmentEnd end = FulumaMakeSpotSegmentEnd(ray, far, inverseH);

    // Width and midpoint in phi, as in FulumaSpotQuadratureSegment (u1 >= u0, so the cheaper atan2 applies).
    float width = FulumaAtan2NonNegativeY(end.u - start.u, 1.0 + start.u * end.u);
    float s = constants.h * (start.u * start.cosPhi + end.u * end.cosPhi) / (start.cosPhi + end.cosPhi);

    float d2 = ray.h2 + s * s;
#if defined(_FULUMA_FALLOFF_UNITY)
    float range2 = d2 * constants.inverseRange2;
    float window = saturate(1.0 - range2 * range2);
#else
    float window = saturate(1.0 - d2 * constants.inverseRange2);
#endif

    float inverseD = rsqrt(max(d2, 1.0e-12));
    float x = (ray.axialClosest + s * ray.axialSlope) * inverseD * constants.angleScale - constants.falloffBias;
    float value = width * window * window * FulumaSpotFalloffProfile(x);

#if defined(_FULUMA_PHASE_HG)
    // The phase at the sample: it may peak inside a long segment, like the angular falloff.
    value *= FulumaSpotPhase(-s * inverseD);
#endif

    return value;
}

// One piece of the ray inside the light's region, with the variant's integrator: profiled (the table penumbra, or Fast's
// one table difference), one sample (_FULUMA_ONE_SAMPLE, the inner cone's arguments unused) or the quadrature split at the
// inner cone.
FULUMA_SPOT_VALUE FulumaSpotPiece(FulumaSpotRay ray, FulumaSpotSampleConstants constants, float inverseH, float near, float far,
    float innerNear, float innerFar, bool innerHit)
{
#if defined(_FULUMA_SPOT_PROFILE) && defined(_FULUMA_ONE_SAMPLE)
    return FulumaSpotProfiledOneSample(ray, constants, near, far);
#elif defined(_FULUMA_SPOT_PROFILE)
    return FulumaSpotProfiledPiece(ray, constants, near, far, innerNear, innerFar, innerHit);
#elif defined(_FULUMA_ONE_SAMPLE)
    return FulumaSpotOneSample(ray, constants, inverseH, near, far);
#else
    return FulumaSpotQuadraturePiece(ray, constants, inverseH, near, far, innerNear, innerFar, innerHit);
#endif
}

// ---------------------------------------------------------------------------------------------------------------------

#if defined(FULUMA_CLIP_BOXES_INCLUDED)
// Glow of one light along a ray limited to its clip boxes: walks the ray's [near, far] breakpoint by breakpoint and
// integrates each piece of the region as it closes. At most pieceLimit pieces: once pieceLimit - 1 are closed, the last
// one stays open to the last inside point, merging the remaining pieces (their gaps glow). ray: FulumaMakeSpotRay.
FULUMA_SPOT_VALUE FulumaSpotLightScatteringClipped(FulumaSpotRay ray, FulumaSpotLight light, FulumaClipIntervals clip, float near,
    float far, float innerNear, float innerFar, bool innerHit, uint pieceLimit)
{
    float inverseH;
    FulumaSpotSampleConstants constants = FulumaMakeSpotSampleConstants(ray, light, inverseH);

    FULUMA_SPOT_VALUE value = 0.0;
    float t = near;
    bool open = false;
    float pieceStart = near;
    float lastInside = near;
    uint closed = 0;

    // At most 9 steps: the 4 slots' starts and ends, and far. One copy of the quadrature: a piece is integrated in the step that
    // closes it (it turns outside, or the ray ends).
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

        // Outside with room for more pieces: close (lastInside is t then). Past the limit the piece stays open over the
        // gap, merging the rest; the end of the ray closes it.
        bool final = next >= far;
        if (open && ((inside == false && closed + 1 < pieceLimit) || final))
        {
            value += FulumaSpotPiece(ray, constants, inverseH, pieceStart, lastInside, innerNear, innerFar, innerHit);
            closed++;
            open = false;
        }

        t = next;
    }

    return value * FulumaSpotScale(light, inverseH);
}

// Glow of one light along at most two pieces of the ray (the one- and two-box variants; an empty piece has
// end <= start). One copy of the quadrature, run once per non-empty piece. ray: FulumaMakeSpotRay.
FULUMA_SPOT_VALUE FulumaSpotLightScatteringTwoPieces(FulumaSpotRay ray, FulumaSpotLight light, float2 firstPiece, float2 secondPiece,
    float innerNear, float innerFar, bool innerHit)
{
    float inverseH;
    FulumaSpotSampleConstants constants = FulumaMakeSpotSampleConstants(ray, light, inverseH);

    FULUMA_SPOT_VALUE value = 0.0;
    float2 piece = firstPiece;

    UNITY_LOOP
    for (uint i = 0; i < 2; i++)
    {
        if (piece.y > piece.x)
            value += FulumaSpotPiece(ray, constants, inverseH, piece.x, piece.y, innerNear, innerFar, innerHit);

        piece = secondPiece;
    }

    return value * FulumaSpotScale(light, inverseH);
}

// Glow of one light along at most three pieces of the ray (the two-subtract variant). One copy of the quadrature, run
// once per non-empty piece. ray: FulumaMakeSpotRay.
FULUMA_SPOT_VALUE FulumaSpotLightScatteringThreePieces(FulumaSpotRay ray, FulumaSpotLight light, float2 firstPiece,
    float2 secondPiece, float2 thirdPiece, float innerNear, float innerFar, bool innerHit)
{
    float inverseH;
    FulumaSpotSampleConstants constants = FulumaMakeSpotSampleConstants(ray, light, inverseH);

    FULUMA_SPOT_VALUE value = 0.0;
    float2 piece = firstPiece;

    UNITY_LOOP
    for (uint i = 0; i < 3; i++)
    {
        if (piece.y > piece.x)
            value += FulumaSpotPiece(ray, constants, inverseH, piece.x, piece.y, innerNear, innerFar, innerHit);

        piece = i == 0 ? secondPiece : thirdPiece;
    }

    return value * FulumaSpotScale(light, inverseH);
}
#endif

// cosInner from the packed data (see top of file). Clamped below 1: an inner angle of 0 has no inner cone.
float FulumaSpotCosInner(FulumaSpotLight light)
{
    return min(light.cosOuter + 1.0 / max(light.angleScale, 1.0e-4), 0.999999);
}

#endif // FULUMA_SPOT_LIGHT_SCATTERING_INCLUDED

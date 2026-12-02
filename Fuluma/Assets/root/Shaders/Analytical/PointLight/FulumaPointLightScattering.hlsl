#ifndef FULUMA_POINT_LIGHT_SCATTERING_INCLUDED
#define FULUMA_POINT_LIGHT_SCATTERING_INCLUDED

// In-scattering of a fake point light along a view ray: the spot light's model (FulumaSpotLightScattering.hlsl) without the
// angular falloff, integrated over the ray's chord through the light's sphere, clipped at the scene depth.
// Study: docs/dev/PointLightModel.md and docs/dev/LookupTextures.md in the repository.
//
// With h the ray line's distance from the lamp, H^2 = h^2 + e^2 (e: the lamp size, FULUMA_SOURCE_RADIUS * range; the point
// lamp keeps H >= FULUMA_POINT_LAMP_MIN_H * range instead) and s = t - tClosest = H tan(phi) (the airlight angle),
// ds / (d^2 + e^2) = dphi / H exactly, so
//   glow = scale / H * integral of window(d)^2 * phase dphi,   d^2 = h^2 + s^2,
// scale = range / (4 pi) (or 1 for URP's falloff, _FULUMA_FALLOFF_UNITY).
//
// The integral comes from a pre-integrated chord table Q(h, phi), the cumulative integral of window^2 * phase from -90
// degrees, baked on the CPU or GPU (PointLightChordTableHolder.cs) into a table array, one slice per light profile (slice
// 0: the feature's scattering settings). A piece of the chord is Q(far) - Q(near): two bilinear fetches, whatever the phase,
// falloff window or profile. The fetches' coordinates need only the ray (h^2) and the chord end (u = tan(phi)), so the
// fragment program issues them as early as it can and uses the values last (see FulumaPointLightGlow). The closed form
// with a Henyey-Greenstein quadrature this replaced is archived in the repository's
// Fuluma/Assets/Archive/PointLightClosedForm.

// The drawn light's slice of the table array, set once per fragment (FulumaPointLightGlow) before any table fetch: the
// clipped paths build their constants deep inside, where the varyings aren't at hand.
static float s_FulumaPointChordSlice;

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

// The light's scale without the 1 / H every ray adds: range / (4 pi), or 1 for URP's falloff. Per light: the vertex stage
// folds it into the radiance. The chord table holds the window but not this scale.
float FulumaPointLightScale(float range)
{
#if defined(_FULUMA_FALLOFF_UNITY)
    return 1.0;
#else
    return range * (0.25 / PI);
#endif
}

// What every piece of one ray shares: the padded distance H from the lamp and the table row. The pieces' integrals are
// multiplied by inverseH (and the light's scale, FulumaPointLightScale).
struct FulumaPointConstants
{
    float inverseH;
    float tableRow;     // the chord table's texture row for this ray
    float tableSlice;   // the light's slice of the table array
};

// range2: range^2, inverseRange2: 1 / range^2 (per light, from the vertex stage).
FulumaPointConstants FulumaMakePointConstants(FulumaPointRay ray, float range2, float inverseRange2)
{
    // The table's rows are baked with the same padding (the lamp keyword picks it).
#if defined(_FULUMA_POINT_LAMP)
    float paddedH2 = max(ray.h2, FULUMA_POINT_LAMP_MIN_H * FULUMA_POINT_LAMP_MIN_H * range2);
#else
    float paddedH2 = ray.h2 + FULUMA_SOURCE_RADIUS * FULUMA_SOURCE_RADIUS * range2;
#endif

    FulumaPointConstants constants;
    constants.inverseH = rsqrt(paddedH2);
    // Rows are uniform in sqrt(h / range) = (h^2 / range^2)^(1/4), at texel centers.
    constants.tableRow = sqrt(sqrt(ray.h2 * inverseRange2)) * _FulumaPointChordScale.z + _FulumaPointChordScale.w;
    constants.tableSlice = s_FulumaPointChordSlice;
    return constants;
}

// Q at the ray's t from the chord table (_FulumaPointChordTable, FulumaPointLightInput.hlsl): one fetch, x accumulated from
// -90 degrees, y from +90 (FulumaPointChordDifference). tan(phi / 2) = sin / (1 + cos) with cos = rsqrt(1 + u^2),
// sin = u cos, from u = tan(phi). The level is explicit (0), so the fetch can sit anywhere, in a branch or loop, and a
// compiler may hoist it freely.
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

// The integral of window^2 * phase dphi over the ray from t = near to t = far (near < far, both inside the sphere),
// before the scale: both fetches first, the difference when both are in.
float FulumaPointPiece(FulumaPointRay ray, FulumaPointConstants constants, float near, float far)
{
    float2 qNear = FulumaSamplePointChordTable(ray, constants, near);
    float2 qFar = FulumaSamplePointChordTable(ray, constants, far);
    return FulumaPointChordDifference(qNear, qFar);
}

#if defined(FULUMA_CLIP_BOXES_INCLUDED)
// The glow along at most two pieces of the ray (the one- and two-box variants; an empty piece has end <= start), each
// integrated on its own. One copy of the integration in a loop, as for spot lights: flattened ifs integrated empty pieces
// too (a keep box's second piece always is).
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

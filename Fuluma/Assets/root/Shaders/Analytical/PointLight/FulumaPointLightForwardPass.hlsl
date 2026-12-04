#ifndef FULUMA_POINT_LIGHT_FORWARD_PASS_INCLUDED
#define FULUMA_POINT_LIGHT_FORWARD_PASS_INCLUDED

#include "FulumaPointLightScattering.hlsl"

struct Attributes
{
    float3 positionOS : POSITION;   // on (or just outside) the unit sphere: the proxy mesh is already inflated, see
                                    // PointLightProxyMeshBuilder.cs
    uint instanceID : SV_InstanceID;
};

// Where the small flat values go, so they add no varying row (GLES 3 devices may have 15; every row is read per
// pixel). Flat values share rows only with flat ones, interpolated with interpolated ones:
// - the one-box variant's role rides in box 0's flat term (w: +1 keep, -1 subtract, times slice + 1),
//   so it keeps no references row;
// - the table's slice (the light's profile) joins the general variant's references row (z) or box 0's flat term (w) in
//   the pair, union and exclude variants; without clip boxes it has a row of its own (4 rows, far below the limit):
//   in place of 1 / range^2 in the radiance row it cost 2.9% GPU time on a Mali-G77 (the per-pixel rcp), more than the
//   row saved (docs/dev/LookupTextures.md, "Cost isolation"). That row also carries the lamp's padding times range^2
//   (per pixel it cost 4% on the Mali-G77; with clip boxes it is computed per pixel, FulumaPointPaddingOf).
// The closed form (FULUMA_POINT_CLOSED_FORM) reads no table: the slice is 0 wherever it rides (no row more or less).
#if defined(_FULUMA_CLIP_BOX_SINGLE)
#define FULUMA_POINT_ROLE_IN_BOX0
#endif
#if defined(_FULUMA_CLIP_BOXES)
#define FULUMA_POINT_SLICE_IN_REFERENCES
#elif defined(FULUMA_CLIP_BOX_VARYINGS)
#define FULUMA_POINT_SLICE_IN_BOX0
#else
#define FULUMA_POINT_SLICE_OWN_ROW
#endif

// The light is decoded once per vertex and handed to the fragment stage as flat varyings, like the spot light's.
struct Varyings
{
    float4 positionCS : SV_POSITION;
    float3 viewVectorWS : TEXCOORD0;                        // world position minus camera position
    nointerpolation float4 lightToCameraRange2 : TEXCOORD1; // xyz: camera position minus light position, w: range^2
    nointerpolation float4 radianceInverseRange2 : TEXCOORD2;   // xyz: radiance times the light's scale
                                                                // (FulumaPointLightScale), w: 1 / range^2
#if defined(FULUMA_POINT_SLICE_OWN_ROW)
    // Without clip boxes: x the table's slice (the light's profile), y the lamp's padding times range^2.
    nointerpolation float2 chordSlicePadding : TEXCOORD3;
#endif
#if defined(_FULUMA_CLIP_BOXES)
    // The light's packed clip box references (xy), and the table's slice (z, FULUMA_POINT_SLICE_IN_REFERENCES).
#if defined(FULUMA_POINT_SLICE_IN_REFERENCES)
    nointerpolation uint3 clipBoxReferencesSlice : TEXCOORD3;
#else
    nointerpolation uint2 clipBoxReferences : TEXCOORD3;
#endif
#endif
#if defined(FULUMA_CLIP_BOX_VARYINGS)
    // Per box, its ray in box space (FulumaClipBoxVaryings): a flat and an interpolated term. Pair variants: box 0 is
    // the keep box (keep + subtract), box 1 the other. Box 0's flat w: the one-box role or the slice (see above).
#if defined(FULUMA_POINT_ROLE_IN_BOX0) || defined(FULUMA_POINT_SLICE_IN_BOX0)
    nointerpolation float4 clipBox0FlatW : TEXCOORD4;
#else
    nointerpolation float3 clipBox0Flat : TEXCOORD4;
#endif
    float3 clipBox0Ray : TEXCOORD5;
#endif
#if defined(FULUMA_CLIP_BOX_PAIR_VARYINGS)
    nointerpolation float3 clipBox1Flat : TEXCOORD6;
    float3 clipBox1Ray : TEXCOORD7;
#endif
#if defined(FULUMA_CLIP_BOX_PACKED_VARYINGS)
    // The four slots' terms, packed: 3 flat and 3 interpolated rows (FulumaPackClipBoxTerms).
    nointerpolation float4 clipBoxFlatA : TEXCOORD4;
    nointerpolation float4 clipBoxFlatB : TEXCOORD5;
    nointerpolation float4 clipBoxFlatC : TEXCOORD6;
    float4 clipBoxRayA : TEXCOORD7;
    float4 clipBoxRayB : TEXCOORD8;
    float4 clipBoxRayC : TEXCOORD9;
#endif
#if defined(FULUMA_POINT_TWO_COLOR)
    // Two-color gradient: the edge minus the core color times the radiance (the core color is in radianceInverseRange2).
    // One row more: 12 of 15 at most (general clip boxes).
    nointerpolation float3 gradientRadiance : TEXCOORD10;
#endif
};

// The clip box fields packed above, by name (ClipBoxVaryings.hlsl).
#if defined(FULUMA_POINT_SLICE_IN_REFERENCES)
#define FULUMA_CLIP_REFERENCES(varyings) (varyings).clipBoxReferencesSlice.xy
#endif
#if defined(FULUMA_POINT_ROLE_IN_BOX0) || defined(FULUMA_POINT_SLICE_IN_BOX0)
#define FULUMA_CLIP_BOX0_FLAT(varyings) (varyings).clipBox0FlatW.xyz
#endif
#if defined(FULUMA_POINT_ROLE_IN_BOX0)
#define FULUMA_CLIP_SINGLE_SUBTRACT(varyings) ((varyings).clipBox0FlatW.w < 0.0)
#endif

// The clip box varyings and the region they give (needs Varyings above).
#include "../ShaderLibrary/ClipBoxVaryings.hlsl"

// The table slice of the light's profile, from wherever the vertex stage packed it.
float FulumaPointChordSliceOf(Varyings input)
{
#if defined(FULUMA_POINT_SLICE_IN_REFERENCES)
    return (float)input.clipBoxReferencesSlice.z;
#elif defined(FULUMA_POINT_ROLE_IN_BOX0)
    return abs(input.clipBox0FlatW.w) - 1.0;
#elif defined(FULUMA_POINT_SLICE_IN_BOX0)
    return input.clipBox0FlatW.w;
#else
    return input.chordSlicePadding.x;
#endif
}

// The lamp's padding times range^2 (FulumaPointLampPadding): from the vertex stage without clip boxes, else per pixel.
float FulumaPointPaddingOf(Varyings input, float range2)
{
#if defined(FULUMA_POINT_SLICE_OWN_ROW)
    return input.chordSlicePadding.y;
#else
    return FulumaPointLampPadding(range2);
#endif
}

Varyings FulumaPointLightVertex(Attributes input)
{
    // The instance is the n-th visible light of this draw's list; which pass draws it was decided by CPU culling
    // (PointLightCullingMath.CameraNearProxy).
    FulumaPackedPointTransformData packedTransform;
    FulumaPackedPointLightData packedData;
    uint2 clipBoxReferences;
    FulumaLoadDrawPointLight(input.instanceID, packedTransform, packedData, clipBoxReferences);
    FulumaPointLight light = FulumaDecodePointLight(packedTransform, packedData);

    // A sphere needs no orientation: the mesh is scaled by the range around the light.
    float3 positionWS = light.position + input.positionOS * light.range;
    float3 cameraPosition = GetCameraPositionWS();

    Varyings output;
    output.positionCS = TransformWorldToHClip(positionWS);
    output.viewVectorWS = positionWS - cameraPosition;
    float range2 = light.range * light.range;
    output.lightToCameraRange2 = float4(cameraPosition - light.position, range2);
#if defined(FULUMA_POINT_CLOSED_FORM)
    // The closed form reads no table: no slice, no remap.
    uint slice = 0u;
#else
    // Only profiles some light uses have a slice: the remap gives it (FulumaPointLightRenderPass.UpdateRemap). A profile
    // without one yet (-1) puts every vertex outside the clip volume: the light draws nothing this frame.
    float sliceOrNone = FulumaPointSliceOfProfile(light.profile);
    uint slice = (uint)max(sliceOrNone, 0.0);
    output.positionCS = sliceOrNone < 0.0 ? float4(-2.0, -2.0, 0.0, 1.0) : output.positionCS;
#endif
    float3 radiance = light.radiance * FulumaPointLightScale(light.range);
#if defined(FULUMA_POINT_TWO_COLOR)
    // glow = core * Q + (edge - core) * Q_blend: both colors scaled here, once per vertex.
    float3 core;
    float3 edge;
    FulumaPointProfileColors(light.profile, core, edge);
    output.gradientRadiance = radiance * (edge - core);
    radiance *= core;
#endif
    output.radianceInverseRange2 = float4(radiance, rcp(range2));
#if defined(FULUMA_POINT_SLICE_OWN_ROW)
    output.chordSlicePadding = float2((float)slice, FulumaPointLampPadding(range2));
#endif

    // The rows the clip box function fills in part get their other values first: it takes the whole (initialized) output.
#if defined(FULUMA_POINT_SLICE_IN_REFERENCES)
    output.clipBoxReferencesSlice = uint3(0u, 0u, slice);
#endif
#if defined(FULUMA_POINT_ROLE_IN_BOX0)
    // Keep +1, subtract -1 (no box reads as keep: unlimited), times slice + 1 so the slice rides along.
    output.clipBox0FlatW = float4(0.0, 0.0, 0.0,
        (FulumaClipIsSubtract(clipBoxReferences.x & 0xFFFFu) ? -1.0 : 1.0) * (float)(slice + 1u));
#elif defined(FULUMA_POINT_SLICE_IN_BOX0)
    output.clipBox0FlatW = float4(0.0, 0.0, 0.0, (float)slice);
#endif
    FulumaSetClipBoxVaryings(output, clipBoxReferences, cameraPosition);
    return output;
}

// View ray through this pixel, relative to the light (rayToLight: ray origin minus light position).
// Perspective: from the camera. Orthographic: parallel rays starting on the camera plane.
// inverseViewLength: 1 / |viewVectorWS| (shared with the clip boxes, FulumaClipToRegion).
void FulumaGetPointViewRay(Varyings input, float inverseViewLength, out float3 rayToLight, out float3 rayDirection)
{
    UNITY_BRANCH
    if (IsPerspectiveProjection())
    {
        rayToLight = input.lightToCameraRange2.xyz;
        rayDirection = input.viewVectorWS * inverseViewLength;
    }
    else
    {
        rayDirection = GetViewForwardDir();
        rayToLight = input.lightToCameraRange2.xyz + input.viewVectorWS - rayDirection * dot(input.viewVectorWS, rayDirection);
    }
}

// The near-plane fade (inside pass only), as for spot lights (FulumaNearFade): 0 where the near plane cuts the proxy, 1
// from the fade distance on; no keyword, scale 1e9 with the fade off.
float FulumaPointNearFade(Varyings input)
{
#if defined(FULUMA_INSIDE_PASS)
    float proxyDepth = dot(input.viewVectorWS, GetViewForwardDir());
    return saturate(max(proxyDepth - _ProjectionParams.y, 1.0e-6) * _FulumaNearFadeScale);
#else
    return 1.0;
#endif
}

#if defined(FULUMA_CLIPPING)
// Glow of the light along the region's pieces of [near, far] (FulumaClipToRegion).
FULUMA_POINT_VALUE FulumaPointLightScatteringInRegion(FulumaPointRay ray, float range2, float inverseRange2, FulumaClipRegion region,
    float near, float far)
{
#if defined(_FULUMA_CLIP_BOX_EXCLUDE)
    return FulumaPointLightScatteringThreePieces(ray, range2, inverseRange2, region.firstPiece, region.secondPiece,
        region.thirdPiece);
#elif defined(FULUMA_CLIP_BOX_VARYINGS)
    return FulumaPointLightScatteringTwoPieces(ray, range2, inverseRange2, region.firstPiece, region.secondPiece);
#else
    return FulumaPointLightScatteringClipped(ray, range2, inverseRange2, region.intervals, near, far,
        (uint)_FulumaClipPieceLimit);
#endif
}
#endif

// The table without clip boxes fetches the chord's near end before the scene depth is read (see below).
#if !defined(FULUMA_CLIPPING) && !defined(FULUMA_POINT_CLOSED_FORM)
#define FULUMA_POINT_EARLY_FETCH
#endif

// The light's glow at this pixel; exactly 0 where the ray misses the sphere, the scene hides it or clip boxes cut it
// away.
half4 FulumaPointLightGlow(Varyings input)
{
#if !defined(FULUMA_POINT_CLOSED_FORM)
    s_FulumaPointChordSlice = FulumaPointChordSliceOf(input);
#endif

    float inverseViewLength = rsqrt(dot(input.viewVectorWS, input.viewVectorWS));
    float3 rayToLight, rayDirection;
    FulumaGetPointViewRay(input, inverseViewLength, rayToLight, rayDirection);

    FulumaPointRay ray = FulumaMakePointRay(rayToLight, rayDirection);

    // The chord through the sphere, from the ray's origin on (a camera inside the light starts there).
    float range2 = input.lightToCameraRange2.w;
    float inverseRange2 = input.radianceInverseRange2.w;
    s_FulumaPointPadding = FulumaPointPaddingOf(input, range2);
    if (ray.h2 >= range2)
        return half4(0.0, 0.0, 0.0, 0.0);

    float halfChord = sqrt(range2 - ray.h2);
    float near = max(ray.tClosest - halfChord, 0.0);
    float far = ray.tClosest + halfChord;

#if defined(FULUMA_POINT_EARLY_FETCH)
    // Unclipped: the near end doesn't depend on the scene, so its fetch is issued now and overlaps the depth read below;
    // the far end follows once the depth is known, and the difference and the 1 / H scale come last.
    FulumaPointConstants constants = FulumaMakePointConstants(ray, range2, inverseRange2);
#if defined(FULUMA_POINT_TWO_COLOR)
    float4 tableNear = FulumaSamplePointTables(ray, constants, near);
#else
    float2 tableNear = FulumaSamplePointChordTable(ray, constants, near);
#endif
#endif

    // Stop at the first opaque surface; a sphere behind the camera or behind the scene leaves here.
    far = min(far, FulumaSceneDistance(input.positionCS.xy, rayDirection));
#if defined(FULUMA_POINT_EARLY_FETCH)
    // No early return here: an empty chord (far == near) gives two equal fetches, a glow of exactly 0, and a branch would
    // let the compiler sink the near fetch below it, next to its use (measured in the DXBC).
    far = max(far, near);
#else
    if (far <= near)
        return half4(0.0, 0.0, 0.0, 0.0);
#endif

#if defined(FULUMA_CLIPPING)
    // Clip boxes: rays that miss the light's region leave before the integration.
    FulumaClipRegion region;
    if (FulumaClipToRegion(input, inverseViewLength, near, far, region) == false)
        return half4(0.0, 0.0, 0.0, 0.0);

    FULUMA_POINT_VALUE scattering = FulumaPointLightScatteringInRegion(ray, range2, inverseRange2, region, near, far);
#elif defined(FULUMA_POINT_CLOSED_FORM)
    float scattering = FulumaPointLightScattering(ray, range2, inverseRange2, near, far);
#elif defined(FULUMA_POINT_TWO_COLOR)
    float4 tableFar = FulumaSamplePointTables(ray, constants, far);
    float2 scattering = float2(FulumaPointChordDifference(tableNear.xy, tableFar.xy),
        FulumaPointChordDifference(tableNear.zw, tableFar.zw)) * constants.inverseH;
#else
    float scattering = FulumaPointChordDifference(tableNear, FulumaSamplePointChordTable(ray, constants, far)) * constants.inverseH;
#endif

    float fade = FulumaPointNearFade(input);
#if defined(FULUMA_POINT_TWO_COLOR)
    // The two colors' mix along the ray; never negative (the blend-weighted integral is at most the whole one, up to the
    // tables' rounding).
    float3 glow = input.radianceInverseRange2.xyz * scattering.x + input.gradientRadiance * scattering.y;
    return half4(max(glow, 0.0) * fade, 0.0);
#else
    return half4(input.radianceInverseRange2.xyz * (scattering * fade), 0.0);
#endif
}

// Pixels without glow skip the blend (exact discard), as for spot lights.
half4 FulumaPointLightFragment(Varyings input) : SV_Target
{
    half4 glow = FulumaPointLightGlow(input);
    if (max(glow.r, max(glow.g, glow.b)) <= 0.0)
        discard;

    return glow;
}

#endif // FULUMA_POINT_LIGHT_FORWARD_PASS_INCLUDED

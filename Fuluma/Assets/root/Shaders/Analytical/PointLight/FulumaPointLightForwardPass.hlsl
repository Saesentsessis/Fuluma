#ifndef FULUMA_POINT_LIGHT_FORWARD_PASS_INCLUDED
#define FULUMA_POINT_LIGHT_FORWARD_PASS_INCLUDED

#include "FulumaPointLightScattering.hlsl"

struct Attributes
{
    float3 positionOS : POSITION;   // on (or just outside) the unit sphere: the proxy mesh is already inflated, see
                                    // PointLightProxyMeshBuilder.cs
    uint instanceID : SV_InstanceID;
};

// The light is decoded once per vertex and handed to the fragment stage as flat varyings, like the spot light's.
struct Varyings
{
    float4 positionCS : SV_POSITION;
    float3 viewVectorWS : TEXCOORD0;                        // world position minus camera position
    nointerpolation float4 lightToCameraRange : TEXCOORD1;  // xyz: camera position minus light position, w: range
    nointerpolation float4 radianceInverseRange2 : TEXCOORD2;   // xyz: radiance times the light's scale
                                                                // (FulumaPointLightScale), w: 1 / range^2
#if defined(_FULUMA_CLIP_BOX_SINGLE) || defined(_FULUMA_CLIP_BOXES)
    nointerpolation uint2 clipBoxReferences : TEXCOORD3;    // the light's packed clip box references
#endif
#if defined(FULUMA_CLIP_BOX_VARYINGS)
    // Per box, its ray in box space (FulumaClipBoxVaryings): a flat and an interpolated term. Pair variants: box 0 is
    // the keep box (keep + subtract), box 1 the other.
    nointerpolation float3 clipBox0Flat : TEXCOORD4;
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
};

// The clip box varyings and the region they give (needs Varyings above).
#include "../ShaderLibrary/ClipBoxVaryings.hlsl"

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
    output.lightToCameraRange = float4(cameraPosition - light.position, light.range);
    output.radianceInverseRange2 = float4(light.radiance * FulumaPointLightScale(light.range),
        rcp(light.range * light.range));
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
        rayToLight = input.lightToCameraRange.xyz;
        rayDirection = input.viewVectorWS * inverseViewLength;
    }
    else
    {
        rayDirection = GetViewForwardDir();
        rayToLight = input.lightToCameraRange.xyz + input.viewVectorWS - rayDirection * dot(input.viewVectorWS, rayDirection);
    }
}

// The near-plane fade (_FULUMA_NEAR_FADE, inside pass only), as for spot lights: 0 where the near plane cuts the proxy,
// 1 from the fade distance on.
float FulumaPointNearFade(Varyings input)
{
#if defined(_FULUMA_NEAR_FADE)
    float proxyDepth = dot(input.viewVectorWS, GetViewForwardDir());
    return saturate((proxyDepth - _ProjectionParams.y) / _FulumaNearFadeDistance);
#else
    return 1.0;
#endif
}

#if defined(FULUMA_CLIPPING)
// Glow of the light along the region's pieces of [near, far] (FulumaClipToRegion).
float FulumaPointLightScatteringInRegion(FulumaPointRay ray, float range2, float inverseRange2, FulumaClipRegion region,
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

// The light's glow at this pixel; exactly 0 where the ray misses the sphere, the scene hides it or clip boxes cut it
// away.
half4 FulumaPointLightGlow(Varyings input)
{
    float inverseViewLength = rsqrt(dot(input.viewVectorWS, input.viewVectorWS));
    float3 rayToLight, rayDirection;
    FulumaGetPointViewRay(input, inverseViewLength, rayToLight, rayDirection);

    float range = input.lightToCameraRange.w;
    float inverseRange2 = input.radianceInverseRange2.w;
    FulumaPointRay ray = FulumaMakePointRay(rayToLight, rayDirection);

    // The chord through the sphere, from the ray's origin on (a camera inside the light starts there).
    float range2 = range * range;
    if (ray.h2 >= range2)
        return half4(0.0, 0.0, 0.0, 0.0);

    float halfChord = sqrt(range2 - ray.h2);
    float near = max(ray.tClosest - halfChord, 0.0);
    float far = ray.tClosest + halfChord;

#if defined(FULUMA_POINT_LUT) && !defined(FULUMA_CLIPPING)
    // Lookup table: the near end doesn't depend on the scene, so its fetch is issued now and overlaps the depth read below;
    // the far end follows once the depth is known, and the difference and the 1 / H scale come last.
    FulumaPointConstants constants = FulumaMakePointConstants(ray, range2, inverseRange2);
    float tableNear = FulumaSamplePointChordTable(ray, constants, near);
#endif

    // Stop at the first opaque surface; a sphere behind the camera or behind the scene leaves here.
    far = min(far, FulumaSceneDistance(input.positionCS.xy, rayDirection));
#if defined(FULUMA_POINT_LUT) && !defined(FULUMA_CLIPPING)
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

    float scattering = FulumaPointLightScatteringInRegion(ray, range2, inverseRange2, region, near, far);
#elif defined(FULUMA_POINT_LUT)
    float scattering = (FulumaSamplePointChordTable(ray, constants, far) - tableNear) * constants.inverseH;
#else
    float scattering = FulumaPointLightScattering(ray, range2, inverseRange2, near, far);
#endif

    return half4(input.radianceInverseRange2.xyz * (scattering * FulumaPointNearFade(input)), 0.0);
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

#ifndef FULUMA_SPOT_LIGHT_FORWARD_PASS_INCLUDED
#define FULUMA_SPOT_LIGHT_FORWARD_PASS_INCLUDED

#include "FulumaSpotLightScattering.hlsl"

struct Attributes
{
    float3 positionOS : POSITION;   // proxy space, see SpotLightProxyMeshBuilder.cs
    uint instanceID : SV_InstanceID;
};

// The light is decoded once per vertex and handed to the fragment stage as flat varyings, instead of every pixel reloading
// it from the structured buffers and decoding it again (2 buffer loads, 2 sincos for the packed direction, half and
// RGBA8 unpacking, the color-space conversion). Everything that depends only on the light and the camera position is
// computed here too: with a perspective camera every pixel's ray starts at the camera, so those terms are the same for
// all of a light's pixels.
struct Varyings
{
    float4 positionCS : SV_POSITION;
    float3 viewVectorWS : TEXCOORD0;                                // world position minus camera position
    nointerpolation float4 lightToCameraRange : TEXCOORD1;          // xyz: camera position minus light position, w: range
    nointerpolation float4 lightDirectionCosOuter : TEXCOORD2;      // xyz: axis, w: cos(outer half-angle)
    nointerpolation float4 lightRadianceAngleScale : TEXCOORD3;     // xyz: radiance, w: angleScale
#if defined(_FULUMA_SPOT_PROFILE)
    nointerpolation float4 lightCosInnerCameraInside : TEXCOORD4;   // xyz as below; w: the profile's chord table slice
#else
    nointerpolation float3 lightCosInnerCameraInside : TEXCOORD4;   // x: cos(inner half-angle); y, z: the camera is
                                                                    // inside the outer / inner capped cone (1 or 0).
                                                                    // _FULUMA_ONE_SAMPLE: x = dot(camera - light,
                                                                    // axis), z = |camera - light|^2 (no inner cone)
#endif
#if defined(_FULUMA_SPOT_PROFILE_2COLOR)
    // Two-color gradient: xyz the edge minus the core color times the radiance (the core color is in
    // lightRadianceAngleScale), w the gradient slice (negative: none). One row more: 14 of GLES's 15 at most.
    nointerpolation float4 gradientRadianceSlice : TEXCOORD12;
#endif
#if defined(_FULUMA_CLIP_BOX_SINGLE) || defined(_FULUMA_CLIP_BOXES)
    nointerpolation uint2 clipBoxReferences : TEXCOORD5;            // the light's packed clip box references
#endif
#if defined(FULUMA_CLIP_BOX_VARYINGS)
    // Per box, its ray in box space (FulumaClipBoxVaryings): a flat and an interpolated term. Pair variants: box 0 is
    // the keep box (keep + subtract), box 1 the other.
    nointerpolation float3 clipBox0Flat : TEXCOORD6;
    float3 clipBox0Ray : TEXCOORD7;
#endif
#if defined(FULUMA_CLIP_BOX_PAIR_VARYINGS)
    nointerpolation float3 clipBox1Flat : TEXCOORD8;
    float3 clipBox1Ray : TEXCOORD9;
#endif
#if defined(FULUMA_CLIP_BOX_PACKED_VARYINGS)
    // The four slots' terms (FulumaClipBoxVaryings), packed: 3 flat and 3 interpolated rows instead of 4 + 4
    // (FulumaPackClipBoxTerms).
    nointerpolation float4 clipBoxFlatA : TEXCOORD6;
    nointerpolation float4 clipBoxFlatB : TEXCOORD7;
    nointerpolation float4 clipBoxFlatC : TEXCOORD8;
    float4 clipBoxRayA : TEXCOORD9;
    float4 clipBoxRayB : TEXCOORD10;
    float4 clipBoxRayC : TEXCOORD11;
#endif
};

// The clip box varyings and the region they give (needs Varyings above).
#include "../ShaderLibrary/ClipBoxVaryings.hlsl"

FulumaSpotLight FulumaUnpackSpotLightVaryings(Varyings input)
{
    FulumaSpotLight light;
    light.position = GetCameraPositionWS() - input.lightToCameraRange.xyz;
    light.range = input.lightToCameraRange.w;
    light.direction = input.lightDirectionCosOuter.xyz;
    light.cosOuter = input.lightDirectionCosOuter.w;
    light.radiance = input.lightRadianceAngleScale.xyz;
    light.angleScale = input.lightRadianceAngleScale.w;
    light.profile = 0u;
#if defined(_FULUMA_SPOT_PROFILE)
    light.slice = input.lightCosInnerCameraInside.w;
#else
    light.slice = 0.0;
#endif
#if defined(_FULUMA_SPOT_PROFILE_2COLOR)
    light.gradientRadiance = input.gradientRadianceSlice.xyz;
    light.gradientSlice = input.gradientRadianceSlice.w;
#else
    light.gradientRadiance = 0.0;
    light.gradientSlice = -1.0;
#endif
    return light;
}

// Maps a proxy-space vertex onto a polyhedron that encloses the light's capped cone.
// The flat faces would cut inside the curved surfaces, so two corrections apply:
//  - The cone side is widened: with N segments the face midpoints sit at cos(pi / N) of the vertex radius, so the rim
//    goes to the angle whose tangent is tan(outer) / cos(pi / N).
//  - Cap vertices are pushed out by 1 / cos(c * widened half-angle), c being the LOD's largest cap face angle per
//    radian of widened half-angle (_FulumaSpotProxyShape.y, fitted on the CPU), so every cap face stays outside the
//    range sphere.
void FulumaSpotProxyShape(float cosOuter, out float widenedHalfAngle, out float inflation)
{
    // Widen the cone so the rim's flat faces enclose the round cone, and inflate the cap so its flat faces enclose the
    // round cap (fitted per LOD on the CPU, see SpotLightProxyShape).
    float sinOuter = sqrt(saturate(1.0 - cosOuter * cosOuter));
    widenedHalfAngle = atan2(sinOuter, cosOuter * _FulumaSpotProxyShape.x);
    // Capped by the LOD's largest face angle (.z): the linear estimate passes pi/2 for the widest cones on coarse rims.
    inflation = 1.0 / cos(min(_FulumaSpotProxyShape.y * widenedHalfAngle, _FulumaSpotProxyShape.z));
}

float3 FulumaSpotProxyVertex(float3 proxyPosition, float range, float widenedHalfAngle, float inflation)
{
    if (proxyPosition.z < 0.0)
        return float3(0.0, 0.0, 0.0); // apex

    float polar = (1.0 - proxyPosition.z) * widenedHalfAngle;
    float sinPolar, cosPolar;
    sincos(polar, sinPolar, cosPolar);

    return range * inflation * float3(proxyPosition.xy * sinPolar, cosPolar);
}

Varyings FulumaSpotLightVertex(Attributes input)
{
    // The instance is the n-th visible light of this draw's list; which pass draws it was decided by CPU culling
    // (SpotLightCullingMath.CameraNearProxy).
    FulumaPackedTransformData packedTransform;
    FulumaPackedSpotLightData packedData;
    uint2 clipBoxReferences;
    FulumaLoadDrawLight(input.instanceID, packedTransform, packedData, clipBoxReferences);
    FulumaSpotLight light = FulumaDecodeSpotLight(packedTransform, packedData);

    float widenedHalfAngle, inflation;
    FulumaSpotProxyShape(light.cosOuter, widenedHalfAngle, inflation);

    float3 local = FulumaSpotProxyVertex(input.positionOS, light.range, widenedHalfAngle, inflation);

    // Right-handed basis around the light axis, so the mesh winding survives the transform.
    float3 forward = light.direction;
    float3 up = abs(forward.y) < 0.999 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
    float3 tangent = normalize(cross(up, forward));
    float3 bitangent = cross(forward, tangent);

    float3 positionWS = light.position + tangent * local.x + bitangent * local.y + forward * local.z;
    float3 cameraPosition = GetCameraPositionWS();
    float3 lightToCamera = cameraPosition - light.position;

    // Whether the camera is inside each capped cone: what a perspective ray's origin test gives for every pixel.
    FulumaConeRay cameraRay = FulumaMakeConeRayRelative(lightToCamera, light.direction, light.direction);

    Varyings output;
    output.positionCS = TransformWorldToHClip(positionWS);
    output.viewVectorWS = positionWS - cameraPosition;

    output.lightToCameraRange = float4(lightToCamera, light.range);
    output.lightDirectionCosOuter = float4(light.direction, light.cosOuter);
    output.lightRadianceAngleScale = float4(light.radiance, light.angleScale);
#if defined(_FULUMA_ONE_SAMPLE)
    // No inner cone: the camera's terms of a perspective ray instead (FulumaSpotLightGlowOneSample).
    output.lightCosInnerCameraInside.xyz = float3(cameraRay.rayToConeAxialDot,
        FulumaIsInsideCappedCone(cameraRay, light.range, light.cosOuter) ? 1.0 : 0.0,
        cameraRay.rayToConeLengthSquared);
#else
    float cosInner = FulumaSpotCosInner(light);
    output.lightCosInnerCameraInside.xyz = float3(cosInner,
        FulumaIsInsideCappedCone(cameraRay, light.range, light.cosOuter) ? 1.0 : 0.0,
        FulumaIsInsideCappedCone(cameraRay, light.range, cosInner) ? 1.0 : 0.0);
#endif

#if defined(_FULUMA_SPOT_PROFILE)
    // Only profiles some light uses have a slice: the remap gives it (FulumaSpotLightRenderPass.UpdateRemap). A profile
    // without one yet (-1) puts every vertex outside the clip volume: the light draws nothing this frame.
    float sliceOrNone = FulumaSpotSliceOfProfile(light.profile);
    output.positionCS = sliceOrNone < 0.0 ? float4(-2.0, -2.0, 0.0, 1.0) : output.positionCS;
    output.lightCosInnerCameraInside.w = max(sliceOrNone, 0.0);
#endif
#if defined(_FULUMA_SPOT_PROFILE_2COLOR)
    // glow = core * Q + (edge - core) * Q_blend: both colors scaled here, once per vertex (the slice's row of the profile
    // data holds them).
    int dataRow = (int)max(sliceOrNone, 0.0);
    float4 coreSlice = _FulumaSpotProfileData.Load(int3(FULUMA_SPOT_PROFILE_CORE_TEXEL, dataRow, 0));
    float3 edge = _FulumaSpotProfileData.Load(int3(FULUMA_SPOT_PROFILE_CORE_TEXEL + 1, dataRow, 0)).rgb;
    output.gradientRadianceSlice = float4(light.radiance * (edge - coreSlice.rgb), coreSlice.w);
    output.lightRadianceAngleScale.xyz = light.radiance * coreSlice.rgb;
#endif

    FulumaSetClipBoxVaryings(output, clipBoxReferences, cameraPosition);

    return output;
}

// View ray through this pixel, relative to the light (rayToLight: ray origin minus light position), and whether its
// origin is inside the outer / inner capped cone.
// Perspective: from the camera, so the origin terms are per light and come from the vertex shader.
// Orthographic: parallel rays starting on the camera plane, so the origin (and its inside tests) vary per pixel.
// inverseViewLength: 1 / |viewVectorWS| (shared with the clip boxes, FulumaClipToRegion).
void FulumaGetViewRay(Varyings input, FulumaSpotLight light, float cosInner, float inverseViewLength,
    out float3 rayToLight, out float3 rayDirection, out bool insideOuter, out bool insideInner)
{
    UNITY_BRANCH
    if (IsPerspectiveProjection())
    {
        rayToLight = input.lightToCameraRange.xyz;
        rayDirection = input.viewVectorWS * inverseViewLength;
        insideOuter = input.lightCosInnerCameraInside.y > 0.5;
        insideInner = input.lightCosInnerCameraInside.z > 0.5;
    }
    else
    {
        rayDirection = GetViewForwardDir();
        rayToLight = input.lightToCameraRange.xyz + input.viewVectorWS
            - rayDirection * dot(input.viewVectorWS, rayDirection);

        FulumaConeRay originRay = FulumaMakeConeRayRelative(rayToLight, light.direction, rayDirection);
        insideOuter = FulumaIsInsideCappedCone(originRay, light.range, light.cosOuter);
        insideInner = FulumaIsInsideCappedCone(originRay, light.range, cosInner);
    }
}

#if defined(FULUMA_CLIPPING)

// Glow of the light along the region's pieces of [near, far] (FulumaClipToRegion), each integrated by FulumaSpotPiece.
FULUMA_SPOT_VALUE FulumaSpotLightScatteringInRegion(FulumaSpotRay ray, FulumaSpotLight light, FulumaClipRegion region, float near,
    float far, float innerNear, float innerFar, bool innerHit)
{
#if defined(_FULUMA_CLIP_BOX_EXCLUDE)
    return FulumaSpotLightScatteringThreePieces(ray, light, region.firstPiece, region.secondPiece, region.thirdPiece,
        innerNear, innerFar, innerHit);
#elif defined(FULUMA_CLIP_BOX_VARYINGS)
    return FulumaSpotLightScatteringTwoPieces(ray, light, region.firstPiece, region.secondPiece, innerNear, innerFar,
        innerHit);
#else
    return FulumaSpotLightScatteringClipped(ray, light, region.intervals, near, far, innerNear, innerFar, innerHit,
        (uint)_FulumaClipPieceLimit);
#endif
}
#endif

// The glow's color from its integral: the radiance times it, or with a two-color gradient
// core * x + (edge - core) * y (both colors times the radiance, from the vertex stage).
float3 FulumaSpotGlowColor(FulumaSpotLight light, FULUMA_SPOT_VALUE scattering)
{
#if defined(_FULUMA_SPOT_PROFILE_2COLOR)
    return light.radiance * scattering.x + light.gradientRadiance * scattering.y;
#else
    return light.radiance * scattering;
#endif
}

// The near-plane fade (inside pass): the proxy fragment's eye depth (the view vector along the camera's forward axis,
// perspective and orthographic alike) gives 0 where the near plane cuts the proxy, 1 from the fade distance on, so the cut
// leaves no hard edge; the outside pass never fades (culling keeps its lights clear of the fade zone). No keyword: with the
// fade off the scale is 1e30, which gives 1 past the near plane (the max keeps a fragment exactly on it from fading).
float FulumaNearFade(Varyings input)
{
#if defined(FULUMA_INSIDE_PASS)
    float proxyDepth = dot(input.viewVectorWS, GetViewForwardDir());
    return saturate(max(proxyDepth - _ProjectionParams.y, 1.0e-6) * _FulumaNearFadeScale);
#else
    return 1.0;
#endif
}

#if defined(_FULUMA_ONE_SAMPLE)
// LightQuality.Fast: the ray's ends from the outer cone's roots and the range sphere without the capped-cone
// intersection's validity tests, then one sample per piece (FulumaSpotOneSample). Perspective per-light terms come from
// the vertex stage. docs/dev/CheapSpotLight.md ("LEAN").
half4 FulumaSpotLightGlowOneSample(Varyings input)
{
    FulumaSpotLight light = FulumaUnpackSpotLightVaryings(input);
    float3 view = input.viewVectorWS;
    float3 forward = GetViewForwardDir();

    // The ray relative to the light: origin o (ray origin minus light), direction d, and the proxy fragment's distance.
    float3 rayToLight, rayDirection;
    float fragment;
    FulumaConeRay coneRay;

    // Shared with the clip boxes (FulumaClipToRegion).
    float viewLength2 = dot(view, view);
    float inverseViewLength = rsqrt(viewLength2);

    UNITY_BRANCH
    if (IsPerspectiveProjection())
    {
        rayDirection = view * inverseViewLength;
        rayToLight = input.lightToCameraRange.xyz;
        fragment = viewLength2 * inverseViewLength;
        coneRay.rayToConeAxialDot = input.lightCosInnerCameraInside.x;
        coneRay.rayToConeLengthSquared = input.lightCosInnerCameraInside.z;
    }
    else
    {
        rayDirection = forward;
        fragment = dot(view, forward);
        rayToLight = input.lightToCameraRange.xyz + view - forward * fragment;
        coneRay.rayToConeAxialDot = dot(rayToLight, light.direction);
        coneRay.rayToConeLengthSquared = dot(rayToLight, rayToLight);
    }

    coneRay.directionDot = dot(rayDirection, light.direction);
    coneRay.rayDirectionRayToCone = dot(rayToLight, rayDirection);
#if defined(_FULUMA_WIDE_CONES)
    float3 moment = cross(rayToLight, rayDirection);
    coneRay.momentLengthSquared = dot(moment, moment);
    coneRay.momentAxialDot = dot(moment, light.direction);
#endif

    float da = coneRay.directionDot;
    float oa = coneRay.rayToConeAxialDot;
    float od = coneRay.rayDirectionRayToCone;
    float oo = coneRay.rayToConeLengthSquared;
    float cos2 = light.cosOuter * light.cosOuter;

    // Cone roots r1 <= r2 (a t^2 + 2 halfB t + c = 0) and the range sphere.
    float a = da * da - cos2;
    a = abs(a) < 1.0e-6 ? -1.0e-6 : a;
    float halfB = da * oa - cos2 * od;
#if defined(_FULUMA_WIDE_CONES)
    // Cancellation-free quarter discriminant (FulumaAccumulateConeSurfaceHits).
    float quarterDiscriminant = cos2 * (coneRay.momentLengthSquared * (1.0 - cos2)
        - coneRay.momentAxialDot * coneRay.momentAxialDot);
#else
    float quarterDiscriminant = halfB * halfB - a * (oa * oa - cos2 * oo);
#endif
    float rootOffset = sqrt(max(quarterDiscriminant, 0.0));
    float inverseA = rcp(a);
    float rootA = (-halfB - rootOffset) * inverseA;
    float rootB = (-halfB + rootOffset) * inverseA;
    float r1 = min(rootA, rootB);
    float r2 = max(rootA, rootB);
    float sphereOffset = sqrt(max(od * od - oo + light.range * light.range, 0.0));
    float sphereNear = -od - sphereOffset;
    float sphereFar = sphereOffset - od;

    // a < 0: the cone is between the roots; a > 0: outside them (the ray is steeper than the cone's surface), the lit
    // nappe before r1 or after r2. The entry is the cone's or the sphere's, whichever is later, and never before where the
    // ray can start: the proxy's front face (outside pass; coarse LODs sit well outside the cone) or the camera.
#if defined(FULUMA_INSIDE_PASS)
    float earliest = 0.0;
#else
    float earliest = fragment;
#endif
    bool insideBeforeR1 = a > 0.0 && oa + r1 * da > 0.0 && earliest < r1;
    float coneEntry = a < 0.0 ? r1 : (insideBeforeR1 ? -FULUMA_INTERSECTION_NO_HIT : r2);
    float near = max(earliest, max(coneEntry, sphereNear));
#if defined(FULUMA_INSIDE_PASS)
    near = input.lightCosInnerCameraInside.y > 0.5 && IsPerspectiveProjection() ? 0.0 : near;
#endif
    float far = min(a < 0.0 ? r2 : (near < r1 ? r1 : sphereFar), sphereFar);
    if (far <= near)
        return half4(0.0, 0.0, 0.0, 0.0);

    // Stop at the first opaque surface along the ray.
    float tScene = FulumaSceneDistance(input.positionCS.xy, rayDirection);
    if (tScene <= near)
        return half4(0.0, 0.0, 0.0, 0.0);

    far = min(far, tScene);

#if defined(FULUMA_CLIPPING)
    FulumaClipRegion region;
    if (FulumaClipToRegion(input, inverseViewLength, near, far, region) == false)
        return half4(0.0, 0.0, 0.0, 0.0);
#endif

    FulumaSpotRay ray = FulumaMakeSpotRay(rayToLight, rayDirection, coneRay);

#if defined(FULUMA_CLIPPING)
    FULUMA_SPOT_VALUE scattering = FulumaSpotLightScatteringInRegion(ray, light, region, near, far, 0.0, 0.0, false);
#else
    float inverseH;
    FulumaSpotSampleConstants constants = FulumaMakeSpotSampleConstants(ray, light, inverseH);
    FULUMA_SPOT_VALUE scattering = FulumaSpotPiece(ray, constants, inverseH, near, far, 0.0, 0.0, false) * FulumaSpotScale(light, inverseH);
#endif

    return half4(FulumaSpotGlowColor(light, scattering) * FulumaNearFade(input), 0.0);
}
#endif

// The light's glow at this pixel; exactly 0 where the ray misses the volume, the scene hides it or clip boxes cut it away.
half4 FulumaSpotLightGlow(Varyings input)
{
#if defined(_FULUMA_ONE_SAMPLE)
    return FulumaSpotLightGlowOneSample(input);
#else
    FulumaSpotLight light = FulumaUnpackSpotLightVaryings(input);
    float cosInner = input.lightCosInnerCameraInside.x;

    float inverseViewLength = rsqrt(dot(input.viewVectorWS, input.viewVectorWS));
    float3 rayToLight, rayDirection;
    bool insideOuter, insideInner;
    FulumaGetViewRay(input, light, cosInner, inverseViewLength, rayToLight, rayDirection, insideOuter, insideInner);

    // Outer volume first: most proxy pixels of a light miss it, and they leave before the depth fetch and before the
    // inner cone is solved.
    FulumaConeRay coneRay = FulumaMakeConeRayRelative(rayToLight, light.direction, rayDirection);
    FulumaCapSphereHits cap = FulumaIntersectCapSphere(coneRay, light.range);

    float outerNear, outerFar;
    if (!FulumaRayCappedConeOfPair(coneRay, cap, light.range, light.cosOuter, insideOuter, outerNear, outerFar))
        return half4(0.0, 0.0, 0.0, 0.0);

    // Stop at the first opaque surface along the ray; fully hidden volumes leave before the inner cone too.
    float tScene = FulumaSceneDistance(input.positionCS.xy, rayDirection);
    if (tScene <= outerNear)
        return half4(0.0, 0.0, 0.0, 0.0);

#if defined(FULUMA_CLIPPING)
    // Clip boxes: rays that miss the light's region leave before the inner cone.
    float clippedFar = min(outerFar, tScene);
    FulumaClipRegion region;
    if (FulumaClipToRegion(input, inverseViewLength, outerNear, clippedFar, region) == false)
        return half4(0.0, 0.0, 0.0, 0.0);
#endif

    float innerNear, innerFar;
    bool innerHit = FulumaRayCappedConeOfPair(coneRay, cap, light.range, cosInner, insideInner, innerNear, innerFar);
    innerHit = FulumaNestInnerSegment(innerHit, outerNear, outerFar, innerNear, innerFar);

#if defined(FULUMA_CLIPPING)
    FulumaSpotRay ray = FulumaMakeSpotRay(rayToLight, rayDirection, coneRay);
    FULUMA_SPOT_VALUE scattering = FulumaSpotLightScatteringInRegion(ray, light, region, outerNear, clippedFar, innerNear, innerFar,
        innerHit);
#else
    FULUMA_SPOT_VALUE scattering = FulumaSpotLightScattering(rayToLight, rayDirection, coneRay, tScene, light,
        outerNear, outerFar, innerNear, innerFar, innerHit);
#endif

    return half4(FulumaSpotGlowColor(light, scattering) * FulumaNearFade(input), 0.0);
#endif
}

// Pixels without glow skip the blend (exact discard: no visual change). A threshold discard of faint pixels and an early
// discard by an upper bound of the glow were measured and rejected: docs/dev/CheapSpotLight.md, section 7. The passes
// write no depth, so the discard costs no early depth test or hidden-surface removal.
half4 FulumaSpotLightFragment(Varyings input) : SV_Target
{
    half4 glow = FulumaSpotLightGlow(input);
    if (max(glow.r, max(glow.g, glow.b)) <= 0.0)
        discard;

    return glow;
}

#endif // FULUMA_SPOT_LIGHT_FORWARD_PASS_INCLUDED

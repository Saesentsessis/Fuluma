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
    nointerpolation float3 radiance : TEXCOORD2;
};

Varyings FulumaPointLightVertex(Attributes input)
{
    // The instance is the n-th visible light of this draw's list; which pass draws it was decided by CPU culling
    // (PointLightCullingMath.CameraNearProxy).
    FulumaPackedPointTransformData packedTransform;
    FulumaPackedPointLightData packedData;
    FulumaLoadDrawPointLight(input.instanceID, packedTransform, packedData);
    FulumaPointLight light = FulumaDecodePointLight(packedTransform, packedData);

    // A sphere needs no orientation: the mesh is scaled by the range around the light.
    float3 positionWS = light.position + input.positionOS * light.range;
    float3 cameraPosition = GetCameraPositionWS();

    Varyings output;
    output.positionCS = TransformWorldToHClip(positionWS);
    output.viewVectorWS = positionWS - cameraPosition;
    output.lightToCameraRange = float4(cameraPosition - light.position, light.range);
    output.radiance = light.radiance;
    return output;
}

// View ray through this pixel, relative to the light (rayToLight: ray origin minus light position).
// Perspective: from the camera. Orthographic: parallel rays starting on the camera plane.
void FulumaGetPointViewRay(Varyings input, out float3 rayToLight, out float3 rayDirection)
{
    UNITY_BRANCH
    if (IsPerspectiveProjection())
    {
        rayToLight = input.lightToCameraRange.xyz;
        rayDirection = normalize(input.viewVectorWS);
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

// The light's glow at this pixel; exactly 0 where the ray misses the sphere or the scene hides it.
half4 FulumaPointLightGlow(Varyings input)
{
    float3 rayToLight, rayDirection;
    FulumaGetPointViewRay(input, rayToLight, rayDirection);

    float range = input.lightToCameraRange.w;
    FulumaPointRay ray = FulumaMakePointRay(rayToLight, rayDirection);

    // The chord through the sphere, from the ray's origin on (a camera inside the light starts there).
    float range2 = range * range;
    if (ray.h2 >= range2)
        return half4(0.0, 0.0, 0.0, 0.0);

    float halfChord = sqrt(range2 - ray.h2);
    float near = max(ray.tClosest - halfChord, 0.0);
    float far = ray.tClosest + halfChord;

    // Stop at the first opaque surface; a sphere behind the camera or behind the scene leaves here.
    far = min(far, FulumaSceneDistance(input.positionCS.xy, rayDirection));
    if (far <= near)
        return half4(0.0, 0.0, 0.0, 0.0);

    float scattering = FulumaPointLightScattering(ray, range, near, far);
    return half4(input.radiance * (scattering * FulumaPointNearFade(input)), 0.0);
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

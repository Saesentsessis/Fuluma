#ifndef FULUMA_POINT_LIGHT_INPUT_INCLUDED
#define FULUMA_POINT_LIGHT_INPUT_INCLUDED

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
// SRGBToLinear: the light color is converted in linear-space projects.
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"
#include "../ShaderLibrary/FulumaLightCommon.hlsl"
#include "../ShaderLibrary/FulumaSceneDepth.hlsl"

// ---------------------------------------------------------------------------------------------------------------------
// GPU data. Layouts must match Runtime/Data/PackedPointTransformData.cs (16 B) and Runtime/Data/PackedPointLightData.cs
// (8 B).

struct FulumaPackedPointTransformData
{
    float3 position;
    float range;            // also the bounding sphere's radius
};

struct FulumaPackedPointLightData
{
    uint packedColor;       // RGBA8, R in the lowest byte; A is an intensity multiplier
    uint packedHalves;      // low 16 bits: half intensity, high 16 bits: reserved (0)
};

// ---------------------------------------------------------------------------------------------------------------------
// Storage: structured buffers (the constant-buffer path for OpenGL ES comes later for point lights).

// One pair per light pool (static or dynamic), bound on that pool's materials once per camera.
StructuredBuffer<FulumaPackedPointTransformData> _FulumaPointTransforms;
StructuredBuffer<FulumaPackedPointLightData> _FulumaPointLights;

// Visible lights of this draw, from CPU culling (PointLightCuller): dense indices into the two buffers above. Each draw
// reads its own list, starting at _FulumaVisibleOffset.
StructuredBuffer<uint> _FulumaVisiblePointLights;
uint _FulumaVisibleOffset;

CBUFFER_START(UnityPerMaterial)
    float _Intensity;
    float _FulumaNearFadeDistance;  // _FULUMA_NEAR_FADE: eye-depth distance past the near plane over which the glow fades in
    float4 _FulumaPhase;            // _FULUMA_PHASE_HG: (a, b, m) of the phase function, see FulumaPhaseHG
CBUFFER_END

// ---------------------------------------------------------------------------------------------------------------------
// Decoded light

struct FulumaPointLight
{
    float3 position;
    float range;
    float3 radiance;    // linear color * intensity * alpha * material intensity
};

void FulumaLoadDrawPointLight(uint instanceID, out FulumaPackedPointTransformData transform, out FulumaPackedPointLightData data)
{
    uint lightIndex = _FulumaVisiblePointLights[_FulumaVisibleOffset + instanceID];
    transform = _FulumaPointTransforms[lightIndex];
    data = _FulumaPointLights[lightIndex];
}

FulumaPointLight FulumaDecodePointLight(FulumaPackedPointTransformData transform, FulumaPackedPointLightData data)
{
    float4 color = FulumaDecodeRGBA8(data.packedColor);
    float intensity = f16tof32(data.packedHalves & 0xFFFF);

    // Color32 is authored in gamma space, like Unity's light colors.
#if !defined(UNITY_COLORSPACE_GAMMA)
    color.rgb = SRGBToLinear(color.rgb);
#endif

    FulumaPointLight light;
    light.position = transform.position;
    light.range = transform.range;
    light.radiance = color.rgb * (intensity * color.a * _Intensity);
    return light;
}

#endif // FULUMA_POINT_LIGHT_INPUT_INCLUDED

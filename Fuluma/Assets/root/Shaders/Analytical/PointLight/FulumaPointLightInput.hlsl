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
    uint packedProfile;     // low 16 bits: the light's profile (its chord table slice), high 16 bits: spare (0)
    uint spare;             // 0; the struct is 16 B (PackedPointLightData.Size)
};

// Clip box variants (one per clip class) and the clip box library.
#include "../ShaderLibrary/ClipBoxVariants.hlsl"

// Storage of the drawn lights, per GPU buffer type.
#include "FulumaPointLightStorage.hlsl"

CBUFFER_START(UnityPerMaterial)
    float _Intensity;
    float _FulumaNearFadeDistance;  // _FULUMA_NEAR_FADE: eye-depth distance past the near plane over which the glow fades in
    float _FulumaClipPieceLimit;    // _FULUMA_CLIP_BOXES: most pieces of a ray integrated (3 to 5), the rest merge
    float4 _FulumaPhase;            // _FULUMA_PHASE_HG: (a, b, m) of the phase function, see FulumaPhaseHG
    float4 _FulumaPointChordScale;  // _FULUMA_LUT: the chord table's addressing, see PointLightChordTable.ShaderScale
    float _FulumaPointChordSlices;  // _FULUMA_LUT: slices in the table array (1 + the feature's light profiles)
CBUFFER_END

#if defined(_FULUMA_LUT)
// The chord table array Q(h, phi), one slice per light profile (PointLightChordTable.cs, PointLightChordTableHolder.cs):
// rows = sqrt(h / range), columns = tan(phi / 2), any size (addressed through _FulumaPointChordScale). Bilinear and
// clamped by the texture's own sampler state.
TEXTURE2D_ARRAY(_FulumaPointChordTable);
SAMPLER(sampler_FulumaPointChordTable);
#endif

// ---------------------------------------------------------------------------------------------------------------------
// Decoded light

struct FulumaPointLight
{
    float3 position;
    float range;
    float3 radiance;    // linear color * intensity * alpha * material intensity
    uint profile;       // the light's profile: its chord table slice (PointLightData.Profile)
};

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
    light.profile = data.packedProfile & 0xFFFF;
    return light;
}

#endif // FULUMA_POINT_LIGHT_INPUT_INCLUDED

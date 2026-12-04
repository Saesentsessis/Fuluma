#ifndef FULUMA_SPOT_LIGHT_INPUT_INCLUDED
#define FULUMA_SPOT_LIGHT_INPUT_INCLUDED

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
// SRGBToLinear: the light color is converted in linear-space projects.
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"
#include "../ShaderLibrary/FulumaLightCommon.hlsl"
#include "../ShaderLibrary/FulumaSceneDepth.hlsl"

// ---------------------------------------------------------------------------------------------------------------------
// GPU data. Layouts must match Runtime/Data/PackedTransformData.cs and Runtime/Data/PackedSpotLightData.cs (16 B each).

struct FulumaPackedTransformData
{
    float3 position;
    uint packedDirection;   // polar rotation: azimuth (high 16 bits) and elevation (low 16 bits), unorm16 each
};

struct FulumaPackedSpotLightData
{
    uint packedColor;       // RGBA8, R in the lowest byte; A is an intensity multiplier
    float range;
    float cosOuter;         // cosine of the outer half-angle
    uint packedHalves;      // low 16 bits: half angleScale, high 16 bits: half intensity
};

// Clip box variants (one per clip class) and the clip box library.
#include "../ShaderLibrary/ClipBoxVariants.hlsl"

// The light data's buffers and loaders, per GPU buffer type.
#include "FulumaSpotLightStorage.hlsl"

// Shape of the proxy LOD this draw uses, set per draw by the pass (SpotLightProxyShape.cs). x: cos(pi / rim segments),
// y: largest cap face angle per radian of the widened half-angle.
float4 _FulumaSpotProxyShape;

// The scalars share the first 16 B register, then the float4s: 48 B (a float4 can't straddle a register, so a scalar
// after them would take a register of its own).
CBUFFER_START(UnityPerMaterial)
    float _Intensity;
    float _FulumaNearFadeDistance;  // _FULUMA_NEAR_FADE: eye-depth distance past the near plane over which the glow fades in
    float _FulumaClipPieceLimit;    // _FULUMA_CLIP_BOXES: most pieces of a ray integrated (3 to 5), the rest merge
    float _FulumaSpotChordSlice;    // _FULUMA_SPOT_INNER_TABLE: the Scattering settings' slice of the shared table
    float4 _FulumaPhase;            // _FULUMA_PHASE_HG: (a, b, m) of the phase function, see FulumaSpotPhase
    float4 _FulumaSpotChordScale;   // _FULUMA_SPOT_INNER_TABLE: the chord table's addressing (PointLightChordTable.ShaderScale)
CBUFFER_END

// _FULUMA_SPOT_INNER_TABLE: the shared chord table array Q(h, phi) (LookupTableRegistry.cs, PointLightChordTable.cs); the
// slice baked from the Scattering settings is _FulumaSpotChordSlice. Bilinear, clamped.
TEXTURE2D_ARRAY(_FulumaSpotChordTable);
SAMPLER(sampler_FulumaSpotChordTable);

// ---------------------------------------------------------------------------------------------------------------------
// Decoded light

struct FulumaSpotLight
{
    float3 position;
    float3 direction;   // cone axis, unit length
    float range;
    float cosOuter;
    float angleScale;   // 1 / (cosInner - cosOuter)
    float3 radiance;    // linear color * intensity * alpha * material intensity
};

// Inverse of QuaternionUtils.PackPolar / ToPolarRotation (Runtime/Utils/QuaternionUtils.cs):
// azimuth = atan2(x, z) in [-pi, pi], elevation = atan2(y, sqrt(x^2 + z^2)) in [-pi/2, pi/2], each unorm16 (rounded).
float3 FulumaDecodePolarDirection(uint packed)
{
    float azimuth = ((packed >> 16) / 65535.0 * 2.0 - 1.0) * PI;
    float elevation = ((packed & 0xFFFF) / 65535.0 * 2.0 - 1.0) * HALF_PI;

    float sinAzimuth, cosAzimuth, sinElevation, cosElevation;
    sincos(azimuth, sinAzimuth, cosAzimuth);
    sincos(elevation, sinElevation, cosElevation);

    return float3(cosElevation * sinAzimuth, sinElevation, cosElevation * cosAzimuth);
}

// Decodes a light loaded with FulumaLoadDrawLight (FulumaSpotLightStorage.hlsl).
FulumaSpotLight FulumaDecodeSpotLight(FulumaPackedTransformData transform, FulumaPackedSpotLightData data)
{
    float4 color = FulumaDecodeRGBA8(data.packedColor);
    float intensity = f16tof32(data.packedHalves >> 16);

    // Color32 is authored in gamma space, like Unity's light colors.
#if !defined(UNITY_COLORSPACE_GAMMA)
    color.rgb = SRGBToLinear(color.rgb);
#endif

    FulumaSpotLight light;
    light.position = transform.position;
    light.direction = FulumaDecodePolarDirection(transform.packedDirection);
    light.range = data.range;
    light.cosOuter = data.cosOuter;
    light.angleScale = f16tof32(data.packedHalves & 0xFFFF);
    light.radiance = color.rgb * (intensity * color.a * _Intensity);
    return light;
}

#endif // FULUMA_SPOT_LIGHT_INPUT_INCLUDED

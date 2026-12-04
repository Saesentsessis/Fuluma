#ifndef FULUMA_SPOT_LIGHT_INPUT_INCLUDED
#define FULUMA_SPOT_LIGHT_INPUT_INCLUDED

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
// SRGBToLinear: the light color is converted in linear-space projects.
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"
#include "../ShaderLibrary/FulumaLightCommon.hlsl"
#include "../ShaderLibrary/FulumaSceneDepth.hlsl"

// Two-color gradient profiles are profiled lights too: every profiled path applies, with paired integrals.
#if defined(_FULUMA_SPOT_PROFILE_2COLOR) && !defined(_FULUMA_SPOT_PROFILE)
#define _FULUMA_SPOT_PROFILE
#endif

// Variants that read the shared chord table: profiled lights (_FULUMA_SPOT_PROFILE, every LOD) and unprofiled lights' inner
// cone (_FULUMA_SPOT_INNER_TABLE, Accurate).
#if defined(_FULUMA_SPOT_PROFILE) || defined(_FULUMA_SPOT_INNER_TABLE)
#define FULUMA_SPOT_CHORD_TABLE
#endif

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
    uint packedOuter;       // low 16 bits: half 1 - cos(outer half-angle), high 16 bits: profile index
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
    float _FulumaNearFadeScale;     // inside pass: 1 / the eye-depth distance past the near plane over which the glow fades in (1e9: no fade)
    float _FulumaClipPieceLimit;    // _FULUMA_CLIP_BOXES: most pieces of a ray integrated (3 to 5), the rest merge
    float _FulumaSpotChordSlice;    // _FULUMA_SPOT_INNER_TABLE: the Scattering settings' slice of the shared table
    float4 _FulumaPhase;            // xyz, _FULUMA_PHASE_HG: (a, b, m) of the phase function, see FulumaSpotPhase; w: the
                                    // lamp's padding (source radius^2, 0 for a point lamp), FulumaMakeSpotSampleConstants
    float4 _FulumaSpotChordScale;   // FULUMA_SPOT_CHORD_TABLE: the chord table's addressing (PointLightChordTable.ShaderScale)
    float4 _FulumaSpotProfileParams; // _FULUMA_SPOT_PROFILE: x: entries of the profile-to-row remap, y: 1 / rows of the
                                     // per-slice textures, z: the colored profiles' first row (their slice is row - z)
CBUFFER_END

// FULUMA_SPOT_CHORD_TABLE: the shared chord table array Q(h, phi) (LookupTableRegistry.cs, PointLightChordTable.cs); the
// slice baked from the Scattering settings is _FulumaSpotChordSlice, a profiled light's comes from the remap. Bilinear,
// clamped.
TEXTURE2D_ARRAY(_FulumaSpotChordTable);
SAMPLER(sampler_FulumaSpotChordTable);

// _FULUMA_SPOT_PROFILE: profile slot to chord table slice (R16_SFloat, -1: no slice yet, the light is skipped for the
// frame; FulumaSpotLightRenderPass.UpdateRemap), read with a load in the vertex stage. Laid out in rows of 256 slots
// (FULUMA_PROFILE_REMAP_WIDTH): slot s at (s & 255, s >> 8), so every one of the store's 65535 slots stays addressable.
Texture2D<float> _FulumaSpotProfileSlices;

// _FULUMA_SPOT_PROFILE: rows per chord table slice (a slice belongs to one profile; FulumaSpotLightRenderPass
// .UploadProfileData), as many rows as the table has slices, five texels each (RGBA32F, loaded): the weighted Fast path's
// radial proxy's eight coefficients in d / range and phase constants (a, b, m); then the core color with the gradient
// and the edge color (linear; white for monochrome profiles).
Texture2D<float4> _FulumaSpotProfileData;
#define FULUMA_SPOT_PROFILE_CORE_TEXEL 3

#if defined(_FULUMA_SPOT_PROFILE_2COLOR)
// Two-color gradient profiles: the colored table array (LookupTableKind.PointColored, RGBA16F: the chord table's two sides in
// RG, the integral with the profile's Blend weight inside it in BA; one slice per colored profile, the chord table's layout).
TEXTURE2D_ARRAY(_FulumaSpotColoredTable);
SAMPLER(sampler_FulumaSpotColoredTable);
#endif

// _FULUMA_SPOT_PROFILE: per slice a row of FULUMA_SPOT_ANGULAR_SAMPLES texels (RG16F, bilinear, clamped): R the angular
// profile P at x = i / (n - 1), G its mean M along a segment between two points of the outer cone at u = x / (1 + x)
// (Fast candidate A).
TEXTURE2D(_FulumaSpotAngularTable);
SAMPLER(sampler_FulumaSpotAngularTable);
#define FULUMA_SPOT_ANGULAR_SAMPLES 256.0

// The table slice of a profiled light's profile, or -1 while it has none (first used after this frame's settle).
float FulumaSpotSliceOfProfile(uint profile)
{
    return profile < (uint)_FulumaSpotProfileParams.x ? round(_FulumaSpotProfileSlices.Load(FulumaProfileRemapTexel(profile))) : -1.0;
}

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
    uint profile;       // the light's profile slot in its store (0: unprofiled)
    float slice;        // _FULUMA_SPOT_PROFILE: the profile's data row (fragment stage; 0 elsewhere): its chord table slice,
                        // or for _FULUMA_SPOT_PROFILE_2COLOR _FulumaSpotProfileParams.z plus its colored table slice
    float3 gradientRadiance; // _FULUMA_SPOT_PROFILE_2COLOR: (edge - core) times the radiance (radiance is core times it)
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
    light.cosOuter = 1.0 - f16tof32(data.packedOuter & 0xFFFF);
    light.angleScale = f16tof32(data.packedHalves & 0xFFFF);
    light.radiance = color.rgb * (intensity * color.a * _Intensity);
    light.profile = data.packedOuter >> 16;
    light.slice = 0.0;
    light.gradientRadiance = 0.0;
    return light;
}

#endif // FULUMA_SPOT_LIGHT_INPUT_INCLUDED

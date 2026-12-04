#ifndef FULUMA_POINT_LIGHT_INPUT_INCLUDED
#define FULUMA_POINT_LIGHT_INPUT_INCLUDED

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
// SRGBToLinear: the light color is converted in linear-space projects.
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"
#include "../ShaderLibrary/FulumaLightCommon.hlsl"
#include "../ShaderLibrary/FulumaSceneDepth.hlsl"

// How a drawn light's glow is integrated (FulumaPointLightRenderPass picks it per light class): through the chord table,
// monochrome or with a profile's two-color gradient (_FULUMA_2COLOR_GRADIENT_PROFILE), or, for unprofiled lights while the
// feature's Point Light Lookup Table is off, in closed form (_FULUMA_POINT_CLOSED_FORM; Henyey-Greenstein adds a quadrature,
// _FULUMA_PHASE_HG, 3 nodes in a rational variable, or in phi on Fast LODs, _FULUMA_ONE_SAMPLE). The pass never draws with a combination
// outside these (stripping drops them); each still compiles, as the closed form or the table alone.
#if defined(_FULUMA_POINT_CLOSED_FORM)
#define FULUMA_POINT_CLOSED_FORM
#if defined(_FULUMA_PHASE_HG)
#define FULUMA_POINT_PHASE_HG
#if defined(_FULUMA_ONE_SAMPLE)
#define FULUMA_POINT_ONE_SAMPLE
#endif
#endif
#elif defined(_FULUMA_2COLOR_GRADIENT_PROFILE)
#define FULUMA_POINT_TWO_COLOR
#endif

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
    uint packedHalves;      // low 16 bits: half intensity, high 16 bits: the light's profile (its chord table slice)
    uint spare0;            // 0 (the constant-buffer records carry the clip box references in these 8 B)
    uint spare1;            // 0; the struct is 16 B (PackedPointLightData.Size)
};

// Clip box variants (one per clip class) and the clip box library.
#include "../ShaderLibrary/ClipBoxVariants.hlsl"

// Storage of the drawn lights, per GPU buffer type.
#include "FulumaPointLightStorage.hlsl"

// The scalars share the first 16 B register, then the float4s: 64 B (a scalar after them would take a register of its own).
CBUFFER_START(UnityPerMaterial)
    float _Intensity;
    float _FulumaNearFadeScale;     // inside pass: 1 / the eye-depth distance past the near plane over which the glow fades in (1e9: no fade)
    float _FulumaClipPieceLimit;    // _FULUMA_CLIP_BOXES: most pieces of a ray integrated (3 to 5), the rest merge
    float _FulumaPointProfileCount; // entries of the profile-to-slice remap (profile indices a light may hold)
    float4 _FulumaPointChordScale;  // the chord table's addressing, see PointLightChordTable.ShaderScale
    float4 _FulumaPointLightModel;  // x: the lamp's padding (source radius^2, 0 for a point lamp), y, z: the light's scale
                                    // range * y + z (range-scaled 1 / (4 pi), 0; Unity 0, 1); PointLightChordTable.ShaderModel;
                                    // w: the closed form's phase straight back, (1 - g) / (1 + g)^2
                                    // (FulumaPointLightRenderPass.ClosedFormModel)
    float4 _FulumaPhase;            // the closed form's Henyey-Greenstein: (a, b, m) of the phase function, see FulumaPhaseHG;
                                    // w: kappa = (1 - g) / (1 + g) (FulumaPointLightRenderPass.ClosedFormPhase)
CBUFFER_END

// Profile slot to table slice (FulumaPointLightRenderPass.UpdateRemap): only profiles some light uses have a slice. One texel per
// profile slot (R16_SFloat: exact integers up to 2048, the texture array's layer limit; signed: -1 for a profile with no
// slice yet, whose lights are skipped for the frame), read with a load; rows of 256 slots, slot s at (s & 255, s >> 8)
// (FulumaProfileRemapTexel).
Texture2D<float> _FulumaPointProfileSlices;

// The table slice of a light's profile (an index past the remap draws with profile 0's slice), or -1 while its profile
// has none (first used after this frame's settle: the light is skipped for the frame).
float FulumaPointSliceOfProfile(uint profile)
{
    profile = profile < (uint)_FulumaPointProfileCount ? profile : 0u;
    return round(_FulumaPointProfileSlices.Load(FulumaProfileRemapTexel(profile)));
}

// The chord table array Q(h, phi), one slice per light profile (PointLightChordTable.cs, PointLightChordTableHolder.cs):
// rows = sqrt(h / range), columns by the angle at the lamp or per row along its chord (PointLightChordTable.ColumnToU), any size (addressed through _FulumaPointChordScale). Bilinear and
// clamped by the texture's own sampler state.
TEXTURE2D_ARRAY(_FulumaPointChordTable);
SAMPLER(sampler_FulumaPointChordTable);

#if defined(FULUMA_POINT_TWO_COLOR)
// Two-color gradient profiles: the colored table array (LookupTableKind.PointColored, RGBA16F: the chord table's two sides
// in RG, the integral with the profile's Blend weight inside it in BA; one slice per colored profile, the chord table's
// layout, the light's slice from the remap) and, per profile slot, the core color and the edge color (linear;
// FulumaPointLightRenderPass.UploadProfileColors): rows of 256 slots in pairs, slot s's core at (s & 255, 2 (s >> 8)),
// its edge in the row below.
TEXTURE2D_ARRAY(_FulumaPointColoredTable);
SAMPLER(sampler_FulumaPointColoredTable);
Texture2D<float4> _FulumaPointProfileColors;

// A light's core and edge colors by profile slot (a slot past the remap reads 0's).
void FulumaPointProfileColors(uint profile, out float3 core, out float3 edge)
{
    profile = profile < (uint)_FulumaPointProfileCount ? profile : 0u;
    int3 texel = int3(profile & (FULUMA_PROFILE_REMAP_WIDTH - 1u), 2u * (profile >> FULUMA_PROFILE_REMAP_SHIFT), 0);
    core = _FulumaPointProfileColors.Load(texel).rgb;
    edge = _FulumaPointProfileColors.Load(texel + int3(0, 1, 0)).rgb;
}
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
    light.profile = data.packedHalves >> 16;
    return light;
}

#endif // FULUMA_POINT_LIGHT_INPUT_INCLUDED

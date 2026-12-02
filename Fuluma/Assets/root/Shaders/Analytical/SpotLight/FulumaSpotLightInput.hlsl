#ifndef FULUMA_SPOT_LIGHT_INPUT_INCLUDED
#define FULUMA_SPOT_LIGHT_INPUT_INCLUDED

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
// SRGBToLinear: the light color is converted in linear-space projects.
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"

// Largest MSAA sample count the nearest-sample depth loop handles.
#define FULUMA_MAX_MSAA_SAMPLES 8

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

// Clip box variants, one per clip class (FulumaSpotLightRenderPass draws each class with its own): _FULUMA_CLIP_BOX_SINGLE
// for lights with one box, _FULUMA_CLIP_BOX_PAIR for one keep and one subtract box, _FULUMA_CLIP_BOX_UNION for two keep
// boxes, _FULUMA_CLIP_BOX_EXCLUDE for two subtract boxes, _FULUMA_CLIP_BOXES for the rest (three or four boxes; or any
// lights, when culling didn't sort them).
#if defined(_FULUMA_CLIP_BOX_SINGLE) || defined(_FULUMA_CLIP_BOX_PAIR) || defined(_FULUMA_CLIP_BOX_UNION) \
    || defined(_FULUMA_CLIP_BOX_EXCLUDE) || defined(_FULUMA_CLIP_BOXES)
#define FULUMA_CLIPPING
#endif

// Every clip variant transforms its boxes in the vertex stage (FulumaSpotLightForwardPass.hlsl): the pixel gets each
// box's ray in box space through varyings and does no buffer loads or matrix math. The general variant (up to four
// boxes) packs its four boxes' terms into float4s (FULUMA_CLIP_BOX_PACKED_VARYINGS) to stay well inside the 15 fragment
// input rows GLES 3.0 guarantees.
#if defined(_FULUMA_CLIP_BOX_SINGLE) || defined(_FULUMA_CLIP_BOX_PAIR) || defined(_FULUMA_CLIP_BOX_UNION) \
    || defined(_FULUMA_CLIP_BOX_EXCLUDE)
#define FULUMA_CLIP_BOX_VARYINGS
#endif
#if defined(_FULUMA_CLIP_BOX_PAIR) || defined(_FULUMA_CLIP_BOX_UNION) || defined(_FULUMA_CLIP_BOX_EXCLUDE)
#define FULUMA_CLIP_BOX_PAIR_VARYINGS
#endif
#if defined(_FULUMA_CLIP_BOXES)
#define FULUMA_CLIP_BOX_PACKED_VARYINGS
#endif

#if defined(FULUMA_CLIPPING)
#include "../ShaderLibrary/ClipBoxes.hlsl"
#endif

// The light data's buffers and loaders, per GPU buffer type.
#include "FulumaSpotLightStorage.hlsl"

// MSAA sample count of the depth input attachment (only read by the _FULUMA_DEPTH_INPUT_ATTACHMENT_MSAA variant).
int _FulumaMsaaSampleCount;

// Shape of the proxy LOD this draw uses, set per draw by the pass (SpotLightProxyShape.cs). x: cos(pi / rim segments),
// y: largest cap face angle per radian of the widened half-angle.
float4 _FulumaSpotProxyShape;

CBUFFER_START(UnityPerMaterial)
    float _Intensity;
    float _FulumaNearFadeDistance;  // _FULUMA_NEAR_FADE: eye-depth distance past the near plane over which the glow fades in
    float _FulumaClipPieceLimit;    // _FULUMA_CLIP_BOXES: most pieces of a ray integrated (3 to 5), the rest merge
    float4 _FulumaPhase;            // _FULUMA_PHASE_HG: (a, b, m) of the phase function, see FulumaSpotPhase
CBUFFER_END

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
// azimuth = atan2(x, z) in [-pi, pi], elevation = asin(y) in [-pi/2, pi/2].
float3 FulumaDecodePolarDirection(uint packed)
{
    float azimuth = ((packed >> 16) / 65535.0 * 2.0 - 1.0) * PI;
    float elevation = ((packed & 0xFFFF) / 65535.0 * 2.0 - 1.0) * HALF_PI;

    float sinAzimuth, cosAzimuth, sinElevation, cosElevation;
    sincos(azimuth, sinAzimuth, cosAzimuth);
    sincos(elevation, sinElevation, cosElevation);

    return float3(cosElevation * sinAzimuth, sinElevation, cosElevation * cosAzimuth);
}

float4 FulumaDecodeRGBA8(uint packed)
{
    return float4(packed & 0xFF, (packed >> 8) & 0xFF, (packed >> 16) & 0xFF, packed >> 24) / 255.0;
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

// ---------------------------------------------------------------------------------------------------------------------
// Scene depth: input attachment when the platform supports reading depth that way, else URP's _CameraDepthTexture.
// Drawn into a downsampled light buffer: the low-resolution depth the pass made (farthest depth of each block, or
// farthest and nearest alternating for the depth-aware composite), at this low-resolution pixel, as linear eye depth
// (not raw depth).

#if defined(_DEPTH_LOW_RES)
#include "../../LightBuffer/FulumaLowResDepth.hlsl"
FULUMA_LOW_RES_DEPTH_TEXTURE(_FulumaLowResDepth);
#endif

// The depth input attachment, declared here rather than through URP's FetchSceneDepth (DeclareDepthTexture.hlsl): URP
// declares that only under its own keywords _DEPTH_AS_INPUT_ATTACHMENT(_MSAA), and URP's build stripper removes the
// variants of every shader using those keywords unless a Render Objects feature reads depth that way
// (ShaderScriptableStripper.StripUnusedFeatures_RenderObjectDepthInputAttachment, URP 17.7). Players then drew with the
// depth-texture variant, without that texture: the glow ignored the scene. Same declaration and load as URP's (Core's
// framebuffer-input macros). Index 0 matches the pass's SetInputAttachment. Before Unity 6000.6 (UNITY_VERSION
// 60060000) nothing binds it: those versions compile these variants as the depth-texture path.
#if defined(_FULUMA_DEPTH_INPUT_ATTACHMENT) && UNITY_VERSION >= 60060000
#define FULUMA_READS_DEPTH_INPUT_ATTACHMENT
FRAMEBUFFER_INPUT_X_FLOAT(0);
#elif defined(_FULUMA_DEPTH_INPUT_ATTACHMENT_MSAA) && UNITY_VERSION >= 60060000
#define FULUMA_READS_DEPTH_INPUT_ATTACHMENT_MSAA
FRAMEBUFFER_INPUT_X_FLOAT_MS(0);
#endif

float LoadFulumaSceneDepth(float2 fragCoord)
{
#if defined(_DEPTH_LOW_RES)
    return FULUMA_LOAD_LOW_RES_DEPTH(_FulumaLowResDepth, uint2(fragCoord));
#elif defined(FULUMA_READS_DEPTH_INPUT_ATTACHMENT)
    return LOAD_FRAMEBUFFER_INPUT_X(0, fragCoord).r;
#elif defined(FULUMA_READS_DEPTH_INPUT_ATTACHMENT_MSAA)
    // Nearest of all samples: the glow never reaches past geometry covering any part of the pixel.
    float nearest = LOAD_FRAMEBUFFER_INPUT_X_MS(0, 0, fragCoord).r;

    UNITY_UNROLL
    for (int i = 1; i < FULUMA_MAX_MSAA_SAMPLES; i++)
    {
        if (i >= _FulumaMsaaSampleCount)
            break;

        float sampleDepth = LOAD_FRAMEBUFFER_INPUT_X_MS(0, i, fragCoord).r;
    #if UNITY_REVERSED_Z
        nearest = max(nearest, sampleDepth);
    #else
        nearest = min(nearest, sampleDepth);
    #endif
    }

    return nearest;
#else
    return LoadSceneDepth(uint2(fragCoord));
#endif
}

#endif // FULUMA_SPOT_LIGHT_INPUT_INCLUDED

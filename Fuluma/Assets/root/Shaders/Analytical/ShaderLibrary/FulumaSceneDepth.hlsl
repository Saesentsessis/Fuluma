#ifndef FULUMA_SCENE_DEPTH_INCLUDED
#define FULUMA_SCENE_DEPTH_INCLUDED

// Scene depth for every analytical light (spot and point), and the distance along a view ray to the first opaque surface.
// Needs URP's Core.hlsl before the include.

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"

// Largest MSAA sample count the nearest-sample depth loop handles.
#define FULUMA_MAX_MSAA_SAMPLES 8

// MSAA sample count of the depth input attachment (only read by the _FULUMA_DEPTH_INPUT_ATTACHMENT_MSAA variant).
int _FulumaMsaaSampleCount;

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
// framebuffer-input macros). Index 0 matches the passes' SetInputAttachment. Before Unity 6000.6 (UNITY_VERSION
// 60060000) nothing binds it: those versions compile these variants as the depth-texture path. So does OpenGL Core: no
// device there reads depth as an input attachment (SystemInfo.supportsDepthAttachmentAsInputAttachment, which the
// passes check), and Core's fallback declaration for it, an unsized multisampled texture, doesn't compile on it (a Linux
// player build failed on the MSAA variant).
#if UNITY_VERSION >= 60060000 && !defined(SHADER_API_GLCORE)
#define FULUMA_DEPTH_INPUT_ATTACHMENT_API
#endif

#if defined(_FULUMA_DEPTH_INPUT_ATTACHMENT) && defined(FULUMA_DEPTH_INPUT_ATTACHMENT_API)
#define FULUMA_READS_DEPTH_INPUT_ATTACHMENT
FRAMEBUFFER_INPUT_X_FLOAT(0);
#elif defined(_FULUMA_DEPTH_INPUT_ATTACHMENT_MSAA) && defined(FULUMA_DEPTH_INPUT_ATTACHMENT_API)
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

// Distance along the ray to the first opaque surface.
float FulumaSceneDistance(float2 positionCS, float3 rayDirection)
{
#if defined(_DEPTH_NONE)
    // The feature's "Use Scene Depth" is off: nothing occludes the lights.
    return FLT_MAX;
#elif defined(_DEPTH_LOW_RES)
    // The downsampled buffer's depth is already linear eye depth (FulumaLightBuffer.shader's downsample): along the
    // camera's forward axis for perspective, and the distance from the camera plane for orthographic.
    float eyeDepth = LoadFulumaSceneDepth(positionCS);
    return IsPerspectiveProjection() ? eyeDepth / dot(rayDirection, GetViewForwardDir()) : eyeDepth;
#else
    float rawDepth = LoadFulumaSceneDepth(positionCS);
    float tScene;

    UNITY_BRANCH
    if (IsPerspectiveProjection())
    {
        // Eye depth is measured along the camera's forward axis; the ray reaches it after depth / cos(angle).
        // Much cheaper than reconstructing the world position (4x4 matrix multiply and divide).
        tScene = LinearEyeDepth(rawDepth, _ZBufferParams) / dot(rayDirection, GetViewForwardDir());
    }
    else
    {
        // Orthographic depth is linear between the clip planes, and the ray starts on the camera plane, so the
        // distance along it is the eye depth. No screen position needed (the target may be a downsampled buffer).
        float depth01 = rawDepth;
#if UNITY_REVERSED_Z
        depth01 = 1.0 - depth01;
#endif
        tScene = lerp(_ProjectionParams.y, _ProjectionParams.z, depth01);
    }

    return tScene;
#endif
}

#endif // FULUMA_SCENE_DEPTH_INCLUDED

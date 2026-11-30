// Prototype of a cheap spot light variant (docs/dev/CheapSpotLight.md): the package's shader with its fragment program
// replaced by FulumaSpotLightCheapForwardPass.hlsl. Dev project only, not part of the package. A global keyword picks the
// prototype (none: the package's fragment program). Clip boxes, wide cones and the light model keywords are
// shader_feature here (the package: multi_compile), so a player that includes this shader (Resources material, for the
// profiling build) only gets their "off" variants.
Shader "Hidden/Fuluma/Dev/SpotLightCheap"
{
    Properties
    {
        _Intensity("Intensity", Float) = 1.0
        _FulumaNearFadeDistance("Near Fade Distance", Float) = 0.5
        // Depth test of the outside pass: LessEqual, or Always when the feature doesn't use scene depth (RenderGraph can
        // merge the pass into URP's opaque render pass, whose depth then stays bound).
        [Enum(UnityEngine.Rendering.CompareFunction)] _FulumaOutsideZTest("Outside Pass Depth Test", Float) = 4
        _FulumaClipPieceLimit("Clip Box Piece Limit", Float) = 3
        _FulumaPhase("Phase Constants", Vector) = (1, 1, 0, 0)
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Transparent"
            "Queue" = "Transparent"
            "IgnoreProjector" = "True"
        }

        // Every light is drawn by one of two passes. CPU culling (SpotLightCullingJob) picks it per light and camera, and
        // the render pass draws each pass over its own list of visible lights.

        // Pass 0: the camera may be inside or touching the light's proxy. Back faces only, no depth test: exactly one
        // fragment per covered pixel even with the camera inside the volume. Occlusion comes from the scene depth in
        // the fragment program.
        Pass
        {
            Name "FulumaSpotLightInside"
            Tags { "LightMode" = "FulumaSpotLight" }

            Blend One One
            ZWrite Off
            ZTest Always
            Cull Front

            HLSLPROGRAM
            // GPU buffer type, set per pass by FulumaSpotLightRenderPass (FulumaRenderFeature.GpuBufferType): structured
            // buffers in the vertex stage (shader model 4.5), or constant buffers in 16 or 64 KB windows (OpenGL ES 3.0).
            #pragma multi_compile_local _FULUMA_STRUCTURED_BUFFERS _FULUMA_CONSTANT_BUFFERS _FULUMA_CONSTANT_BUFFERS_LARGE
            #pragma target 3.5
            #pragma target 4.5 _FULUMA_STRUCTURED_BUFFERS

            #pragma vertex FulumaSpotLightCheapVertex
            #pragma fragment FulumaSpotLightCheapFragment
            #pragma multi_compile _ FULUMA_CHEAP_ONE_SAMPLE FULUMA_CHEAP_ONE_SAMPLE_ENDS FULUMA_CHEAP_PROXY_ENDS FULUMA_CHEAP_ONE_SEGMENT FULUMA_CHEAP_LEAN FULUMA_CHEAP_MIXED FULUMA_CHEAP_FLOOR

            // Scene depth source, set per camera by the pass: depth input attachment (single- or multisampled),
            // _CameraDepthTexture where depth can't be read as an input attachment, or the pass's low-resolution depth
            // when the lights draw into a downsampled buffer, or none (_DEPTH_NONE: the feature's "Use Scene Depth" off).
            // Local on purpose: URP's global keywords of the same name don't leak in.
            #pragma multi_compile_local _ _DEPTH_AS_INPUT_ATTACHMENT _DEPTH_AS_INPUT_ATTACHMENT_MSAA _DEPTH_LOW_RES _DEPTH_NONE

            // Fades the glow where this pass's proxy fragments approach the near plane, which cuts them off with a hard
            // edge when the camera is near the light (feature toggle; only this pass, since only its lights can be
            // clipped by the near plane).
            #pragma multi_compile_local _ _FULUMA_NEAR_FADE

            // Lights limited by clip boxes (feature setting; only while the store uses boxes). Local, like the others.
            #pragma shader_feature_local _ _FULUMA_CLIP_BOX_SINGLE _FULUMA_CLIP_BOX_PAIR _FULUMA_CLIP_BOX_UNION _FULUMA_CLIP_BOX_EXCLUDE _FULUMA_CLIP_BOXES

            // Cancellation-free cone intersections for wide lights (feature toggle "Wide Cone Precision"): a few more
            // instructions per pixel, exact near the axis of cones wider than ~160 degrees.
            #pragma shader_feature_local _ _FULUMA_WIDE_CONES

            // Light model (feature settings "Scattering"): phase function, distance falloff, lamp glare.
            #pragma shader_feature_local _ _FULUMA_PHASE_HG
            #pragma shader_feature_local _ _FULUMA_FALLOFF_UNITY
            #pragma shader_feature_local _ _FULUMA_POINT_LAMP

            #define FULUMA_CHEAP_INSIDE_PASS
            #include "Assets/root/Shaders/Analytical/SpotLight/FulumaSpotLightInput.hlsl"
            #include "FulumaSpotLightCheapForwardPass.hlsl"
            ENDHLSL
        }

        // Pass 1: the camera is clearly outside the proxy. Front faces with a depth test against the scene: still one
        // fragment per covered pixel, and pixels whose proxy surface is behind geometry are rejected before the
        // fragment program runs (the volume lies behind its front faces, so nothing visible is lost).
        Pass
        {
            Name "FulumaSpotLightOutside"
            Tags { "LightMode" = "FulumaSpotLight" }

            Blend One One
            ZWrite Off
            ZTest [_FulumaOutsideZTest]
            Cull Back

            HLSLPROGRAM
            // GPU buffer type, set per pass by FulumaSpotLightRenderPass (FulumaRenderFeature.GpuBufferType): structured
            // buffers in the vertex stage (shader model 4.5), or constant buffers in 16 or 64 KB windows (OpenGL ES 3.0).
            #pragma multi_compile_local _FULUMA_STRUCTURED_BUFFERS _FULUMA_CONSTANT_BUFFERS _FULUMA_CONSTANT_BUFFERS_LARGE
            #pragma target 3.5
            #pragma target 4.5 _FULUMA_STRUCTURED_BUFFERS

            #pragma vertex FulumaSpotLightCheapVertex
            #pragma fragment FulumaSpotLightCheapFragment
            #pragma multi_compile _ FULUMA_CHEAP_ONE_SAMPLE FULUMA_CHEAP_ONE_SAMPLE_ENDS FULUMA_CHEAP_PROXY_ENDS FULUMA_CHEAP_ONE_SEGMENT FULUMA_CHEAP_LEAN FULUMA_CHEAP_MIXED FULUMA_CHEAP_FLOOR

            // Scene depth source, set per camera by the pass: depth input attachment (single- or multisampled),
            // _CameraDepthTexture where depth can't be read as an input attachment, or the pass's low-resolution depth
            // when the lights draw into a downsampled buffer, or none (_DEPTH_NONE: the feature's "Use Scene Depth" off).
            // Local on purpose: URP's global keywords of the same name don't leak in.
            #pragma multi_compile_local _ _DEPTH_AS_INPUT_ATTACHMENT _DEPTH_AS_INPUT_ATTACHMENT_MSAA _DEPTH_LOW_RES _DEPTH_NONE

            // Lights limited by clip boxes (feature setting; only while the store uses boxes). Local, like the others.
            #pragma shader_feature_local _ _FULUMA_CLIP_BOX_SINGLE _FULUMA_CLIP_BOX_PAIR _FULUMA_CLIP_BOX_UNION _FULUMA_CLIP_BOX_EXCLUDE _FULUMA_CLIP_BOXES

            // Cancellation-free cone intersections for wide lights (feature toggle "Wide Cone Precision"): a few more
            // instructions per pixel, exact near the axis of cones wider than ~160 degrees.
            #pragma shader_feature_local _ _FULUMA_WIDE_CONES

            // Light model (feature settings "Scattering"): phase function, distance falloff, lamp glare.
            #pragma shader_feature_local _ _FULUMA_PHASE_HG
            #pragma shader_feature_local _ _FULUMA_FALLOFF_UNITY
            #pragma shader_feature_local _ _FULUMA_POINT_LAMP

            #include "Assets/root/Shaders/Analytical/SpotLight/FulumaSpotLightInput.hlsl"
            #include "FulumaSpotLightCheapForwardPass.hlsl"
            ENDHLSL
        }
    }

    Fallback Off
}

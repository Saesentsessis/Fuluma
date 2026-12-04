// Analytical (fake) volumetric spot light, drawn by FulumaSpotLightRenderPass: per light pool, one instanced draw per
// pass (inside / outside, see below) and proxy LOD, one instance per light, over the proxy mesh from
// SpotLightProxyMeshBuilder.cs (one submesh per LOD; inside-pass lights always use LOD0).
//
// Layout follows URP's Lit shader:
//   FulumaSpotLightInput.hlsl        GPU data layouts, material constants, scene depth access
//   FulumaSpotLightStorage.hlsl      where a drawn light's data and clip boxes come from, per GPU buffer type
//   FulumaSpotLightScattering.hlsl   in-scattering: inverse-square falloff, Gauss-Legendre quadrature per segment, or
//                                    one sample per ray (_FULUMA_ONE_SAMPLE, LightQuality.Fast)
//   FulumaSpotLightForwardPass.hlsl  vertex/fragment programs
//   ../ShaderLibrary/Intersections.hlsl  ray vs. sphere-capped cone (shared by analytical lights)
//   ../ShaderLibrary/ClipBoxes.hlsl      clip box intervals along the ray (clip box variants only)
//
// A keyword only one stage reads is declared for that stage (multi_compile_local_vertex / _fragment), so the other stage
// compiles fewer programs; found by comparing each stage's bytecode with and without the keyword. The GPU buffer type
// keywords stay on both stages: they pick the shader target.
Shader "Hidden/Fuluma/Analytical/SpotLight"
{
    Properties
    {
        _Intensity("Intensity", Float) = 1.0
        // 1 / the near-plane fade distance, or 1e30 with the fade off (FulumaNearFade).
        _FulumaNearFadeScale("Near Fade Scale", Float) = 2.0
        // Depth test of the outside pass: LessEqual, or Always when the feature doesn't use scene depth (RenderGraph can
        // merge the pass into URP's opaque render pass, whose depth then stays bound).
        [Enum(UnityEngine.Rendering.CompareFunction)] _FulumaOutsideZTest("Outside Pass Depth Test", Float) = 4
        _FulumaClipPieceLimit("Clip Box Piece Limit", Float) = 3
        _FulumaPhase("Phase Constants", Vector) = (1, 1, 0, 0)
        // _FULUMA_SPOT_INNER_TABLE: the chord table (PointLightChordTable.cs, one slice: the scattering settings) and its
        // addressing; declared so material copies carry them.
        [NoScaleOffset] _FulumaSpotChordTable("Chord Table", 2DArray) = "" {}
        _FulumaSpotChordScale("Chord Table Addressing", Vector) = (1, 0, 1, 0)
        _FulumaSpotChordSlice("Chord Table Slice", Float) = 0
        // _FULUMA_SPOT_PROFILE: the profile-to-slice remap and its length (FulumaSpotLightInput.hlsl).
        [NoScaleOffset] _FulumaSpotProfileSlices("Profile Slices", 2D) = "black" {}
        [NoScaleOffset] _FulumaSpotAngularTable("Angular Profiles", 2D) = "white" {}
        [NoScaleOffset] _FulumaSpotProfileData("Profile Data", 2D) = "black" {}
        [NoScaleOffset] _FulumaSpotGradientTable("Gradient Table", 2DArray) = "" {}
        _FulumaSpotProfileParams("Profile Addressing", Vector) = (0, 1, 0, 0)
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

            #pragma vertex FulumaSpotLightVertex
            #pragma fragment FulumaSpotLightFragment

            // Scene depth source, set per camera by the pass: depth input attachment (single- or multisampled),
            // _CameraDepthTexture where depth can't be read as an input attachment, or the pass's low-resolution depth
            // when the lights draw into a downsampled buffer, or none (_DEPTH_NONE: the feature's "Use Scene Depth" off).
            // Local on purpose: URP's global keywords of the same name don't leak in.
            #pragma multi_compile_local_fragment _ _FULUMA_DEPTH_INPUT_ATTACHMENT _FULUMA_DEPTH_INPUT_ATTACHMENT_MSAA _DEPTH_LOW_RES _DEPTH_NONE

            // Lights limited by clip boxes (feature setting; only while the store uses boxes). Local, like the others.
            #pragma multi_compile_local _ _FULUMA_CLIP_BOX_SINGLE _FULUMA_CLIP_BOX_PAIR _FULUMA_CLIP_BOX_UNION _FULUMA_CLIP_BOX_EXCLUDE _FULUMA_CLIP_BOXES

            // Cancellation-free cone intersections for wide lights (feature toggle "Wide Cone Precision"): a few more
            // instructions per pixel, exact near the axis of cones wider than ~160 degrees.
            #pragma multi_compile_local_fragment _ _FULUMA_WIDE_CONES

            // Light model (feature settings "Scattering"): phase function, distance falloff, lamp glare.
            #pragma multi_compile_local_fragment _ _FULUMA_PHASE_HG
            #pragma multi_compile_local_fragment _ _FULUMA_FALLOFF_UNITY
            #pragma multi_compile_local_fragment _ _FULUMA_POINT_LAMP

            // Shading quality of the drawn LOD (SpotLightProxyDescriptor.Quality): Fast = one sample per ray.
            #pragma multi_compile_local _ _FULUMA_ONE_SAMPLE

            // Feature setting Spot Light Lookup Table: Accurate integrates the inner cone's segment from the shared chord
            // lookup table (two fetches) instead of its quadrature.
            #pragma multi_compile_local_fragment _ _FULUMA_SPOT_INNER_TABLE

            // Profiled lights (SpotLightData.Profile naming one of the feature's Spot Light Profiles): the whole ray from the
            // chord table slice of the profile, the penumbra shaped by its angular profile; 2COLOR: a profile with a two-color
            // gradient (a second table, paired integrals). The vertex stage reads the slice (and the colors).
            #pragma multi_compile_local _ _FULUMA_SPOT_PROFILE _FULUMA_SPOT_PROFILE_2COLOR

            // The one-sample variant's ray ends and the near-plane fade (FulumaNearFade) differ per pass (back faces here).
            #define FULUMA_INSIDE_PASS

            #include "FulumaSpotLightInput.hlsl"
            #include "FulumaSpotLightForwardPass.hlsl"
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

            #pragma vertex FulumaSpotLightVertex
            #pragma fragment FulumaSpotLightFragment

            // Scene depth source, set per camera by the pass: depth input attachment (single- or multisampled),
            // _CameraDepthTexture where depth can't be read as an input attachment, or the pass's low-resolution depth
            // when the lights draw into a downsampled buffer, or none (_DEPTH_NONE: the feature's "Use Scene Depth" off).
            // Local on purpose: URP's global keywords of the same name don't leak in.
            #pragma multi_compile_local_fragment _ _FULUMA_DEPTH_INPUT_ATTACHMENT _FULUMA_DEPTH_INPUT_ATTACHMENT_MSAA _DEPTH_LOW_RES _DEPTH_NONE

            // Lights limited by clip boxes (feature setting; only while the store uses boxes). Local, like the others.
            #pragma multi_compile_local _ _FULUMA_CLIP_BOX_SINGLE _FULUMA_CLIP_BOX_PAIR _FULUMA_CLIP_BOX_UNION _FULUMA_CLIP_BOX_EXCLUDE _FULUMA_CLIP_BOXES

            // Cancellation-free cone intersections for wide lights (feature toggle "Wide Cone Precision"): a few more
            // instructions per pixel, exact near the axis of cones wider than ~160 degrees.
            #pragma multi_compile_local_fragment _ _FULUMA_WIDE_CONES

            // Light model (feature settings "Scattering"): phase function, distance falloff, lamp glare.
            #pragma multi_compile_local_fragment _ _FULUMA_PHASE_HG
            #pragma multi_compile_local_fragment _ _FULUMA_FALLOFF_UNITY
            #pragma multi_compile_local_fragment _ _FULUMA_POINT_LAMP

            // Shading quality of the drawn LOD (SpotLightProxyDescriptor.Quality): Fast = one sample per ray.
            #pragma multi_compile_local _ _FULUMA_ONE_SAMPLE

            // Feature setting Spot Light Lookup Table: Accurate integrates the inner cone's segment from the shared chord
            // lookup table (two fetches) instead of its quadrature.
            #pragma multi_compile_local_fragment _ _FULUMA_SPOT_INNER_TABLE

            // Profiled lights (SpotLightData.Profile naming one of the feature's Spot Light Profiles): the whole ray from the
            // chord table slice of the profile, the penumbra shaped by its angular profile; 2COLOR: a profile with a two-color
            // gradient (a second table, paired integrals). The vertex stage reads the slice (and the colors).
            #pragma multi_compile_local _ _FULUMA_SPOT_PROFILE _FULUMA_SPOT_PROFILE_2COLOR

            #include "FulumaSpotLightInput.hlsl"
            #include "FulumaSpotLightForwardPass.hlsl"
            ENDHLSL
        }
    }

    Fallback Off
}

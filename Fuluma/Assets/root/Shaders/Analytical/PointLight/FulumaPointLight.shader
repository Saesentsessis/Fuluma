// Analytical (fake) volumetric point light: per light pool, one instanced draw per pass (inside / outside, see below) and
// proxy LOD, one instance per light, over the proxy mesh from PointLightProxyMeshBuilder.cs (one submesh per LOD, each a
// sphere already inflated to enclose the unit sphere; inside-pass lights always use LOD0).
//
// Layout follows the spot light shader:
//   FulumaPointLightInput.hlsl        GPU data layouts, material constants, decoding
//   FulumaPointLightStorage.hlsl      where a drawn light's data comes from, per GPU buffer type
//   FulumaPointLightScattering.hlsl   in-scattering: closed form for isotropic scattering, plus a Gauss-Legendre estimate
//                                     of Henyey-Greenstein's deviation from it; or a pre-integrated chord table (_FULUMA_LUT)
//   FulumaPointLightForwardPass.hlsl  vertex/fragment programs
//   ../ShaderLibrary/FulumaLightCommon.hlsl  light model constants, color decoding, phase function (shared)
//   ../ShaderLibrary/FulumaSceneDepth.hlsl   scene depth and the distance to it along a ray (shared)
//   ../ShaderLibrary/ClipBoxVariants.hlsl    clip box variants, one per clip class (shared)
//   ../ShaderLibrary/ClipBoxes.hlsl          clip box intervals along the ray (shared, clip box variants only)
//   ../ShaderLibrary/ClipBoxVaryings.hlsl    vertex-side clip boxes and the region they give a ray (shared)
Shader "Hidden/Fuluma/Analytical/PointLight"
{
    Properties
    {
        _Intensity("Intensity", Float) = 1.0
        _FulumaNearFadeDistance("Near Fade Distance", Float) = 0.5
        // Depth test of the outside pass: LessEqual, or Always when the feature doesn't use scene depth.
        [Enum(UnityEngine.Rendering.CompareFunction)] _FulumaOutsideZTest("Outside Pass Depth Test", Float) = 4
        _FulumaClipPieceLimit("Clip Box Piece Limit", Float) = 3
        _FulumaPhase("Phase Constants", Vector) = (1, 1, 0, 0)
        // The chord table array of _FULUMA_LUT and its slice count (PointLightChordTableHolder.cs); declared so material
        // copies carry them.
        [NoScaleOffset] _FulumaPointChordTable("Chord Table", 2DArray) = "" {}
        _FulumaPointChordSlices("Chord Table Slices", Float) = 1
        _FulumaPointChordScale("Chord Table Addressing", Vector) = (1, 0, 1, 0)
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

        // Every light is drawn by one of two passes. CPU culling (PointLightCullingJob) picks it per light and camera.

        // Pass 0: the camera may be inside or touching the light's proxy. Back faces only, no depth test: exactly one
        // fragment per covered pixel even with the camera inside the sphere. Occlusion comes from the scene depth in the
        // fragment program.
        Pass
        {
            Name "FulumaPointLightInside"
            Tags { "LightMode" = "FulumaPointLight" }

            Blend One One
            ZWrite Off
            ZTest Always
            Cull Front

            HLSLPROGRAM
            // GPU buffer type, set by FulumaPointLightRenderPass (FulumaRenderFeature.GpuBufferType): structured buffers in
            // the vertex stage (shader model 4.5), or constant buffers in 16 or 64 KB windows (OpenGL ES 3.0).
            #pragma multi_compile_local _FULUMA_STRUCTURED_BUFFERS _FULUMA_CONSTANT_BUFFERS _FULUMA_CONSTANT_BUFFERS_LARGE
            #pragma target 3.5
            #pragma target 4.5 _FULUMA_STRUCTURED_BUFFERS

            #pragma vertex FulumaPointLightVertex
            #pragma fragment FulumaPointLightFragment

            // Scene depth source, set per camera by the pass (see FulumaSpotLight.shader).
            #pragma multi_compile_local _ _FULUMA_DEPTH_INPUT_ATTACHMENT _FULUMA_DEPTH_INPUT_ATTACHMENT_MSAA _DEPTH_LOW_RES _DEPTH_NONE

            // Fades the glow where the near plane cuts the proxy (only this pass's lights can be cut).
            #pragma multi_compile_local _ _FULUMA_NEAR_FADE

            // Light model (feature settings "Scattering", shared with spot lights): phase function, distance falloff, lamp glare.
            #pragma multi_compile_local _ _FULUMA_PHASE_HG
            #pragma multi_compile_local _ _FULUMA_FALLOFF_UNITY
            #pragma multi_compile_local _ _FULUMA_POINT_LAMP

            // Shading quality of the drawn LOD (PointLightProxyDescriptor.Quality): Fast = 3 instead of 5 phase samples.
            // Only Henyey-Greenstein uses samples; isotropic scattering is exact either way, so the pass sets it only
            // with Henyey-Greenstein (isotropic Fast LODs draw with the Accurate variant).
            #pragma multi_compile_local _ _FULUMA_ONE_SAMPLE

            // Chord lookup table array (one slice per light profile, isotropic too) instead of the closed form and quadrature;
            // the pass turns _FULUMA_PHASE_HG off with it (feature setting).
            #pragma multi_compile_local _ _FULUMA_LUT

            // Lights limited by clip boxes, one variant per clip class (feature setting; only while the store uses boxes).
            #pragma multi_compile_local _ _FULUMA_CLIP_BOX_SINGLE _FULUMA_CLIP_BOX_PAIR _FULUMA_CLIP_BOX_UNION _FULUMA_CLIP_BOX_EXCLUDE _FULUMA_CLIP_BOXES

            #include "FulumaPointLightInput.hlsl"
            #include "FulumaPointLightForwardPass.hlsl"
            ENDHLSL
        }

        // Pass 1: the camera is clearly outside the proxy. Front faces with a depth test against the scene: pixels whose
        // proxy surface is behind geometry are rejected before the fragment program runs.
        Pass
        {
            Name "FulumaPointLightOutside"
            Tags { "LightMode" = "FulumaPointLight" }

            Blend One One
            ZWrite Off
            ZTest [_FulumaOutsideZTest]
            Cull Back

            HLSLPROGRAM
            // GPU buffer type, set by FulumaPointLightRenderPass (FulumaRenderFeature.GpuBufferType): structured buffers in
            // the vertex stage (shader model 4.5), or constant buffers in 16 or 64 KB windows (OpenGL ES 3.0).
            #pragma multi_compile_local _FULUMA_STRUCTURED_BUFFERS _FULUMA_CONSTANT_BUFFERS _FULUMA_CONSTANT_BUFFERS_LARGE
            #pragma target 3.5
            #pragma target 4.5 _FULUMA_STRUCTURED_BUFFERS

            #pragma vertex FulumaPointLightVertex
            #pragma fragment FulumaPointLightFragment

            #pragma multi_compile_local _ _FULUMA_DEPTH_INPUT_ATTACHMENT _FULUMA_DEPTH_INPUT_ATTACHMENT_MSAA _DEPTH_LOW_RES _DEPTH_NONE

            #pragma multi_compile_local _ _FULUMA_PHASE_HG
            #pragma multi_compile_local _ _FULUMA_FALLOFF_UNITY
            #pragma multi_compile_local _ _FULUMA_POINT_LAMP

            #pragma multi_compile_local _ _FULUMA_ONE_SAMPLE

            // Chord lookup table array (one slice per light profile, isotropic too) instead of the closed form and quadrature;
            // the pass turns _FULUMA_PHASE_HG off with it (feature setting).
            #pragma multi_compile_local _ _FULUMA_LUT

            // Lights limited by clip boxes, one variant per clip class (feature setting; only while the store uses boxes).
            #pragma multi_compile_local _ _FULUMA_CLIP_BOX_SINGLE _FULUMA_CLIP_BOX_PAIR _FULUMA_CLIP_BOX_UNION _FULUMA_CLIP_BOX_EXCLUDE _FULUMA_CLIP_BOXES

            #include "FulumaPointLightInput.hlsl"
            #include "FulumaPointLightForwardPass.hlsl"
            ENDHLSL
        }
    }

    Fallback Off
}

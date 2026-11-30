// Analytical (fake) volumetric point light: per light pool, one instanced draw per pass (inside / outside, see below) and
// proxy LOD, one instance per light, over the proxy mesh from PointLightProxyMeshBuilder.cs (one submesh per LOD, each a
// sphere already inflated to enclose the unit sphere; inside-pass lights always use LOD0).
//
// Layout follows the spot light shader:
//   FulumaPointLightInput.hlsl        GPU data layouts and buffers, material constants, decoding
//   FulumaPointLightScattering.hlsl   in-scattering: closed form for isotropic scattering, plus a Gauss-Legendre estimate
//                                     of Henyey-Greenstein's deviation from it
//   FulumaPointLightForwardPass.hlsl  vertex/fragment programs
//   ../ShaderLibrary/FulumaLightCommon.hlsl  light model constants, color decoding, phase function (shared)
//   ../ShaderLibrary/FulumaSceneDepth.hlsl   scene depth and the distance to it along a ray (shared)
//
// Not yet for point lights: clip boxes and the constant-buffer path (OpenGL ES).
Shader "Hidden/Fuluma/Analytical/PointLight"
{
    Properties
    {
        _Intensity("Intensity", Float) = 1.0
        _FulumaNearFadeDistance("Near Fade Distance", Float) = 0.5
        // Depth test of the outside pass: LessEqual, or Always when the feature doesn't use scene depth.
        [Enum(UnityEngine.Rendering.CompareFunction)] _FulumaOutsideZTest("Outside Pass Depth Test", Float) = 4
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
            #pragma target 4.5

            #pragma vertex FulumaPointLightVertex
            #pragma fragment FulumaPointLightFragment

            // Scene depth source, set per camera by the pass (see FulumaSpotLight.shader).
            #pragma multi_compile_local _ _DEPTH_AS_INPUT_ATTACHMENT _DEPTH_AS_INPUT_ATTACHMENT_MSAA _DEPTH_LOW_RES _DEPTH_NONE

            // Fades the glow where the near plane cuts the proxy (only this pass's lights can be cut).
            #pragma multi_compile_local _ _FULUMA_NEAR_FADE

            // Light model (feature settings "Scattering", shared with spot lights): phase function, distance falloff, lamp glare.
            #pragma multi_compile_local _ _FULUMA_PHASE_HG
            #pragma multi_compile_local _ _FULUMA_FALLOFF_UNITY
            #pragma multi_compile_local _ _FULUMA_POINT_LAMP

            // Shading quality of the drawn LOD (PointLightProxyDescriptor.Quality): Fast = 3 instead of 5 phase samples.
            // Only Henyey-Greenstein uses samples; isotropic scattering is exact either way.
            #pragma multi_compile_local _ _FULUMA_ONE_SAMPLE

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
            #pragma target 4.5

            #pragma vertex FulumaPointLightVertex
            #pragma fragment FulumaPointLightFragment

            #pragma multi_compile_local _ _DEPTH_AS_INPUT_ATTACHMENT _DEPTH_AS_INPUT_ATTACHMENT_MSAA _DEPTH_LOW_RES _DEPTH_NONE

            #pragma multi_compile_local _ _FULUMA_PHASE_HG
            #pragma multi_compile_local _ _FULUMA_FALLOFF_UNITY
            #pragma multi_compile_local _ _FULUMA_POINT_LAMP

            #pragma multi_compile_local _ _FULUMA_ONE_SAMPLE

            #include "FulumaPointLightInput.hlsl"
            #include "FulumaPointLightForwardPass.hlsl"
            ENDHLSL
        }
    }

    Fallback Off
}

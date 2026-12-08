// Analytical (fake) volumetric point light: per light pool, one instanced draw per pass (inside / outside, see below) and
// proxy LOD, one instance per light, over the proxy mesh from PointLightProxyMeshBuilder.cs (one submesh per LOD, each a
// sphere already inflated to enclose the unit sphere; inside-pass lights always use LOD0).
//
// Layout follows the spot light shader:
//   FulumaPointLightInput.hlsl        GPU data layouts, material constants, decoding
//   FulumaPointLightStorage.hlsl      where a drawn light's data comes from, per GPU buffer type
//   FulumaPointLightScattering.hlsl   in-scattering from a pre-integrated chord table (one slice per light profile) or in
//                                     closed form (unprofiled lights with the feature's Point Light Lookup Table off)
//   FulumaPointLightForwardPass.hlsl  vertex/fragment programs
//   ../ShaderLibrary/FulumaLightCommon.hlsl  light model constants, color decoding, phase function (shared)
//   ../ShaderLibrary/FulumaSceneDepth.hlsl   scene depth and the distance to it along a ray (shared)
//   ../ShaderLibrary/ClipBoxVariants.hlsl    clip box variants, one per clip class (shared)
//   ../ShaderLibrary/ClipBoxes.hlsl          clip box intervals along the ray (shared, clip box variants only)
//   ../ShaderLibrary/ClipBoxVaryings.hlsl    vertex-side clip boxes and the region they give a ray (shared)
//
// A keyword only one stage reads is declared for that stage (multi_compile_local_vertex / _fragment), so the other stage
// compiles fewer programs; found by comparing each stage's bytecode with and without the keyword. The GPU buffer type
// keywords stay on both stages: they pick the shader target.
Shader "Hidden/Fuluma/Analytical/PointLight"
{
    Properties
    {
        _Intensity("Intensity", Float) = 1.0
        // 1 / the near-plane fade distance, or 1e9 with the fade off (FulumaPointNearFade).
        _FulumaNearFadeScale("Near Fade Scale", Float) = 1000000000
        // Depth test of the outside pass: LessEqual, or Always when the feature doesn't use scene depth.
        [Enum(UnityEngine.Rendering.CompareFunction)] _FulumaOutsideZTest("Outside Pass Depth Test", Float) = 4
        _FulumaClipPieceLimit("Clip Box Piece Limit", Float) = 3
        // The chord table array (LookupTable.cs, shared through LookupTableRegistry.cs) and the profile-to-slice remap (FulumaPointLightRenderPass.UpdateRemap);
        // declared so material copies carry them.
        [NoScaleOffset] _FulumaPointChordTable("Chord Table", 2DArray) = "" {}
        [NoScaleOffset] _FulumaPointProfileSlices("Profile Slices", 2D) = "black" {}
        _FulumaPointProfileCount("Profile Count", Float) = 1
        _FulumaPointChordScale("Chord Table Addressing", Vector) = (1, 0, 1, 0)
        // The closed form's Henyey-Greenstein constants (FulumaPointLightRenderPass.ClosedFormPhase): a, b, m, kappa.
        _FulumaPhase("Phase Constants", Vector) = (1, 1, 0, 1)
        // Set once by FulumaPointLightRenderPass, not per camera, so declared: an asset import while the game runs resets
        // every undeclared value of the passes' materials (Unity 6000.3; every point light drew black until the passes were
        // rebuilt). The light model (ApplyModelKeywords), the colored table and the profiles' two colors (ApplyLookupTable).
        _FulumaPointLightModel("Light Model", Vector) = (0, 0, 0, 0)
        [NoScaleOffset] _FulumaPointColoredTable("Colored Table", 2DArray) = "" {}
        [NoScaleOffset] _FulumaPointProfileColors("Profile Colors", 2D) = "black" {}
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
            #pragma multi_compile_local_fragment _ _FULUMA_DEPTH_INPUT_ATTACHMENT _FULUMA_DEPTH_INPUT_ATTACHMENT_MSAA _DEPTH_LOW_RES _DEPTH_NONE

            // Light model (feature settings "Scattering", shared with spot lights): the phase and the falloff's window are
            // in the chord table; the light's scale (distance falloff) and the ray's padding (lamp glare), which the table's
            // rows are baked with, are material values (_FulumaPointLightModel), and so is the closed form's falloff
            // window (FulumaPointUnityFalloff).

            // Lights limited by clip boxes, one variant per clip class (feature setting; only while the store uses boxes).
            #pragma multi_compile_local _ _FULUMA_CLIP_BOX_SINGLE _FULUMA_CLIP_BOX_PAIR _FULUMA_CLIP_BOX_UNION _FULUMA_CLIP_BOX_EXCLUDE _FULUMA_CLIP_BOXES

            // Lights whose profile draws with a two-color gradient (LightProfileColorMode.TwoColorGradient): culling draws
            // them apart, so monochrome lights keep the variant without it.
            #pragma multi_compile_local _ _FULUMA_2COLOR_GRADIENT_PROFILE

            // The lookup table's column layout (feature setting Point Light Lookup Accuracy): each row along its own chord,
            // spread in sqrt (default) or asinh.
            #pragma multi_compile_local_fragment _ _FULUMA_ACCURATE_CHORD_COLUMNS

            // Unprofiled lights with the feature's Point Light Lookup Table off: the closed form instead of the table (both
            // stages: the vertex stage reads no remap), culling drawing them apart from profiled ones. Only the closed form
            // reads the phase (the table holds it): Henyey-Greenstein adds 3 samples, in a rational variable on Accurate LODs
            // and in phi of the phase's deviation on Fast ones (PointLightProxyDescriptor.Quality; isotropic Fast LODs draw
            // with the Accurate variant, the same code). The pass never combines the closed form with the gradient or
            // column keywords, nor the phase or quality ones with the table: stripping drops those variants
            // (FulumaShaderStrippingSource.PointLightPatterns).
            #pragma multi_compile_local _ _FULUMA_POINT_CLOSED_FORM
            #pragma multi_compile_local_fragment _ _FULUMA_PHASE_HG
            #pragma multi_compile_local_fragment _ _FULUMA_ONE_SAMPLE

            // The near-plane fade applies in this pass only (FulumaPointNearFade).
            #define FULUMA_INSIDE_PASS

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

            #pragma multi_compile_local_fragment _ _FULUMA_DEPTH_INPUT_ATTACHMENT _FULUMA_DEPTH_INPUT_ATTACHMENT_MSAA _DEPTH_LOW_RES _DEPTH_NONE

            // Lights limited by clip boxes, one variant per clip class (feature setting; only while the store uses boxes).
            #pragma multi_compile_local _ _FULUMA_CLIP_BOX_SINGLE _FULUMA_CLIP_BOX_PAIR _FULUMA_CLIP_BOX_UNION _FULUMA_CLIP_BOX_EXCLUDE _FULUMA_CLIP_BOXES

            // Lights whose profile draws with a two-color gradient (LightProfileColorMode.TwoColorGradient): culling draws
            // them apart, so monochrome lights keep the variant without it.
            #pragma multi_compile_local _ _FULUMA_2COLOR_GRADIENT_PROFILE

            // The lookup table's column layout (feature setting Point Light Lookup Accuracy): each row along its own chord,
            // spread in sqrt (default) or asinh.
            #pragma multi_compile_local_fragment _ _FULUMA_ACCURATE_CHORD_COLUMNS

            // The closed form, its phase and quality (see the inside pass).
            #pragma multi_compile_local _ _FULUMA_POINT_CLOSED_FORM
            #pragma multi_compile_local_fragment _ _FULUMA_PHASE_HG
            #pragma multi_compile_local_fragment _ _FULUMA_ONE_SAMPLE

            #include "FulumaPointLightInput.hlsl"
            #include "FulumaPointLightForwardPass.hlsl"
            ENDHLSL
        }
    }

    Fallback Off
}

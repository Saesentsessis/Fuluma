// Fullscreen passes around a downsampled fake light buffer, drawn by FulumaSpotLightRenderPass when its light buffer scale
// is below 1 (Blitter's fullscreen triangle; _BlitTexture is the pass's source). Any scale works: every pass maps pixels
// through the actual size ratio, which needn't be a whole number.
//   0  FulumaDownsampleDepth        camera depth -> low-resolution depth: a depth buffer (raw depth, for early-Z) and an
//                                   R32_UInt copy holding linear eye depth's bits (what the light shader and the depth-aware
//                                   composite use, so neither converts it; FulumaLowResDepth.hlsl). Farthest depth of each block, or, with
//                                   _FULUMA_CHECKERBOARD, farthest and nearest alternating like a checkerboard (for the
//                                   depth-aware composite).
//   1  FulumaComposite              low-resolution light buffer -> camera color, bilinear, additive
//   2  FulumaCompositeDepthAware    the same, weighting the 4 nearest low-resolution texels by bilinear weight x depth
//                                   similarity to the camera pixel (joint bilateral upsampling), nearest depth if none fits
// Gathers (2x2 texels per fetch) keep both depth passes cheap on mobile GPUs, where the per-texel loads dominated
// (measured on a Mali-G52, see docs/dev/PixelShaderIdeas.md); they need shader model 4.5. The second SubShader (shader
// model 3.5: OpenGL ES 3.0) reads the same texels with loads; Unity picks the first SubShader the device supports. Both
// compile FulumaLightBuffer.hlsl, and their passes have the same order and names.
// _FULUMA_CAMERA_DEPTH_TEXTURE (passes 0 and 2): the scene depth is URP's _CameraDepthTexture instead of the texture
// the pass is given. The Compatibility path uses it where the camera's depth attachment can't be sampled (MSAA, or no
// intermediate depth), since C# there can't bind URP's depth texture. Both keywords are fragment-only (the vertex stage is
// Blitter's shared triangle).
Shader "Hidden/Fuluma/LightBuffer"
{
    // Shader model 4.5: the depth passes gather 2x2 texels per fetch.
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }
        LOD 200

        Pass
        {
            Name "FulumaDownsampleDepth"

            ZTest Always
            ZWrite On
            Cull Off
            Blend Off

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment DownsampleDepthFragment
            #pragma multi_compile_local_fragment _ _FULUMA_CHECKERBOARD
            #pragma multi_compile_local_fragment _ _FULUMA_CAMERA_DEPTH_TEXTURE
            #define FULUMA_PASS_DOWNSAMPLE
            #include "FulumaLightBuffer.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "FulumaComposite"

            ZTest Always
            ZWrite Off
            Cull Off
            Blend One One

            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment CompositeFragment
            #define FULUMA_PASS_COMPOSITE
            #include "FulumaLightBuffer.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "FulumaCompositeDepthAware"

            ZTest Always
            ZWrite Off
            Cull Off
            Blend One One

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment DepthAwareCompositeFragment
            #pragma multi_compile_local_fragment _ _FULUMA_CAMERA_DEPTH_TEXTURE
            #define FULUMA_PASS_DEPTH_AWARE
            #include "FulumaLightBuffer.hlsl"
            ENDHLSL
        }
    }

    // Shader model 3.5 (OpenGL ES 3.0, no gathers): the same texels with loads. LOD 100 also lets tests pick it on any GPU
    // (Shader.maximumLOD).
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }
        LOD 100

        Pass
        {
            Name "FulumaDownsampleDepth"

            ZTest Always
            ZWrite On
            Cull Off
            Blend Off

            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment DownsampleDepthFragment
            #pragma multi_compile_local_fragment _ _FULUMA_CHECKERBOARD
            #pragma multi_compile_local_fragment _ _FULUMA_CAMERA_DEPTH_TEXTURE
            #define FULUMA_PASS_DOWNSAMPLE
            #include "FulumaLightBuffer.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "FulumaComposite"

            ZTest Always
            ZWrite Off
            Cull Off
            Blend One One

            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment CompositeFragment
            #define FULUMA_PASS_COMPOSITE
            #include "FulumaLightBuffer.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "FulumaCompositeDepthAware"

            ZTest Always
            ZWrite Off
            Cull Off
            Blend One One

            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment DepthAwareCompositeFragment
            #pragma multi_compile_local_fragment _ _FULUMA_CAMERA_DEPTH_TEXTURE
            #define FULUMA_PASS_DEPTH_AWARE
            #include "FulumaLightBuffer.hlsl"
            ENDHLSL
        }
    }

    Fallback Off
}

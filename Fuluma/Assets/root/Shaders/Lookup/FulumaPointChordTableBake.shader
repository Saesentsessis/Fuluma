// The chord table bake for devices without compute shaders: a full-screen triangle into one slice of the table array's
// render target, in two passes. Pass 0 writes every texel's column segment integral into a float target; pass 1 sums a
// row's segments up to the texel's column (R: Q from -90 degrees) and past it (G: Q from +90 degrees) into the slice, at
// most 1024 loads per texel. Pass 2 resamples a Raw Table
// profile's texture into a slice (with every baking type that renders: compute and raster). See
// FulumaPointChordTableBake.compute.
Shader "Hidden/Fuluma/PointChordTableBake"
{
    SubShader
    {
        Cull Off
        ZWrite Off
        ZTest Always
        Blend Off

        HLSLINCLUDE
        #pragma target 3.5
        #pragma vertex Vertex
        // A colored table (LookupTableKind.PointColored, RGBA16F): the chord (RG) and the Blend-weighted integrals (BA);
        // the segments target is then RG32F.
        #pragma multi_compile_local _ FULUMA_BAKE_COLORED
        #include "FulumaPointChordTableIntegrand.hlsl"

        struct Varyings
        {
            float4 positionCS : SV_POSITION;
        };

        // One triangle covering the target: (-1,-1), (-1,3), (3,-1).
        Varyings Vertex(uint vertexID : SV_VertexID)
        {
            Varyings output;
            float2 uv = float2((vertexID << 1) & 2, vertexID & 2);
            // Texels are addressed by SV_POSITION, so the target's vertical orientation doesn't matter.
            output.positionCS = float4(uv * 2.0 - 1.0, 0.0, 1.0);
            return output;
        }
        ENDHLSL

        Pass
        {
            Name "Segments"
            HLSLPROGRAM
            #pragma fragment FragmentSegments

            FULUMA_BAKE_VALUE FragmentSegments(Varyings input) : SV_Target
            {
                uint2 texel = (uint2)input.positionCS.xy;
                return texel.x == 0 ? (FULUMA_BAKE_VALUE)0.0 : FulumaBakeSegment(texel.y, texel.x);
            }
            ENDHLSL
        }

        Pass
        {
            Name "Cumulative"
            HLSLPROGRAM
            #pragma fragment FragmentCumulative

            Texture2D<FULUMA_BAKE_VALUE> _FulumaBakeSegments;

#if defined(FULUMA_BAKE_COLORED)
            float4 FragmentCumulative(Varyings input) : SV_Target
            {
                uint2 texel = (uint2)input.positionCS.xy;
                uint columns = (uint)_FulumaBakeSize.y;
                float4 sums = 0.0;
                for (uint column = 1; column < columns; column++)
                {
                    float2 segment = _FulumaBakeSegments.Load(int3(column, texel.y, 0));
                    sums += column <= texel.x ? float4(segment.x, 0.0, segment.y, 0.0) : float4(0.0, segment.x, 0.0, segment.y);
                }

                return sums;
            }
#else
            float2 FragmentCumulative(Varyings input) : SV_Target
            {
                uint2 texel = (uint2)input.positionCS.xy;
                uint columns = (uint)_FulumaBakeSize.y;
                float2 sums = 0.0;
                for (uint column = 1; column < columns; column++)
                {
                    float segment = _FulumaBakeSegments.Load(int3(column, texel.y, 0));
                    sums += column <= texel.x ? float2(segment, 0.0) : float2(0.0, segment);
                }

                return sums;
            }
#endif
            ENDHLSL
        }

        // A Raw Table profile: the user's texture resampled bilinearly into the slice (any size and format; its R channel, Q
        // from -90 degrees). G, Q from +90 degrees, is the row's last value minus R.
        Pass
        {
            Name "Resample"
            HLSLPROGRAM
            #pragma fragment FragmentResample

            Texture2D<float4> _FulumaBakeRaw;
            Texture2D<float4> _FulumaBakeRawGradient;
            SamplerState sampler_linear_clamp;

            // A raw table resampled at this texel: (Q from -90 degrees, Q from +90 degrees).
            float2 FulumaResampleRaw(Texture2D<float4> raw, float2 position)
            {
                // Texel centers to texel centers: both tables span the same axes, first texel to last (inline sampler:
                // bilinear, clamped, whatever the user's import settings).
                float2 coordinate = (position - 0.5) / max(_FulumaBakeSize.yx - 1.0, 1.0);
                float width, height;
                raw.GetDimensions(width, height);
                float2 size = float2(width, height);
                float2 uv = (coordinate * (size - 1.0) + 0.5) / size;
                float fromStart = raw.SampleLevel(sampler_linear_clamp, uv, 0).r;
                float total = raw.SampleLevel(sampler_linear_clamp, float2((size.x - 0.5) / size.x, uv.y), 0).r;
                return float2(fromStart, total - fromStart);
            }

#if defined(FULUMA_BAKE_COLORED)
            // A colored Raw Table profile: its raw table (RG) and its raw gradient table (BA).
            float4 FragmentResample(Varyings input) : SV_Target
            {
                return float4(FulumaResampleRaw(_FulumaBakeRaw, input.positionCS.xy), FulumaResampleRaw(_FulumaBakeRawGradient, input.positionCS.xy));
            }
#else
            float2 FragmentResample(Varyings input) : SV_Target
            {
                return FulumaResampleRaw(_FulumaBakeRaw, input.positionCS.xy);
            }
#endif
            ENDHLSL
        }
    }

    Fallback Off
}

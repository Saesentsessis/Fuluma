// The chord table bake for devices without compute shaders: a full-screen triangle into the table's render target, in two
// passes. Pass 0 writes every texel's column segment integral into a float target; pass 1 sums a row's segments up to the
// texel's column (at most 256 loads per texel) into the table. See FulumaPointChordTableBake.compute.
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

            float FragmentSegments(Varyings input) : SV_Target
            {
                uint2 texel = (uint2)input.positionCS.xy;
                return texel.x == 0 ? 0.0 : FulumaBakeSegment(texel.y, texel.x);
            }
            ENDHLSL
        }

        Pass
        {
            Name "Cumulative"
            HLSLPROGRAM
            #pragma fragment FragmentCumulative

            Texture2D<float> _FulumaBakeSegments;

            float FragmentCumulative(Varyings input) : SV_Target
            {
                uint2 texel = (uint2)input.positionCS.xy;
                float sum = 0.0;
                for (uint column = 1; column <= texel.x; column++)
                    sum += _FulumaBakeSegments.Load(int3(column, texel.y, 0));

                return sum;
            }
            ENDHLSL
        }
    }

    Fallback Off
}

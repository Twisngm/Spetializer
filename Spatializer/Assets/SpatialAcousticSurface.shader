Shader "Spatializer/Acoustic Surface"
{
    SubShader
    {
        Pass
        {
            Cull Off
            ZWrite Off
            ZTest Always
            Blend SrcAlpha OneMinusSrcAlpha, Zero One

            CGPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment Frag
            #include "UnityCG.cginc"

            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
            sampler3D_float _ViewPower;
            float3 _ViewGridSize;
            float4x4 _SampledViewProjection;
            float4 _SampledEyeRow;
            float3 _SampledDepths;
            float4x4 _ClipToWorld;
            float3 _LevelRange;

            struct Varyings
            {
                float4 position : SV_POSITION;
                float2 viewport : TEXCOORD0;
            };

            Varyings Vert(uint vertexID : SV_VertexID)
            {
                float2 corner = float2((vertexID << 1) & 2, vertexID & 2);
                Varyings result;
                result.position = float4(corner * 2.0 - 1.0, 0.0, 1.0);
                result.viewport = ComputeScreenPos(result.position).xy;
                return result;
            }

            float SamplePower(float4 world)
            {
                float eyeDepth = -dot(_SampledEyeRow, world);
                if (eyeDepth < _SampledDepths.x || eyeDepth > _SampledDepths.y)
                    return 0.0;

                float4 clip = mul(_SampledViewProjection, world);
                float2 viewport = clip.xy / clip.w * 0.5 + 0.5;
                if (any(viewport < 0.0) || any(viewport > 1.0))
                    return 0.0;

                float3 grid = float3(viewport, (eyeDepth - _SampledDepths.x) * _SampledDepths.z);
                float3 uv = (grid * (_ViewGridSize - 1.0) + 0.5) / _ViewGridSize;
                return tex3Dlod(_ViewPower, float4(uv, 0.0)).r;
            }

            float3 LevelColor(float level)
            {
                const float3 blue = float3(0.035, 0.19, 0.88);
                const float3 teal = float3(0.025, 0.67, 0.57);
                const float3 amber = float3(1.0, 0.34, 0.07);
                return level < 0.58
                    ? lerp(blue, teal, level / 0.58)
                    : lerp(teal, amber, (level - 0.58) / 0.42);
            }

            float4 Frag(Varyings input) : SV_Target
            {
                float depth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, input.viewport);
                #if defined(UNITY_REVERSED_Z)
                depth = 1.0 - depth;
                #endif
                if (depth >= 1.0)
                    return 0.0;

                // Camera.projectionMatrix uses the [-1, 1] clip range on every graphics API.
                float3 clip = float3(input.viewport, depth) * 2.0 - 1.0;
                float4 world = mul(_ClipToWorld, float4(clip, 1.0));
                float power = SamplePower(world / world.w);
                float db = 10.0 * log10(max(1e-12, power));
                float level = saturate((db - _LevelRange.x) * _LevelRange.y);
                return float4(LevelColor(level), smoothstep(0.0, 1.0, level) * _LevelRange.z);
            }
            ENDCG
        }
    }
    Fallback Off
}

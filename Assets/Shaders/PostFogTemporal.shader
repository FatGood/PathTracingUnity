Shader "Hidden/URPPT/PostFogTemporal"
{
    Properties { _MainTex ("Current fog", 2D) = "white" {} }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 4.5
            #include "UnityCG.cginc"

            sampler2D _MainTex, _FogHistory;
            Texture2D<float4> _FogHit;
            SamplerState sampler_linear_clamp;
            float4 _MainTex_TexelSize, _FogLimits;
            float4x4 _FogInvProjection, _FogPrevFromView;

            float4 frag(v2f_img i) : SV_Target
            {
                // Native storage already flips Y. Use the same unjittered CPU
                // projection and bilinear ray distance as fogRgen, including misses.
                float2 uv = i.uv;
                float4 fog = tex2Dlod(_MainTex, float4(uv,0,0));
                float3 ray = normalize(mul(_FogInvProjection, float4(uv*2-1,1,1)).xyz);
                float hit = _FogHit.SampleLevel(sampler_linear_clamp, uv, 0).w;
                float dist = hit > 0 ? min(hit, _FogLimits.y) : _FogLimits.y;
                float z = min(min(_FogLimits.x, 65000.0), dist * max(-ray.z, 1e-4));
                float4 current = float4(fog.rgb, z);
                if (_FogLimits.z <= 0 || fog.a >= 1.0) return current;

                float4 prev = mul(_FogPrevFromView, float4(ray * (z/max(-ray.z,1e-4)), 1));
                if (prev.w <= 0) return current;
                float2 oldUV = prev.xy / prev.w * 0.5 + 0.5;
                if (any(oldUV < 0) || any(oldUV > 1)) return current;
                float4 old = tex2Dlod(_FogHistory, float4(oldUV,0,0));
                float dz = abs(old.a - prev.w) / max(prev.w, 0.25);
                if (dz >= 0.12) return current;

                float2 size = _MainTex_TexelSize.zw;
                float motion = length((oldUV-uv)*size);
                float moving = smoothstep(0.15, 2.0, motion);
                float weight = lerp(0.94, 0.85, moving);
                weight = lerp(weight, 0.60, smoothstep(2.0, 14.0, motion));
                weight = min(weight, _FogLimits.z) * (1-smoothstep(0.02, 0.12, dz));

                float3 lo = fog.rgb, hi = fog.rgb, sum = 0, sq = 0;
                [unroll] for (int y=-1; y<=1; ++y)
                [unroll] for (int x=-1; x<=1; ++x)
                {
                    float3 s = tex2Dlod(_MainTex, float4(uv + float2(x,y)/size,0,0)).rgb;
                    lo = min(lo,s);
                    hi = max(hi,s);
                    sum += s;
                    sq += s*s;
                }
                float3 mean = sum/9;
                float3 radius = lerp(2.5,1.5,moving) * sqrt(max(0, sq/9 - mean*mean));
                float3 bounded = clamp(old.rgb, max(lo,mean-radius), min(hi,mean+radius));
                return float4(lerp(fog.rgb,bounded,weight),z);
            }
            ENDCG
        }
    }
    Fallback Off
}

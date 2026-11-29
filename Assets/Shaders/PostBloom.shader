Shader "Hidden/URPPT/PostBloom"
{
    // 泛光（bloom）四段式：
    //   0 prefilter  ：全分辨率 HDR -> 1/2 分辨率（9-tap 降采样 + 阈值软膝 + 上限 clamp）
    //   1 downsample ：mip[i-1] -> mip[i]（同级 9-tap 降采样）
    //   2 upsample   ：mip[i] -> mip[i-1]，加法式混合
    //                  （Blend SrcAlpha OneMinusSrcAlpha，alpha = scatter，
    //                   等价于 lerp(dst, up(src), scatter)）
    //   3 composite  ：scene + bloom * intensity
    //
    // 约定：
    //   - 全程线性 HDR，不做 sRGB 编码（编码交给 tonemap 之后的最终上屏）。
    //   - _URPPTBloomTexel 是"源纹理"的 texel 尺寸，由 C# 用 cmd.SetGlobalVector 逐次设置
    //     （材质级 SetVector 不会被 CommandBuffer 记录，多次 blit 会互相踩）。
    //   - 阈值/膝/scatter/强度都是帧内常量，材质级 SetFloat 是安全的。
    Properties
    {
        _MainTex ("Source", 2D) = "white" {}
    }

    CGINCLUDE
    #include "UnityCG.cginc"

    sampler2D _MainTex;
    sampler2D _URPPTBloomTex;

    float4 _URPPTBloomTexel;    // xy = 1/width, 1/height（源纹理）

    float _BloomThreshold;
    float _BloomKnee;
    float _BloomClamp;
    float _BloomScatter;
    float _BloomIntensity;

    // 3x3 二项式核（权重 1/2/1, 2/4/2, 1/2/1，和为 1），采样步长 2 个源 texel。
    // 每次双线性采样覆盖一个 2x2 texel 块，9 次采样覆盖 6x6，正好匹配"分辨率减半"。
    half3 Downsample9(float2 uv, float2 texel)
    {
        float2 t = texel * 2.0;

        half3 c = 0;
        c += tex2D(_MainTex, uv + t * float2(-1, -1)).rgb * 1.0;
        c += tex2D(_MainTex, uv + t * float2( 0, -1)).rgb * 2.0;
        c += tex2D(_MainTex, uv + t * float2( 1, -1)).rgb * 1.0;

        c += tex2D(_MainTex, uv + t * float2(-1,  0)).rgb * 2.0;
        c += tex2D(_MainTex, uv                      ).rgb * 4.0;
        c += tex2D(_MainTex, uv + t * float2( 1,  0)).rgb * 2.0;

        c += tex2D(_MainTex, uv + t * float2(-1,  1)).rgb * 1.0;
        c += tex2D(_MainTex, uv + t * float2( 0,  1)).rgb * 2.0;
        c += tex2D(_MainTex, uv + t * float2( 1,  1)).rgb * 1.0;

        return c * (1.0 / 16.0);
    }

    // 上采样用 3x3 tent（同样 1/16 归一化），步长 1 个源 texel。
    half3 UpsampleTent(float2 uv, float2 texel)
    {
        float2 t = texel;

        half3 c = 0;
        c += tex2D(_MainTex, uv + t * float2(-1, -1)).rgb * 1.0;
        c += tex2D(_MainTex, uv + t * float2( 0, -1)).rgb * 2.0;
        c += tex2D(_MainTex, uv + t * float2( 1, -1)).rgb * 1.0;

        c += tex2D(_MainTex, uv + t * float2(-1,  0)).rgb * 2.0;
        c += tex2D(_MainTex, uv                      ).rgb * 4.0;
        c += tex2D(_MainTex, uv + t * float2( 1,  0)).rgb * 2.0;

        c += tex2D(_MainTex, uv + t * float2(-1,  1)).rgb * 1.0;
        c += tex2D(_MainTex, uv + t * float2( 0,  1)).rgb * 2.0;
        c += tex2D(_MainTex, uv + t * float2( 1,  1)).rgb * 1.0;

        return c * (1.0 / 16.0);
    }

    // 阈值 + 软膝：把"亮部"连续地抽出来。
    //   b    = max(r,g,b)（不用 luma：纯色高光 luma 偏低会漏检）
    //   soft = (clamp(b - T + K, 0, 2K))^2 / 4K   -- 二次过渡，T 上下各 K 的范围内平滑
    //   mult = max(b - T, soft) / b               -- 乘回去，保留原色相
    half3 ApplyThreshold(half3 c)
    {
        half b = max(c.r, max(c.g, c.b));
        half k = max(_BloomKnee, 1e-4);
        // 上界是 2k（不是 1）：k 小于 0.5 时若按 1 夹，膝盖区会被多算亮，
        // 光晕在阈值附近鼓出一圈。这里与 URP 的公式保持一致。
        half soft = clamp(b - _BloomThreshold + k, 0.0, 2.0 * k);
        soft = soft * soft / (4.0 * k);
        half mult = max(b - _BloomThreshold, soft) / max(b, 1e-4);
        return c * mult;
    }
    ENDCG

    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        // -- 0 prefilter --------------------------------
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 3.0

            half4 frag (v2f_img i) : SV_Target
            {
                half3 c = Downsample9(i.uv, _URPPTBloomTexel.xy);

                // 上限 clamp：PT 的 radiance 不做 clamp，一个 firefly / inf 会被
                // 后续所有 mip 与上采样摊到全屏（inf 在 half 里还会传染）。
                c = min(max(c, 0.0), _BloomClamp);

                return half4(ApplyThreshold(c), 1.0);
            }
            ENDCG
        }

        // -- 1 downsample -------------------------------
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 3.0

            half4 frag (v2f_img i) : SV_Target
            {
                half3 c = Downsample9(i.uv, _URPPTBloomTexel.xy);
                return half4(min(max(c, 0.0), _BloomClamp), 1.0);
            }
            ENDCG
        }

        // -- 2 upsample（加法式混合）--------------------
        Pass
        {
            Blend SrcAlpha OneMinusSrcAlpha

            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 3.0

            half4 frag (v2f_img i) : SV_Target
            {
                half3 c = UpsampleTent(i.uv, _URPPTBloomTexel.xy);
                // alpha 当混合权重用：dst = c * scatter + dst * (1 - scatter)
                return half4(c, _BloomScatter);
            }
            ENDCG
        }

        // -- 3 composite --------------------------------
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 3.0

            half4 frag (v2f_img i) : SV_Target
            {
                half3 scene = tex2D(_MainTex, i.uv).rgb;
                half3 bloom = tex2D(_URPPTBloomTex, i.uv).rgb;
                return half4(scene + bloom * _BloomIntensity, 1.0);
            }
            ENDCG
        }
    }

    Fallback Off
}

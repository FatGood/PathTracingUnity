Shader "Hidden/URPPT/PostFogComposite"
{
    // 体积雾合成层：C_out = C_in · T + S
    //   _MainTex = 前置段颜色（RR 输出，线性 HDR，输出分辨率）
    //   _FogTex  = 雾图（rgb = 单次散射 S，a = 透射 T，输出分辨率）
    //
    // 位置：RR **之后**、Bloom **之前**（线性 HDR 域、tonemap 之前）。
    //   在 RR 之后：RR 的输入分布是 PT 原始 radiance，雾不能进降噪器（OOD）。
    //   在 Bloom 之前：雾的光柱本身要让泛光捡到，否则光柱没有辉光。
    // 无分支、无上采样：雾图和颜色同分辨率，1:1 采样。
    Properties
    {
        _MainTex ("Source", 2D) = "white" {}
    }

    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            sampler2D _FogTex, _FogScatter;
            float _FogDebugMode;   // 0=正常合成，非 0=调试视图
            float _FogValid;       // 0 = 雾图本帧不可信（新图/还没写入）→ 直接透传

            fixed4 frag (v2f_img i) : SV_Target
            {
                float4 c = tex2D(_MainTex, i.uv);

                // 雾图不可信时直接透传：新创建的 RT 内容未定义，alpha=0 会把整屏乘成黑色。
                // （native 每帧都会写雾图，所以这里只会发生在「刚重建 RT / native 跳过 dispatch」的
                //   头几帧；这几帧透传 = 链退回到引入雾之前的样子，不会闪黑。）
                if (_FogValid < 0.5)
                    return c;

                float4 f = float4(tex2D(_FogScatter, i.uv).rgb, tex2D(_FogTex, i.uv).a);

                // ── 调试视图（S5 的 debugMode）──
                // 这些分支是渲染常量的均匀分支（整屏同一个值），代价可忽略；
                // 调试视图**不**参与合成，直接替换颜色，便于逐条对照验收清单。
                if (_FogDebugMode > 0.5)
                {
                    if (_FogDebugMode < 1.5)      return fixed4(f.a, f.a, f.a, 1.0);                     // 1 = T（灰度）
                    if (_FogDebugMode < 2.5)      return fixed4(max(f.rgb, 0.0), 1.0);                   // 2 = S
                    if (_FogDebugMode < 3.5)      return fixed4(f.a < 0.9999 ? 1.0 : 0.0, 0.0, 0.0, 1.0); // 3 = 盒 mask
                    return fixed4(max(f.rgb, 0.0), 1.0);                                                 // 4 = 仅可见性（S 已含）
                }

                // 正常合成：T 广播到 rgb（σt 是标量 ⇒ 彩色雾由 σs/σt 的 albedo 表达）
                return fixed4(c.rgb * f.a + f.rgb, c.a);
            }
            ENDCG
        }
    }

    Fallback Off
}

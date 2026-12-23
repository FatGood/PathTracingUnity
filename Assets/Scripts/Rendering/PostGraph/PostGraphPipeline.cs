using UnityEngine;

namespace URPPT.Rendering
{
    /// <summary>后置段用到的材质集合（由 Renderer Feature 预建，pass 只读）。</summary>
    public struct PostGraphMaterials
    {
        public Material Tonemap;
        public Material Bloom;
        public Material FogTemporal;
        public Material FogComposite;
    }

    /// <summary>
    /// 后置段的链：Import(Color, Fog) → [FogComposite] → [Bloom] → [Tonemap] → Present。
    /// 以后加 pass 只改这里（顺序就是代码顺序），不要动 PostGraph 本体。
    /// 开关与参数在 PostGraphSettings（独立资产）。
    ///
    /// 顺序上有两条硬约束：
    ///   1) 泛光必须在 tonemap **之前**（线性 HDR 域取阈值），且在 DLSS RR **之后**
    ///      （RR 的输入分布是 PT 原始 radiance，不能喂泛光结果）；
    ///   2) 雾合成在 RR 之后、Bloom **之前**：雾不进降噪器，但雾的光柱要让泛光捡到。
    /// </summary>
    public static class PostGraphPipeline
    {
        public static RgTexture Build(PostGraphBuilder g, FrameInputs inputs,
                                      PostGraphMaterials materials, PostGraphSettings settings)
        {
            RgTexture color = g.Import(inputs.Color, "Input.Color");

            // ── 体积雾合成层：RR 之后、Bloom 之前 ──
            // 雾图每帧由 native 写出（无雾时恒 (0,0,0,1)），所以这里不做开关判断：
            // 合成 pass 永远在链上，恒等性由数据保证（方案 §5.4）。
            // 只有「雾图缺失 / shader 找不到」才退化为不合成（此时链与引入雾之前完全一致）。
            if (inputs.Fog != null && materials.FogComposite != null)
            {
                RgTexture fog = g.Import(inputs.Fog, "Input.Fog");
                RgTexture history = default;
                if (inputs.FogTemporal)
                    history = g.Add(new FogTemporalPass(materials.FogTemporal) { Input = fog });
                color = g.Add(new FogCompositePass(materials.FogComposite)
                {
                    Input = color,
                    Fog = fog,
                    History = history,
                });
            }

            if (settings == null)
            {
                g.Present(color);
                return color;
            }

            // 泛光：RR 输出（线性 HDR）→ 亮部 mip 链 → 与场景叠加
            if (settings.bloomEnabled && materials.Bloom != null)
            {
                color = g.Add(new BloomPass(materials.Bloom, settings,
                                            inputs.Color.width, inputs.Color.height)
                {
                    Input = color,
                });
            }

            // tonemap 永远在泛光之后、Present 之前
            if (settings.tonemapEnabled && materials.Tonemap != null)
            {
                color = g.Add(new TonemapPass(materials.Tonemap, settings)
                {
                    Input = color,
                });
            }

            // 以后在这里按顺序插入：FXAA / ForwardOverlay / OverlayUI ...
            // 注意 FXAA 要放在 tonemap 之后（LDR 域）。

            g.Present(color);
            return color;
        }
    }
}

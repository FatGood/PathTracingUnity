using UnityEngine;

namespace URPPT.Rendering
{
    /// <summary>后置段用到的材质集合（由 Renderer Feature 预建，pass 只读）。</summary>
    public struct PostGraphMaterials
    {
        public Material Tonemap;
        public Material Bloom;
    }

    /// <summary>
    /// 后置段的链：Import(Color) → [Bloom] → [Tonemap] → Present。
    /// 以后加 pass 只改这里（顺序就是代码顺序），不要动 PostGraph 本体。
    /// 开关与参数在 PostGraphSettings（独立资产）。
    ///
    /// 顺序上有一条硬约束：泛光必须在 tonemap **之前**（线性 HDR 域取阈值），
    /// 且在 DLSS RR **之后**（RR 的输入分布是 PT 原始 radiance，不能喂泛光结果）。
    /// </summary>
    public static class PostGraphPipeline
    {
        public static RgTexture Build(PostGraphBuilder g, FrameInputs inputs,
                                      PostGraphMaterials materials, PostGraphSettings settings)
        {
            RgTexture color = g.Import(inputs.Color, "Input.Color");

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

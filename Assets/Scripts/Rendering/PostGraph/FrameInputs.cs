using UnityEngine;

namespace URPPT.Rendering
{
    /// <summary>
    /// 前置段（PT + DLSS）交给后置段的只读输入。
    /// 约定：Color 稳态下是输出分辨率；DLSS 未就绪的 1~2 帧可能是渲染分辨率（按实际 width/height 处理）。
    /// GBuffer0/1 是渲染分辨率（DLSS 关闭时等于输出分辨率），只能被升采样/重建类 pass 消费。
    /// </summary>
    public struct FrameInputs
    {
        internal PtGpuTiming.Recorder Timing;

        /// <summary>必填。DLSS 输出，或 DLSS 关闭/失败时的 PT 原图。</summary>
        public RenderTexture Color;

        /// <summary>可选，输出分辨率。现在恒为 null；将来 native 直接出深度时填这里。</summary>
        public RenderTexture Depth;

        /// <summary>可选，渲染分辨率：worldPos.xyz + 命中距离。</summary>
        public RenderTexture GBuffer0;

        /// <summary>可选，渲染分辨率：normal.xyz + roughness。</summary>
        public RenderTexture GBuffer1;

        /// <summary>
        /// 可选，输出分辨率：体积雾合成层，rgb = 单次散射 S，a = 透射 T。
        /// 由 native 的 fogRgen 每帧无条件写出（无雾时整图 (0,0,0,1)），
        /// 所以合成 pass 一直在链上，靠**数据**保证恒等性（方案 §5.4）。
        /// </summary>
        public RenderTexture Fog;

        /// <summary>
        /// 雾调试图模式（0=关 / 1=T / 2=S / 3=盒 mask / 4=仅可见性）。
        /// 非 0 时 FogComposite 直接把调试值铺到画面上，用于验收。
        /// </summary>
        public int FogDebugMode;

        /// <summary>
        /// 雾图本帧是否可信。false 时 FogComposite 直接透传颜色（不乘 T、不加 S）：
        /// 新建的 RT 内容未定义，alpha=0 会把整屏乘黑；native 每帧都会写雾图，
        /// 所以只有「刚重建 RT / native 跳过 dispatch」的头几帧需要透传。
        /// </summary>
        public bool FogValid;
        public bool FogTemporal, FogReset;
        public float FogFar;
        public int FogSignature;

        public Matrix4x4 View;
        public Matrix4x4 Proj;
        public Matrix4x4 PrevViewProj;
        public Vector2 Jitter;
        public int FrameIndex;
    }
}

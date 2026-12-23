using UnityEngine;

namespace URPPT.Rendering
{
    /// <summary>
    /// 体积雾合成：C_out = C_in · T + S（线性 HDR 域，RR 之后、Bloom 之前）。
    ///
    /// 为什么这个 pass 永远在链上（不做拓扑开关）：
    ///   雾 pass 每帧无条件执行，`fogEnabled=0` 时整张雾图是 (0,0,0,1)，
    ///   合成因此退化为恒等。恒等性由**数据**保证 → 不需要跨层同步开关，
    ///   也不会出现「关掉雾 pass 后合成读到旧图」的黑屏/闪烁（方案 §5.4）。
    ///
    /// 因此本 pass 不进 PostGraphSettings.TopologyHash：它的存在与雾开关无关。
    /// </summary>
    public sealed class FogCompositePass : PostPass
    {
        public override string Name => "FogComposite";

        static readonly int IdFogTex = Shader.PropertyToID("_FogTex");
        static readonly int IdDebugMode = Shader.PropertyToID("_FogDebugMode");
        static readonly int IdFogValid = Shader.PropertyToID("_FogValid");

        readonly Material _material;

        /// <summary>雾图句柄（Import 进图的外部资源）。</summary>
        public RgTexture Fog;
        public RgTexture History;
        static readonly int IdScatter = Shader.PropertyToID("_FogScatter");

        public FogCompositePass(Material material)
        {
            _material = material;
        }

        public override void Declare(PostGraphBuilder g)
        {
            g.Read(Input);
            g.Read(Fog);
            if (History.IsValid) g.Read(History);

            Output = g.Create(new RgTextureDesc
            {
                Name = "FogComposite.Out",
                Format = RgFormat.ColorRGBAHalf,
                Filter = FilterMode.Bilinear,
            });
        }

        public override void Render(PostPassContext ctx)
        {
            var src = ctx.Get(Input);
            var fog = ctx.Get(Fog);
            var dst = ctx.Get(Output);
            if (src == null || fog == null || dst == null || _material == null)
                return;

            // 雾图用全局纹理传：cmd.Blit 的 _MainTex 被 src 占用，
            // 且材质级 SetTexture 不会被 CommandBuffer 记录（与 BloomPass 同一套写法）。
            // debugMode 每帧从 inputs 读：只改 uniform 的参数不能进图拓扑签名，
            // 否则 Play 中切调试视图不会生效（方案 §5 的「拓扑只随 pass/资源数量变」）。
            ctx.cmd.SetGlobalTexture(IdFogTex, fog);
            ctx.cmd.SetGlobalTexture(IdScatter, History.IsValid ? ctx.Get(History) : fog);
            ctx.cmd.SetGlobalFloat(IdDebugMode, ctx.inputs.FogDebugMode);
            ctx.cmd.SetGlobalFloat(IdFogValid, ctx.inputs.FogValid ? 1f : 0f);
            ctx.cmd.Blit(src, dst, _material, 0);
            ctx.inputs.Timing.Mark(ctx.cmd, NativeBridge.GpuEvent.FogComposite);
        }
    }
}

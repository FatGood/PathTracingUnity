using UnityEngine;

namespace URPPT.Rendering
{
    /// <summary>
    /// 泛光：在 RR 输出（线性 HDR，显示分辨率或渲染分辨率）上做 mip 链式模糊，再与原图叠加。
    ///
    /// 为什么在 RR 之后、tonemap 之前：
    ///   - RR 的训练分布是 PT 的原始 radiance，泛光结果不能喂回降噪器（OOD 输入）；
    ///   - 阈值与叠加都必须在线性 HDR 域，tonemap 之后做就是 LDR bloom，又暗又脏。
    ///
    /// 资源策略：Declare 里一次性登记所有 mip 与合成输出（全部走图的池），Render 只录 blit。
    /// 只有合成输出作为本 pass 的 Output 参与图的版本校验；mip 是 pass 内部中间量，
    /// 不与其它 pass 交换——这样不需要给图加"一个 pass 多个输出"的能力。
    /// </summary>
    public sealed class BloomPass : PostPass
    {
        public override string Name => "Bloom";

        public override bool Enabled => _settings != null && _settings.bloomEnabled && _material != null;

        const int PassPrefilter = 0;
        const int PassDownsample = 1;
        const int PassUpsample = 2;
        const int PassComposite = 3;

        static readonly int IdTexel = Shader.PropertyToID("_URPPTBloomTexel");
        static readonly int IdBloomTex = Shader.PropertyToID("_URPPTBloomTex");
        static readonly int IdThreshold = Shader.PropertyToID("_BloomThreshold");
        static readonly int IdKnee = Shader.PropertyToID("_BloomKnee");
        static readonly int IdClamp = Shader.PropertyToID("_BloomClamp");
        static readonly int IdScatter = Shader.PropertyToID("_BloomScatter");
        static readonly int IdIntensity = Shader.PropertyToID("_BloomIntensity");

        readonly Material _material;
        readonly PostGraphSettings _settings;
        readonly int _inputW;
        readonly int _inputH;

        /// <summary>Declare 期登记、Render 期按序 blit 的 mip 句柄（[0] 是 1/2 分辨率）。</summary>
        RgTexture[] _mips;

        /// <param name="inputWidth">输入颜色（RR 输出或 PT 原图）的实际宽——DLSS 关闭时它不是相机分辨率。</param>
        public BloomPass(Material material, PostGraphSettings settings, int inputWidth, int inputHeight)
        {
            _material = material;
            _settings = settings;
            _inputW = inputWidth;
            _inputH = inputHeight;
        }

        public override void Declare(PostGraphBuilder g)
        {
            g.Read(Input);

            int levels = Mathf.Clamp(_settings.bloomMipCount, 1, PostGraphSettings.MaxMipCount);
            _mips = new RgTexture[levels];

            // mip 尺寸从"输入实际尺寸"逐级减半，而不是从相机分辨率按比例算：
            // DLSS 关闭时输入是渲染分辨率，按相机分辨率建链会多花 4 倍代价去模糊一张
            // 本来就要被放大的图。
            int w = Mathf.Max(1, _inputW);
            int h = Mathf.Max(1, _inputH);
            for (int i = 0; i < levels; i++)
            {
                w = Mathf.Max(1, w / 2);
                h = Mathf.Max(1, h / 2);
                _mips[i] = g.Create(new RgTextureDesc
                {
                    Name = "Bloom.Mip" + i,
                    Size = RgSize.Absolute,
                    Width = w,
                    Height = h,
                    Format = RgFormat.ColorRGBAHalf,
                    Filter = FilterMode.Bilinear,
                });
            }

            // 合成结果必须是全分辨率：之后要交给 tonemap / Present。
            Output = g.Create(new RgTextureDesc
            {
                Name = "Bloom.Out",
                Format = RgFormat.ColorRGBAHalf,
                Filter = FilterMode.Bilinear,
            });
        }

        public override void Render(PostPassContext ctx)
        {
            var src = ctx.Get(Input);
            var dst = ctx.Get(Output);
            if (src == null || dst == null || _material == null || _mips == null || _mips.Length == 0)
                return;

            var mip0 = ctx.Get(_mips[0]);
            if (mip0 == null)
                return;

            // 帧内常量：这里必须用材质级 SetFloat（同一次 blit 一批，值不变）。
            // 逐次变化的 texel size 走 cmd.SetGlobalVector——材质级 SetVector 不会被
            // CommandBuffer 记录，多次 blit 会全部读到最后一次的值。
            _material.SetFloat(IdThreshold, Mathf.Max(0f, _settings.bloomThreshold));
            _material.SetFloat(IdKnee, Mathf.Max(0f, _settings.bloomKnee));
            _material.SetFloat(IdClamp, Mathf.Max(1e-3f, _settings.bloomClamp));
            _material.SetFloat(IdScatter, Mathf.Clamp01(_settings.bloomScatter));
            _material.SetFloat(IdIntensity, Mathf.Max(0f, _settings.bloomIntensity));

            // prefilter：全分辨率 → 1/2，同时抽亮部
            SetSourceTexel(ctx, src);
            ctx.cmd.Blit(src, mip0, _material, PassPrefilter);

            // 降采样链
            for (int i = 1; i < _mips.Length; i++)
            {
                var from = ctx.Get(_mips[i - 1]);
                var to = ctx.Get(_mips[i]);
                if (from == null || to == null)
                    continue;
                SetSourceTexel(ctx, from);
                ctx.cmd.Blit(from, to, _material, PassDownsample);
            }

            // 上采样链：写回上一级（含其自身降采样结果），混合由 shader 的 Blend 完成
            for (int i = _mips.Length - 1; i >= 1; i--)
            {
                var from = ctx.Get(_mips[i]);
                var to = ctx.Get(_mips[i - 1]);
                if (from == null || to == null)
                    continue;
                SetSourceTexel(ctx, from);
                ctx.cmd.Blit(from, to, _material, PassUpsample);
            }

            // 合成：scene + bloom * intensity（在 tonemap 之前）
            SetSourceTexel(ctx, src);
            ctx.cmd.SetGlobalTexture(IdBloomTex, mip0);
            ctx.cmd.Blit(src, dst, _material, PassComposite);
            ctx.inputs.Timing.Mark(ctx.cmd, NativeBridge.GpuEvent.Bloom);
        }

        static void SetSourceTexel(PostPassContext ctx, RenderTexture rt)
        {
            float w = Mathf.Max(1, rt.width);
            float h = Mathf.Max(1, rt.height);
            ctx.cmd.SetGlobalVector(IdTexel, new Vector4(1f / w, 1f / h, w, h));
        }
    }
}

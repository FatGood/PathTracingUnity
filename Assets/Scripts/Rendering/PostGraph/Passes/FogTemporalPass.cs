using UnityEngine;

namespace URPPT.Rendering
{
    // Lifetime follows the compiled graph. No history survives a rebuild.
    public sealed class FogTemporalPass : PostPass
    {
        public override string Name => "FogTemporal";
        readonly Material _material;
        RgTexture _previous;
        int _lastFrame, _signature, _age;

        public FogTemporalPass(Material material) => _material = material;

        public override void Declare(PostGraphBuilder g)
        {
            g.Read(Input);
            Output = g.Create(History("FogTemporal.Current"));
            _previous = g.Create(History("FogTemporal.Previous"));
        }

        static RgTextureDesc History(string name) => new RgTextureDesc
        {
            Name = name, Format = RgFormat.ColorRGBAHalf, Filter = FilterMode.Bilinear,
        };

        public override void Render(PostPassContext ctx)
        {
            var f = ctx.inputs;
            if (f.FogReset || f.FrameIndex != _lastFrame + 1 || f.FogSignature != _signature)
                _age = 0;

            ctx.graph.SwapHistory(Output, _previous);
            var cmd = ctx.cmd;
            cmd.SetGlobalTexture("_FogHistory", ctx.Get(_previous));
            cmd.SetGlobalTexture("_FogHit", f.GBuffer0);
            cmd.SetGlobalMatrix("_FogInvProjection", f.Proj.inverse);
            cmd.SetGlobalMatrix("_FogPrevFromView", f.PrevViewProj * f.View.inverse);
            cmd.SetGlobalVector("_FogLimits", new Vector4(f.FogFar, ctx.camera.farClipPlane,
                _age / (_age + 1f), 0f));
            cmd.Blit(ctx.Get(Input), ctx.Get(Output), _material, 0);

            _age = Mathf.Min(32, _age + 1);
            _lastFrame = f.FrameIndex;
            _signature = f.FogSignature;
        }
    }
}

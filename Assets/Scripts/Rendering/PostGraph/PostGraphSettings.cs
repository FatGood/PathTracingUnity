using UnityEngine;

namespace URPPT.Rendering
{
    /// <summary>
    /// 后置段（PostGraph）的参数资产。
    ///
    /// 为什么是独立 SO：后置段参数是调参密集型（尤其泛光），需要 Play 中实时拖滑杆；
    /// 而 Renderer Feature 的字段会写进 URP-PathTrace-Renderer.asset，参数塞进去会让共享资产不断膨胀。
    /// 所以参数放这里，Renderer Feature 上只保留一个引用字段。
    ///
    /// 未赋值时自动回退到 <see cref="Default"/>（内存实例，字段初始值与本类默认值一致），
    /// 保证"资产没拖"和"资产用了默认值"行为完全相同。
    /// </summary>
    [CreateAssetMenu(fileName = "PostGraphSettings", menuName = "URPPT/Post Graph Settings", order = 0)]
    public sealed class PostGraphSettings : ScriptableObject
    {
        /// <summary>泛光 mip 级数上限（1/2 ... 1/128）。</summary>
        public const int MaxMipCount = 7;

        [Header("Tonemap（在泛光之后）")]
        [Tooltip("关掉则链退化为 Import → [Bloom] → Present，用于和旧路径 A/B。")]
        public bool tonemapEnabled = true;

        [Tooltip("线性域曝光倍率（在 tonemap 曲线之前乘上）。")]
        public float tonemapExposure = 1f;

        [Tooltip("0 = ACES，1 = Reinhard，2 = 直接截断（对照用）。")]
        [Range(0, 2)] public int tonemapMode = 0;

        [Header("Bloom（泛光：RR 之后、Tonemap 之前，线性 HDR 域）")]
        [Tooltip("泛光总开关。关掉后链与上一版逐像素一致。")]
        public bool bloomEnabled = true;

        [Tooltip("mip 级数：1 = 只到 1/2，5 = 到 1/32。级数越多光晕越宽，" +
                 "但同时决定多少张半精度 RT，改变会触发一次图重建。")]
        [Range(1, MaxMipCount)] public int bloomMipCount = 5;

        [Tooltip("亮度阈值（线性 HDR，按 max(r,g,b) 判定）。1.0 只抓自发光与太阳镜面高光。")]
        [Min(0f)] public float bloomThreshold = 1f;

        [Tooltip("阈值软膝宽度：阈值上下各 knee 的范围内做二次平滑过渡，避免硬切锯齿与闪烁。")]
        [Range(0f, 2f)] public float bloomKnee = 0.5f;

        [Tooltip("泛光加回强度。这是乘在最终 bloom 纹理上的系数，与 mip 级数无耦合。")]
        [Min(0f)] public float bloomIntensity = 0.06f;

        [Tooltip("prefilter 单点亮度上限，防止 PT 的 firefly / inf 把整屏泛白。")]
        [Min(0.001f)] public float bloomClamp = 64f;

        [Tooltip("上采样时粗一级 mip 的权重：0 = 只有本级（硬边），1 = 全用粗一级（最散）。")]
        [Range(0f, 1f)] public float bloomScatter = 0.7f;

        static PostGraphSettings s_default;

        /// <summary>Renderer Feature 未指定资产时使用的内存实例。</summary>
        public static PostGraphSettings Default
        {
            get
            {
                if (s_default == null)
                {
                    s_default = CreateInstance<PostGraphSettings>();
                    s_default.name = "PostGraphSettings (default)";
                    s_default.hideFlags = HideFlags.HideAndDontSave;
                }
                return s_default;
            }
        }

        /// <summary>
        /// 影响图拓扑（pass 数量 / 资源数量）的参数签名。值变了必须重建图；
        /// 只影响 uniform 的参数（阈值/强度/scatter/clamp）不进签名，每帧直接读。
        /// </summary>
        public int TopologyHash()
        {
            unchecked
            {
                int h = 17;
                h = h * 31 + (tonemapEnabled ? 1 : 0);
                h = h * 31 + (bloomEnabled ? 1 : 0);
                h = h * 31 + Mathf.Clamp(bloomMipCount, 1, MaxMipCount);
                return h;
            }
        }
    }
}

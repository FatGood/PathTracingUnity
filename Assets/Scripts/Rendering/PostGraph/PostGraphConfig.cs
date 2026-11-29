namespace URPPT.Rendering
{
    /// <summary>
    /// 后置段的**总开关**（不是调参面板）。
    ///
    /// false 时 <c>PathTraceRendererFeature</c> 完全绕过图，直接 <c>cmd.Blit</c> 上屏——
    /// 用途是"一键回退到引入图之前"，用于逐像素 A/B 和线上排障。
    ///
    /// 所有可调参数（泛光 / tonemap）都在 <c>Assets/Settings/PostGraphSettings.asset</c>，
    /// Play 中可实时拖，不需要重编译。
    /// </summary>
    public static class PostGraphConfig
    {
        /// <summary>后置段总开关；false 时走旧的直接 Blit。</summary>
        public static bool Enabled = true;
    }
}

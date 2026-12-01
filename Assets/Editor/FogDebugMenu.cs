using UnityEditor;

/// <summary>
/// 雾图回读的 Editor 入口。
///
/// 为什么还要一个菜单项：F8 需要 Game 视图有键盘焦点，在 Scene 视图里调试时按不到；
/// 菜单项在 Play 中随时可点（它只是置一个静态标志，下一帧 Execute 里执行一次回读）。
/// 仅在 Play 中有效 —— 编辑模式下没有 PT 渲染，也不存在雾图。
/// </summary>
static class FogDebugMenu
{
    [MenuItem("URPPT/雾/回读雾图（Play 中）")]
    private static void DumpFog()
    {
        if (!EditorApplication.isPlaying)
        {
            UnityEngine.Debug.LogWarning("[FogDump] 只在 Play 模式下有效（编辑模式没有 PT 渲染，不存在雾图）。");
            return;
        }
        PathTraceRenderPass.RequestFogDump();
        UnityEngine.Debug.Log("[FogDump] 已请求回读一帧雾图，结果在下一帧打到 Console。");
    }
}

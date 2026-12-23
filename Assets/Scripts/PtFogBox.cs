using UnityEngine;

/// <summary>AABB 的来源。</summary>
public enum FogBoxBoundsSource
{
    /// <summary>取本 GO 上 Renderer 的世界包围盒（Unity 已缓存，开销可忽略）。旋转会把盒撑大。</summary>
    RendererAuto = 0,

    /// <summary>用组件自带的局部 center/size，8 角点变换到世界再取 AABB。不依赖其它组件。</summary>
    ManualLocalBox = 1,
}

/// <summary>
/// 体积雾盒（AABB 雾盒合成层）的场景侧输入。
///
/// 定位：只描述「雾在哪、多浓、什么颜色」，不含任何渲染逻辑。每帧由
/// <see cref="FogBoxManager"/> 收集 → 打包成 64B/盒 → 上传到 native 的 host-visible SSBO
/// （binding 20）。所以拖动本 GO、拖 sigmaT 滑杆、关 contribute 都是**实时**生效的，
/// 不需要重建场景（方案 §5.7.4）。
///
/// 关于本 GO 上的 Renderer / mesh：**允许有，而且它不会参与路径追踪**。
///   · RendererAuto 需要 Renderer 提供世界 AABB；
///   · 但那个 mesh 一旦进 TLAS 就变成一堵实心墙，会挡住 traceShadowTransmission
///     （光柱整片消失），自己还会被 PT 着色、在画面里多出一块东西；
///   · 所以 ModelManager 在建场景时会跳过「挂在本 GO 或其子物体上」的所有 Renderer
///     （见 <see cref="PtFogBox.IsFogVolume"/>）——雾盒体只是个取 AABB 的占位物，
///     不进 BLAS/TLAS、不出现在 PT 画面里。
///   仍然不要把组件挂到「需要参与 PT 的复杂建筑 mesh」上：那样整栋楼会从 PT 里消失，
///   而且 AABB 对非盒形物体会明显外扩（方案 §5.7.2、§9-⑨）。
///
/// 可视化一律走 OnDrawGizmos（只在编辑器画，不进任何加速结构）。
/// </summary>
[DisallowMultipleComponent]
[AddComponentMenu("URPPT/PT Fog Box (体积雾盒)")]
public class PtFogBox : MonoBehaviour
{
    [Header("范围（世界 AABB）")]
    [Tooltip("RendererAuto：取本 GO 上 Renderer 的世界包围盒（该 GO 的 mesh 不会被 PT 渲染，只用来取 AABB）。\n" +
             "ManualLocalBox：用下面的 center/size（局部空间）自己摆，不依赖 Renderer。\n" +
             "注意 RendererAuto 下旋转会把 AABB 外扩（转 45° 的立方体 → 1.41 倍），属已知行为。\n" +
             "建议用专门的空 GO / 简单 Cube 当雾体，不要挂在需要参与 PT 的复杂建筑 mesh 上。")]
    public FogBoxBoundsSource boundsSource = FogBoxBoundsSource.RendererAuto;

    [Tooltip("ManualLocalBox 模式下的局部中心（相对本 GO 的 Transform）")]
    public Vector3 manualCenter = Vector3.zero;

    [Tooltip("ManualLocalBox 模式下的局部尺寸（米，受 Transform 缩放影响）")]
    public Vector3 manualSize = new Vector3(10f, 10f, 10f);

    [Header("介质参数")]
    [Tooltip("消光系数 σt（1/m）。0.01~0.05 是薄雾档；0 = 关闭该盒。\n" +
             "浓雾会让「物体受光不被衰减」这条已知限制变明显（方案 §9-①）。")]
    [Min(0f)] public float sigmaT = 0.02f;

    [Tooltip("单次散射反照率（σs = σt · albedo），决定雾/光束的颜色。白色=中性雾。\n" +
             "按 sRGB 输入，上传时转成线性值。")]
    public Color albedo = Color.white;

    [Tooltip("Henyey-Greenstein 非对称因子：0 = 各向同性，0.3~0.6 = 明显的丁达尔光柱。")]
    [Range(-0.9f, 0.9f)] public float g = 0.4f;

    [Tooltip("临时关掉这个盒而不删 GO（false 时完全不参与渲染）。")]
    public bool contribute = true;

    [Header("美术 / 渲染参数（非物理）")]
    [Tooltip("固定透射率 T = 1.0：该盒仍然贡献散射 S，但不再衰减其后的场景颜色（合成项 C·T）。\n" +
             "用于突出体积光的场景，防止雾把室内压得太黑。关闭时按 σt 正常计算 T。")]
    public bool forceTransmittanceOne = false;

    [Tooltip("整体缩放该盒对 S（单次散射）的贡献：1 = 原样，0 = 不贡献散射，>1 = 更亮。\n" +
             "只缩放散射源（σs），不影响 σt / T / 光源侧衰减。")]
    [Min(0f)] public float scatterScale = 1f;

    /// <summary>退化阈值：任一轴的世界尺寸 ≤ 该值就当作「没有雾」。</summary>
    public const float MinExtent = 1e-4f;

    // ── Gizmos 颜色（不参与渲染）──
    static readonly Color s_GizmoActive = new Color(0.2f, 0.9f, 1f, 0.9f);
    static readonly Color s_GizmoInactive = new Color(0.5f, 0.5f, 0.5f, 0.5f);

    /// <summary>
    /// 取世界空间 AABB。
    /// 返回 false 表示本盒当前不可用（没有 Renderer / 尺寸退化），调用方应跳过它。
    /// </summary>
    public bool TryGetWorldAABB(out Vector3 min, out Vector3 max)
    {
        min = max = Vector3.zero;

        if (boundsSource == FogBoxBoundsSource.RendererAuto)
        {
            // 只认本 GO 上的 Renderer：混入子物体包围盒会让范围随层级变化漂移，
            // 排障时看不出雾是从哪来的。
            var r = GetComponent<Renderer>();
            if (r == null)
                return false;

            Bounds b = r.bounds;
            min = b.min;
            max = b.max;
            return IsValidExtent(min, max);
        }

        // ManualLocalBox：8 角点 → 世界 → AABB（旋转/缩放都会正确包住）
        Vector3 c = manualCenter;
        Vector3 h = manualSize * 0.5f;
        Matrix4x4 m = transform.localToWorldMatrix;

        Vector3 p0 = m.MultiplyPoint3x4(c + new Vector3(-h.x, -h.y, -h.z));
        min = max = p0;

        for (int i = 0; i < 8; i++)
        {
            var sign = new Vector3(
                (i & 1) == 0 ? -1f : 1f,
                (i & 2) == 0 ? -1f : 1f,
                (i & 4) == 0 ? -1f : 1f);
            Vector3 p = m.MultiplyPoint3x4(c + Vector3.Scale(h, sign));
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }

        return IsValidExtent(min, max);
    }

    public static bool IsValidExtent(Vector3 min, Vector3 max)
    {
        Vector3 d = max - min;
        return d.x > MinExtent && d.y > MinExtent && d.z > MinExtent;
    }

    /// <summary>当前是否会被上传（供 Gizmos / Manager 判定，不含 AABB 有效性）。</summary>
    public bool IsContributing => isActiveAndEnabled && contribute && sigmaT > 0f;

    /// <summary>
    /// 该 Transform 是否属于某个**启用中的**雾盒（含自身与父级）。
    /// ModelManager 用它把雾盒体排除在 BLAS/TLAS 之外：雾盒只需要 Renderer 的 AABB，
    /// 它的 mesh 不该出现在 PT 里（否则会变成一堵挡住阴影射线的实心墙）。
    /// 组件被禁用后返回 false —— 那时 mesh 会重新参与路径追踪，行为可预期。
    /// </summary>
    public static bool IsFogVolume(Transform t)
    {
        if (t == null) return false;
        PtFogBox box = t.GetComponentInParent<PtFogBox>();
        return box != null && box.isActiveAndEnabled;
    }

    private void OnEnable()  => FogBoxManager.MarkDirty();
    private void OnDisable() => FogBoxManager.MarkDirty();
    private void OnDestroy() => FogBoxManager.MarkDirty();

#if UNITY_EDITOR
    private void OnValidate()
    {
        // 编辑器侧提示（只在编辑时触发，不进运行时热路径）。报 warning 而不是自动改值：
        // 自动纠正会掩盖作者意图，尤其是「我明明挂了个空 GO」这种场景。
        // 注意：这里**不**对旋转/缩放、非均匀缩放报警。缩放/旋转一个 Cube 当雾体是正常用法，
        // AABB 外扩属于已知行为（方案 §9-⑩），提示写在字段 tooltip 里，不刷 Console。
        if (boundsSource == FogBoxBoundsSource.RendererAuto)
        {
            if (GetComponent<Renderer>() == null)
                Debug.LogWarning($"[PtFogBox] '{name}' 用的是 RendererAuto 但本 GO 上没有 Renderer，" +
                                 "该雾盒会被静默剔除。改用 ManualLocalBox 或给 GO 一个 Renderer。", this);
        }
        else
        {
            if (manualSize.x <= 0f || manualSize.y <= 0f || manualSize.z <= 0f)
                Debug.LogWarning($"[PtFogBox] '{name}' 的 manualSize 有非正分量 ({manualSize})，" +
                                 "该雾盒会被剔除。", this);
        }

        if (sigmaT < 0f)
            Debug.LogWarning($"[PtFogBox] '{name}' 的 sigmaT < 0，已按 0（关闭该盒）处理。", this);

        if (scatterScale < 0f)
            Debug.LogWarning($"[PtFogBox] '{name}' 的 scatterScale < 0，已按 0 处理。", this);
    }

    private void OnDrawGizmos()
    {
        if (!TryGetWorldAABB(out Vector3 min, out Vector3 max))
        {
            // 退化盒：画个小的红色叉号，避免「挂了组件但什么都没画」的困惑
            Gizmos.color = new Color(1f, 0.3f, 0.3f, 0.8f);
            Gizmos.DrawWireSphere(transform.position, 0.25f);
            return;
        }

        Gizmos.color = IsContributing ? s_GizmoActive : s_GizmoInactive;
        Gizmos.DrawWireCube((min + max) * 0.5f, max - min);
    }
#endif
}

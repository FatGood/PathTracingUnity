using System.Runtime.InteropServices;
using UnityEngine;

/// <summary>
/// 雾盒收集器：场景里的 <see cref="PtFogBox"/> → 64B/盒数组 → native host-visible SSBO。
///
/// 与 <see cref="LightManager"/> 的形态相同（单例、Awake 收集、统计日志），但**刷新是每帧的**：
/// 雾盒要能拖动/改参数实时生效，所以不走 VPT_SceneUpdate（那条路只在场景构建时上传一次，
/// ModelManager 重建场景还会把它冲回旧值 → 两个真相来源，必然踩「改了组件没生效」）。
/// 上传入口是 <see cref="RefreshAndUpload"/>，由 PathTraceRenderPass.Execute 在
/// PrepareDispatch **之前**调用（同一函数内、同一帧，没有跨帧时序问题）。
///
/// 场景里没有挂本组件也能工作：第一次调用时自动创建一个 HideAndDontSave 的隐藏 GO
/// （没有它就得让每个场景手动挂一个收集器，忘了挂的表现是「雾盒全部无效」，很难查）。
/// </summary>
[DisallowMultipleComponent]
[AddComponentMenu("URPPT/Fog Box Manager (雾盒收集器)")]
public class FogBoxManager : MonoBehaviour
{
    /// <summary>雾盒数量上限（与 vpt_types.h VPT_MAX_FOG_BOXES / shader MAX_FOG_BOXES 一致）。</summary>
    public const int MaxFogBoxes = 16;

    /// <summary>没有 dirty 标记时的兜底重扫周期（帧）。运行时新建的盒也能在一个周期内被捡到。</summary>
    private const int RescanIntervalFrames = 60;

    [Tooltip("收集完成时打印一次统计（盒数 / 被剔除的盒数）")]
    public bool logBuildStats = true;

    [Tooltip("上传数据的盒参数发生变化时打印一行（拖动 GO / 改 sigmaT 时的验证用；稳态不刷屏）")]
    public bool logFogBoxes = true;

    /// <summary>全局单例（没有时由 EnsureInstance 自动创建）。</summary>
    public static FogBoxManager Instance { get; private set; }

    /// <summary>本帧已收集的 PtFogBox 引用（含被剔除的）。</summary>
    public PtFogBox[] FogBoxes => _boxes;

    /// <summary>本帧实际上传的盒数（已剔除禁用 / 退化 / 超上限的）。</summary>
    public int UploadedCount => _count;
    public int UploadedHash { get; private set; }

    // ── 内部状态 ──
    private PtFogBox[] _boxes = new PtFogBox[0];
    private static bool s_Dirty = true;
    private int _nextRescanFrame;
    private int _count;
    private int _lastLoggedHash;
    private int _lastLoggedCount = -1;
    private float _lastDataLogTime;
    private int _lastCollectTotal = -1;
    private int _lastCollectContributing = -1;
    private readonly System.Collections.Generic.Dictionary<int, float> _warnedDegenerate =
        new System.Collections.Generic.Dictionary<int, float>();
    private bool _warnedOverflow;

    /// <summary>退化盒告警的最小间隔（秒/盒）：每帧刷屏会把编辑器拖死（方案 §5.7.6 第 4 条）。</summary>
    private const float DegenerateWarnInterval = 5f;

    /// <summary>数据变化日志的最小间隔（秒）。拖动时每帧都变，限频避免刷屏；盒数变化不受限。</summary>
    private const float DataLogInterval = 0.25f;

    /// <summary>上传缓冲（pinned）：定长 MaxFogBoxes × 64B，永久复用，不每帧分配。</summary>
    private NativeBridge.VPT_FogBox[] _buffer = new NativeBridge.VPT_FogBox[MaxFogBoxes];
    private GCHandle _pinned;

    /// <summary>标记需要重扫场景（PtFogBox 的启用/禁用/销毁、以及手动调用）。</summary>
    public static void MarkDirty() => s_Dirty = true;

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Debug.LogWarning("[FogBoxManager] 已存在实例，忽略重复组件。", this);
            return;
        }
        Instance = this;
        s_Dirty = true;
    }

    private void OnDestroy()
    {
        if (Instance == this)
            Instance = null;
        Unpin();
        s_Dirty = true;
    }

    /// <summary>
    /// 每帧调用（PathTraceRenderPass.Execute，且必须早于 PrepareDispatch）：
    /// 必要时重扫场景 → 逐盒取世界 AABB → 剔除退化/禁用/超上限 → 上传。
    /// </summary>
    public static void RefreshAndUpload()
    {
        FogBoxManager mgr = EnsureInstance();
        if (mgr == null)
            return;
        mgr.Refresh();
        mgr.Upload();
    }

    private static FogBoxManager EnsureInstance()
    {
        if (Instance != null)
            return Instance;

        // 场景里没有收集器：自动补一个隐藏实例。删掉它也没关系，下次调用会重建。
        var go = new GameObject("[FogBoxManager]") { hideFlags = HideFlags.HideAndDontSave };
        Instance = go.AddComponent<FogBoxManager>();
        return Instance;
    }

    // ── 收集 ──────────────────────────────────────────────

    private void Collect()
    {
        // includeInactive=true 后自己过滤：inactive 的盒也要能即时响应（否则第一次启用时
        // 要等一个重扫周期才生效）。FindObjectsOfType 只在 dirty/周期时调用，不进每帧热路径。
        PtFogBox[] found = FindObjectsOfType<PtFogBox>(true);

        int valid = 0;
        for (int i = 0; i < found.Length; i++)
            if (found[i] != null) found[valid++] = found[i];

        if (valid != found.Length)
            System.Array.Resize(ref found, valid);

        _boxes = found;
        s_Dirty = false;
        _nextRescanFrame = Time.frameCount + RescanIntervalFrames;
        _warnedDegenerate.Clear();

        // 只在「组件数量或有效数量」真的变化时打日志：
        // 兜底重扫每 60 帧一次，若每次都打就等于每 60 帧刷一行无意义日志。
        int contributing = 0;
        for (int i = 0; i < _boxes.Length; i++)
            if (_boxes[i] != null && _boxes[i].IsContributing) contributing++;

        if (logBuildStats &&
            (_boxes.Length != _lastCollectTotal || contributing != _lastCollectContributing))
        {
            _lastCollectTotal = _boxes.Length;
            _lastCollectContributing = contributing;
            Debug.Log($"[FogBoxManager] 收集完成：PtFogBox 组件 {_boxes.Length} 个" +
                      $"（contribute+enabled {contributing} 个，上限 {MaxFogBoxes}）");
        }
    }

    // ── 逐帧刷新 + 上传 ────────────────────────────────────

    private void Refresh()
    {
        if (s_Dirty || Time.frameCount >= _nextRescanFrame)
            Collect();

        int n = 0;

        for (int i = 0; i < _boxes.Length; i++)
        {
            PtFogBox box = _boxes[i];
            if (box == null)
            {
                s_Dirty = true;      // 被销毁了：下一帧重扫
                continue;
            }
            if (!box.IsContributing)
                continue;

            if (!box.TryGetWorldAABB(out Vector3 min, out Vector3 max))
            {
                // 限频：同一个盒最多每 5 s 告警一次（每帧刷屏会把编辑器拖死，方案 §5.7.6 第 4 条）
                int id = box.GetInstanceID();
                float now = Time.realtimeSinceStartup;
                if (!_warnedDegenerate.TryGetValue(id, out float last) || now - last > DegenerateWarnInterval)
                {
                    _warnedDegenerate[id] = now;
                    Debug.LogWarning($"[FogBoxManager] 跳过雾盒 '{box.name}'：世界 AABB 退化" +
                                     $"（boundsSource={box.boundsSource}）。RendererAuto 需要 Renderer；" +
                                     "ManualLocalBox 需要 manualSize 各分量 > 0。", box);
                }
                continue;
            }

            if (n >= MaxFogBoxes)
            {
                if (!_warnedOverflow)
                {
                    _warnedOverflow = true;
                    Debug.LogWarning($"[FogBoxManager] 雾盒数超过上限 {MaxFogBoxes}，多余的被截断。");
                }
                break;
            }

            float sigmaT = Mathf.Max(0f, box.sigmaT);
            float g = Mathf.Clamp(box.g, -0.9f, 0.9f);
            // albedo 按 sRGB 输入 → 线性（σs 是物理量，必须在线性域里乘）
            Color a = box.albedo.linear;

            _buffer[n].mn = new Vector4(min.x, min.y, min.z, sigmaT);
            _buffer[n].mx = new Vector4(max.x, max.y, max.z, g);
            _buffer[n].albedo = new Vector4(a.r, a.g, a.b, 0f);
            _buffer[n].renderParams = new Vector4(
                box.forceTransmittanceOne ? 1f : 0f,
                Mathf.Max(0f, box.scatterScale),
                0f, 0f);
            n++;
        }

        _count = n;
    }

    private void Upload()
    {
        if (!_pinned.IsAllocated)
            _pinned = GCHandle.Alloc(_buffer, GCHandleType.Pinned);

        // 每帧无条件上传（含 0 盒）：让「删掉最后一个盒」当帧就生效，不依赖脏标记时序。
        // 走 SafeUpdateFogBoxes：加载到旧版 DLL 时只告警一次，不会每帧抛异常。
        NativeBridge.SafeUpdateFogBoxes(_pinned.AddrOfPinnedObject(), _count);

        UploadedHash = ComputeHash();
        if (logFogBoxes)
            LogIfChanged(UploadedHash);
    }

    /// <summary>
    /// 雾历史失效与日志共用上传数据签名，不依赖日志开关或限频。
    /// </summary>
    private int ComputeHash()
    {
        int hash = 17;
        unchecked
        {
            for (int i = 0; i < _count; i++)
            {
                hash = hash * 31 + _buffer[i].mn.GetHashCode();
                hash = hash * 31 + _buffer[i].mx.GetHashCode();
                hash = hash * 31 + _buffer[i].albedo.GetHashCode();
                hash = hash * 31 + _buffer[i].renderParams.GetHashCode();
            }
            hash = hash * 31 + _count;
        }

        return hash;
    }

    private void LogIfChanged(int hash)
    {
        if (hash == _lastLoggedHash)
            return;

        float now = Time.realtimeSinceStartup;
        bool countChanged = (_count != _lastLoggedCount);
        if (!countChanged && now - _lastDataLogTime < DataLogInterval)
            return;   // 拖动中：限频，避免每帧刷屏

        _lastLoggedHash = hash;
        _lastLoggedCount = _count;
        _lastDataLogTime = now;

        if (_count == 0)
        {
            Debug.Log("[FogBoxManager] 雾盒数组：0 个（无雾）");
            return;
        }

        var sb = new System.Text.StringBuilder(256);
        sb.Append("[FogBoxManager] 雾盒数组：").Append(_count).Append(" 个");
        int show = Mathf.Min(_count, 4);
        for (int i = 0; i < show; i++)
        {
            Vector4 mn = _buffer[i].mn, mx = _buffer[i].mx, al = _buffer[i].albedo, pr = _buffer[i].renderParams;
            sb.Append("\n  [").Append(i).Append("] min=(")
              .Append(mn.x.ToString("F2")).Append(", ").Append(mn.y.ToString("F2")).Append(", ")
              .Append(mn.z.ToString("F2")).Append(") max=(")
              .Append(mx.x.ToString("F2")).Append(", ").Append(mx.y.ToString("F2")).Append(", ")
              .Append(mx.z.ToString("F2")).Append(") σt=").Append(mn.w.ToString("F3"))
              .Append(" g=").Append(mx.w.ToString("F2"))
              .Append(" albedo=(").Append(al.x.ToString("F2")).Append(", ")
              .Append(al.y.ToString("F2")).Append(", ").Append(al.z.ToString("F2")).Append(")")
              .Append(" T1=").Append(pr.x > 0.5f ? "on" : "off")
              .Append(" S×").Append(pr.y.ToString("F2"));
        }
        if (_count > show)
            sb.Append("\n  ... 其余 ").Append(_count - show).Append(" 个略");
        Debug.Log(sb.ToString());
    }

    private void Unpin()
    {
        if (_pinned.IsAllocated)
            _pinned.Free();
    }
}

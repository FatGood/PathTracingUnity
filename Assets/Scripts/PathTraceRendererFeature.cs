using System;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using URPPT.Rendering;

/// <summary>
/// URP 路径追踪渲染特性：把 Vulkan Ray Tracing Pipeline 原生插件的路径追踪结果接入 URP 管线，
/// 并调度 DLSS Ray Reconstruction（RR）完成降噪与超分。
///
/// 管线（全部路径追踪计算都在 native Vulkan 插件侧）：
///   1. native Vulkan RT pipeline PT → OutputRT(radiance) + GBuffer0(pos+depth) +
///                                  GBuffer1(normal+rough) + Diffuse/Specular Albedo（RR 材质分解）
///   2. MotionVector kernel       → MotionVectorRT + LinearDepthRT + ReflectionRT
///   3. NGX DLSS RR Evaluate（native）→ 全分辨率输出
///   4. 后置段 PostGraph：Bloom（线性 HDR 泛光）→ Tonemap → Blit 到相机颜色目标
///
/// 用法：
///   1. 场景中存在挂载 ModelManager 的 GameObject（负责收集模型/材质并推送 native）；
///   2. 场景中存在挂载 LightManager 的 GameObject（负责收集光源）；
///   3. 在 URP Renderer 资产的 Renderer Features 列表中添加本特性；
///   4. 将 DlssAux.compute 资产拖入 motionVectorShader 字段（启用 DLSS 时必需）；
///   5. （可选）把 Assets/Settings/PostGraphSettings.asset 拖到 postGraphSettings 字段调泛光/tonemap；
///   6. 播放后画面显示 Vulkan 路径追踪 + DLSS RR 重建结果。
///
/// 说明：软件路径追踪链路（HLSL 光线求交 + 自研时域累积/空域滤波 + ReSTIR GI）与
///       tinybvh 依赖已移除；DLSS 只保留 RR（SR 与 debug 深度图分支已删除）。
/// </summary>
public class PathTraceRendererFeature : ScriptableRendererFeature
{
    [Header("生效范围")]
    [Tooltip("仅对 Game 相机执行路径追踪：Scene View / 预览相机直接跳过。\n" +
             "必须保持开启——否则 Scene View 会额外跑一份完整 PT，且两个相机分辨率不同会让\n" +
             "PathTraceRenderPass 的 RenderTarget 与 DLSS feature 每帧互相踩状态、反复重建。\n" +
             "关闭后所有使用本 Renderer 的相机都会执行 PT（仅调试用）。")]
    public bool onlyGameCamera = true;

    [Header("路径追踪")]
    [Tooltip("DLSS 辅助数据计算着色器（从 G-buffer 生成运动矢量、线性深度和反射距离）。\n" +
             "仅在启用 DLSS 时需要；留空则关闭 DLSS 后仍可正常显示 PT 结果。")]
    public ComputeShader motionVectorShader;

    [Tooltip("输出中间 RenderTexture 的格式（native 侧写入，需支持 UAV）")]
    public RenderTextureFormat outputFormat = RenderTextureFormat.ARGBHalf;

    [Tooltip("最大弹射深度（光线反弹次数），传给 native 侧路径追踪")]
    [Range(1, 32)] public int maxDepth = 8;

    [Tooltip("每像素采样数（每帧每像素发射的独立光线路径数，1=单路径靠 DLSS RR 重建）")]
    [Range(1, 32)] public int samplesPerPixel = 1;

    [Header("皮肤次表面散射（仅首跳，材质在 ModelManager 中登记）")]
    public bool enableSkinSSS = true;
    public bool enableBurley = true;
    public bool enableSingleScattering = true;
    public bool enableBoundaryTransmission = true;

    [Header("环境光")]
    [Tooltip("环境光颜色（偏蓝天空）。双重用途：1) 光线未命中几何时返回的天空辐亮度；" +
             "2) NEE one-sample MIS 的常数环境辐亮度（无环境贴图时退化）。\n" +
             "RR 抖动修复：此值越大 → 环境分支帧间方差越大 → RR 累积越强；" +
             "但暗区会被该值点亮，需在「抖动消失」与「不过曝暗区」间平衡。")]
    public Color ambientColor = new Color(0.05f, 0.10f, 0.20f, 1f);

    [Tooltip("HDR 环境光贴图（equirectangular）。赋值后原生插件创建 RGBA32F VkImage +" +
             " 构建 alias-method importance 采样表，NEE 环境分支用 importance 采样替代常数 ambient。" +
             " 消除 RR 亮区残余抖动，同时获得真实天空照明/IBL 反射/软阴影半影。" +
             " 空时回退到常数 ambientColor。")]
    public Texture2D hdrEnvironment;

    [Tooltip("HDR 环境光整体强度倍率")]
    [Range(0f, 8f)] public float envIntensity = 1.0f;

    [Tooltip("HDR 环境贴图绕 Y 轴旋转角度（0-360）")]
    [Range(0f, 360f)] public float envRotation = 0f;

    [Header("体积雾（AABB 雾盒合成层）")]
    [Tooltip("体积雾总开关。雾 pass 每帧无条件执行，关闭时雾图整张写 (0,0,0,1)，\n" +
             "合成公式 C·T+S 退化为恒等 —— 所以关雾是逐像素等价的，不会读到上一帧的雾。\n" +
             "雾盒本体在场景里的 PtFogBox 组件上（σt/albedo/g/范围），不在这里。")]
    public bool fogEnabled = true;

    [Tooltip("在每步内部抖动采样，关闭后使用固定中点。")]
    public bool fogJitter = true;
    [Tooltip("对散射做独立时域重投影。关闭后固定抖动相位。")]
    public bool fogTemporal = true;

    [Tooltip("雾调试图：0=正常合成 / 1=显示 T / 2=显示 S / 3=盒 mask / 4=仅可见性 / 5=雾深度（tFogEnd/farPlane，灰度）。\n" +
             "非 0 时后置段的雾合成 pass 会把调试值直接铺到画面上。")]
    [Range(0, 5)] public int fogDebugMode = 0;

    [Tooltip("最多对多少盏灯计算散射（每盏灯在每个步进点 1 条可见性射线）。0 = 不算任何灯（只剩纯吸收）。")]
    [Range(0, 8)] public int fogMaxLights = 4;

    [Tooltip("3D 纹理深度分辨率（froxel 的 z 切片数）。64 = 默认；128 更细但显存/步进射线上升。")]
    [Range(8, 256)] public int fogVolumeSlices = 64;

    [Tooltip("froxel 的屏幕空间 tile 大小（像素）——决定 3D 纹理的 XY 分辨率。\n" +
             "8 = 默认；4 = XY 各 2 倍分辨率（体积光边缘更清晰，步进列数/显存约 ×4）；\n" +
             "2 = XY 各 4 倍（×16，较吃性能）。越小越清晰，代价近似按 (8/tile)² 上升。")]
    [Range(2, 16)] public int fogVolumeTilePx = 8;

    [Tooltip("froxel 最远距离（米）。超出该距离的雾不渲染（T=1、S=0）。\n" +
             "必须 ≥ 最远雾盒远角到相机的距离，否则盒的远端会被裁掉。")]
    [Min(1f)] public float fogVolumeFar = 80f;

    [Tooltip("片内最小步长（米）。每个 z 切片按自己的有效 span 分成 ceil(span / 该值) 步，\n" +
             "再被 fogMaxStepsPerSlice 夹住。调小更准（阴影/光柱边缘更细），射线数线性上升。")]
    [Range(0.05f, 4f)] public float fogMinStep = 0.5f;

    [Tooltip("单个切片的最大步进次数。远处切片厚、span 大时会被它夹住，相当于片内采样的\n" +
             "最粗档；调大更准更慢。")]
    [Range(1, 32)] public int fogMaxStepsPerSlice = 8;

    [Tooltip("列的积分终点取法：\n" +
             "0 = tile 内最远命中（远像素拿得到足量雾；表面所在片会多走 ≤1 片）\n" +
             "1 = tile 内最近命中（整列掐在最近表面，去掉表面之后的那一片；同 tile 的远景像素会欠雾）")]
    [Range(0, 1)] public int fogDepthMode = 1;

    [Tooltip("调试：忽略几何深度，所有列都积到 fogVolumeFar。\n" +
             "用来分离两种原因——打开后泄漏消失 → 是「列级 tile 截断/跨列混入」；\n" +
             "打开后仍在 → 是「玻璃深度语义（雾只积到玻璃）」或窗前散射。")]
    public bool fogFullRange = false;

    private bool _envMapPushed = false;
    /// <summary>本 Play 会话是否已打印过 PT 配置（只打印一次，避免刷屏）。</summary>
    private bool _loggedConfig = false;

    [Header("DLSS Ray Reconstruction")]
    [Tooltip("启用 DLSS RR（降噪+超分一体化）。关闭则直接输出 native 路径追踪的 1spp 原始结果。")]
    public bool dlssEnabled = true;

    [Tooltip("质量模式：0=Quality(1.5x) 1=Balanced(1.7x) 2=Performance(2x) 3=UltraPerformance(3x)")]
    [Range(0, 3)] public int dlssQualityMode = 1;

    [Tooltip("仅供对照。恢复旧的 NGX Y 抖动方向，PT 采样位置保持不变。")]
    public bool legacyJitterY;
    [Tooltip("仅供对照。默认提交 R32F 反射距离，开启后提交方向与距离的 RGBA16F 组合。")]
    public bool packedReflectionGuide;

    internal int HistoryRevision { get; private set; }
    public void ResetDlssHistory() => HistoryRevision++;

    [Header("后置段（Bloom / Tonemap）")]
    [Tooltip("后置段参数资产：泛光阈值/强度/级数、tonemap 曲线。留空时使用内置默认值（与资产默认值一致）。\n" +
             "参数不写进本 Renderer 资产，避免共享的 URP-PathTrace-Renderer.asset 不断膨胀。")]
    public PostGraphSettings postGraphSettings;

    [Header("GPU 计时（调试）")]
    [Tooltip("启用 Vulkan 时间戳并输出场景更新、光追、RR 和后置段的平均值、P95、最大值及占比。关闭时不写时间戳。")]
    public bool logGpuTiming = true;

    [Tooltip("每个相机累计多少个有效 GPU 样本后汇总一次")]
    [Range(10, 300)] public int gpuTimingLogInterval = 60;

    // Fallback only when NGX cannot report optimal dimensions.
    public static void RenderSizeOf(int mode, int outW, int outH, out int w, out int h)
    {
        switch (mode)
        {
            case 0:  w = outW * 2 / 3;   h = outH * 2 / 3;   break; // Quality 1.5x
            case 1:  w = outW * 58 / 100; h = outH * 58 / 100; break; // Balanced
            case 2:  w = outW / 2;       h = outH / 2;       break; // Performance 2x
            default: w = outW / 3;       h = outH / 3;       break; // Ultra Performance 3x
        }
        w = Mathf.Max(1, w);
        h = Mathf.Max(1, h);
    }

    // ── Halton 序列抖动生成器（至少 32 相位，用于 DLSS 时域抖动） ──
    // 返回 [-0.5, 0.5] 范围的亚像素偏移（渲染像素空间）
    private static float Halton(int index, int haltonBase)
    {
        float f = 1f, r = 0f;
        for (int i = index; i > 0; i /= haltonBase)
        {
            f /= haltonBase;
            r += f * (i % haltonBase);
        }
        return r - 0.5f;
    }

    /// <summary>获取当前帧的 Halton(2,3) 抖动偏移（至少 32 相位）</summary>
    public static int JitterPhaseCount(int width, int height, int outputWidth, int outputHeight)
    {
        float ratio = Mathf.Max((float)outputWidth / width, (float)outputHeight / height);
        return Mathf.Max(32, Mathf.CeilToInt(8f * ratio * ratio));
    }

    public static Vector2 GetJitter(int frameCount, int phaseCount = 32)
    {
        int phase = (frameCount % phaseCount) + 1;
        return new Vector2(Halton(phase, 2), Halton(phase, 3));
    }

    private PathTraceRenderPass _pass;
    private bool _nativeInitialized;
    /// <summary>GPU 设备丢失（TDR）后置位：停止一切 native 调用，等重进 Play。</summary>
    private bool _nativeLost;
    private bool _deviceLostLogged;

    /// <summary>Native 插件是否已就绪（供 Pass 检查）</summary>
    public bool IsNativeReady => _nativeInitialized && !_nativeLost;

    public override void Create()
    {
        // 卡死诊断日志（<项目根>/Logs/VPT-trace-csharp.log，每行立即 flush）
        VptTrace.Init();
        VptTrace.Stage("Feature.Create");
        VptTrace.Line("Feature.Create: pass created, dlssEnabled=" + dlssEnabled +
                      ", quality=" + dlssQualityMode);

        // 新的一次渲染管线实例 = 新的 Play 会话：清掉设备丢失状态
        _nativeLost = false;
        _deviceLostLogged = false;

        // 注入点必须用 AfterRenderingPostProcessing(600) 而非 AfterRendering(1000)：
        // URP 14 只把 event==AfterRenderingPostProcessing 的 pass 视为"后处理后的 pass"
        // （hasPassesAfterPostProcessing）。若用 AfterRendering，相机的 Post Processing 开启时
        // 后处理栈会直接 blit 到屏幕并跳过 FinalBlitPass，本 pass 的 Blit 落在离屏
        // _CameraColorAttachment 上，永远不会上屏（Game 视图只见光栅）。挂在 600 上：
        // 后处理(550)写入交换缓冲 → 本 pass blit PT 结果 → FinalBlit(1000+1) 呈现上屏。
        _pass?.ClearGpuTiming();
        _pass = new PathTraceRenderPass(this)
        {
            renderPassEvent = RenderPassEvent.AfterRenderingPostProcessing
        };
    }

    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
    {
        // ── 生效范围：只让 Game 相机跑 PT ──
        // 编辑器 Play 模式下 Scene View 相机同样会走 Renderer Feature。若不过滤：
        //   1) PT 会被跑两遍（Game + Scene View），编辑器下 GPU 时间直接翻倍；
        //   2) 两相机分辨率不同 → EnsureRTs 每帧释放重建 7 张 RT、
        //      DLSS 每帧 Destroy + 重新 Init NGX（含 vkQueueWaitIdle），产生 ms 级尖峰。
        if (onlyGameCamera && renderingData.cameraData.cameraType != CameraType.Game)
            return;

        if (ModelManager.Instance == null)
            return;

        VptTrace.Beat();
        VptTrace.Stage("AddRenderPasses");

        // ── 设备丢失（GPU 复位 / TDR）检测 ──
        // native 侧检测到 VK_ERROR_DEVICE_LOST 后会停止一切 GPU 工作，这里同步停掉
        // PT：继续 IssuePluginEvent / 重建场景只会在死设备上反复失败，甚至把编辑器卡住。
        if (_nativeInitialized && !_nativeLost && NativeBridge.VPT_GetDeviceStatus() == 1)
        {
            _nativeLost = true;
            VptTrace.Line("AddRenderPasses: NATIVE DEVICE LOST detected");
            if (!_deviceLostLogged)
            {
                _deviceLostLogged = true;
                Debug.LogError("[PathTrace] Vulkan 设备已丢失（GPU 复位 / TDR）：路径追踪已停止。" +
                               "请退出 Play 后重新进入；若重进仍丢失，请重启编辑器。");
            }
        }
        if (_nativeLost)
            return;

        // 一次性初始化 Native Vulkan 插件
        if (!_nativeInitialized)
        {
            VptTrace.Stage("AddRenderPasses:TryInitialize");
            VptTrace.Line("AddRenderPasses: VPT_Initialize begin ...");
            _nativeInitialized = NativeBridge.TryInitialize();
            VptTrace.Line("AddRenderPasses: VPT_Initialize -> " + _nativeInitialized);
            if (_nativeInitialized)
            {
                VptTrace.Line("native trace log: " + NativeBridge.GetNativeTracePath());
                VptTrace.Line("csharp trace log: " + VptTrace.Path);
            }
            if (_nativeInitialized && NativeBridge.IsRayTracingPipelineSupported())
                Debug.Log("[PathTrace] Native Vulkan plugin ready, VK_KHR_ray_tracing_pipeline supported.");
        }

        // 一次性打印本帧生效的 PT 配置（排查“透过玻璃看不到对面”这类问题时要先知道
        // RR/采样数/最大深度到底是多少；logGpuTiming 关闭时 Console 里没有任何 PT 配置信息）
        if (_nativeInitialized && !_loggedConfig)
        {
            _loggedConfig = true;
            Debug.Log($"[PathTrace] PT 配置：maxDepth={maxDepth}, spp={samplesPerPixel}, " +
                      $"DLSS_RR={(dlssEnabled ? "开" : "关")}" +
                      (dlssEnabled ? $"（quality={dlssQualityMode}）" : "") + ", " +
                      $"env={(hdrEnvironment != null ? hdrEnvironment.name : "无（常数 ambient 回退）")}, " +
                      $"envIntensity={envIntensity}, ambient={ambientColor}, outputFormat={outputFormat}");
        }

        // 如果插件刚就绪且有待推送数据，重新推送
        if (_nativeInitialized && ModelManager.Instance.NativePushPending)
        {
            Debug.Log("[PathTrace] Retrying deferred PushToNative.");
            ModelManager.Instance.PushToNative();
        }

        // 推送 HDR 环境贴图（一次性，插件就绪且贴图赋值且未推送时）
        if (_nativeInitialized && hdrEnvironment != null && !_envMapPushed)
        {
            // 确保贴图已读取像素（Read/Write enabled）
            if (!hdrEnvironment.isReadable)
            {
                Debug.LogWarning("[PathTrace] hdrEnvironment is not Read/Write enabled in import settings. " +
                                  "HDR env map upload will fail. Enable Read/Write in the texture import settings.");
            }
            else
            {
                VptTrace.Stage("AddRenderPasses:SetEnvironmentMap");
                VptTrace.Line("AddRenderPasses: env map push begin ...");
                bool ok = NativeBridge.SetEnvironmentMap(hdrEnvironment);
                VptTrace.Line("AddRenderPasses: env map push -> " + ok);
                if (ok)
                {
                    Debug.Log("[PathTrace] HDR environment map queued to native plugin " +
                              "(upload recorded on the render thread).");
                    _envMapPushed = true;
                }
                else
                {
                    Debug.LogWarning("[PathTrace] HDR environment map upload failed. Check import format (need uncompressed RGBA float).");
                }
            }
        }
        else if (hdrEnvironment == null)
        {
            _envMapPushed = false;  // 贴图被清空时重置标志，允许重新赋值后重新推送
        }

        _pass.Renderer = renderer;
        renderer.EnqueuePass(_pass);
    }

    protected override void Dispose(bool disposing)
    {
        VptTrace.Line("Feature.Dispose (disposing=" + disposing + ")");
        _pass?.Dispose();
        if (_nativeInitialized)
        {
            // 走 Shutdown 而不是直接 VPT_Destroy：同时清掉 NativeBridge 的初始化缓存，
            // 保证重进 Play 时 TryInitialize 会真正重新初始化 native 管线。
            NativeBridge.Shutdown();
            _nativeInitialized = false;
            _envMapPushed = false;
        }

        // 停掉 C# 侧看门狗线程并关闭日志文件。
        // 实测退出 Play 时 Unity 会走到这里（日志末尾能看到本函数打的 Feature.Dispose 行），
        // 但 VptTrace 的静态状态不会随之重置：不在这里 Shutdown，看门狗线程会跨 Play 会话残留
        //（关掉域重载时为每个会话累积一个线程；开域重载时线程可能对着已卸载的域执行）。
        // Shutdown 后再有 Line() 调用是安全的：_writer == null 时直接 return。
        VptTrace.Shutdown();
    }
}

/// <summary>
/// 路径追踪渲染 Pass：每帧 同步场景 → native dispatch PT → MotionVector → DLSS/Blit。
/// </summary>
public class PathTraceRenderPass : ScriptableRenderPass
{
    private readonly PathTraceRendererFeature _feature;

    // ── DLSS 辅助 kernel ──
    private ComputeShader _resolvedShader;
    private int _kMotionVector, _kMotionVectorPacked;
    private RenderTexture _reflectionRT;
    private bool _prevPacked, _prevLegacyY, _initFailed;
    private int _prevFrame, _prevSceneRevision, _prevHistoryRevision;
    private Camera _prevCamera;
    private ModelManager _prevManager;
    private Vector3 _prevPosition;
    private Quaternion _prevRotation;
    private float _prevFov;

    // ── Render Targets（按渲染分辨率维护） ──
    private RenderTexture _outputRT;          // native PT radiance 输出
    private RenderTexture _gbuffer0;          // worldPos.xyz + depth (ARGBFloat)
    private RenderTexture _gbuffer1;          // normal.xyz + roughness (ARGBHalf)
    // ── DLSS RR albedo G-buffer（无条件创建：native binding 14/15 descriptor 必须始终有效）──
    private RenderTexture _diffuseAlbedoRT;   // 低分辨率 ARGBHalf，albedo*(1-metallic)
    private RenderTexture _specularAlbedoRT;  // 低分辨率 ARGBHalf，EnvBRDFApprox(F0, roughness², NoV)
    private RenderTexture _specGuideRT;       // 低分辨率 ARGBHalf，PT 辅助数据（xyz=上一帧减当前世界位置, w=反射距离）
    // ── 体积雾合成层（固定输出分辨率，与 DLSS 开关无关；native binding 19 必须始终有效）──
    private RenderTexture _fogRT;             // 输出分辨率 ARGBHalf，rgb=S(散射), a=T(透射)

    // ── DLSS 专用 RT ──
    private RenderTexture _motionVectorRT;    // 低分辨率 RGFloat（运动矢量）
    private RenderTexture _linearDepthRT;     // 低分辨率 RFloat（视空间线性距离，RR 用）
    private RenderTexture _dlssOutputRT;      // 全分辨率 ARGBHalf（NGX DLSS 输出）

    private int _cachedW = -1;
    private int _cachedH = -1;

    /// <summary>
    /// 雾图在「重建后的第几帧」才可信。新创建的 RenderTexture 内容是未定义的（实测为 0），
    /// 而 alpha=0 会让合成把整屏乘黑；native 在场景重建那一帧又会跳过 dispatch。
    /// 所以重建后的头几帧让 FogComposite 透传（不乘不增），等 native 写过再接上。
    /// 8 帧 ≈ 130 ms，肉眼不可见，远小于「万一多跳几帧」的风险窗口。
    /// </summary>
    private const int FogWarmupFrames = 8;
    private int _fogValidFromFrame;

    private bool _hasPrev;         // 上一帧是否实际提交了 RR
    private bool _warnedNoMotionVector;  // motionVectorShader 缺失只告警一次

    private readonly PtGpuTiming _timing = new PtGpuTiming();
    internal void ClearGpuTiming() => _timing.Clear();

    /// <summary>当前 URP renderer 引用，由 feature 在 AddRenderPasses 中注入。</summary>
    public ScriptableRenderer Renderer { get; set; }

    public PathTraceRenderPass(PathTraceRendererFeature feature)
    {
        _feature = feature;
    }

    /// <summary>motionVectorShader 引用变化时重新解析 kernel 索引。</summary>
    private ComputeShader ResolveKernels()
    {
        ComputeShader cs = _feature.motionVectorShader;
        if (cs == null) return null;
        if (_resolvedShader != cs)
        {
            _resolvedShader = cs;
            _kMotionVector = cs.FindKernel("MotionVector");
            _kMotionVectorPacked = cs.FindKernel("MotionVectorPacked");
        }
        return cs;
    }

    public override void OnCameraSetup(CommandBuffer cmd, ref RenderingData renderingData)
    {
    }

    public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
    {
        // native Vulkan 插件是唯一路径追踪实现，未就绪则直接跳过
        if (!_feature.IsNativeReady)
            return;

        ModelManager mm = ModelManager.Instance;
        if (mm == null || !mm.HasScene)
            return;

        // 卡死诊断：每帧只更新"当前阶段" + 喂狗（纯内存操作，不写文件）。
        // 卡住时看门狗线程会把最后设置的 Stage 打出来，这就是死点 —— 不需要每帧写日志。
        VptTrace.Beat();
        VptTrace.NextFrame();
        VptTrace.Stage("Execute:enter");

        // ── 1. 相机参数 ──
        Camera camera = renderingData.cameraData.camera;
        int w = camera.pixelWidth, h = camera.pixelHeight;
        if (w <= 0 || h <= 0) return;

        Matrix4x4 camToWorld = camera.cameraToWorldMatrix;
        Matrix4x4 invProj = camera.projectionMatrix.inverse;
        Matrix4x4 curView = camera.worldToCameraMatrix;
        Matrix4x4 curProj = camera.projectionMatrix;

        // NGX selects the exact input size synchronously. Feature creation is deferred
        // to the render thread. Both stages must use the same dimensions.
        bool settingsChanged = _dlssOutW != w || _dlssOutH != h || _dlssQuality != _feature.dlssQualityMode
            || _prevPacked != _feature.packedReflectionGuide;
        if (!_feature.dlssEnabled || settingsChanged)
        {
            if (_dlssInitialized || _dlssInitPending || _initFailed)
                NativeBridge.VPT_DLSS_Destroy();
            _dlssInitialized = _dlssInitPending = _initFailed = _hasPrev = false;
        }
        if (_feature.dlssEnabled)
        {
            if (!_dlssInitialized && !_dlssInitPending && !_initFailed)
            {
                VptTrace.Stage("Execute:DLSS-Init");
                _dlssOutW = w;
                _dlssOutH = h;
                _dlssQuality = _feature.dlssQualityMode;
                PathTraceRendererFeature.RenderSizeOf(_dlssQuality, _dlssOutW, _dlssOutH, out w, out h);
                int result = NativeBridge.VPT_DLSS_Init(
                    w, h, camera.pixelWidth, camera.pixelHeight, _feature.dlssQualityMode);
                if (result == 0)
                {
                    NativeBridge.VPT_DLSS_GetOptimalSettings(out var settings);
                    if (settings.width > 0 && settings.height > 0)
                    {
                        w = settings.width;
                        h = settings.height;
                    }
                    else Debug.LogWarning($"[PathTrace] RR Optimal Settings unavailable, using {w}x{h}.");
                    _dlssInitPending = true;
                }
                else
                {
                    _initFailed = true;
                    Debug.LogWarning($"[PathTrace] DLSS RR init failed ({result}), using plain Blit.");
                }
                _dlssRenderW = w;
                _dlssRenderH = h;
            }
            w = _dlssRenderW;
            h = _dlssRenderH;

            // 轮询延迟创建结果
            if (_dlssInitPending && !_dlssInitialized)
            {
                VptTrace.Stage("Execute:DLSS-QueryStatus");
                int status = NativeBridge.VPT_DLSS_QueryStatus();
                VptTrace.Line("Execute: DLSS status poll -> " + status);
                if (status == 1)
                {
                    _dlssInitPending = false;
                    _dlssInitialized = true;
                    _hasPrev = false;
                    Debug.Log($"[PathTrace] DLSS RR initialized: {_dlssRenderW}x{_dlssRenderH} -> " +
                              $"{_dlssOutW}x{_dlssOutH} (quality={_dlssQuality})");
                }
                else if (status < 0)
                {
                    _dlssInitPending = false;
                    _initFailed = true;
                    Debug.LogWarning("[PathTrace] DLSS RR init failed (native CreateFeature), " +
                                     "falling back to plain Blit.");
                }
            }
        }

        VptTrace.Stage("Execute:EnsureRTs");
        EnsureRTs(w, h, camera.pixelWidth, camera.pixelHeight);
        ComputeShader cs = _feature.dlssEnabled ? ResolveKernels() : null;
        bool useDlssOutput = _feature.dlssEnabled && _dlssInitialized && cs != null;
        int phases = PathTraceRendererFeature.JitterPhaseCount(w, h, camera.pixelWidth, camera.pixelHeight);
        Vector2 jitter = useDlssOutput
            ? PathTraceRendererFeature.GetJitter(Time.frameCount, phases) : Vector2.zero;

        // Register this frame's skinning work before marking the corresponding
        // instances as having valid previous-vertex data in their TLAS slice.
        VptTrace.Stage("Execute:SyncSkinnedMeshes");
        mm.SyncSkinnedMeshesNative();

        // ── 动态场景：同步实例变换 → native 每帧重建 TLAS（必须在 PrepareDispatch 之前，
        //    使 descriptor 指向本帧槽位）──
        VptTrace.Stage("Execute:SyncInstances");
        mm.SyncInstancesNative();
        // Treat hard cuts separately from continuous animation and camera motion.
        bool cameraCut = _prevFrame + 1 != Time.frameCount || camera != _prevCamera
            || mm != _prevManager || _prevSceneRevision != mm.SceneRevision
            || _prevHistoryRevision != _feature.HistoryRevision || _prevLegacyY != _feature.legacyJitterY
            || Vector3.SqrMagnitude(camera.transform.position - _prevPosition) > 25f
            || Quaternion.Angle(camera.transform.rotation, _prevRotation) > 45f
            || Mathf.Abs(camera.fieldOfView - _prevFov) > 10f;
        bool reset = !_hasPrev || cameraCut;
        Matrix4x4 prevViewProj = reset ? curProj * curView : _prevProj * _prevView;

        int lightCount = (LightManager.Instance != null && LightManager.Instance.Lights != null)
            ? LightManager.Instance.Lights.Length : 0;

        // ── 体积雾：收集 + 每帧上传雾盒数组 ──
        // 必须在 PrepareDispatch 之前（同一帧、同一函数内）：native 的 PrepareDispatch 会把
        // 「本帧实际上传的盒数」写进 UBO 的 fogParams.z，shader 的循环上界以它为准。
        // 不用 LateUpdate：SRP 下执行顺序不保证（方案 §5.7.4）。
        VptTrace.Stage("Execute:FogBoxUpload");
        FogBoxManager.RefreshAndUpload();

        CommandBuffer cmd = CommandBufferPool.Get("PathTrace");

        RTHandle colorTarget = Renderer.cameraColorTargetHandle;

        // ══════════════════════════════════════════════════════════════
        //  阶段 1：Vulkan Ray Tracing Pipeline 路径追踪 → _outputRT + G-buffer + albedo
        // ══════════════════════════════════════════════════════════════
        // 旧资产反序列化时新字段可能是 0：给出与 Inspector 默认值一致的兜底。
        int   fogSlices = _feature.fogVolumeSlices >= 8 ? Mathf.Clamp(_feature.fogVolumeSlices, 8, 256) : 64;
        int   fogTile   = _feature.fogVolumeTilePx  >= 2 ? Mathf.Clamp(_feature.fogVolumeTilePx, 2, 16) : 8;
        float fogMinStep = _feature.fogMinStep > 1e-3f ? Mathf.Clamp(_feature.fogMinStep, 0.05f, 4f) : 0.5f;
        int   fogMaxSteps = _feature.fogMaxStepsPerSlice >= 1 ? Mathf.Clamp(_feature.fogMaxStepsPerSlice, 1, 32) : 8;
        float fogFar    = _feature.fogVolumeFar     >= 1f ? _feature.fogVolumeFar : 80f;

        bool temporal = _feature.fogEnabled && _feature.fogTemporal && PostGraphConfig.Enabled
            && (_feature.fogDebugMode == 0 || _feature.fogDebugMode == 2)
            && FogBoxManager.Instance != null && FogBoxManager.Instance.UploadedCount > 0
            && Time.frameCount >= _fogValidFromFrame;
        if (temporal)
        {
            EnsurePostGraph();
            temporal = _postGraph != null && _postGraphMaterials.FogTemporal != null
                && _postGraphMaterials.FogTemporal.shader.isSupported && _postGraphMaterials.FogComposite != null;
        }

        var camData = new NativeBridge.VPT_CameraData
        {
            viewInv = MatrixToFloat16(camToWorld),
            projInv = MatrixToFloat16(invProj),
            position = new float[]
            {
                camera.transform.position.x,
                camera.transform.position.y,
                camera.transform.position.z
            },
            fov = camera.fieldOfView,
            jitter = new float[] { jitter.x, jitter.y },
            nearPlane = camera.nearClipPlane,
            farPlane = camera.farClipPlane,
            frameCount = Time.frameCount,
            maxDepth = Mathf.Max(1, _feature.maxDepth),
            ambientColor = new float[]
            {
                _feature.ambientColor.r,
                _feature.ambientColor.g,
                _feature.ambientColor.b
            },
            // Low three bits select skin modes. Bit 3 enables the RR guide ray.
            pad = (useDlssOutput ? 8 : 0) | (!_feature.enableSkinSSS ? 0 :
                  (_feature.enableBurley ? 1 : 0) |
                  (_feature.enableSingleScattering ? 2 : 0) |
                  (_feature.enableBoundaryTransmission ? 4 : 0)),
            envIntensity = _feature.envIntensity,
            envRotation = _feature.envRotation * Mathf.Deg2Rad,
            // 体积雾全局参数：x=0 关闭 / 1 中点 / 2 静态抖动 / 3 时域抖动, y=debugMode, z=boxCount（native 会覆写为实际上传数量）,
            // w=fogMaxLights。盒参数在 PtFogBox 组件上，不在这里。
            fogParams = new float[]
            {
                !_feature.fogEnabled ? 0f : !_feature.fogJitter ? 1f : temporal ? 3f : 2f,
                _feature.fogDebugMode,
                FogBoxManager.Instance != null ? FogBoxManager.Instance.UploadedCount : 0,
                Mathf.Max(0, _feature.fogMaxLights)
            },
            // froxel 参数：x=gridZ（3D 深度分辨率）, y=zNear, z=zFar（froxel 最远距离）, w=k
            // gridX/gridY/volumeReady 由 native 覆写（它与 3D 图实际尺寸是同一份真相）。
            fogParams2 = new float[]
            {
                fogSlices,
                0.5f,                                            // zNear：不用相机 near，前几片太薄没意义
                fogFar,                                          // fogVolumeFar
                3.0f                                              // 近密远疏的分布指数
            },
            fogParams3 = new float[] { 0f, 0f, 0f, fogTile },      // x/y/ready native 覆写；w=tilePx
            fogParams4 = new float[] { fogMinStep, fogMaxSteps, _feature.fogDepthMode, _feature.fogFullRange ? 1f : 0f }   // z=depthMode, w=fullRange
        };

        // Plan B: 两阶段 dispatch（消除 vkQueueWaitIdle）
        // Phase 1: 准备 dispatch 参数（AccessTexture + UBO + DescriptorSet）
        // Phase 2: IssuePluginEvent 将 dispatch 录制进 Unity 的命令缓冲
        TextureArrayManager texArr = mm.TextureArrays;
        VptTrace.Stage("Execute:PrepareDispatch");
        IntPtr callbackPtr = NativeBridge.PrepareDispatch(_outputRT, _gbuffer0, _gbuffer1,
            _diffuseAlbedoRT, _specularAlbedoRT, _specGuideRT, _fogRT,
            texArr != null ? texArr.BaseColorArray : System.IntPtr.Zero,
            texArr != null ? texArr.MetallicSmoothArray : System.IntPtr.Zero,
            texArr != null ? texArr.NormalArray : System.IntPtr.Zero,
            texArr != null ? texArr.EmissiveArray : System.IntPtr.Zero,
            w, h, _fogRT.width, _fogRT.height, ref camData,
            lightCount, Mathf.Max(1, _feature.samplesPerPixel));
        // F8 的临时 Blit/回读属于诊断帧，不计入稳态后处理。
        bool dumpFog = _fogRT != null && (s_FogDumpRequested || Input.GetKeyDown(KeyCode.F8));
        var timing = _timing.Begin(_feature, camera, w, h, useDlssOutput, (int)camData.pad & 7, dumpFog);
        timing.Dispatch(cmd, callbackPtr, NativeBridge.EventPathTrace);

        // ═══ 阶段 1.5：MotionVector + 线性深度（DLSS RR 专用） ═══
        // 读当前帧 GBufferPosDepth + PrevViewProj，输出运动矢量 + 视空间线性深度
        if (cs == null && _feature.dlssEnabled && !_warnedNoMotionVector)
        {
            _warnedNoMotionVector = true;
            Debug.LogWarning("[PathTrace] DLSS 已启用但 motionVectorShader 未赋值（或缺少 MotionVector kernel），" +
                              "将退化为 Bilinear 上采样。");
        }

        if (useDlssOutput)
        {
            VptTrace.Stage("Execute:MotionVector");
            int kernel = _feature.packedReflectionGuide ? _kMotionVectorPacked : _kMotionVector;
            int gx = (w + 7) / 8, gy = (h + 7) / 8;
            cmd.SetComputeIntParam(cs, "ResetHistory", reset ? 1 : 0);
            cmd.SetComputeMatrixParam(cs, "CameraToWorld", camToWorld);
            cmd.SetComputeMatrixParam(cs, "InvProjection", invProj);
            cmd.SetComputeVectorParam(cs, "SampleOffset", new Vector4(jitter.x, -jitter.y, 0, 0));
            cmd.SetComputeTextureParam(cs, kernel, "WorldDeltaDistance", _specGuideRT);
            cmd.SetComputeTextureParam(cs, kernel, "SpecularGuideOut", _reflectionRT);
            if (_feature.packedReflectionGuide)
                cmd.SetComputeTextureParam(cs, kernel, "NormalRough", _gbuffer1);
            cmd.SetComputeIntParam(cs, "Width", w);
            cmd.SetComputeIntParam(cs, "Height", h);
            cmd.SetComputeFloatParam(cs, "FarPlane", camera.farClipPlane);
            cmd.SetComputeMatrixParam(cs, "PrevViewProj", prevViewProj);
            cmd.SetComputeMatrixParam(cs, "CurViewProj", curProj * curView);
            cmd.SetComputeTextureParam(cs, kernel, "GBufferPosDepth", _gbuffer0);
            cmd.SetComputeTextureParam(cs, kernel, "MotionVectorOut", _motionVectorRT);
            cmd.SetComputeTextureParam(cs, kernel, "LinearDepthOut", _linearDepthRT);
            cmd.DispatchCompute(cs, kernel, gx, gy, 1);
        }

        // ══════════════════════════════════════════════════════════════
        //  阶段 2：NGX DLSS RR 重建
        // ══════════════════════════════════════════════════════════════
        if (useDlssOutput)
        {
            // RR: 1spp 噪声 color + linearDepth + normalRough + albedo + 相机矩阵
            VptTrace.Stage("Execute:DLSS-PrepareRRDispatch");
            float[] viewMat = MatrixToFloat16(curView);
            float[] projMat = MatrixToFloat16(curProj);
            IntPtr dlssPtr = NativeBridge.PrepareDLSSRRDispatch(
                _outputRT, _motionVectorRT, _linearDepthRT, _dlssOutputRT,
                _gbuffer1, _diffuseAlbedoRT, _specularAlbedoRT, _reflectionRT,
                w, h, camera.pixelWidth, camera.pixelHeight,
                jitter.x, _feature.legacyJitterY ? -jitter.y : jitter.y, reset ? 1 : 0,
                viewMat, projMat);
            timing.Dispatch(cmd, dlssPtr, NativeBridge.EventDlss);
        }

        // ══════════════════════════════════════════════════════════════
        //  阶段 3：后置段（雾合成、Bloom、Tonemap）或直接上屏
        // ══════════════════════════════════════════════════════════════
        // 雾图数值回读（S2+ 验收用）：按 F8 或 Editor 菜单 "URPPT/雾/回读雾图" 触发，单帧一次。
        if (dumpFog)
        {
            s_FogDumpRequested = false;
            RecordFogDump(cmd);
        }

        RenderTexture presentSource = useDlssOutput ? _dlssOutputRT : _outputRT;
        if (presentSource != null)
        {
            Present(cmd, context, camera, colorTarget, presentSource, jitter, timing, temporal, cameraCut);
            // PostGraph 与直接 Blit 两条路径共用同一终点。
            timing.Mark(cmd, NativeBridge.GpuEvent.Present);
        }

        VptTrace.Stage("Execute:ExecuteCommandBuffer");
        context.ExecuteCommandBuffer(cmd);
        CommandBufferPool.Release(cmd);

        // 回读必须在命令提交之后（否则读到的是上一帧的雾图）
        ReadFogDumpIfReady();

        _timing.Poll();

        // ── 更新上一帧矩阵 ──
        _prevView = curView;
        _prevProj = curProj;
        _hasPrev = useDlssOutput;
        _prevCamera = camera;
        _prevManager = mm;
        _prevSceneRevision = mm.SceneRevision;
        _prevHistoryRevision = _feature.HistoryRevision;
        _prevLegacyY = _feature.legacyJitterY;
        _prevFrame = Time.frameCount;
        _prevPosition = camera.transform.position;
        _prevRotation = camera.transform.rotation;
        _prevFov = camera.fieldOfView;

        VptTrace.Stage("idle");
    }

    // ══════════════════════════════════════════════════════════════
    //  雾图数值回读（验收工具）
    //
    //  为什么需要：S2/S3/S4 的验收判据都是**数值**的（`T=exp(-σt·L)` 误差 ≤1%、
    //  σs 加倍亮度加倍…），Game 视图肉眼判断不了。这里把雾图 blit 到一张 ARGBFloat
    //  临时 RT（保留半精度原值），下一帧回读后把统计量打到 Console。
    //  触发：Play 中按 F8（Game 视图有焦点），或 Editor 菜单 "URPPT/雾/回读雾图"。
    //  代价：一次性 GPU 同步 + 一次 CPU 回读（~0.6M 像素），只在触发的那一帧发生。
    // ══════════════════════════════════════════════════════════════

    private static bool s_FogDumpRequested;
    private bool _fogDumpWaiting;
    private RenderTexture _fogDumpRT;

    /// <summary>请求回读一帧雾图（下一帧执行，结果打到 Console）。</summary>
    public static void RequestFogDump() => s_FogDumpRequested = true;

    private void RecordFogDump(CommandBuffer cmd)
    {
        if (_fogDumpWaiting || _fogRT == null)
            return;

        if (_fogDumpRT == null || _fogDumpRT.width != _fogRT.width || _fogDumpRT.height != _fogRT.height)
        {
            Release(ref _fogDumpRT);
            _fogDumpRT = NewRT(_fogRT.width, _fogRT.height, RenderTextureFormat.ARGBFloat, FilterMode.Point);
        }

        cmd.Blit(_fogRT, _fogDumpRT);
        _fogDumpWaiting = true;
    }

    private void ReadFogDumpIfReady()
    {
        if (!_fogDumpWaiting || _fogDumpRT == null)
            return;
        _fogDumpWaiting = false;

        int w = _fogDumpRT.width;
        int h = _fogDumpRT.height;

        var prevActive = RenderTexture.active;
        Texture2D tex = null;
        try
        {
            RenderTexture.active = _fogDumpRT;
            tex = new Texture2D(w, h, TextureFormat.RGBAFloat, false, true);
            tex.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
            tex.Apply(false);

            Color[] px = tex.GetPixels();

            float minT = float.MaxValue, maxT = float.MinValue, sumT = 0f, maxS = 0f, sumS = 0f;
            int eqOne = 0, ltOne = 0;
            for (int i = 0; i < px.Length; i++)
            {
                float t = px[i].a;
                if (t < minT) minT = t;
                if (t > maxT) maxT = t;
                sumT += t;
                float s = Mathf.Max(px[i].r, Mathf.Max(px[i].g, px[i].b));
                if (s > maxS) maxS = s;
                sumS += s;
                if (t >= 1f - 1e-5f) eqOne++; else ltOne++;
            }
            float meanT = sumT / Mathf.Max(1, px.Length);
            float meanS = sumS / Mathf.Max(1, px.Length);

            // 中心像素 + 中心行 5 个采样点（看单调性/手算校验用）
            int cy = Mathf.Clamp(h / 2, 0, h - 1);
            int cx = Mathf.Clamp(w / 2, 0, w - 1);
            float centerT = px[cy * w + cx].a;
            Color centerPx = px[cy * w + cx];
            float centerS = Mathf.Max(centerPx.r, Mathf.Max(centerPx.g, centerPx.b));

            var sb = new System.Text.StringBuilder(320);
            sb.Append("[FogDump] ").Append(w).Append('x').Append(h).Append(" | T min=")
              .Append(minT.ToString("F5")).Append(" max=").Append(maxT.ToString("F5"))
              .Append(" mean=").Append(meanT.ToString("F5"))
              .Append(" | T==1: ").Append(eqOne).Append(" px, T<1: ").Append(ltOne).Append(" px")
              .Append("\n[FogDump] S max=").Append(maxS.ToString("F6"))
              .Append(" mean=").Append(meanS.ToString("F6"))
              .Append(" | center T=").Append(centerT.ToString("F5"))
              .Append(" center S=").Append(centerS.ToString("F6"))
              .Append(" center rgb=(").Append(centerPx.r.ToString("F4")).Append(", ")
              .Append(centerPx.g.ToString("F4")).Append(", ")
              .Append(centerPx.b.ToString("F4")).Append(')');
            sb.Append("\n[FogDump] 中心行 T(u=.1/.3/.5/.7/.9)=");
            for (int k = 0; k < 5; k++)
            {
                int x = Mathf.Clamp((int)((k + 0.5f) / 5f * w), 0, w - 1);
                if (k > 0) sb.Append(", ");
                sb.Append(px[cy * w + x].a.ToString("F5"));
            }

            // ── 边缘锐利度：相邻像素 T 的最大跳变 ──
            // 判据：解析裁边的最大跳变量级 ≈ σt × (每像素对应的米数)，且**不会**出现
            // 「一个像素里跳 0.3~0.8」这种阶梯（那是低分辨率 marching / 上采样的典型症状）。
            // 注意：雾盒的 T 在盒轮廓处本来就是**连续**的（L→0 ⇒ T→1），
            // 所以指望看到「白→黑」的硬台阶是错的；要验的是「没有任何模糊/阶梯」。
            float maxStep = 0f;
            int stepX = -1, stepY = -1;
            bool stepHorizontal = true;
            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    float t = px[row + x].a;
                    if (x + 1 < w)
                    {
                        float d = Mathf.Abs(px[row + x + 1].a - t);
                        if (d > maxStep) { maxStep = d; stepX = x; stepY = y; stepHorizontal = true; }
                    }
                    if (y + 1 < h)
                    {
                        float d = Mathf.Abs(px[row + x + w].a - t);
                        if (d > maxStep) { maxStep = d; stepX = x; stepY = y; stepHorizontal = false; }
                    }
                }
            }
            sb.Append("\n[FogDump] max|ΔT|=").Append(maxStep.ToString("F5"))
              .Append(" @(").Append(stepX).Append(',').Append(stepY).Append(')')
              .Append(stepHorizontal ? " 横向" : " 纵向")
              .Append(" | 中心行 16 点剖面: ");
            for (int k = 0; k < 16; k++)
            {
                int x = Mathf.Clamp((int)((k + 0.5f) / 16f * w), 0, w - 1);
                if (k > 0) sb.Append(' ');
                sb.Append(px[cy * w + x].a.ToString("F3"));
            }

            Debug.Log(sb.ToString());
        }
        catch (Exception e)
        {
            Debug.LogWarning("[FogDump] 回读失败：" + e.Message);
        }
        finally
        {
            RenderTexture.active = prevActive;
            if (tex != null)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(tex);
                else UnityEngine.Object.DestroyImmediate(tex);
            }
        }
    }

    /// <summary>将 Unity Matrix4x4 转换为行主序 float[16]</summary>
    private static float[] MatrixToFloat16(Matrix4x4 m)
    {
        float[] f = new float[16];
        for (int r = 0; r < 4; r++)
            for (int c = 0; c < 4; c++)
                f[r * 4 + c] = m[r, c];
        return f;
    }

    public override void OnCameraCleanup(CommandBuffer cmd)
    {
    }

    // 仅散射历史使用，独立于 DLSS 的启用状态。
    private int FogSignature()
    {
        var h = new System.HashCode();
        h.Add(FogBoxManager.Instance.UploadedHash);
        h.Add(_feature.fogJitter);
        h.Add(_feature.fogVolumeSlices);
        h.Add(_feature.fogVolumeTilePx);
        h.Add(_feature.fogVolumeFar);
        h.Add(_feature.fogMinStep);
        h.Add(_feature.fogMaxStepsPerSlice);
        h.Add(_feature.fogMaxLights);
        h.Add(_feature.fogDepthMode);
        h.Add(_feature.fogFullRange);
        var lights = LightManager.Instance != null ? LightManager.Instance.Lights : null;
        if (lights != null)
            foreach (var light in lights)
            {
                h.Add(light.positionOrDir);
                h.Add(light.color);
                h.Add(light.range);
                h.Add(light.type);
            }
        return h.ToHashCode();
    }

    // 把前置段的结果交给后置段，图不可用时直接 Blit。
    private void Present(CommandBuffer cmd, ScriptableRenderContext context, Camera camera,
                         RTHandle colorTarget, RenderTexture source, Vector2 jitter, PtGpuTiming.Recorder timing,
                         bool temporal, bool cameraCut)
    {
        if (!PostGraphConfig.Enabled)
        {
            VptTrace.Stage("Execute:BlitDirect");
            cmd.Blit(source, colorTarget);
            return;
        }

        EnsurePostGraph();
        if (_postGraph == null)
        {
            VptTrace.Stage("Execute:BlitDirect");
            cmd.Blit(source, colorTarget);
            return;
        }

        var inputs = new FrameInputs
        {
            Timing = timing,
            Color = source,
            Depth = null,                 // 将来 native 出深度时填
            Fog = _fogRT,                 // 体积雾合成层（输出分辨率，rgb=S, a=T）
            GBuffer0 = _gbuffer0,
            GBuffer1 = _gbuffer1,
            View = camera.worldToCameraMatrix,
            Proj = camera.projectionMatrix,
            PrevViewProj = _prevProj * _prevView,
            Jitter = jitter,
            FrameIndex = Time.frameCount,
            FogDebugMode = _feature.fogEnabled ? _feature.fogDebugMode : 0,
            FogValid = Time.frameCount >= _fogValidFromFrame,
            FogTemporal = temporal,
            FogReset = cameraCut,
            FogFar = _feature.fogVolumeFar >= 1f ? _feature.fogVolumeFar : 80f,
            FogSignature = temporal ? FogSignature() : 0,
        };

        VptTrace.Stage("Execute:PostGraph");
        if (!_loggedFog)
        {
            // Console 直接可见的一次性标记：native 的 "[VPT] PathTrace RT pipeline initialized ..."
            // 走 stderr，只会进 Editor.log / Logs/VPT-trace-native.log，Console 里搜不到。
            // 这条是 C# 侧证据：雾图、合成 pass、全局参数都接上了。
            _loggedFog = true;
            Debug.Log($"[PathTrace] 体积雾合成层：fogRT={(_fogRT != null ? _fogRT.width + "x" + _fogRT.height : "null")}, " +
                      $"enabled={_feature.fogEnabled}, debugMode={_feature.fogDebugMode}, " +
                      $"maxLights={_feature.fogMaxLights}, 雾盒={FogBoxManager.Instance?.UploadedCount ?? 0}, " +
                      $"froxelSlices={_feature.fogVolumeSlices}, froxelFar={_feature.fogVolumeFar}m, " +
                      $"froxelTile={_feature.fogVolumeTilePx}px, fogMinStep={_feature.fogMinStep}m, fogMaxSteps={_feature.fogMaxStepsPerSlice}, " +
                      $"后置段={PostGraphConfig.Enabled}");
        }

        if (!_postGraph.Execute(cmd, context, camera, inputs, colorTarget))
        {
            VptTrace.Stage("Execute:BlitDirectFallback");
            cmd.Blit(source, colorTarget);
        }
        else if (!_loggedPostChain)
        {
            // 拓扑要到第一次 Execute 才编译出来，这里才是能打出资源/pass 清单的时机。
            // 同时写 Console（Debug.Log）与 VptTrace：Console 里能直接看到链上到底有几个 pass
            // （验收雾合成是否真的在链上，比翻 Editor.log 快）。
            _loggedPostChain = true;
            string chain = _postGraph.DumpChain();
            VptTrace.Line(chain);
            Debug.Log(chain);
        }
    }

    /// <summary>延迟创建后置段：材质依赖 shader 导入，放到第一次执行时更稳。</summary>
    private void EnsurePostGraph()
    {
        // 参数资产可能在运行中被换掉（Inspector 拖另一个资产）：拓扑与参数来源都变了，重建整张图。
        var settings = _feature.postGraphSettings != null
            ? _feature.postGraphSettings
            : PostGraphSettings.Default;

        if (_postGraph != null && !ReferenceEquals(settings, _settings))
        {
            VptTrace.Line("PostGraph: settings asset changed, rebuilding graph");
            _postGraph.Dispose();
            _postGraph = null;
        }

        if (_postGraph != null)
            return;

        _settings = settings;

        if (_postGraphMaterials.Tonemap == null)
            _postGraphMaterials.Tonemap = CreatePostMaterial("Hidden/URPPT/PostTonemap", "tonemap");
        if (_postGraphMaterials.Bloom == null)
            _postGraphMaterials.Bloom = CreatePostMaterial("Hidden/URPPT/PostBloom", "bloom");
        if (_postGraphMaterials.FogTemporal == null)
            _postGraphMaterials.FogTemporal = CreatePostMaterial("Hidden/URPPT/PostFogTemporal", "fog temporal");
        if (_postGraphMaterials.FogComposite == null)
            _postGraphMaterials.FogComposite = CreatePostMaterial("Hidden/URPPT/PostFogComposite", "fog composite");

        // 两个 shader 都找不到：图无法产出画面，退回旧的直接 Blit。
        if (_postGraphMaterials.Tonemap == null && _postGraphMaterials.Bloom == null)
            return;

        // 捕获快照：lambda 只在 Rebuild 时执行，这里不希望它读到之后被改的字段。
        var materials = _postGraphMaterials;
        var graphSettings = _settings;
        _postGraph = new PostGraph(
            (b, i) => PostGraphPipeline.Build(b, i, materials, graphSettings),
            () => graphSettings.TopologyHash());

        VptTrace.Line("PostGraph: created (topology compiled on first Execute)");
    }

    private Material CreatePostMaterial(string shaderName, string label)
    {
        Shader shader = Shader.Find(shaderName);
        if (shader == null)
        {
            if (!_warnedMissingPostShader)
            {
                _warnedMissingPostShader = true;
                Debug.LogWarning($"[PathTrace] 后置段已开启，但找不到 {label} shader ({shaderName})；" +
                                 "该 pass 将被跳过。");
            }
            return null;
        }

        return new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
    }

    public void Dispose()
    {
        // 销毁 DLSS feature
        if (_dlssInitialized || _dlssInitPending || _initFailed)
        {
            NativeBridge.VPT_DLSS_Destroy();
            _dlssInitialized = _dlssInitPending = _initFailed = _hasPrev = false;
        }

        if (_postGraph != null)
        {
            _postGraph.Dispose();
            _postGraph = null;
        }

        DestroyPostMaterial(ref _postGraphMaterials.Tonemap);
        DestroyPostMaterial(ref _postGraphMaterials.Bloom);
        DestroyPostMaterial(ref _postGraphMaterials.FogTemporal);
        DestroyPostMaterial(ref _postGraphMaterials.FogComposite);

        _timing.Clear();

        ReleaseRTs();
    }

    // ── 内部工具 ───────────────────────────────────────

    private bool _prevDlssEnabled;          // 跟踪 dlssEnabled 状态变化（切换时重建 RT）
    private int _cachedOutW = -1;            // 全分辨率宽度（DLSS 输出）
    private int _cachedOutH = -1;            // 全分辨率高度（DLSS 输出）
    private int _rtRecreateCount;            // 诊断：RT 重建次数（BUG-004）
    private int _rtReleaseCount;             // 诊断：RT 释放次数（BUG-004）

    // ── DLSS NGX 状态跟踪 ──
    private bool _dlssInitialized = false;
    private int _dlssRenderW = -1;
    private int _dlssRenderH = -1;
    private int _dlssOutW = -1;
    private int _dlssOutH = -1;
    private int _dlssQuality = -1;

    // native 侧延迟创建（CreateFeature 在渲染事件里录制）的中间态
    private bool _dlssInitPending = false;

    // ── 上一帧相机矩阵（DLSS 重投影用） ──
    private Matrix4x4 _prevView;
    private Matrix4x4 _prevProj;

    // ── 后置段（Bloom + Tonemap）──
    private PostGraph _postGraph;
    private PostGraphMaterials _postGraphMaterials;
    private PostGraphSettings _settings;
    private bool _warnedMissingPostShader;
    private bool _loggedPostChain;
    private bool _loggedFog;

    private static void DestroyPostMaterial(ref Material material)
    {
        if (material == null)
            return;

        if (Application.isPlaying)
            UnityEngine.Object.Destroy(material);
        else
            UnityEngine.Object.DestroyImmediate(material);
        material = null;
    }

    private void EnsureRTs(int w, int h, int outW, int outH)
    {
        bool dlssChanged = _prevDlssEnabled != _feature.dlssEnabled
            || _prevPacked != _feature.packedReflectionGuide;
        bool outResChanged = _cachedOutW != outW || _cachedOutH != outH;
        if (_cachedW == w && _cachedH == h && _outputRT != null && !dlssChanged && !outResChanged)
            return;

        // 重建原因记录（只记前 6 次；正常情况下每个 Play 会话只有 1 次）
        _rtRecreateCount++;
        if (_rtRecreateCount <= 6)
            VptTrace.Line($"[RT] recreate #{_rtRecreateCount}: w={w}x{h} out={outW}x{outH} " +
                          $"cached={_cachedW}x{_cachedH}/{_cachedOutW}x{_cachedOutH} " +
                          $"dlssChanged={dlssChanged} outResChanged={outResChanged} rtNull={_outputRT == null}");

        // ⚠ 顺序很重要：必须先 ReleaseRTs()（它会把 _cachedW/_prevDlssEnabled 复位），
        // 再记当前状态。之前是「先记状态 → ReleaseRTs 又把它复位成 false」，
        // 于是 dlssEnabled=true 时下一帧 dlssChanged 又变成 true →
        // **每帧都重建全部 RT**（7 张/帧）→ Unity resource ID 耗尽 → 黑屏（BUG-004）。
        ReleaseRTs();
        _prevDlssEnabled = _feature.dlssEnabled;
        _prevPacked = _feature.packedReflectionGuide;
        _hasPrev = false;

        // DLSS 开启时，最终 Blit 源 RT 使用 Bilinear 以获得平滑上采样；
        // 关闭时使用 Point（与原始行为一致）
        FilterMode rtFilter = _feature.dlssEnabled ? FilterMode.Bilinear : FilterMode.Point;

        _outputRT   = NewRT(w, h, _feature.outputFormat, rtFilter);
        _gbuffer0   = NewRT(w, h, RenderTextureFormat.ARGBFloat);
        _gbuffer1   = NewRT(w, h, RenderTextureFormat.ARGBHalf);
        // DLSS RR albedo G-buffer（无条件创建：native pipeline binding 14/15 的
        // descriptor 必须始终有效，即使 DLSS 关闭也不能为 null）
        _diffuseAlbedoRT  = NewRT(w, h, RenderTextureFormat.ARGBHalf);
        _specularAlbedoRT = NewRT(w, h, RenderTextureFormat.ARGBHalf);
        // RR specular guide：同样无条件创建 —— PT shader 的 binding 18 描述符必须始终有效，
        // 即使 DLSS 关闭也不能为 null（与上面两张 albedo 图同样的理由）。
        _specGuideRT = NewRT(w, h, RenderTextureFormat.ARGBHalf);
        // ── 体积雾（输出分辨率，Bilinear，UAV）──
        // 固定按**输出分辨率**创建：雾是 RR 之后的全分辨率解析合成层，没有上采样（方案 §4.7）。
        // 无条件创建：native binding 19 的 descriptor 必须始终有效，即使关雾也不能为 null。
        _fogRT = NewRT(outW, outH, RenderTextureFormat.ARGBHalf, FilterMode.Bilinear);
        // 新 RT 内容未定义（实测 0）→ 合成前几帧先透传，避免开局闪黑（见 FogWarmupFrames）
        _fogValidFromFrame = Time.frameCount + FogWarmupFrames;

        // ── DLSS 专用 RT ──
        if (_feature.dlssEnabled)
        {
            _reflectionRT = NewRT(w, h, _prevPacked ? RenderTextureFormat.ARGBHalf : RenderTextureFormat.RFloat);
            _motionVectorRT = NewRT(w, h, RenderTextureFormat.RGFloat);   // 低分辨率运动矢量
            _linearDepthRT  = NewRT(w, h, RenderTextureFormat.RFloat);     // 低分辨率视空间线性距离（RR 用）
            _dlssOutputRT   = NewRT(outW, outH, RenderTextureFormat.ARGBHalf, FilterMode.Bilinear);  // 全分辨率 NGX 输出
        }

        _cachedW = w;
        _cachedH = h;
        _cachedOutW = outW;
        _cachedOutH = outH;
    }

    private static RenderTexture NewRT(int w, int h, RenderTextureFormat fmt,
                                       FilterMode filter = FilterMode.Point)
    {
        var rt = new RenderTexture(w, h, 0, fmt)
        {
            enableRandomWrite = true,
            antiAliasing = 1,
            filterMode = filter,
            useMipMap = false,
            autoGenerateMips = false
        };
        rt.Create();
        return rt;
    }

    private void ReleaseRTs()
    {
        _rtReleaseCount++;
        if (_rtReleaseCount <= 6)
            VptTrace.Line($"[RT] ReleaseRTs #{_rtReleaseCount}");

        Release(ref _outputRT);
        Release(ref _gbuffer0);
        Release(ref _gbuffer1);
        Release(ref _diffuseAlbedoRT);
        Release(ref _specularAlbedoRT);
        Release(ref _specGuideRT);
        Release(ref _reflectionRT);
        Release(ref _fogRT);
        Release(ref _fogDumpRT);
        // ── DLSS ──
        Release(ref _motionVectorRT);
        Release(ref _linearDepthRT);
        Release(ref _dlssOutputRT);
        _cachedW = -1;
        _cachedH = -1;
        _cachedOutW = -1;
        _cachedOutH = -1;
        // ⚠ 这里**不能**复位 _prevDlssEnabled：ReleaseRTs 由 EnsureRTs 在重建前调用，
        // 复位会让 EnsureRTs 里的 dlssChanged 判定永远为 true → 每帧重建 RT → 耗尽 Unity
        // resource ID（黑屏，BUG-004）。DLSS 开关变化本来就由 EnsureRTs 的
        // `_prevDlssEnabled != _feature.dlssEnabled` 判定，不需要在这里掺一脚。
    }

    private static void Release(ref RenderTexture rt)
    {
        if (rt != null) { rt.Release(); rt = null; }
    }
}

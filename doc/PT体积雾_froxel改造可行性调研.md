# PT 体积雾：ray marching → froxel 改造调研（v2）

> **v2 前提（2026-12-02 更新，覆盖 v1）**：
> 1. **不需要硬盒边界** —— 雾盒边界允许在 1 个 froxel 内软化，不再把「盒边是一条锐利直线」当验收项；
> 2. **T 保留解析法** —— 逐像素用 `exp(-Σσt·L)`，与今天的代码完全一致，不从体积取；
> 3. **S 走 froxel** —— 把「沿视线的入散射积分」烘进 3D 体积，逐像素只按表面深度取一次。
>
> 因此上一版（v1）的推荐（为保硬边而做「froxel 光照注入 + 逐像素积分」）**不再是首选**；v1 的现状梳理、网格定义、RR 边界、改动清单沿用。本文覆盖 v1 的结论，v1 的「局部量 + 逐像素积分」作为 froxel 内部的替代 resolve 保留在 §4.3。
>
> 口径：输出 **1025×577**（DLSS RR Balanced 1.7×，渲染 602×339），`maxDepth=4, spp=1`；16 盒上限、`fogMaxLights=4`。
> **2026-12-02 修正：S 的积累方式**。第一版把 S 做成「每列从相机到切片的累计量」（integrate 前缀和 + resolve 单采），
> 实测相机旋转时光柱会扭曲：累计量是沿**列中心射线**积出来的，相邻列之间线性插值 ≠ 沿像素自己射线的积分；
> 视角一转，列的采样图案跟着转，插值误差就表现为光柱「拧」。已改为：
> **体积只存局部 `Ls`/`σt`，resolve 逐像素沿自己的射线做 8~maxTaps tap 积分**（τ 解析，maxTaps 默认 128）。
> `fogIntegrateRgen` 保留但不再 dispatch。下面 §5.3~§5.5 的累计量描述是旧版，以本节和 §5.3b 为准。
>
> **本期完全替代 marching**：`fogRgen` 的步进循环、`fogStepSize`、`MAX_FOG_STEPS`、`BoxExitDistance` 一并删除，不保留运行时开关/回退；T 的解析代码搬进 resolve。froxel 的 Inspector 暴露 `fogVolumeTilePx`（XY tile，默认 8）、`fogVolumeSlices`（3D 深度分辨率，默认 64）与 `fogVolumeFar`（最远距离，默认 80 m）。
> **状态（2026-12-02）**：**已实现并编译通过**（SPV 95248 B / DLL 295936 B）；Unity Play 内的画面与性能验收待做，见 §12。
> 本文只做设计记录，**未实测**；数字除代码引用外均为推算。
>
> **2026-12-03 再改：切回「累计量 + 片内步进」（v3，当前实现）**。对照另一台机器上已验证的实现，改为：
> - **`fogMarchRgen`（2D raygen，每列一线程）**：逐 slice 求「该片 ∩ 雾盒」的有效 `span`，
>   按 `clamp(ceil(span / minStep), 1, maxStepsPerSlice)` 在片内做完整 marching（每步都算
>   介质 + 每灯阴影透射 + 光侧光深），边步进边做 `S/T` 前缀累计，texel 写「到该片后边界」
>   的累计量；不在盒内的片 0 步，直接复制上一片。
> - **`fogRgen`（resolve）**：只在表面深度**单采一次**累计 S（含半片偏移）+ 解析 T。
> - 列终点取 tile 内**最大** hitT（一列覆盖 8×8 像素、没有唯一深度；取 max 才对所有像素安全），
>   截断点之后的所有片写同一个 S（尾部复制），保证三线性采样不越界。
> - `fogInjectRgen` / `fogIntegrateRgen` 两个入口**已删除**：SBT 8 group → 7 group、4 raygen → 3 raygen。
> - Inspector：`fogResolveMaxTaps` 退役，换成 `fogMinStep`（默认 0.5 m）与 `fogMaxStepsPerSlice`（默认 8）。
>
> §5.3b 的「累计量跨列插值会扭曲」是**旧版**（每片只取 1 个 `Ls` + 单采）的实测结论；v3 的差别是
> 片内多次 marching，每片积分精度不再受切片厚度限制。这次没有留运行时回退开关（与工程约定一致）。

---

## 0. 结论速览

1. **可以：T 与 S 解耦。** T 继续用今天的解析式（逐像素段裁剪 + `exp(-ΣσtL)`）；S 由 froxel 体积承担。合成仍然是 `C_out = C_rr·T + S`，RR 与 PostGraph 一行不改。

   **完全替代**：不保留 marching 的回退开关。`fogRgen` 的步进循环、`fogStepSize`、`MAX_FOG_STEPS`、`BoxExitDistance` 和逐歩 `T_light` 全部删除；T 的段裁剪代码原样搬进 resolve。

2. **froxel 负责的 S 是「局部量 + 逐像素积分」，不是「每列累计量」。** 三趟 pass：
   - **inject**：每个 froxel 求介质 + 每盏灯的可见性/光侧光深 → 写「每米入散射」`Ls` 与 `σt`；
   - **resolve**：每像素沿自己的射线积分 `S = ∫ Ls(t)·exp(-τ(t)) dt`（τ 解析），同时算 `T`，输出今天的 2D `(S,T)`；
   - **composite**（已有）：`C_rr·T + S` → Bloom → Tonemap。
   - `integrate` 前缀和**不再 dispatch**（累计量会让光柱随视角扭曲，见开头修正）。

3. **「一条线的 3D 纹理像素值累加」这个理解对，但累加必须发生在 resolve、沿像素自己的射线**：froxel 的 (u,v) 列是固定的，深度方向就是这条线；把 `Ls` 沿这条线积分。**不要**把「每列积分好的累计量」再跨列插值——那正是第一版光柱随视角扭曲的原因。

4. **代价只在 S**：xy 按 8 px、z 按 64 片量化，S 的边界/阴影细节降到 froxel 分辨率；**T 不受 S 的量化影响**（仍精确、仍可手算校验、仍逐像素），唯一变化是多了 `fogVolumeFar` 的远截断。彩窗/光柱细节会降 1~2 档，这是 froxel 的固有取舍，不是实现 bug。**超出 `fogVolumeFar` 的雾不渲染**：T 只积到 `tFar`、S 取到 `w=1`；盒完全在 `tFar` 之外 → `T=1、S=0`。

5. **性能**：注入射线从「像素 × 步数 × 灯数」（整屏深盒 4 灯推算 ~4×10⁸ 条/帧）降到「froxel × 灯数」（同场景 ~2.4×10⁶ 条/帧，推算），降 1~2 个数量级；integrate 是 59 万次切片步进（可忽略）；resolve 从 v1 的 8~16 tap 降到 **1 次采样**。

6. **仍然先测量。** 实现方案 S0 被跳过，雾耗时至今并在 `[PT-GPU]`「路径追踪」段里。没测出「雾占 PT 段多少 %」之前不做实现（§6.4）。

---

## 1. 现状梳理

> 本节描述的是**改造前**的实现，用于对照；改造完成后 §1.2 的步进循环、§1.4 的成本模型都不再存在（marching 代码删除，见 §8.2）。

### 1.1 一帧的数据流（雾相关）

```
Game Camera（cullingMask=0）
 └─ PathTraceRenderPass.Execute  [AfterRenderingPostProcessing]
     ① 场景同步：实例变换 → TLAS、骨骼 → BLAS/蒙皮
     ② FogBoxManager.RefreshAndUpload()        // 16×64B → host-visible SSBO
     ③ PrepareDispatch(... fogRT ...) + IssuePluginEvent(EventPathTrace)
        └─ native RenderCallback（同一个 VkCommandBuffer）：
             barrier 7 图 → GENERAL
             TraceRays#1  rgenMain    extent = 渲染分辨率  → output/gbuffer0/gbuffer1/albedo/specGuide
             RAW barrier（gbuffer0：PT 写 → 雾读）
             TraceRays#2  fogRgen     extent = **输出分辨率**（1025×577）→ fogRT (S,T)
             barrier 7 图 → SHADER_READ_ONLY
     ④ MotionVector compute（GBuffer → MV + LinearDepth，渲染分辨率）
     ⑤ IssuePluginEvent(EventDlss) → NGX DLSS RR：
            outputRT（1spp 噪声辐射）+ MV + LinearDepth + normalRough + albedo 分解 + specGuide
            → dlssOutputRT（输出分辨率，已降噪+超分）
     ⑥ PostGraph：Import(Color=dlssOutput, Fog=fogRT)
            → FogComposite  C_out = C_rr·T + S
            → Bloom → Tonemap → Present
```

三条硬约束（实现方案 §1.2、§5.4）：

| 约束 | 原因 |
|---|---|
| 雾必须在 **RR 之后**合成 | RR 的输入分布是 PT 原始 radiance；雾是解析无噪层，不能喂降噪器 |
| 雾必须有**独立 raygen / 独立 TraceRays** | 雾图是输出分辨率，`rgenMain` 的 extent 是渲染分辨率 |
| 雾 pass **每帧无条件执行**，关雾写 `(0,0,0,1)` | 恒等性由数据保证，避免读到未初始化/上一帧的雾图；`FogWarmupFrames=8` 只负责 RT 刚重建的头几帧 |

### 1.2 现状的数学

> 本文的「ray marching」指 `fogRgen` 内沿视线对**雾盒**的散射 marching；PT 主循环里玻璃介质的距离采样（`pt.slang` 的 `isInsideVolume` / `volumeSigma`）不在本次范围。下文的「RR 输出」= `dlssOutputRT` 经 PostGraph `Import` 后的 `Color`。

对每个**输出分辨率**像素的相机射线 `O + t·D`（`D` 归一化，`t` 单位米）：

```
逐盒（i < boxCount）：
  [t0, t1] = slab(O, D, boxMin, boxMax)
  s0 = max(t0, 0)                       // 不用 near：0.3 m 的雾也是真实存在的
  s1 = min(t1, tEnd)                    // tEnd = gbuffer0.w（首命中距离），miss → farPlane
  L  = s1 - s0
  τ += σt_i · L                          // T 对多盒是精确的（消光可加）；S 的逐盒独立积分才是 S6 的近似
  T   = exp(-τ)                          // 输出 alpha

  对每盏灯（≤ fogMaxLights）沿 [s0, s1] marching（步长 fogStepSize，上限 1024 步）：
    w      = exp(-σt_i·(t - s0)) · h     // 相机侧透射 × 步长
    vis    = traceShadowTransmission(P, toL, maxT)   // 复用玻璃/彩窗透射
    Tlight = exp(-σt_i · tExit)          // 光侧光深（方向光：到盒出口；点光：到光源）
    phase  = HG(dot(toL, D), g)
    S     += σs_i · vis · Tlight · phase · Lcolor(t) · w
```

对应代码：

| 环节 | 位置 |
|---|---|
| 段裁剪 `RayBoxInterval` | `NativePlugin/shaders/pt.slang:437-448` |
| 光侧光深 `BoxExitDistance` | `pt.slang:489-496` |
| 相函数 `HGPhase` | `pt.slang:479-484` |
| 深度重采样 `FetchHitT`（gbuffer0.w 双线性） | `pt.slang:455-474` |
| 雾 raygen `fogRgen` | `pt.slang:498-697` |
| 打包 `fogImg = float4(S, T)` | `pt.slang:694-696` |
| 阴影透射 `traceShadowTransmission` | `pt_common.slang:675-696` |
| 雾盒结构 / MAX | `pt_common.slang:171-191`（16 盒、`MAX_FOG_STEPS=1024`） |
| UBO 参数 | `pt_common.slang:93-107`（`fogParams` @208、`fogParams2` @224） |
| 第二次 TraceRays + RAW barrier | `NativePlugin/src/vpt_dispatch.cpp:1343-1384` |
| 21 bindings / 2 条 raygen 记录 | `vpt_dispatch.cpp:214-...`、`NativePlugin/src/vpt_rt.h:65-83` |
| 盒收集/上传 | `Assets/Scripts/FogBoxManager.cs`、`Assets/Scripts/PtFogBox.cs` |
| 合成层 | `Assets/Shaders/PostFogComposite.shader`、`Passes/FogCompositePass.cs` |
| 后置链位置 | `Assets/Scripts/Rendering/PostGraph/PostGraphPipeline.cs:30-42` |
| 雾图分配（输出分辨率） | `Assets/Scripts/PathTraceRendererFeature.cs:1134-1139` |

### 1.3 历史：为什么当初必须是「逐像素 marching」

两条被实测推翻的捷径：

1. **「每盏灯段中点一条射线」**（实现方案 §4.3 原文）：影子随相机游移、彩窗纹理像贴在盒面上的投影。改成**沿段 marching** 后才验收通过。
2. **A（τ 截断）+ C（几何递增步长）**（实现方案 §14.6）：跑通了但观感不佳，同日回退；疑点是「采样点间距随距离增大 → 相机移动时远段采样图案漂移」。

这两条说明的是：**可见性有空间结构，采样图案要稳**。froxel 的列/切片固定在视空间，满足「稳」；它牺牲的是分辨率。既然 v2 明确不要求硬盒边界，那么「S 用 froxel 的低分辨率」是可以接受的，这正是本文的前提。

### 1.4 成本模型（现状）

```
rays = Σ_像素 [ 盒覆盖该像素 ? Σ_盒 Σ_灯 ceil(L / fogStepSize) : 0 ]
```

| 场景（推算） | 盒内像素 | 段长 L | 步数 | 灯 | 阴影射线/帧 |
|---|---|---|---|---|---|
| 光柱，1 方向光，盒占屏 30% | 177k | 10 m | 40 | 1 | 7.1M |
| 同上 + 3 点光 | 177k | 10 m | 40 | 4 | **28.3M** |
| 整屏盒，4 灯 | 591k | 10 m | 40 | 4 | **94.6M** |
| 深盒 45 m，整屏，4 灯 | 591k | 45 m | 180 | 4 | **425M** |

> **实现方案 §8.2 的「1 条射线/像素/灯」是 S3 改 marching 之前的数字，已过期。** 现在每像素是 `步数 × 灯数` 条。本文按当前代码重算。
>
> 作为参照，主 PT 整帧约 `182k 像素 × (1 + 弹射 + NEE) ≈ 1M` 条混合射线。雾在最坏配置下可以是主 PT 的 **100~400 倍**；盒覆盖小的场景可能只有几倍。**这个跨度就是必须先测量的原因。**

雾的耗时目前被并在 `[PT-GPU]` 的「路径追踪」段（`vpt_gpu_timer.h`：PT 回调只有 4 个 Mark，雾在最后一个区间内）。`kMarks=8` 有余量、C# `GpuStageCount=7` 也有位置，加一段「雾」可行（§6.4）。

---

## 2. froxel 与网格

### 2.1 froxel 的三趟 pass

froxel = frustum + voxel：把视锥按「屏幕 tile × 深度切片」切成 3D 网格，把体渲染的光照算在低分辨率网格里，合成时按像素深度查表。

| Pass | 做什么 | 分辨率 | 本工程对应 |
|---|---|---|---|
| ① Inject（介质 + 光照） | 每个 froxel 求 σt/σs、每盏灯的可见性与光侧光深，写「每米入散射」 | 3D 网格 | **新增** raygen（要 TraceRay，只能 raygen） |
| ② Integrate（沿 z 前缀积分） | 每个 (x,y) 列从近到远累积 S、T | 3D 网格 | **新增**；v2 推荐需要它（S 累计） |
| ③ Composite | 每像素按深度查 3D → `C·T + S` | 屏幕 | 已有 `FogComposite`；v2 前面多一个 resolve（取 S + 解析 T） |

UE 的实现是 `InitializeVolumeAttributes → LightScattering → FinalIntegration`，最后 `Texture3DSampleLevel(IntegratedLightScattering, ...)` 在 composite 里查表（[UE5 体素雾分析](https://zhuanlan.zhihu.com/p/657402455)、[UE 论坛片段](https://forums.unrealengine.com/t/horizontal-lines-on-local-fog-from-far-away/2835882/4)）；Unity 官方 `VolumetricLighting` 示例同样是「两趟 compute + 一张 volume texture + composite」（[Unity VolumetricLighting](https://github.com/Unity-Technologies/VolumetricLighting)）。

**v2 的关键点**：UE 的 `IntegratedLightScattering` 就是「累计量」——每片存的是**相机到该片**的积分，所以 composite 每像素只采一次。这与第 3 问的直觉一致。

### 2.2 网格参数（按 1025×577）

**xy**：每 `tile` 像素一列。

```
gridX = ceil(outW / tilePx),  gridY = ceil(outH / tilePx)
```

`tilePx=8` → `129×73`（代码按 `ceil(out/8)` 取；为对齐方便可取 `128×72`，每列 8.01 px）。本文表格统一用 **128×72** 估算，与实际 129×73 差约 2%，不影响结论。`tilePx` 已暴露到 Inspector（`fogVolumeTilePx`，2~16）：4 = XY 各 2 倍分辨率（射线/显存约 ×4），2 = XY 各 4 倍（×16）。

**z**：近密远疏，用「平移指数」（纯几何在 `near=0.3` 时前几片薄到 0.03 m，全是浪费）：

```
s(f)   = (f + 0.5) / gridZ                       // 切片中心，0..1
z(s)   = zNear + (zFar - zNear) · (e^{k·s} − 1) / (e^k − 1)
s(z)   = ln(1 + (z − zNear)·(e^k − 1)/(zFar − zNear)) / k      // 反查，clamp 到 [0,1]
```

- `z` 是**视空间深度**（`clip.w`，即 Unity `_linearDepthRT` 的语义），不是射线距离 `t`；换算 `viewZ = t · dot(D, cameraForward)`。
- 建议初值：`zNear=0.5 m`、`zFar=80 m`（Inspector `fogVolumeFar`）、`k=3`、`gridZ=64`（Inspector `fogVolumeSlices`）。首片厚 ≈ 0.20 m，末片厚 ≈ 3.9 m（推算）。
- `fogVolumeFar` 是**渲染距离上限**：体积只到 `zFar=fogVolumeFar`，resolve 的 T 也只积到对应射线段 `tFar`；超出部分按无雾处理（`T=1、S=0`）。盒远角超过它时 C# 限频告警。v2 用固定参数，不做「按盒自动推」。

**规模**（128×72×64）：

| 项 | 值 |
|---|---|
| froxel 数 | 589,824 |
| 格式 | `RGBA16F`（inject 后：rgb = 每米入散射 `Ls`，a = σt；integrate 后：rgb = 累计 S，a = 累计 T） |
| 显存 | 4.7 MB（原地积分；双缓冲则 9.4 MB） |
| 注入阴影射线（4 灯、整屏盒） | 2.36M（推算） |
| integrate 切片步进 | 9,216 列 × 64 片 ≈ 59 万次（推算） |

### 2.3 现状 → froxel 的逐项映射

| 现状 | froxel（v2） | 说明 |
|---|---|---|
| 每像素 slab 裁剪出 `[s0,s1]` | **保留**（只为算 T） | T 仍逐像素解析 |
| `T = exp(-Σσt·L)` | **保留，原样** | 不从体积取 T |
| 每步 1 条 `traceShadowTransmission` | **搬到 inject**：每 froxel 每灯 1 条 | 最贵的一项，降 1~2 个数量级 |
| 每步 `T_light` | **搬到 inject**：逐 froxel、多盒光深叠加 | 同时修掉「多盒光深只算一个盒」的隐含近似 |
| 每步 `HG(dot(toL,D), g)` | **搬到 inject**：用该列的视方向烘进体积 | 同一列内视方向近似恒定 |
| 每步 `exp(-σt·(t−s0))` 权重 | **搬到 integrate**：逐列前缀积分 | 这就是「一条线的累加」 |
| 逐像素对 S 的 marching | **删除**；resolve 只按 `tEnd` 取一次累计 S | 前提是体积存累计量 |
| 输出 `rgba16f (S,T)` @输出分辨率 | **保留** | 合成端零改动 |

### 2.4 froxel 顺带解决/改变的事

| 现状问题 | froxel 后 |
|---|---|
| 重叠盒按 τ 相加、散射逐盒独立积分（S6 未做） | 体积里 σt 与 σs 直接相加，光侧光深也按多盒叠加 → **天然正确**（单次散射、共同可见性假设下） |
| 逐像素 1024 步上限 + 步长欠积分 | 不存在「步数」概念；精度由 froxel 分辨率和切片数决定 |
| 每盏灯都要整段 marching | 灯只影响 inject；resolve 与灯数无关 |
| 全局高度雾（实现方案明确放弃） | 介质注入里加 `σt = σt0·exp(-(y-y0)/H)` 几乎免费 |

---

## 3. 可行性判定（v2）

### 3.1 可行的部分

| 维度 | 判定 | 依据 |
|---|---|---|
| 注入需要 TraceRay | ✅ | RT pipeline 已有 6 group、2 条 raygen 记录；加 2 条（inject / integrate），resolve 复用现有 fog raygen（`vpt_rt.h`） |
| 3D UAV + 线性采样 | ✅ | 桌面 Vulkan 对 `R16G16B16A16_SFLOAT` 的 3D storage/linear 支持是标配；插件已有 image/view/sampler 全套代码 |
| inject→integrate→resolve 的 barrier | ✅ | 与现有 GENERAL→GENERAL RAW barrier 同款（`vpt_dispatch.cpp:1354-1372`） |
| 逐帧重建、无历史 | ✅ | 与现状一致：无 TAA/无时间累积，拖动盒/灯/物体当帧生效 |
| RR 兼容 | ✅ **零影响** | 雾仍只出现在 `fogRT`；`outputRT` / guide / albedo / MV 不动 |
| PostGraph 兼容 | ✅ **零改动** | 只要求 `fogRT` 仍是「输出分辨率 + (S,T)」 |
| T 解析法保留 | ✅ **代码复用** | 段裁剪 + `exp` 原样搬进 resolve；marching 循环 / `BoxExitDistance` / `MAX_FOG_STEPS` 删除，无运行时回退 |
| 完全替代 marching | ✅ | 删除 `fogStepSize` 与步进循环；`fogParams2` 改存 froxel 参数 |
| 计算管线（可选，integrate 用 compute） | ✅ | 蒙皮已有 `vkCreateComputePipelines` 先例（`vpt_scene.cpp:1044`） |

### 3.2 取舍（无硬边前提下的唯一损失）

| 项 | 现状 | froxel 后 | 影响 |
|---|---|---|---|
| S 的角度分辨率 | 逐像素 × 0.25 m | 8×8 px tile | 光柱边缘/彩窗纹理细节降 1~2 档 |
| S 的深度分辨率 | 0.25 m | 64 片（近 0.20 m，远 ~3.9 m） | 远处影子边界在深度方向变糊；切片固定视空间，不会游移 |
| S 的盒边界 | 解析直线 | 边缘 ~1 froxel 的软化 | **v2 明确接受**（前提 1） |
| T | 解析 | **解析（不变）** | 盒边、手算校验、`debugMode=1` 全部不变 |
| 相位精度 | 逐像素 | 每列烘一次 | 宽 FOV 下 tile 内角度差 < 0.5°，可忽略 |
| 点光近场 | 逐像素 1/d² | 每 froxel 1/d² | 极近光源（<1 m）会偏 |

### 3.3 验收清单的调整

| 原验收项 | v2 判定 |
|---|---|
| #2 `T` 与手算 `exp(-σtL)` 误差 ≤1% | ✅ 保留（T 仍解析，数学与代码都没变，只是搬到 resolve） |
| #3 盒边界是一条锐利直线 | ❌ **本条作废**（v2 前提：不要求硬边） |
| #4/#5 光柱随太阳/彩窗颜色变化 | ⚠️ 方向/颜色正确，但彩窗纹理被 8 px 模糊 |
| #7 逐灯开关 | ✅（inject 里逐灯累加） |
| #9 静止 60 帧无闪烁 | ✅（无历史、逐帧重建） |

> 结论：v2 下没有「与验收标准不兼容」的硬冲突；唯一的实质代价是 **S 的细节档位**。

### 3.4 RR 层面：零新风险

RR 的输入是 `_outputRT`（纯 PT radiance）+ MV + LinearDepth + normalRough + albedo 分解 + specGuide。froxel 只新增：

- 一张 native 私有的 3D 图（RR 看不到）；
- 注入 + 积分 + resolve（只写 3D 图 / `fogRT`）；
- `fogRT` 的内容来源变化，**格式、分辨率、语义、写入时机都不变**。

所以 RR 行为逐帧等价（只要 `fogRT` 仍在 PT event 内写完、仍在 barrier 2 里转成 SHADER_READ_ONLY）。与「把雾塞进 `rgenMain`」有本质区别。

### 3.5 判定结论

- **可行**：T 解析、S 走 froxel、合成契约不变。
- **值得做的前提**：实测雾是 PT 段的主要成本（建议门槛：雾 ≥ PT 段 15~20%，或总帧 ≥ 10%）。
- **不值得做的情况**：雾盒只占屏 10% 以下、段长 < 5 m（当前 marching 只有几百万条射线）。

---

## 4. 方案

### 4.1 先定一个关键选择：S 存「局部值」还是「累计值」

| | 局部量（v1 的 B） | **累计量（v2 推荐）** |
|---|---|---|
| inject 写 | `Ls`（每米入散射）、`σt` | 同左 |
| 额外的 integrate | 不需要 | 每列前缀积分，写累计 `S`、`T` |
| resolve | 逐像素 8~16 tap 再积分，用解析 τ 加权 | **1 次采样**（表面深度处）+ 解析 T |
| 任意深度的 S 精度 | 高（连续积分） | z 切片量化（64 片），半片偏差可修正（§5.5） |
| 成本 | resolve 贵 | integrate 一次（59 万步，可忽略），resolve 便宜 |
| 适合 | 需要逐像素深度精度 | **不需要硬边、S 低频（本工程 v2）** |

**v2 选累计量**：既然不要求硬盒边界，就没有必要为了「边界/深度精度」付逐像素积分的钱。你描述的「一条线的 3D 纹理像素值累加」正是累计量方案——累加在 integrate 里做一次，per-pixel 只取「线到表面为止」的值。

### 4.2 推荐形态：T 解析 + S 累计 froxel

**数据流**：

```
inject（3D extent = gridXYZ）：
    每个 froxel：σt/σs/albedo/g + 每灯 vis、T_light → 写局部 Ls（每米入散射）、σt
resolve（输出分辨率）：
    逐像素：解析 T + 段区间；S = ∫ Ls(t)·exp(-τ(t)) dt（8~maxTaps tap）→ 写 fogRT (S,T)
composite（已有）：
    C_out = C_rr·T + S → Bloom → Tonemap
```

**为什么这样最合适**：

1. T 完全解析 → 吸收精度、手算校验、盒边（T 通道）都不变；
2. S 的积分沿**像素自己的射线**，和 marching 一样钉在世界里；局部 `Ls` 跨列插值只造成局部模糊，不会把光柱拧弯；
3. 重叠盒天然正确（σt/σs 相加）；
4. integrate 前缀和不再 dispatch（累计量跨列插值会随视角扭曲，见 §5.3b）。

**代价**：S 的 xy/z 量化（§3.2）+ resolve 的 8~maxTaps tap。

### 4.3 当前实现：T 解析 + S 局部量 + 逐像素积分

这就是现在代码里的做法（取代 §4.2 早期版本的「累计量 + 单采」）：

- 体积只存 `Ls`、`σt`，**不做 integrate**；
- resolve 逐像素在 `[tMed0, tMed1]` 上做 8~maxTaps tap 积分，权重用解析 τ。

优点：任意深度连续、光柱随视角稳定（积分沿像素射线）；缺点：resolve 比单采贵。累计量方案（§4.2/§5.3）已因视角扭曲弃用，`fogIntegrateRgen` 保留但不 dispatch。

### 4.4 不推荐：T 也从体积取

体积的 T 是低分辨率、被三线性插值的；用它替代解析 T 会丢掉：

- 手算校验（#2）和 `debugMode=1` 的精确性；
- 盒边界处吸收的锐利（虽然 v2 不要求硬边，但 T 是免费的）；
- 浓雾时远端 T 的动态范围（16F 的累计 T 在 64 片后可能接近下限）。

T 解析只多 16 次 slab + 1 次 `exp`，没有理由放弃。

### 4.5 形态对比

| 维度 | 现状 marching | v1 的 B（局部+逐像素） | **v2 推荐（累计+单采）** | T 也从体积 |
|---|---|---|---|---|
| 注入射线/帧（整屏 4 灯，推算） | 94.6M / 425M | 2.36M | 2.36M | 2.36M |
| 额外 pass | — | 无 | integrate（59 万步） | integrate |
| resolve | 逐像素 marching | 8~16 tap | **1 次采样** | 1 次采样 |
| T 精度 | 解析 | 解析 | **解析** | 低分辨率 |
| S 深度精度 | 0.25 m | 连续 | 64 片 | 64 片 |
| 盒边（T） | 锐利 | 锐利 | 锐利 | 软 |
| S 盒边 | 锐利 | 锐利 | ~1 froxel 软 | 软 |
| 手算 T 校验 | ✅ | ✅ | ✅ | ❌ |
| 改动面 | — | 中 | 中（多一个 integrate） | 中 |

---

## 5. 3D 纹理怎么叠加回场景（重点）

### 5.1 先厘清映射：像素 → 一列 froxel → 深度 → 采样

froxel 是**视锥对齐**的：第 (u,v) 列对应屏幕上一块固定 tile，所有穿过这列的相机射线在整条路径上都在同一列（这正是 frustum-aligned 的定义）。所以：

```
屏幕像素 (x,y)
   │  uv = (x+0.5, y+0.5)/输出分辨率
   ▼
froxel 列 (u,v)  —— 固定，不随深度变
   │
   ├── w=0    z=zNear
   ├── w=s(b1)  ── slice 0 ──►  累计 S(b1), T(b1)
   ├── w=s(b2)  ── slice 1 ──►  累计 S(b2), T(b2)
   │    ...
   ├── w=s(bN)  ── slice N-1 ──► 累计 S(bN), T(bN)
   │
   └── 表面深度 tEnd ──► w_end = s(viewZ(tEnd))
                          └─► 在体积里插值取 S_cum(w_end)
```

**per-pixel 只做一件事**：在 `w_end` 处取「这一列从相机累计到表面」的 S。累加不是在这里做的，而是在 §5.3 的 integrate 里按列做一次。

### 5.2 为什么「表面深度处的一个局部值」是错的

如果体积里存的是**局部量**（每米入散射 `Ls`），那么 `Ls(w_end)` 只代表表面那一小段雾的散射强度，把它直接当 S 用会：

- 丢掉相机到表面之间的所有雾（整根光柱消失，只剩表面上一个点）；
- 单位也不对（`Ls` 是 radiance/m，S 是 radiance）。

所以两种正确做法只能选一个：

1. **体积存局部量** → per-pixel 必须沿 `w` 再积分一次（v1 的 B / §4.3）；
2. **体积存累计量** → 累积在 integrate 里做掉，per-pixel 一次采样就够（v2 推荐）。

你说的「一条线的 3D 纹理像素值累加」是第 2 种：**累加确实存在，只是发生在体积构建阶段，而不是合成阶段。**

### 5.3 integrate：每列的前缀积分

定义（对第 (u,v) 列）：

- 切片边界 `b_i = z(i/N)`，`i=0..N`；`b_0=zNear`、`b_N=zFar`；
- 该列的射线方向 `D`（由 uv 反投影得到，无 jitter），`cosθ = dot(D, cameraForward)`；
- 射线穿过第 i 片的长度 `Δt_i = (b_{i+1} − b_i) / cosθ`（米）；
- inject 写下的局部量：`Ls_i`（radiance/m，沿射线方向）、`σt_i`（1/m）。

从前到后（front-to-back）：

```
S_0 = 0,  T_0 = 1
for i = 0 .. N-1:
    S_{i+1} = S_i + T_i · Ls_i · Δt_i          // 入散射，按「前面还剩多少光」加权
    T_{i+1} = T_i · exp(−σt_i · Δt_i)          // 透射，Beer-Lambert
    写 texel i ← (S_{i+1}, T_{i+1})             // 存「到该片后边界」的累计量
```

这就是「一条线的累加」。它有两个重要性质：

- **与场景无关**：只依赖雾（盒 + 灯），不依赖几何。所以它只算一次，任何深度的像素都能查；
- **与像素数无关**：只与列数（9,216）和切片数（64）有关，591k 像素不参与。

> 实现上，一个 2D raygen（extent = `gridX×gridY×1`）里每线程循环 `gridZ` 片即可，不需要 TraceRay；也可以用 compute（蒙皮已有先例）。9,216 个线程偏少，但每线程只有 64 次 ~20 flops 的迭代，总量 ~1,200 万 flops，实测应在 0.05 ms 量级。

### 5.3b 修正后的 S 积累：局部量 + 逐像素积分

上一节的累计量方案在实测中出现了**光柱随视角扭曲**，原因不是精度，而是「积分后再插值」本身不成立：

- `S_cum(c, z)` 是沿**列 c 的中心射线**积出来的；resolve 在像素的 (u,v) 处对相邻列做三线性插值。
  积分不是屏幕坐标的线性函数，尤其光柱/阴影边缘处，插值会把边缘拧弯；
- 相机旋转时列射线扫过世界，插值误差图案随之变化 → 光柱看起来随视角扭曲、发「拧」；
- `dt = Δz / cosθ` 用的是列中心的 `cosθ`，和像素自己的射线也不一致，进一步放大误差。

修正后的做法：

- **inject 不变**：体积存局部 `Ls`（radiance/m）与 `σt`；
- **不跑 integrate**：体积里始终是局部量（`fogIntegrateRgen` 保留但不 dispatch）；
- **resolve 逐像素沿自己的射线积分**：

```
[tMed0, tMed1] = 所有盒区间 ∩ [0, tFogEnd] 的并集外包
N = clamp(ceil((s(tMed1) − s(tMed0)) · gridZ) + 2, 8, maxTaps)
for k in 0..N−1:
    t  = tMed0 + (k + 0.5) · dt
    Ls = tex3D(volume, float3(uv, s(t · cosθ)))     // uv 是像素自己的 uv
    S += Ls · exp(−τ(t)) · dt                        // τ 解析，沿像素自己的射线
```

- **为什么稳定**：积分路径就是像素的相机射线（和 marching 一样），误差只剩「局部 `Ls` 被 froxel 分辨率量化」；局部 `Ls` 是空间平滑场（阴影边缘除外），跨列插值只造成局部模糊，不会把整条积分拧弯。
- **代价**：resolve 8~`maxTaps` tap × 16 盒的 `τ` 计算；比单采贵，但仍远低于 marching 的逐 0.25 m 阴影射线。`maxTaps` 由 Inspector `fogResolveMaxTaps`（8~256，默认 128）控制；实际 N 按像素的跨切片数自适应。
- **剩余误差**：相位仍按列烘焙（列内视方向差 <0.5°），一般不可见；若仍觉得亮度随视角「呼吸」，下一步可按灯分层存 `Ls`、在 resolve 里逐灯乘相位。

### 5.4 采样点与表面截断（旧的累计量描述）

resolve 里：

```
tEnd    = min(gbuffer0.w, farPlane)        // gbuffer0.w 是首命中射线距离；miss → farPlane
cosT    = max(dot(D, cameraForward), 1e-4)
tFar    = fogVolumeFar / cosT              // 体积远平面 zFar 在这条射线上的距离
tFogEnd = min(tEnd, tFar)                  // 雾只渲染到这里；tFogEnd 之外 T=1、S=0
viewZ   = tFogEnd · cosT                   // 视空间深度，≤ fogVolumeFar
w_end   = s(viewZ)                         // [0,1]；实际采样时再减半片，见 §5.5
S       = tex3D(volume, float3(uv, w_end)).rgb
T       = exp(-τ_analytic(tFogEnd))        // 只积到 tFogEnd，逐像素解析，见 §5.6
```

**表面截断与 `fogVolumeFar` 截断是同一刀**：

- 表面在 `tFar` 之内 → `tFogEnd = tEnd`：雾只算到表面（和今天一致）；
- 表面在 `tFar` 之外 / sky → `tFogEnd = tFar`：T 只积到 `tFar`、S 取整列（`w_end = 1`）；
- **`tFar` 之外不渲染**：那里没有雾贡献（T 按 1、S 按 0 处理），所以「盒完全在 `fogVolumeFar` 之外」时 `T=1、S=0`；
- 为什么 T 也要夹：只夹 S 的话，解析 T 仍会把 `fogVolumeFar` 之外的盒吸收算进去，和体积 S 对不上（画面会「远处更暗但没有散射」）。

> T 的积分起点仍是 0（与今天一致），体积从 `zNear=0.5 m` 开始；差的这半米在薄雾下 <1%，已知可忽略。若要求严格一致，可以把 T 的起点也夹到 `zNear`。

**sky 像素**：`gbuffer0.w == 0` → `tEnd = farPlane`，于是 `tFogEnd = tFar`、`w_end = 1`，取整列累计。

**为什么不是「只取一个 texel」**：`tex3D` 在 w 方向做三线性插值，表面深度落在两片之间时，得到的是两条边界累计值的线性插值——这已经是对「线积分」的合理重建；不是取最近的 texel。

### 5.5 半片偏差与 w 偏移

累计量存在「第 i 片的**后边界**」`b_{i+1}`（texel i）。硬件采样把 texel i 的中心当作 `(i+0.5)/N`，于是：

- 边界 `b_{i+1}` ↔ texcoord `(i+0.5)/N`；
- 要把「深度 z 的累计」采对，`w` 需要平移半片：

```
w_sample = clamp(s(z) − 0.5/N, 0, 1)
```

验证：`z=b_i` → `w=(i-0.5)/N` → texel i-1 中心（边界 `b_i`）；`z=b_{i+1}` → texel i 中心（边界 `b_{i+1}`）。

- 近端 `z<b_1` 会被 clamp 到 texel 0（返回第一片后边界的 S），误差是第一片那点雾（~0.20 m × σt），可忽略；要严格可多存一片 `(S=0,T=1)` 的哨兵。
- 远端 `z≥b_N` → `w=1-0.5/N` → 最后一片，正确。

> 不存「后边界」而直接存「切片中心」也能跑，但会有半个切片的**前向偏差**（业界真实踩坑，见 [half-slab bias 记录](https://github.com/matiaszanolli/byroredux/blob/f683f374f1cf815c24fd4a57a0173c9a690544b0/.claude/issues/2470/ISSUE.md)）：物体在切片边界附近移动时会看到 S 提前/滞后半片。用「后边界 + 半片偏移」最省事。

### 5.6 与解析 T 的拼接

resolve 同时算两份东西：

```
T_ana = exp(−Σ_boxes σt_i · L_i)          // 段裁剪，逐像素，精确；L_i 是 [0, tFogEnd] 内的长度
S_cum = tex3D(volume, float3(uv, w_end))   // 累计入散射（内部已乘过体积自己的 T；w_end 含 §5.5 的半片偏移）
C_out = C_rr · T_ana + S_cum
```

- `T_ana` 是「表面 → 相机」的总透射；`S_cum` 是「相机 → 表面」的入散射（已按雾自身的透射加权）。两者物理上是一对，合成 `C·T + S` 就是「表面辐射被雾衰减 + 雾自己发出的散射光」。
- `T_ana` 与 `S_cum` 用**同一个** `tFogEnd`（§5.4）：`fogVolumeFar` 之外的盒不参与 T，也不参与 S。
- 例外：inject 里的**光侧光深** `T_light` 不按 `fogVolumeFar` 裁剪——它沿「froxel → 光源」方向积分，和相机距离无关；`fogVolumeFar` 是渲染距离上限，不是介质的物理边界。
- `S_cum` 内部的 T 来自体积的 σt（与解析 T 同源，都是盒参数），差别只在 froxel 量化。若想更严格，可以用体积的 `a`（累计 T）做一次比例校正：

```
float4 v = tex3D(volume, float3(uv, w_end));
S = v.rgb * saturate(T_ana / max(v.a, 1e-4));   // 可选，默认关
```

它把「体积内部用的 T」校正到「解析 T」；在盒边界/切片量化处能减少一点能量误差。默认不做，等 A/B 看有没有可见差别。

### 5.7 采样会插值吗？能不能消掉 marching 的「一层一层」

会插值，而且这正是它能消掉 marching 台阶的原因；但插值只「平滑」，不「补细节」。

**会不会插值**

- `Texture3D` / `Sampler3D` 走 `SampleLevel` 时，线性 sampler 做**三线性**插值（xy 双线性 × z 线性）；`Load` / `[]` 不插值，是最近邻。所以采样必须走 sampler 路径。
- Vulkan 侧：`VkSampler` 的 `magFilter/minFilter = VK_FILTER_LINEAR`、`addressMode = CLAMP_TO_EDGE`；格式 `R16G16B16A16_SFLOAT` 的 3D 线性采样在桌面 GPU 上是标配（启动时查 `VK_FORMAT_FEATURE_SAMPLED_IMAGE_FILTER_LINEAR_BIT`）。
- 用 **3D 纹理**才有免费的 z 插值；若用 `Texture2DArray` 存切片，slice 之间不会自动插值，要手工 lerp 两次。

**为什么能消掉「一层一层」**

- marching 的台阶来自 `vis` 在离散步长上采样：每一步要么被挡、要么没被挡；而且步长位置 `s0 + (k+0.5)h` 随盒入口/相机移动 → 影子边缘呈层状，还会「爬」。
- froxel 的 `vis` 在固定视空间网格上采样，再在 z 方向线性插值 → 相邻两片的累计 S 连续过渡（C0），屏幕上看到的是**平滑梯度**，不是台阶。
- 对累计 S 来说，z 插值得到的是两个切片边界累计值的线性组合；`S(w)` 连续，亮度不会在切片边界跳变。
- 采样坐标仍是 `w = s(z) − 0.5/N`（后边界存储）；如果存中心直接采，会引入半片偏移，反而制造新的「错层」。

**插值不能做什么**

- 不能恢复没采到的信息：阴影/彩窗的角度细节仍受 8 px tile 限制，深度细节仍受 64 片限制。结果是「模糊」，不是「台阶」。
- **空间台阶消失，时域小跳变仍可能**：遮挡物移动扫过某个 froxel 中心时，那个中心的 `vis` 会翻转（0↔1），插值只能让翻转在一条切片上被摊成斜坡，不能消除这一次跳变。这是采样率问题，不是插值问题；提高 tile/gridZ 可缓解，时间滤波不建议（会拖影）。
- 如果一条强阴影边界正好落在切片边界上，`S(w)` 在 z 方向的导数会有折点（C0 但 C1 不连续），极端情况下能看到很淡的「折痕」。加 `gridZ`、或改用 §4.3 的局部 + 逐像素积分可以消掉。
- 远处切片厚（~4 m），跨厚切片是「粗线性」，不是台阶，但细节也少。
- 严格说，「先积分再插值」与「先插值再积分」不完全等价，差二阶小量；64 片、平滑 S 下可忽略。

**一句话对比**：marching 是「沿每条视线在**移动的**步长上采 vis → 台阶 + 爬行」；froxel 是「在**固定**网格上采 vis → 插值 → 平滑 + 低分辨率」。后者把「层」换成了「模糊」，这正是 v2 接受的取舍。

### 5.8 完整伪代码（旧累计版；当前 resolve 以 §5.3b 为准）

```slang
// ── ① inject：3D raygen，extent = (gridX, gridY, gridZ) ──
[shader("raygeneration")]
void fogInjectRgen()
{
    uint3 f = DispatchRaysIndex();
    if (any(f >= uint3(gridX, gridY, gridZ))) return;

    float2 uv  = (float2(f.xy) + 0.5f) / float2(gridX, gridY);
    float2 ndc = float2(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f);
    float3 dir = normalize(mul(cam.viewInv, mul(cam.projInv, float4(ndc, 1.0f, 1.0f))).xyz);
    float3 fwd = normalize(mul(cam.viewInv, float4(0.0f, 0.0f, -1.0f, 0.0f)).xyz);
    float  viewZ = SliceToViewZ((float(f.z) + 0.5f) / float(gridZ));
    float3 P = cam.posFov.xyz + dir * (viewZ / max(dot(dir, fwd), 1e-4f));

    // 介质：16 次 AABB 测试（点是否在盒内）
    float sigmaT = 0.0f; float3 sigmaS = 0.0f; float gNum = 0.0f;
    for (uint i = 0u; i < boxCount; i++)
    {
        VPT_FogBox b = fogBoxes[i];
        if (any(P < b.mn.xyz) || any(P > b.mx.xyz)) continue;
        sigmaT += b.mn.w;
        sigmaS += max(b.albedo.rgb, 0.0f) * b.mn.w;
        gNum   += b.mn.w * b.mx.w;
    }
    if (sigmaT <= 0.0f) { fogVolume[f] = float4(0.0f); return; }
    float g = gNum / sigmaT;

    // 每盏灯：1 条可见性 + 多盒光侧光深
    float3 Ls = float3(0.0f);
    uint   used = 0u;
    for (uint li = 0u; li < lightN && used < lightCap; li++)
    {
        // toL / maxT / Lcolor / phase：与今天 fogRgen 的灯分支一致
        float3 vis  = traceShadowTransmission(P, toL, maxT, false, float3(0.0f));
        float  tauL = 0.0f;
        for (uint j = 0u; j < boxCount; j++)
        {
            float a0, a1;
            if (!RayBoxInterval(P, toL, fogBoxes[j].mn.xyz, fogBoxes[j].mx.xyz, a0, a1)) continue;
            float lo = max(a0, 0.0f), hi = min(a1, maxT);
            if (hi > lo) tauL += fogBoxes[j].mn.w * (hi - lo);
        }
        Ls += sigmaS * HGPhase(clamp(dot(toL, dir), -1.0f, 1.0f), g)
            * vis * exp(-tauL) * Lcolor;       // radiance / m
        used++;
    }
    fogVolume[f] = float4(Ls, sigmaT);
}

// ── ② integrate：2D raygen，extent = (gridX, gridY, 1)，每线程一列 ──
[shader("raygeneration")]
void fogIntegrateRgen()
{
    uint2 c = DispatchRaysIndex().xy;
    if (any(c >= uint2(gridX, gridY))) return;

    float2 uv  = (float2(c) + 0.5f) / float2(gridX, gridY);
    float2 ndc = float2(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f);
    float3 dir = normalize(mul(cam.viewInv, mul(cam.projInv, float4(ndc, 1.0f, 1.0f))).xyz);
    float3 fwd = normalize(mul(cam.viewInv, float4(0.0f, 0.0f, -1.0f, 0.0f)).xyz);
    float  cosT = max(dot(dir, fwd), 1e-4f);

    float3 S = float3(0.0f);
    float  T = 1.0f;
    float  zPrev = SliceToViewZ(0.0f);              // b_0
    for (uint i = 0u; i < gridZ; i++)
    {
        float4 local = fogVolume[uint3(c, i)];      // 先读局部量（后面才覆盖）
        float  zNext = SliceToViewZ(float(i + 1u) / float(gridZ));   // b_{i+1}
        float  dt = (zNext - zPrev) / cosT;

        S += T * local.rgb * dt;
        T *= exp(-local.a * dt);
        zPrev = zNext;

        fogVolume[uint3(c, i)] = float4(S, T);      // 写「到 b_{i+1}」的累计量
    }
}

// ── ③ resolve：输出分辨率 raygen（今天 fogRgen 的位置）──
[shader("raygeneration")]
void fogRgen()
{
    uint2 pixel = DispatchRaysIndex().xy;
    // …uv / dir / rayOrg / tEnd 与今天一致…
    float3 camFwd = normalize(mul(cam.viewInv, float4(0.0f, 0.0f, -1.0f, 0.0f)).xyz);
    float  cosT   = max(dot(rayDir, camFwd), 1e-4f);
    float  tFar   = fogVolumeFar / cosT;          // fogVolumeFar 之外的雾不渲染
    float  tFogEnd = min(tEnd, tFar);

    // 解析 T（段裁剪，夹到 tFogEnd）
    float tauEnd = 0.0f;
    for (uint i = 0u; i < boxCount; i++)
    {
        float t0, t1;
        if (!RayBoxInterval(rayOrg, rayDir, fogBoxes[i].mn.xyz, fogBoxes[i].mx.xyz, t0, t1)) continue;
        float s0 = max(t0, 0.0f), s1 = min(t1, tFogEnd);
        if (s1 > s0) tauEnd += fogBoxes[i].mn.w * (s1 - s0);
    }
    float T = exp(-tauEnd);

    // 累计 S：按 tFogEnd 取一次
    float  viewZ = tFogEnd * cosT;                // 视空间深度，≤ fogVolumeFar
    float  w     = clamp(ViewZToSlice(viewZ) - 0.5f / float(gridZ), 0.0f, 1.0f);
    float3 S     = fogVolumeTex.SampleLevel(float3(uv, w), 0.0f).rgb;

    fogImg[dstCoord] = float4(S, T);               // 与今天格式完全一致
}
```

```hlsl
// ── ④ composite：PostFogComposite.shader，一行不改 ──
float4 f = tex2D(_FogTex, i.uv);
return fixed4(c.rgb * f.a + f.rgb, c.a);           // C_rr · T + S
```

### 5.9 为什么必须在 RR 之后、为什么不能用硬件 blend

| 问题 | 原因 |
|---|---|
| 为什么在 RR 之后 | RR 输出的是**表面**辐射；雾是相机到表面之间的介质。先合成雾再进 RR，等于把无噪的雾当表面信号喂给降噪器/时域反馈，违反 RR 的输入分布 |
| 为什么不用硬件 alpha blend | 每个像素的 T 不同、S 是加性辐射；3D 纹理也不是屏幕空间颜色，采样坐标依赖每像素深度。固定 blend 方程表达不了 `C·T+S` |
| 为什么不在 tonemap 之后 | 雾必须在 HDR 域、在 Bloom 之前，光柱才会被泛光捡到，颜色才会被同一条曲线压缩 |
| 为什么不用 2D 雾图直接加 | 直接当加色层（`C + S`）会丢掉 T 的乘性衰减：物体不会被雾挡暗，浓雾会变成「叠一层亮雾」 |

### 5.10 边界情况

| 情况 | 处理 |
|---|---|
| `fogEnabled=0` / `boxCount=0` | resolve 写 `(0,0,0,1)`；inject/integrate 可跳过 |
| 体积图刚创建 | 内容未定义，但 resolve 只在 `boxCount>0` 时才读；`FogValid` 的 8 帧透传仍在合成端 |
| 输出分辨率 / DLSS 模式变化 | `gridXY` 变化 → 重建 3D 图（`EnsureFogVolume`），重置 `_fogValidFromFrame` |
| `z` 超出 `fogVolumeFar` | **超出部分不渲染**：T 只积到 `tFar`、S 取到 `w=1`；盒完全在 `tFar` 之外 → `T=1、S=0`；C# 侧对「盒远角 > fogVolumeFar」限频告警 |
| 盒退化 / `σt<=0` | inject 跳过；resolve 的 `tauEnd=0` → `(0,1)` |
| 点光在 froxel 内（`dist→0`） | 沿用今天的 `dist=max(dist,1e-2)` firefly 保护 |
| 空 froxel | inject 写 0；integrate 自然保持 T=1、S 不变 |
| 3D 图不支持线性采样 | 启动查 `vkGetPhysicalDeviceFormatProperties`；失败则 nearest + 手工三线性（仍是 froxel），或直接报错关雾。**不回退 marching（代码已删）** |
| 原地 integrate 的读写 | 每线程只碰自己的列，先读后写同一 texel，无跨线程冲突；若担心，双缓冲（+4.7 MB） |

### 5.11 可选的后续改进

| 项 | 收益 | 代价 |
|---|---|---|
| 部分切片校正（用局部 `Ls` 补表面所在切片的后半段） | 去掉 z 量化的半片误差 | 需要保留局部量（第二张 3D 图或 RGBA32F） |
| 深度感知的双边上采样 | xy 8 px → 视觉更接近全分辨率 | 需要全分辨率深度 + 权重 |
| 时间累积（3D 历史 + 重投影） | 阴影射线减半以上 | 会拖影（盒子/物体动），无降噪器；不建议 |
| 全局高度雾 | 体积里加一条密度函数 | 几乎免费 |
| tile 4 px | 彩窗细节更好 | 射线 ×4、显存 ×4 |

---

## 6. 性能预算

### 6.1 射线数（推算，未实测）

| 场景 | 现状 marching | v2 注入 | 倍数 |
|---|---|---|---|
| 盒占屏 30%、段长 10 m、1 灯 | 7.1M | 0.09M | ~80× |
| 盒占屏 30%、段长 10 m、4 灯 | 28.3M | 0.35M | ~80× |
| 整屏、10 m、4 灯 | 94.6M | 2.36M | ~40× |
| 整屏、45 m、4 灯 | 425M | 2.36M | ~180× |

> 「15% 体积」= 30% 屏幕覆盖 × 50% 深度覆盖的粗估；froxel 只对盒内 froxel 打灯（空 froxel 早退）。
>
> **耗时换算（谨慎）**：注入是 any-hit 阴影射线，比主 PT 的混合射线便宜，但便宜多少取决于 TLAS 深度。按「与主 PT 同量级吞吐」粗估：0.1M 注入 ≈ 0.2~1 ms，2.4M ≈ 3~8 ms（最坏整屏 4 灯）。真正的收益区间是「几十~几百 M 射线 → 0.1~2.4M」，不是「雾变免费」。**ms 级数字必须用 §6.4 实测替换。**

### 6.2 integrate / resolve

| 项 | 量级 |
|---|---|
| integrate | 9,216 列 × 64 片 ≈ 59 万次步进，~1,200 万 flops + 59 万 `exp`；0.02~0.1 ms（推算） |
| resolve | 591k 像素 ×（16 slab + 1 `exp` + 1 次 3D 采样）；0.1~0.3 ms（推算） |
| composite | 1 mul + 1 add 全屏；不变 |

### 6.3 显存 / 带宽

| 项 | 值 |
|---|---|
| 体积 RGBA16F 128×72×64 | 4.7 MB（原地积分）；实际网格 129×73×64 ≈ 4.8 MB；显存 ∝ `fogVolumeSlices`（64→128 时约 9.4/9.6 MB） |
| 双缓冲 | 9.4 MB |
| 每帧写体积 | 4.7 MB（inject）+ 4.7 MB（integrate 原地写） |
| 每帧读体积 | resolve 591k 次采样（~4.7M texel，cache 命中后更低） |

### 6.4 测量方法（S0，必须先做）

1. **最省事**：固定相机、固定盒，`fogEnabled` 开/关各跑 60 帧，对比 `[PT-GPU]`「路径追踪」段平均值差值。差值 = 雾的全部成本。
2. **更准**：给雾的 TraceRays 前后各加一个 `VPTGpuTimer::Mark`（`kMarks=8`，PT 回调当前只用 4 个；C# 的 `GpuStageCount`/`GpuStageNames` 加一项「雾」），重编译 DLL 后读 `[PT-GPU]`。注意 `Mark` 的下标是顺序的，C# 侧 `GpuStage` 枚举要同步。
3. **同时记录**：盒占屏比例（`debugMode=3` 的 mask 统计）、平均段长、每像素平均步数。

**判定门槛建议**：雾占 PT 段 ≥ 15%（或总帧 ≥ 10%）→ 立项；否则优先做更便宜的优化。

---

## 7. 质量影响与验收方法

### 7.1 阴影/彩窗

- 现状：每 0.25 m 一条阴影射线，逐像素方向；
- froxel：每 8 px × 每 z 切片一条 → 边缘/纹理被抹到 8 px 和切片厚度；
- **A/B 方法**：固定相机/太阳，`debugMode=2` 截屏对比；重点看彩窗图案边缘、栏杆影子的最小可分辨宽度；
- **缓解**：`tilePx=4`（256×144×64 = 2.36M froxel，18.9 MB，射线 ×4）；或近场（`t<8 m`）保留逐像素补采。

### 7.2 T 与 S 的边界

- T 解析 → 盒在 `fogVolumeFar` 内时与今天逐像素同值（远截断按设计改变超出部分）；`debugMode=1` 的 `T==1`/`T<1` 计数应与今天**一致**（无盒超出 `fogVolumeFar` 时）；
- S 边界 → 允许 1 froxel 的软化（v2 前提）；`debugMode=2` 下看光柱边缘是否可接受。

### 7.3 z 切片 / 半片偏差

- 用「后边界存储 + `w-0.5/N` 偏移」；物体在切片边界附近移动时观察 S 是否提前/滞后半片；
- 若可见，启用 §5.11 的部分切片校正。

### 7.4 A/B 验收清单（v2）

1. `fogEnabled=0` 与改造前逐像素一致（雾图 `(0,0,0,1)`）；
2. `debugMode=1` 的 T 与改造前**逐像素一致**（前提：所有盒都在 `fogVolumeFar` 内；否则远截断会按设计改变 T）；`T==1`/`T<1` 计数相同；
3. `debugMode=2` 的光柱形态/彩窗颜色正确，S 边界软化在可接受范围；
4. 把 `fogVolumeFar` 调到小于盒远角：超出部分无雾（T 恢复 1、S 为 0），截断处没有 T 的「硬吸收」残留；
5. 拖动盒/改 σt/关 contribute 当帧生效；
6. 静止 60 帧雾区 RMS ≈ 0（无历史）；
7. 相机横移 5 m：S 无爬行、无切片跳变；
8. `[PT-GPU]` 雾段/PT 段数字前后对比；
9. 连续 10 分钟无 `VK_ERROR_DEVICE_LOST`；
10. **marching 已彻底删除**：grep `fogStepSize` / `MAX_FOG_STEPS` / `BoxExitDistance` 为空，`pt.spv` 重新编译通过，Inspector 上不再有 `fogStepSize`。

---

## 8. 改动清单（v2，供实施参考）

### 8.1 native

| 文件 | 改动 |
|---|---|
| `vpt_rt.h` | `kGroupCount 6→8`；新增 `kGroupFogInjectRaygen`、`kGroupFogIntegrateRaygen`；`kRaygenRecordCount` 2→4（顺序：main / inject / integrate / resolve） |
| `vpt_dispatch.cpp` | ① 创建 3D image（`VK_IMAGE_TYPE_3D`，`R16G16B16A16_SFLOAT`，usage `SAMPLED` + `STORAGE`，GENERAL）+ storage view + sampled view + **CLAMP_TO_EDGE** sampler（现有 `s_TexSampler` 是 REPEAT，不能复用）；② descriptor layout/pool/writes 加 binding 21（storage 3D）/22（combined sampler 3D）；③ stages/groups 加 inject/integrate 两条 raygen；④ dispatch：inject `(gridX,gridY,gridZ)` → barrier（WRITE→READ）→ integrate `(gridX,gridY,1)` → barrier（WRITE→READ）→ resolve 输出分辨率；⑤ 重建 3D 图（`gridZ` 或输出分辨率变化时；仅 `fogVolumeFar` 变化不用重建，改 UBO 即可）；⑥ UBO 填 `fogParams2/3` |
| `vpt_types.h` / UBO 结构 | `fogParams2` 语义改成 `(gridZ, zNear, zFar, k)`；新增 `fogParams3.xy = (gridX, gridY)`（`VPT_CameraData` 224→240B、`PathTraceCameraUBO` 240→256B，补 `static_assert`）。gridX/gridY 由 native 按 out/tile 算好再写真值 |
| `vpt_api.cpp/.h`、`NativeBridge.cs` | `VPT_CameraData` 加字段（注意 Marshal 布局断言，参照 `VPT_FogBox` 的 64B 校验） |
| `vpt_gpu_timer.h` + C# | （可选）加「雾」计时段 |

### 8.2 shader

| 文件 | 改动 |
|---|---|
| `pt_common.slang` | binding 21/22；`RWTexture3D<float4> fogVolume` / `Sampler3D<float4> fogVolumeTex`；`SliceToViewZ`/`ViewZToSlice`；UBO 字段 |
| `pt.slang` | 新增 `fogInjectRgen`、`fogIntegrateRgen`；`fogRgen` 改成 resolve（段裁剪 + 解析 T + 1 次采样）；**删除** marching 内层循环、逐歩 `T_light`、`BoxExitDistance`、`MAX_FOG_STEPS`、`fogStepSize` 读取 |
| `build_shaders.ps1` | 重编 `pt.spv`；入口名仍用 `-fvk-use-entrypoint-name`（4 个 raygen 名都要对） |

### 8.3 C# / 资源

| 文件 | 改动 |
|---|---|
| `PathTraceRendererFeature.cs` | Inspector 暴露：`fogVolumeTilePx`（XY tile，默认 **8**，2~16）、`fogVolumeSlices`（3D 深度分辨率，默认 **64**）、`fogVolumeFar`（froxel 最远距离，默认 **80 m**）、`fogResolveMaxTaps`（每射线最大采样数，默认 **128**，8~256）；填 `fogParams2/3/4`；日志打印参数；**删除 `fogStepSize`**；`FogValid` 逻辑不变。`zNear=0.5`、`k=3` 仍为常量 |
| `FrameInputs.cs` / `PostGraph*` | **不改** |
| `PostFogComposite.shader` | **不改** |

> 3D 图由 native 私有持有（不经过 Unity RT），C# 不需要 `RenderTexture` / `AccessTexture`——这是 native resolve 比 Unity 采样省事的关键。

### 8.4 参数建议

| 参数 | 初值 | 来源 | 说明 |
|---|---|---|---|
| `fogVolumeTilePx` | **8** | Inspector | XY 每 tile 像素数；4 = 各 2 倍分辨率（射线/显存约 ×4），2 = 各 4 倍（×16） |
| `fogVolumeSlices` | **64** | Inspector | 3D 纹理深度分辨率；48 也够，128 更细 |
| `fogVolumeFar` | **80 m** | Inspector | froxel 最远距离；之外按无雾处理（T=1、S=0） |
| `fogResolveMaxTaps` | **128** | Inspector | 每像素射线的最大采样数（8~256）；实际 N = clamp(跨切片数+2, 8, 此值) |
| `zNear` | 0.5 m | 常量 | 别用相机 near（0.3），前几片太薄没意义 |
| `k` | 3.0 | 常量 | 近密远疏；k=0 退化为线性 |
| 灯上限 | 沿用 `fogMaxLights` | Inspector（已有） | inject 里逐灯 |
| 时间累积 | **关** | — | 无降噪器 + 盒子会动 → 拖影 |

> `fogStepSize`、`MAX_FOG_STEPS`、`BoxExitDistance`、逐歩 `T_light` **随 marching 一起删除**（不是保留字段）；`fogParams2` 改存 `(gridZ, zNear, zFar, k)`。

---

## 9. 分阶段实施计划

| 阶段 | 内容 | 人天 | 验收物 |
|---|---|---|---|
| **S0** | 测量：`fogEnabled` A/B +（可选）「雾」GPU 计时段；记录盒占屏/段长/步数 | 0.5 | `[PT-GPU]` 差值；统计表 |
| **S1** | 3D 图 + inject + integrate + 参数通路；**保持现有 `fogRgen` marching 不动**（画面不变），体积用 debug 视图验证 | 2.5 | 画面与今天逐像素一致；体积/累计量可 dump（`debugMode=5/6`） |
| **S2** | `fogRgen` 改成 resolve（按 `tEnd` 取累计 S + 解析 T）；**同一次提交删除 marching 代码**（步进循环、逐歩 `T_light`、`BoxExitDistance`、`MAX_FOG_STEPS`、`fogStepSize`） | 1.5 | T 与今天逐像素一致；grep `fogStepSize`/`MAX_FOG_STEPS` 为空；S 形态一致；A/B 截屏 |
| **S3** | 调参：`fogVolumeSlices` / `fogVolumeFar` / 半片偏移；彩窗 A/B；性能对比 | 1.0 | 达到性能门槛，质量在可接受范围 |
| **S4**（可选） | 部分切片校正 / 深度感知上采样 / 全局高度雾 | 2~4 | 按需求 |

总计 S0~S3：**5.5 人天**。

---

## 10. 风险与未决问题

| # | 风险 | 影响 | 缓解 |
|---|---|---|---|
| 1 | 彩窗/光柱细节降到 8 px 不可接受 | 高 | tile 4 px；或近场补采；或改用 §4.3 的局部+逐像素（仍是 froxel） |
| 2 | 实测雾成本本来就不高 | 高 | S0 先测；不达标就不做 |
| 3 | z 切片在远处 ~4 m，影子深度方向糊 | 中 | 提 `fogVolumeSlices`；或部分切片校正 |
| 4 | 注入射线在整屏深盒 + 4 灯下仍达 2.4M | 中 | 盒内早退、灯距离剔除、`fogMaxLights` 降级 |
| 5 | 半片偏差在物体移动时可见 | 中 | 后边界存储 + 半片偏移；必要时部分切片校正 |
| 6 | 多盒不同 `g` 时相位取密度加权平均 | 低 | 现状多盒也是逐盒独立相位 |
| 7 | 描述符/SBT/barrier 改动引入验证层报错 | 中 | 按现有 pattern 抄；先跑 `VPTTrace` 确认 23 bindings |
| 8 | 3D 图格式线性采样不支持（老 GPU） | 低 | 启动查 format properties；失败 nearest+手工三线性或关雾；marching 已删，不回退 |
| 9 | 完全替代后没有运行时开关 | 中 | 保留上一版 DLL/SPV 与构建指纹；出问题回滚构建，而不是运行时切换 |

**未决问题（需要拍板）**：

1. 光柱/彩窗的细节档位能不能接受 8 px？（A/B 截图）
2. 是否需要全局高度雾？（决定介质注入要不要加高度函数）
3. 雾的预算上限（PT 段 +x ms）？（决定 S0 门槛）

---

## 11. 参考

**本工程**

- `doc/PT体积雾_AABB雾盒合成层实现方案.md` — 现状实现、S1~S4 记录、§14 marching 评估
- `doc/PT体积散射方程与采样原理.md` — 散射方程、HG、能量记账
- `doc/PT体积雾接入可行性调研.md` — 形态 A~E、RR 风险清单
- `doc/PT半透明材质渲染流程.md` — `traceShadowTransmission` 的玻璃/彩窗语义

**外部**

- Bart Wronski, *Volumetric Fog: Unified Compute Shader Based Solution to Atmospheric Scattering*, SIGGRAPH 2014 — <https://www.realtimerendering.com/advances/s2014/wronski/bwronski_volumetric_fog_siggraph2014.pdf>
- J. Patry, *Advances in Real-Time Rendering* (2021)，Volumetric Haze：froxel 128×64×64、指数深度分布 `Δz_{i+1}=1.2Δz_i` — <https://www.realtimerendering.com/advances/s2021/jpatry_advances2021.pdf>
- UE5 体素雾实现分析（InitializeVolumeAttributes / LightScattering / FinalIntegration、8×8 tile、128 深度切片、指数分布、3D 历史 TAA） — <https://zhuanlan.zhihu.com/p/657402455>
- UE 论坛：`IntegratedLightScattering`（累计量）的 3D 采样与 `VolumetricFogStartDistance` — <https://forums.unrealengine.com/t/horizontal-lines-on-local-fog-from-far-away/2835882/4>
- Unity 官方 `VolumetricLighting` 示例（volume texture + composite） — <https://github.com/Unity-Technologies/VolumetricLighting>
- 一个 froxel fog 的工程化设计记录（inject→temporal→integrate→composite） — <https://github.com/Kyoril/mmo/blob/develop/docs/superpowers/specs/2026-09-14-froxel-volumetric-fog-design.md>
- 累计体积的「half-slab 前向偏差」实例 — <https://github.com/matiaszanolli/byroredux/blob/f683f374f1cf815c24fd4a57a0173c9a690544b0/.claude/issues/2470/ISSUE.md>

---

## 实施记录（2026-12-02）

### 代码改动

| 位置 | 改动 |
|---|---|
| `NativePlugin/shaders/pt_common.slang` | UBO 256B（新增 `fogParams3`）；binding 21（`RWTexture3D`）/22（`Sampler3D`）；`SliceToViewZ` / `ViewZToSlice`；删除 `MAX_FOG_STEPS` |
| `NativePlugin/shaders/pt.slang` | 新增 `fogInjectRgen`（3D）；`fogRgen` 改为 resolve：**解析 T + 对局部体积逐像素 8~maxTaps tap 积分**（`maxTaps` = `fogParams4.x`，默认 128；不再读累计量；`1/rayDir` 提到循环外，每 tap τ 用 `RayBoxIntervalInv`）；`fogIntegrateRgen` 保留但**不 dispatch**；**删除** marching、逐歩 `T_light`、`BoxExitDistance` |
| `NativePlugin/src/vpt_types.h` | `VPT_CameraData` 224→256B（`fogParams3` + `fogParams4`） |
| `NativePlugin/src/vpt_rt.h` / `vpt_rt.cpp` | group 6→8（inject/integrate 均保留）；raygen 记录 2→4 |
| `NativePlugin/src/vpt_dispatch.cpp` | `PathTraceCameraUBO` 240→272B；3D 体积创建/销毁/采样器；descriptor 21→23；stage 8→10 / group 6→8；**inject → barrier → resolve**（integrate 不再 dispatch）；`fogVolumeTilePx`（`fogParams3.w`）/`fogVolumeSlices`/`fogVolumeFar`/`fogResolveMaxTaps`（`fogParams4.x`）通路；删除 marching 参数 |
| `Assets/Scripts/NativeBridge.cs` | `VPT_CameraData.fogParams3/4`；尺寸断言 256 |
| `Assets/Scripts/PathTraceRendererFeature.cs` | 删除 `fogStepSize`；新增 `fogVolumeTilePx`(8) / `fogVolumeSlices`(64) / `fogVolumeFar`(80m) / `fogResolveMaxTaps`(128)；填 `fogParams2/3/4`；日志 |
| `NativePlugin/shaders/build_shaders.ps1` | 入口自检加入 inject/integrate |

### 构建指纹

| 项 | 值 |
|---|---|
| `pt.spv` | 98,388 B |
| raygen 入口 | `rgenMain` / `fogRgen` / `fogInjectRgen` / `fogIntegrateRgen`（后两条中 integrate 不 dispatch） |
| DLL | 299,520 B，SHA256 `4401BE6F92073BB855F6CE7C21D34982BC715E227C773DCB974B93F58C6E1B47`（已复制到 `Assets/Plugins/x86_64/`） |
| C# | `Assembly-CSharp` 编译通过（MSBuild Debug） |
| SPIR-V 静态检查 | binding 21/22 存在；UBO 成员偏移 208/224/240 与 C++ 一致 |

### 待 Play 验收

> **DLL 已复制**（Unity 关闭后由 `Tools\copy_plugin.ps1` 完成）。重开工程进 Play，Editor.log 里 SPV 应为 **98388**。
> 这一版把每射线最大采样数做成了 Inspector `fogResolveMaxTaps`（默认 128）；`fogIntegrateRgen` 仍不 dispatch。

1. `fogEnabled=0` 与改造前逐像素一致（雾图 `(0,0,0,1)`）；
2. `debugMode=1` 的 T 与改造前一致（无盒超出 `fogVolumeFar` 时 `T==1`/`T<1` 计数相同）；
3. `debugMode=2` 的光柱形态/彩窗颜色正确，S 边界软化可接受；
4. 拖动盒 / 改 σt / 关 contribute 当帧生效；
5. `fogVolumeFar` 调到小于盒远角：超出部分无雾（T=1、S=0），无硬吸收残留；
6. `fogVolumeSlices` 64↔128、`fogVolumeTilePx` 8↔4↔2 切换不崩，显存/耗时符合预期；
7. `[PT-GPU]` 雾段/PT 段数字前后对比（`fogEnabled` A/B，tile 8/4/2）。

### 诊断记录：光柱「多层平面」（2026-12-02）

- 实测日志：`[VPT] fog volume: 513x289x64 RGBA16F (72.39 MB)` → **tile=2、slices=64**，XY 已经很高；
  所以问题不在 XY，也不是「3D 纹理里存了累计量」——体积里存的是局部 `Ls`，resolve 逐像素积分。
- 场景雾盒：`Cube` 位置 `(0.42, 7.04, -18.22)`、缩放 `(19.35, 29.69, 48.49)` → AABB 约 **19.35×29.69×48.49 m**，
  **深度 48 m**。`fogVolumeFar=80`、`slices=64` 时，盒内每个 z 切片约 **1~3 m**；每个切片是 view-aligned 平面，
  切片间的光照/阴影（`Ls`）差异被线性插值成宽带 → 看起来就是「多层平面」。
- 另一个同量级因素：当时 resolve 的 tap 上限是 **32**；48 m 盒 → tap 间距约 1.5 m，和切片厚度同量级，
  积分本身也会欠采样。

**参数建议（本场景）**：

| 配置 | 体积 | 盒内 z 切片 | froxel 数（tile×slices） | 备注 |
|---|---|---|---|---|
| 当前：tile 2 / 64 / far 80 | 72 MB | ~1~3 m | 513×289×64 ≈ 9.5M | 平面明显 |
| 推荐：tile 4 / 128 / far 64 | 38 MB | ~0.4~1.5 m | 257×145×128 ≈ 4.8M | **先试这个**；注入射线比当前少 |
| 更细：tile 4 / 256 / far 64 | 76 MB | ~0.2~0.8 m | 257×145×256 ≈ 9.5M | 仍有层再试 |

- `fogVolumeFar` 设成**雾盒远角到相机的距离**（本场景约 64 m），不要用 80 m 浪费切片。
- 片内采样由 Inspector `fogMinStep`（默认 **0.5 m**）与 `fogMaxStepsPerSlice`（默认 **8**）控制：每片步数 = `clamp(ceil(span/minStep), 1, maxSteps)`；调大 minStep 省性能，调小更细。
- 如果 256 切片仍有平面：最后手段是加 **z 方向 3-tap blur**（或一次 3D blur pass），代价是轻微糊掉光柱细节。

### 已知限制（实现层面）

- **S 的积累方式（2026-12-03 起）**：`fogMarchRgen` 每列逐片步进并做前缀累计，体积存累计 `S`；`fogRgen` 在表面深度单采一次（半片偏移）。旧的 inject / integrate / 逐像素积分路径已删除。
- `T_light`（光侧光深）不按 `fogVolumeFar` 裁剪（沿光源方向积分，与相机距离无关）。
- S 从 `zNear=0.5 m` 开始累积，T 从 0 开始；前 0.5 m 的差异在薄雾下 <1%，已知可忽略。
- 3D 体积要求 RGBA16F 的 3D storage + linear filtering；不支持时 fallback 到 1×1×1 占位（resolve 写恒等），不回退 marching。桌面 RTX 上该格式是标配。
- 体积在 `fogVolumeTilePx` / `fogVolumeSlices` / 输出分辨率变化时重建，会做一次 `vkDeviceWaitIdle`（只在参数变化时）。

### 实施记录（2026-12-03）：累计量 + 片内步进

| 项 | 值 |
|---|---|
| `pt.spv` | 100,116 B |
| raygen 入口 | `rgenMain` / `fogRgen` / `fogMarchRgen`（共 9 个入口） |
| SBT | 7 group（0 主 / 1 missMain / 2 missShadow / 3 hit0 / 4 hit1 / 5 fog-resolve / 6 fog-march），3 条 raygen 记录 |
| DLL | 301,056 B，SHA256 `D16F00E953570295DB7DCBE9B6ED23E3AEF12B2A89872C94DC1D5CBD306A00A9`（POST_BUILD 复制；Unity 开着时会失败，需关编辑器跑 `Tools\copy_plugin.ps1`） |
| 参数 | `fogMinStep` = 0.5 m、`fogMaxStepsPerSlice` = 8（`fogParams4.x/y`）；`fogResolveMaxTaps` 删除 |
| dispatch | PT → barrier(gbuffer) → march(extent = gridX×gridY×1) → barrier(3D volume) → resolve(输出分辨率) |

实现细节（与 12-02 版的差异）：

1. **列终点** = tile 内最大 `hitT`（`tile×tile` 个像素逐个 `FetchHitT` 取 max；任一像素 miss/sky → 整列按 farPlane）。取 max 才对所有像素安全，取 min 会出现按 tile 的「雾墙」。
2. **片内步进**：`span` = 该片与所有雾盒 interval 的交集长度之和；`[lo,hi]` 是这些区间的外包，步进铺在 `[lo,hi]`，逐点做盒测试（空隙自动跳过）。单盒时 `lo/hi` 就是精确的片内有效段。
3. **累计量**：texel i 存「到 `b_{i+1}`」的 `(S,T)`；`t0 ≥ tEnd` 的片写同一个 S（尾部复制），保证三线性采样不越界。resolve 采样 `w = s(z_end) − 0.5/N`。
4. **每步光照与旧 inject 完全一致**（方向光/点光、HG、逐灯解析 `τ_light` + `traceShadowTransmission`），所以 A/B 差异只来自积分方式。
5. **表面截断（2026-12-03 追加）**：每片步进前先算 `tCap = min(片尾, tEnd)`，只走到本列代表深度；若这一片被表面截断且截断点仍在雾里（`hi ≥ tCap`），把片内**平均密度外推到片尾**再存 texel（`S = S0 + (S−S0)·(t1−t0)/(tCap−t0)`），保证三线性重建在 `tEnd` 处正好等于 `S(tEnd)`、且不把表面之后的雾带进来；盒子先于表面结束（`hi < tCap`）时保持原值，避免把雾外推到盒外。resolve 另加一条：像素深度在第一个盒入口之前（`tFogEnd ≤ tMed0`）→ `S=0`，消掉盒面那一片的线性外溢。
6. **调试模式 5**：`fogDebugMode=5` 时 resolve 直接输出 `tFogEnd / farPlane`（灰度），用来确认玻璃/天空像素拿到的是玻璃深度还是远平面。
7. **列终点调试（2026-12-04）**：Inspector `fogDepthMode`（0=tile 最远命中 / 1=最近命中，默认 1）；`fogFullRange` 打开后忽略几何深度、所有列积到 `fogVolumeFar`，用来分离「列级 tile 截断/跨列混入」与「玻璃深度语义/窗前散射」。
8. **待验收**：旋转相机是否仍出现视角扭曲；`[PT-GPU]` 与 `fogEnabled` A/B 的性能差；`minStep` 0.25/0.5/1.0 与 `slices` 64/128 的组合。

---

## 附：一句话

**T 继续逐像素解析；S 在 froxel 里按列逐片步进并做「相机 → 切片」的前缀积分，resolve 时按表面深度取一次累计值，再和 RR 输出做 `C·T + S`——「一条线的累加」发生在 march，而不是合成。**

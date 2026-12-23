# PT 体积雾（AABB 雾盒）接入实现方案

> **2026-12-02 更新**：本方案的 ray marching 已被 froxel 取代（见 `doc/PT体积雾_froxel改造可行性调研.md`）。
> 本文保留为 marching 时期的历史记录；代码里的 `fogStepSize` / `MAX_FOG_STEPS` / `BoxExitDistance`
> 已删除，`fogRgen` 现在是 froxel 的 resolve，Inspector 参数是 `fogVolumeSlices` / `fogVolumeFar`。

> 目标：在现有 **PT + DLSS RR + PostGraph** 管线上接入「体积雾盒」，以**单次散射 + 消光的合成层**形式工作。
> 状态：**实施中**（2026-12-02）：S0 跳过，**S1 / S2 / S3 已完成并验收**，S3 的可见性已改为 ray marching（见 §4.3 修订、§13）。
> 前置：`doc/PT体积雾接入可行性调研.md`（形态 A~E 的调研）。本文是该调研里**新增的形态 F**：按本项目的实际取舍裁剪后的落地版，两者冲突时以本文为准。
> 口径：渲染分辨率 **568×320** → DLSS RR Balanced(1.7×) → **967×544**，`maxDepth=4, spp=1`（最近一次 Play 日志，调研 §6.1）。所有性能数字**均为推算**，实测口径见 §8。
> 本文不覆盖：全局高度雾（放弃）、多次散射、雾参与 GI / 反射、软边 falloff / 噪声流动（§11 迭代项）。

---

## 0. 实施状态（滚动更新，2026-12-02）

| 阶段 | 状态 | 备注 |
|---|---|---|
| S0 基线 | **跳过** | 按要求本次不做性能基线，后续所有 +% 需重测 |
| S1 资源与参数通路 | ✅ 完成 | 21 bindings / 8 stages / 6 groups；`fogRT` 输出分辨率；恒等值 `(0,0,0,1)` 逐像素验证通过 |
| S2 盒裁剪 + 纯吸收 | ✅ 完成 | 解析段裁剪 + `T = exp(-Σσt·L)`；实测 `center T=0.81055` 对应 4.2 m 弦长，与手算一致 |
| S3 太阳单次散射 | ✅ 完成（**已改 marching**） | `p_HG` + `T_light` + 每步 1 条 `traceShadowTransmission`；步长 Inspector 可配 |
| S4 全部光源 | ✅ 已实现（待 Play 验收） | 点光在 marching 的每一步求值（方向/1/d²/`range`/相函数），阴影 `maxT=dist`；`fogMaxLights` 对方向光+点光统一计数 |
| S5 打磨 | 未开始 | 调试视图已在 S1 顺带做完（`debugMode` 0~4）；可见性 3×3 平滑未做 |
| S6 重叠盒精确分段 | 未开始 | 现状仍是「τ 相加」近似 |

**当前构建指纹**（改完 DLL 后用它确认 Unity 有没有真的加载）：`shader SPV = 84436 bytes` / DLL 281088 B。
Editor.log 里搜 `PathTrace RT pipeline initialized`，或 `Logs/VPT-trace-native.log`。
> 注：A+C 两条优化分支已在本次重建时删除（2026-12-02），`fogParams2.y/z` 保留为预留字段。

**与方案不一致的地方（均已就地修订，勿按旧文回改）**：

1. **§5.7.3**：雾盒 GO 现在**可以带 Renderer**——`ModelManager` 会把挂 `PtFogBox` 的 GO 及其子树的 mesh 从 PT 排除（`PtFogBox.IsFogVolume`）。原「硬红线」作废。
2. **§4.3**：方向光散射的**可见性改为沿段 marching**（原为段中点 1 条射线）。原因见该节修订；`T` 仍是解析闭式。
3. **§4.1**：段起点取 `max(t0, 0)` 而不是 `max(t0, near)`，否则 10 m 手算校验会差 ~1.5%。
4. **G-buffer 重采样**：雾图是输出分辨率、`gbuffer0` 是渲染分辨率，`hitT` 用**存储坐标系**双线性读取（`FetchHitT`）。
5. **新增 RAW barrier**：两条 `TraceRays` 之间（PT 写 `gbuffer0` → 雾读它）。S1 时雾不读任何图，所以这条是 S2 才出现的。
6. **合成端 `FogValid`**：`fogRT` 刚创建时内容未定义（实测为 0，会把整屏乘黑），重建后 8 帧透传。

详细文件清单、验收工具、构建流程见 **§13**；marching 优化评估见 **§14**。

---

## 1. 结论速览

**一句话：把雾做成「RR 之后的全分辨率解析合成层」——每个像素只算一次视线-雾盒区间，透射用闭式 `exp(-σt·L)`，散射对每盏灯打 1 条可见性射线，输出 `(S, T)` 一张图，合成 `C = C_RR·T + S`。不走 marching、不进 RR、不进主循环。**

### 1.1 已定决策（与上一轮讨论一致）

| # | 决策 | 直接后果 |
|---|---|---|
| ① | **不做 NEE 选灯，改为遍历所有光源，每灯打射线** | 光柱 / 彩窗颜色 / 遮挡全部保留；成本 = 像素数 × 灯数；先这样跑，后续再优化（§11） |
| ② | **全分辨率解析，不做低分辨率 marching** | 雾盒硬边界保持锐利；**合成 pass 不需要任何上采样/双边滤波**；代价是雾必须有自己的 raygen（§5.1） |
| ③ | 允许被玻璃截断 | `t_hit` 直接取 G-buffer 首命中，不做穿透修正；限制见 §9-④ |
| ④ | 接受「不衰减物体受光」 | 雾只乘视线颜色，不介入 pass 1；σt 先控制在薄雾档（0.01~0.05 /m） |
| ⑤ | 只做 AABB 雾盒，不做全局高度雾 | 盒外像素一次 slab 测试就被剔除；盒内常数密度 ⇒ 透射与方向光散射**闭式可积** |
| ⑥ | 多盒重叠 → 分段求和，放到后续迭代 | v1 就支持多盒，但重叠区按「τ 相加」近似（偏暗）；精确分段在 S6 |
| ⑦ | **雾盒输入 = 场景 GO 上的组件**，AABB 取该 GO 的包围盒，参数（σt / albedo / g）在组件上配 | 组件 → `FogBoxManager` 收集 → SSBO；v1 就支持 N 个盒，S6 只剩「重叠精确」。详见 §5.7 |
| ⑧ | **雾盒必须能动（每帧更新）** | 不走 `VPT_SceneUpdate`，改走独立的 `VPT_UpdateFogBoxes()` + host-visible SSBO（与现有 UBO 同款）；组件拖动/改参数实时生效。详见 §5.7.4 |

### 1.2 两条被推导出来的硬约束（不在原决策里，但必须接受）

| 约束 | 原因 |
|---|---|
| **雾必须有独立的 raygen**（不能塞进 `rgenMain` 末尾） | ②要求全分辨率，而 `rgenMain` 的 dispatch 尺寸 = 渲染分辨率（568×320）。见 §5.1 |
| **雾 pass 每帧无条件执行**，`fogEnabled=0` 时直接写 `(0,0,0,1)` | 否则合成 pass 会读到未初始化/上一帧的雾图。恒等性由**数据**保证，而不是靠开关时序（§5.4） |

### 1.3 阶段与工作量

| 阶段 | 内容 | 人天 | 独立验收物 |
|---|---|---|---|
| S0 | 基线（不写代码） | 0.5 | `[PT-GPU]` 基线数字 |
| S1 | 资源与参数通路，雾输出恒 `(0,1)` | 2.5 | 画面逐像素不变 + 雾图全 `(0,0,0,1)` |
| S2 | 盒裁剪 + 纯吸收（`S=0`） | 1.0 | T 灰度图 / `C·T` 变暗、边界锐利 |
| S3 | 太阳单次散射（闭式 + 1 条可见性） | 1.0 | 彩窗光柱随太阳转 |
| S4 | 全部光源（①） | 1.0 | 逐灯开关、成本线性 |
| S5 | 打磨（调试视图 / 可见性平滑 / 参数） | 1.0 | §10 验收清单 |
| S6 | 重叠盒精确分段（迭代，可延后） | +1.0~1.5 | 重叠区无重复吸收 |
| **合计** | S0~S5 | **7 人天** | — |

---

## 2. 方案定位

### 2.1 它是什么

一个**屏幕空间可见性被 RT 硬件解决的单次散射合成层**：

```
C_out = C_RR · T + S
T     = exp( −σt · len(视线在盒内且被表面截断的段) )
S     = Σ_lights  vis · T_light · σs · p(θ) · L · (1 − T) / σt
```

这不是近似编程技巧，而是**对「常数密度盒 + 方向光 + 常数可见性」这一特定配置的解析解**（推导见 §4.3）。所以 ② 选全分辨率解析，在数学上比 marching 更准，不是「更省事的近似」。

### 2.2 它不是什么

| 常见误解 | 实际 |
|---|---|
| 「第二次路径追踪」 | 没有 BSDF、没有弹射、没有路径延续。它是一次线段裁剪 + 一次闭式积分 + 每灯一条阴影射线 |
| 「雾在 PT 里」 | 雾在 RR **之后**。PT 的 radiance、DLSS 的 6 张 guide、运动矢量、albedo 分解**一律不动** |
| 「NEE」 | 决策 ① 明确不做选灯/概率估计，是确定性的全光源求和 |

### 2.3 与调研文档 4 种形态的关系

| 维度 | 形态 A（PT 内解析） | 形态 B/C（PT 内散射） | **形态 F（本文）** |
|---|---|---|---|
| RR 风险 | 无 | **有（调研 §7-1 头号风险）** | **无**（雾不经过 RR） |
| 光柱 | ❌ | ✅ | ✅（复用彩色玻璃阴影透射） |
| 多次散射 | ❌ | ✅ | ❌ |
| 雾参与反射/GI | ❌ | ⚠️ / ✅ | ❌ |
| 物体受光被雾衰减 | ✅ | ✅ | ❌（已接受） |
| 改主循环 | 是 | 是 | **否** |
| 工作量 | 2.5~3.5 d | 6~11 d | **7 d** |

一句话：**用「无多次散射」换「零 RR 风险 + 不动主循环」**，并且比形态 B 更便宜。

---

## 3. 系统边界

```
Game Camera（cullingMask=0，URP 光栅几乎不画东西）
  └─ PathTraceRenderPass.Execute  [AfterRenderingPostProcessing]
       ① PT dispatch（渲染分辨率）           → output / gbuffer0 / gbuffer1 / albedo / specGuide
       ② MotionVector compute                 → motionVector / linearDepth
       ③ 【新增】Fog dispatch（输出分辨率）   → fogRT (rgb=S, a=T)     ← 独立 raygen + 第二次 TraceRays
       ④ NGX DLSS RR Evaluate                 → dlssOutput（全分辨率）  ← 完全不感知雾
       ⑤ PostGraph: Import(color, fog) → 【新增 FogComposite】 → Bloom → Tonemap → Blit
```

关键点：**③ 在 ④ 之前还是之后执行都无所谓**（它是独立图），只要求 ⑤ 能读到它。建议按 ③→④ 的顺序录制，这样 RR 的 NGX 调用保持在最后、与现有 barrier 序列一致。

---

## 4. 数学

### 4.1 段裁剪

对像素的相机射线 `O + t·D`（`D` 已归一化，`t` 单位 = 米）：

```
[t0, t1] = ray-AABB(O, D, boxMin, boxMax)      // 6 次 slab
s0 = max(t0, near)
s1 = min(t1, hitT)                             // hitT 来自 gbuffer0.w；miss 时取 farPlane
if (s1 <= s0)  → 写 (S=0, T=1) 并 return       // 屏幕大部分像素走这条路径
```

> `hitT` 是**世界单位射线距离**，与 `t` 同口径，可直接比较（`pt.slang:212` 写入 `gbufferPosDepth.w`）。
> `gbuffer0` 在 miss 时写 `(0,0,0,0)`，所以读到的 `0` 必须解释为「无表面 → farPlane」，不能当 0 米用。

### 4.2 透射（盒内常数 σt）

```
L  = s1 − s0
T  = exp(−σt · L)                              // σt=0 时 T=1（div-by-zero 见 §4.6）
```

### 4.3 散射：方向光 = 严格闭式

方向光在段内**方向不变、相函数不变、密度不变**，于是积分可以解析完成：

```
S_sun = vis · T_light · σs · p_HG(cosθ) · L_sun · (1 − T) / σt
```

其中 `cosθ = dot(toL, D)`，`p_HG` 用调研 §5.4 的标准式（`g∈[−0.9,0.9]`，`g=0` 退化为 `1/4π`）。

- 量纲检查：`σs`(1/m) × `p`(1/sr) × `L`(radiance) × `L`(m) = radiance ✓
- 光学薄时 `(1−T)/σt → L`，退化为「弦长 × 散射系数」，与 marching 的极限一致 ✓

> 这一步是决策 ⑤ 的全部收益：**盒内没有 march，就没有步数偏差，也没有 `N steps × N lights` 的射线爆炸**。

> **实施修订（2026-12-02，S3）**：上面这条「盒内不 march」只对**消光**成立；**散射的可见性必须体积化**。
> 原实现按本节「每灯 1 条射线、取段中点」后实测出两个硬伤：
> 1. 中间物体的影子由「中点处是否被挡」决定 → 影子随相机游移，像贴着相机的面片，没有体积感；
> 2. 带纹理的彩窗颜色只取中点那一条射线 → 纹理像投影到一个面上贴在盒面，没有厚度。
>
> 所以方向光散射改为**沿段 marching**（每步 1 条 `traceShadowTransmission`，按 `exp(-σt·t)·h` 加权累加），
> 步长由 Inspector 的 `fogStepSize`(米) 决定，步数上限 `MAX_FOG_STEPS=1024`（超出自动放大步长）。
> 保留下来的解析部分：段裁剪、`T = exp(-Σσt·L)`（消光仍是闭式、无步进，所以吸收不会出现 marching 的阶梯/抖动）、
> `T_light` 仍按段中点取一次（§4.5 的已知近似）。数学上 vis 恒为 1 时 marching 结果
> `Σ e^(-σt·t)·h ≡ (1-T)/σt`，与本节闭式解完全一致 —— 也就是说改成 marching 只影响「影子/彩窗的正确性」，不影响「亮度均值」。
> 代价：每像素阴影射线数从 `盒数×灯数` 变成 `盒数×灯数×步数`（按当前取舍不考虑性能）。

### 4.4 散射：点光源 = 2 点求积（1 条射线）

> **实施修订（2026-12-02，S4）**：可见性改为沿段 marching 之后，**点光的"2 点求积"不再需要**——
> marching 的每一步本来就是一个求积点，直接在该步求 `toL` / `1/d²` / `range` 衰减 / 相函数即可：
> ```slang
> d      = L.pos - P
> dist   = max(|d|, 1e-2)                      // §4.6 firefly 保护
> toL    = d / dist
> atten  = L.range < 1e33 ? max(0, 1 - (dist/range)²) : 1
> Lcolor = L.color * atten / dist²
> phase  = p_HG(dot(toL, D), g)                // 逐歩（点光方向随位置变）
> vis    = traceShadowTransmission(P, toL, dist, ...)     // maxT = 距离到光源，不是 1e34
> T_light = exp(-σt · min(BoxExitDistance(P, toL), dist))  // 光在盒内时只算到光
> ```
> 下面的"2 点求积"推导保留作对照，实际实现已不使用。

点光源的 `1/d²`、`range` 截断（`pathtrace`/`pt_common.slang:670` 的 `sampleLightContribution`）和 `p(θ)` 都随位置变化，没有闭式。做法：

```
vis   = 在段中点 P_mid 打 1 条 → 整段共用（可见性沿段变化最慢）
S_pt  = vis · σs · Σ_{k=0,1}  T(s_k) · p(θ_k) · L_pt(s_k) · w_k · (s1−s0) / 2
        s_k = s0 + (k+0.5)·(s1−s0)/2          // 中点法，2 个样本
```

代价：**没有新增射线**，只多 2 次求值。误差只来自「可见性在段内变化」与「1/d² 在段内变化」，薄雾 + 小盒下可接受；不满足时再提到 4 点（§11）。

### 4.5 光侧透射 `T_light`

采样点到光源的那一段**也在雾里**，必须乘掉，否则靠近光源的光束不会变暗（整条光束亮度是「平」的，非常假）：

```
P = O + s_mid · D
t_exit = ray-AABB 从 P 沿 toL 出盒的距离        // 6 次 slab，P 在盒外时为 0
T_light = exp(−σt · t_exit)
```

方向光和点光都用同一式；点光若在盒内（`t_exit` 为 0），该项为 1（光就在雾里，合理）。

**已知近似**：`t_exit` 沿视线是变化的（`P` 往前挪，出盒距离就变），这里按**段中点**取一次，整段共用。效果是光束沿长度方向的亮度曲线不完全是 `exp`，在「长段 + 浓雾 + 盒很厚」的极端配置下偏亮或偏暗。v1 接受；如果一眼能看出来（比如 20 m 长段 + σt=0.1），把它改成沿段 2 点求积即可，不新增射线。

> **实施修订（2026-12-02，S3）**：这条近似在实践中「一眼就能看出来」，已改为 **逐歩计算**——
> marching 每一步都有 `P`，顺手算一次 `BoxExitDistance(P, toL)`（6 次除法，**不新增射线**），
> 积分变成严格形式 `S = σs·p·L_sun·∫ vis(t)·T_light(t)·e^(−σt·(t−s0))dt`。
> 触发原因：盒子深 45 m、σt=0.05 时，段中点可能离盒出口 20 m+，整根光柱被统一乘 `e^(−1)≈0.37`，
> 「越靠近窗越亮、往深处变暗」的梯度被抹平 → 观感是一根亮度均匀的柱子（"没有体积感"）。
> 点光（S4）同样在每一步算，`t_exit` 换成「到光源的距离」。

### 4.6 数值边界（每条都要显式处理）

| 情况 | 处理 | 不处理的后果 |
|---|---|---|
| `σt → 0` | `(1−T)/σt` 用 `L` 兜底（阈值 `1e-4`） | `0/0` → NaN 扩散到整屏 |
| `gbuffer0.w == 0` | 当作 `farPlane` | 雾只算到 0 米，等于没有雾 |
| `s1 <= s0` | 写 `(S=0, T=1)` | 未初始化数据被合成 → 闪烁 |
| 盒退化（`boxMin >= boxMax` 任一轴） | 视为「无雾」，整屏写 `(0,1)` | slab 除法产出 inf |
| 点光距离 → 0 | `dist = max(dist, 1e-2)` | 1/d² 爆亮 firefly |
| `range` 截断跨过段 | v1 接受（求积按段均匀采样） | 边界处 5~10% 亮度台阶，属已知近似 |
| `T` 极小（浓雾） | `T` 用 `max(T, 1e-4)` 再除 | 后段采样点权重溢出 |

### 4.7 打包与合成

| 项 | 取值 |
|---|---|
| 雾图格式 | `RGBAHalf`（rgba16f），`rgb = S`，`a = T`（σt 标量 ⇒ 彩色雾靠 σs/σt 的 albedo 表达） |
| 合成公式 | `C_out = C_in · T + S`，`T` 广播到 rgb |
| 合成位置 | **RR 之后、Bloom 之前**，线性 HDR 域、tonemap 之前（`PostGraphPipeline.cs:34` 的 `color = Import(...)` 之后） |
| 分辨率 | 输出分辨率（967×544），**无上采样** |
| DLSS 关闭时 | 雾仍在输出分辨率；合成 pass 用 Bilinear 采样低分辨率的 `C_in`（等价于现有 Bilinear Blit） |

---

## 5. 架构

### 5.1 为什么必须是独立 raygen

| 事实 | 位置 |
|---|---|
| 主 raygen 的分辨率来自 `outputImg.GetDimensions()` | `pt.slang:41` |
| dispatch 尺寸 = `s_PendingWidth/Height` = 渲染分辨率 | `vpt_dispatch.cpp:1205` |
| 输出分辨率（967×544）只在 DLSS 里出现 | `PathTraceRendererFeature.cs:904` |

⇒ 想全分辨率，就只能新开一个 raygen + 第二次 `vkCmdTraceRaysKHR`，它读自己的输出图尺寸。

**复用现有 pipeline，不新建 pipeline**：RT pipeline 本来就是多入口（7 个 stage / 5 个 group，`vpt_rt.h:69`），加第 8 个入口 + 第 6 个 group（raygen）即可。第二次 TraceRays 用 `raygenRegion.deviceAddress` 偏移到新记录，miss/hit region 复用现有。

### 5.2 描述符与 SBT

| 项 | 现状 | 变化 |
|---|---|---|
| binding 数 | 19（`vpt_dispatch.cpp:193`） | **21**：`binding=19` 雾图（STORAGE_IMAGE）+ `binding=20` 雾盒数组（STORAGE_BUFFER） |
| 输出图槽 | `s_OutputViews[6]` | **7**（`i<6` 的循环全部跟着改） |
| SBT group | 5 | **6**（`kGroupCount` + 新 raygen 记录） |
| `maxPipelineRayRecursionDepth` | 1 | 不变（雾 raygen 里的阴影射线是第 1 层） |
| UBO | 208 B | **224 B**（+1×vec4，见 §7）+ 新 SSBO（盒数组） |

### 5.3 分辨率与生命周期

- `fogRT` 固定按**输出分辨率**创建（`FilterMode.Bilinear`，`RandomWrite`），随 `EnsureRTs` 一起管理；
- 相机 / 输出分辨率变化 → 重建（与 `_dlssOutputRT` 同生命周期）；
- 雾 pass 的 extent 取 `fogRT` 尺寸；若 > 图尺寸要 `if (pixel >= w/h) return` 保护（`pt.slang:43` 已有同款）。

### 5.4 恒等性与开关时序（避免「上一帧雾图」类 bug）

**雾 pass 每帧无条件执行**，`fogEnabled == 0` 时 raygen 第一行写 `float4(0,0,0,1)` 并退出。

理由：合成 pass 永远在链上（不做拓扑开关），恒等性完全由数据保证；这样关雾 → 逐像素等价，不需要跨层同步开关，也不会出现「关掉雾 pass 后合成读到旧图」的黑屏/闪烁。

### 5.5 录制顺序与 barrier（照抄现有 pattern）

现有 dispatch 的形状是：`barrier 1（6 图 → GENERAL）` → `TraceRays` → `barrier 2（6 图 → SHADER_READ_ONLY）`（`vpt_dispatch.cpp:1144-1228`）。雾要插在**两次 barrier 之间**：

```
barrier 1（7 图 → GENERAL，含 fogRT）
TraceRays #1   ← 主 PT（渲染分辨率）
TraceRays #2   ← 雾（输出分辨率，raygen 偏移到 group 5）  ★新增
barrier 2（7 图 → SHADER_READ_ONLY，dst 已含 compute+fragment）
```

`fogRT` 必须同时进 barrier 1 和 barrier 2 的数组——否则 Unity 侧的全屏合成 pass 可能读到未完成的写入（与现有「MotionVector compute 读 6 图」是同一类 hazard，按同一套 pattern 走即可）。

### 5.6 主循环里要动的两处

| 位置 | 改动 |
|---|---|
| `pt.slang:212` 附近 | **不改**。`gbufferPosDepth.w = hitT` 已经是雾要的全部 |
| `pt.slang` 新增 `[shader("raygeneration")] void fogRgen()` | 新入口，见 §6 |
| `pt.slang:27` | **复用** `storeCoordFromPixel()`（Unity RT 是自底向上，Y 翻转必须一致） |

### 5.7 雾盒输入：组件 + Manager + SSBO

**结论：可行，而且这是本项目唯一与现有架构同构的接法**——`LightManager` 已经是「场景对象 → Manager 收集 → 打包数组 → `VPT_SceneUpdate` → SSBO」这一条路（`LightManager.cs:68`、`vpt_types.h:142`）。但「AABB 就是该 GO 的 AABB」这句话里有 5 个口径必须在写代码前定死。

#### 5.7.1 AABB 取哪一个

| 来源 | 写法 | 优点 | 坑 |
|---|---|---|---|
| `Renderer.bounds` | 世界 AABB | 挂到教堂/房间上最自然：「雾 = 这个物体的包围盒」 | ① 没有 Renderer 时是全 0 → **雾静默消失**，最难查；② **旋转会被撑大**（旋转 45° 的 10 m 立方 → 14.1 m）；③ 动画物体的 bounds 每帧变 → 盒会「呼吸」 |
| `Collider.bounds` | 世界 AABB | 与物理对齐 | 同上，还要多一个 collider |
| 组件自带 `center/size`（局部） | 8 角点 → 世界 AABB | 不依赖任何其它组件、可控 | 要手动摆 |

建议：组件加 `boundsSource`（`RendererAuto` / `ManualLocalBox`），两者**统一产出世界 AABB**（6 floats）。`OnValidate` 对下列情况报 warning：没有 Renderer、`size` 任一分量 ≤0、非均匀缩放、`RendererAuto` 模式下 GO 有旋转（提示包围盒已外扩）。

#### 5.7.2 世界 AABB 还是 OBB

v1 只吃世界 AABB：每盒 64 B、shader 6 次 slab、无矩阵乘。OBB（传 3×4 矩阵 + 局部盒）其实只多 ~12 flops，但会引入「非均匀缩放时 `t` 不再等于世界米」这个单位坑，放迭代。代价是旋转的雾盒外扩一点，通常可接受。

⚠️ 比旋转更常见的作者向问题：**AABB 对非盒形物体会明显外扩**。挂在整栋教堂/城堡上，雾会把塔楼外、墙体外的空气一起填满，出现「室内外都起雾 / 雾从墙外渗进来」。正确用法是**专门建一个空 GO（或缩放到所需范围）当雾体**，而不是挂在复杂的建筑 mesh 上。

#### 5.7.3 组件可以带 Renderer，但它的 mesh 不参与路径追踪（S1 实施修订）

> **实施修订（2026-12-01）**：本节原结论是「组件绝对不能带 Renderer」的硬红线。实际实现改成
> 「允许带，但自动从 PT 里排除」：`ModelManager` 建场景时跳过 `PtFogBox.IsFogVolume(transform)`
> 为真的所有 `MeshFilter` / `SkinnedMeshRenderer`（即挂了**启用中** `PtFogBox` 的 GO 及其子树）。
> 因此可以直接拿一个 Cube 当雾体：它只负责提供 AABB，不进 BLAS/TLAS、不挡阴影射线、也不被 PT 着色。
> 组件被禁用后 mesh 会重新参与 PT，行为可预期。

如果不做这个排除，雾盒 GO 一旦带 `MeshRenderer`（比如想「看得见盒子」）：

1. `ModelManager` 会把它当几何收进实例 / TLAS；
2. 那个面片变成一堵实体墙，`traceShadowTransmission` 会被它挡住 → **光柱整片消失**；
3. 它自己还会被 PT 着色，画面里多一块东西。

可视化一律用 `OnDrawGizmos`（只在编辑器画，不进任何加速结构）。仍建议把组件挂在**专门当雾体的 GO**（空 GO 或简单 Cube）上，而不是整栋建筑——AABB 对非盒形物体会明显外扩。

#### 5.7.4 每帧更新（动态，已确认需要）

既然雾盒要动，就**不走 `VPT_SceneUpdate`**——那条路只在场景构建时上传一次，`ModelManager` 重建场景还会把它冲回旧值；两套上传并存 = 两个真相来源，必然踩「改了组件没生效」。

| 项 | 做法 |
|---|---|
| 缓冲 | `binding 20` 的 SSBO 用 `HOST_VISIBLE \| HOST_COHERENT`、按 `sizeof(VPT_FogBox) × MaxFogBoxes` 一次分配、**永久 map**（与现有 UBO 同款，`vpt_dispatch.cpp:342`） |
| 上传 | `VPT_UpdateFogBoxes(const VPT_FogBox*, int count)`：`memcpy` 到 mapped 指针 + 记录 count。**由 `PathTraceRendererFeature.Execute` 在 `PrepareDispatch` 之前调用**（同一函数内、同一帧，没有跨帧时序问题；不要用 `LateUpdate`，SRP 下执行顺序不保证） |
| 同步 | 把现有 `uboBarrier` 扩成 2 个 `VkBufferMemoryBarrier`（UBO + 盒数组），同样是 `HOST_WRITE → SHADER_READ`，位置不变（`vpt_dispatch.cpp:1148`） |
| 帧在飞 | 与现有 UBO **同一套假设**：单缓冲 + 4 套描述符环（`kDescRingSize = 4`，注释写「覆盖 Unity 最多 ~3 帧在飞」）⇒ 最多 1~3 帧的数据年龄。相机矩阵看不出来，移动的雾盒也看不出来（最多滞后 1 帧）。若真出现「雾盒比物体快半帧」，把盒数组改成 4 份 ring buffer、按 set 下标写描述符即可——**不改 shader** |
| 上限 | `MaxFogBoxes = 16` **定稿**：C#/C++ 同名常量，shader 里是编译期循环上界 `MAX_FOG_BOXES`；SSBO 定长 `16 × 64 B = 1024 B`；超出部分截断 + 限频 warning |

> 这条设计的好处：拖动 GO、拖 `sigmaT` 滑杆、开关 `contribute` 全部**实时生效**，调参体验和 `PostGraphSettings` 一样。

#### 5.7.5 组件字段与数据布局

| 字段 | 类型 | 说明 |
|---|---|---|
| `boundsSource` | enum | `RendererAuto` / `ManualLocalBox` |
| `manualCenter` / `manualSize` | Vector3 | 局部空间，`ManualLocalBox` 时生效 |
| `sigmaT` | float | 消光（1/m），0 = 关闭该盒 |
| `albedo` | Color | 单次散射反照率（`σs = σt·albedo`），决定雾/光束颜色 |
| `g` | float | HG 非对称因子，`0` = 各向同性，`0.3~0.6` = 丁达尔 |
| `contribute` | bool | 临时关掉某个盒而不删 GO |
| `forceTransmittanceOne` | bool | 美术开关：开时该盒的 T（透射率）固定为 1.0，只保留散射 S、不衰减其后场景；关时无作用 |
| `scatterScale` | float | 美术参数：整体缩放该盒对 S 的贡献（缩放散射源 σs），不影响 σt / T |

每盒 **64 B（4×vec4）**，字段顺序与 §7 的「雾盒 SSBO 布局」一一对应：

```
vec4 mn;      // xyz = 世界 min, w = sigmaT
vec4 mx;      // xyz = 世界 max, w = g
vec4 albedo;  // rgb = albedo, w = 预留（falloff / flags）
vec4 params;  // x = 固定 T=1 开关(0/1), y = S 整体缩放, zw = 预留
```

#### 5.7.6 收集与刷新（C# 侧）

`FogBoxManager` 照 `LightManager` 的形态写（静态 `Instance`、`Awake` 收集、`FogBoxes[]`、`logBuildStats`），但**刷新是每帧的**：

1. 收集（只在 `Awake` / 场景切换 / `dirty` 时）：`FindObjectsOfType<PtFogBox>()`，缓存引用数组，跳过 `null`、`!activeInHierarchy`；
2. 每帧 `RefreshAndUpload()`（由 `Execute` 调用）：遍历缓存，跳过 `!enabled || !contribute`；
3. 每个盒 `TryGetWorldAABB()` → `min/max`（`RendererAuto` 下即 `renderer.bounds`，Unity 内部已缓存，开销可忽略）；
4. 剔除退化盒（任一轴 `max-min <= 1e-4`）并**限频** `LogWarning`（每帧刷屏会拖垮编辑器）；
5. 截到 `MaxFogBoxes`，写入 `VPT_FogBox[]`，调 `NativeBridge.VPT_UpdateFogBoxes(...)`。

> 命名：组件 `PtFogBox` + 收集器 `FogBoxManager`（"PT AABB FOG" 里的 PT/AABB 不必进类名，后面换 OBB 不用改名）。

---

## 6. 实现步骤（每步独立可验证）

> 每步结束都要**能单独回滚并单独验收**；验收不依赖下一步的实现。
> 着色器改动一律三步走：`build_shaders.ps1` → `cmake --build` → 确认 DLL 已拷到 `Assets/Plugins/x86_64`。

### S0 基线（0.5 d，不写代码）

| 项 | 内容 |
|---|---|
| 做什么 | 固定相机（禁用 `CameraController`），分别记 568×320 与 960×540 的 `[PT-GPU]` 数字（60 帧平均，需累计 180 帧） |
| 验证 | 拿到「路径追踪 / DLSS-RR / 合计」三个基线数字；确认当前 `[PT-GPU]` 里**没有**雾阶段 |
| 通过判据 | 基线数字写回本文件 §8；否则后续所有 +% 都没有意义 |
| 回滚 | — |

### S1 资源与参数通路（2.0 d）—— 只证明「管道通」，不产生任何雾 ✅ 已完成

| 项 | 内容 |
|---|---|
| 做什么 | ① UBO 三侧加 1×vec4（`enabled / debugMode / boxCount / maxLights`，补 `static_assert`）；② 新增 `fogRT` → `s_OutputViews[6]`（数组 6→7）+ `binding 19`；③ 新 raygen `fogRgen()`，**只写 `(0,0,0,1)`**；④ SBT 加 group 5 + 第二次 `TraceRays`；⑤ PostGraph 加 `FogCompositePass`（`C = C·a + rgb`）；⑥ 雾图 + 参数进 `FrameInputs`；⑦ `PtFogBox` 组件 + `FogBoxManager` + `binding 20` host-visible SSBO + `VPT_UpdateFogBoxes()` 每帧上传（§5.7.4） |
| 验证 | ① 开关雾（`fogEnabled`）各跑 30 帧：画面**逐像素完全一致**（合成 pass 读到的是 `(0,0,0,1)`）；② 场景里摆 3 个 `PtFogBox`，RenderDoc 里盒数组条数 = 3、`min/max` 与包围盒一致；③ Play 中拖动 GO / 拖 `sigmaT` 滑杆 / 关 `contribute`：盒数组**当帧**变化（看 RenderDoc 或打印 count） |
| 通过判据 | ① 无校验错误、无验证层报错；② 雾图全为 `(0,0,0,1)`；③ 关/开雾两帧像素 diff = 0；④ 盒数组上传/剔除正确（禁用、`contribute=false`、退化盒都不出现）；⑤ 快速拖动 GO 时盒数据不撕裂（最多滞后 1 帧） |
| 回滚 | 删合成 pass（`PostGraphPipeline.cs` 一行）即恢复旧链路 |
| 常踩 | binding 下标、`i<6` 循环漏改、`fogRT` 被 Unity 每帧换句柄（现有代码已处理，照抄）、盒数组为空时要绑占位 buffer（不能绑 null）、上传必须发生在 `PrepareDispatch` 之前 |

> **这一步最值钱**：它把「资源 / 描述符 / SBT / 第二个 dispatch / 后置合成」全部隔离出来验证，后面任何一步出错都不可能是管线问题。

### S2 盒裁剪 + 纯吸收（1.0 d）✅ 已完成

> **实施修订（2026-12-02）**：段起点取 `max(t0, 0)` 而非 `max(t0, near)`——near 是投影产物，
> 用 near 会让 10 m 手算校验差 1.5%（正好卡在 ±1% 判据上）。另：`hitT` 从渲染分辨率的 `gbuffer0.w`
> 双线性重采样（存储坐标系），因为雾图是输出分辨率。

| 项 | 内容 |
|---|---|
| 做什么 | 相机射线生成（输出分辨率、**不加 jitter**）→ §4.1 段裁剪 → §4.2 写 `T`，`S=0` |
| 验证 | ① 调试图：把 `T` 直接写进颜色，看盒内灰度、盒外纯白、边界是否是一条**锐利的直线**；② 手算校验：相机在盒内、视线穿过 10 m、`σt=0.05` ⇒ `T=exp(-0.5)=0.6065`，逐像素读数应落在 ±1% |
| 通过判据 | 盒外 `T==1` 严格成立；盒内 `T` 随距离单调；边界无锯齿、无软边（**这是决策 ② 的核心验收点**）；与 30 帧前的帧完全一致（无闪烁） |
| 回滚 | `fogEnabled=0`（raygen 写 `(0,0,0,1)`） |
| 常踩 | 射线方向与 PT 不同源（必须先确认相机矩阵与主 PT 一致，只差分辨率与 jitter）；Y 翻转 |

### S3 太阳单次散射（1.0 d）✅ 已完成（可见性已改 marching）

> **实施修订（2026-12-02）**：原方案「每灯 1 条 `traceShadowTransmission(P_mid, ...)`」实测出两个硬伤
> ——影子随相机游移、彩窗纹理像贴在盒面（原因见 §4.3 修订）。现已改成**沿段 marching：每步 1 条射线，
> 按 `exp(−σt·(t−s0))·h` 加权累加**，步长由 Inspector 的 `fogStepSize`（默认 0.25 m）控制，上限 1024 步。
> `T` 与 `T_light` 仍是解析的。数学上 `vis≡1` 时 marching 结果严格等于原闭式解。

| 项 | 内容 |
|---|---|
| 做什么 | 只对 `lights[]` 里 `type==1` 的方向光：`p_HG` + §4.5 `T_light` + 沿段 marching 累积 `vis`（每步 1 条 `traceShadowTransmission`，maxT 用 `1e34`）→ 写 `S` |
| 验证 | ① 教堂场景：彩窗投出**彩色**光柱（颜色来自 `traceShadowTransmission` 的玻璃透射，不是雾给的）；② 太阳方向 ±15°：光柱跟着转；③ 把彩窗换成不透光：光柱消失 |
| 通过判据 | 光柱位置 = 窗的投影；光束在**窗前**截止（盒在室内侧）；`σs` 加倍（= `albedo` ×2，σt 不变）→ 亮度加倍（线性）；`g` 从 0 调到 0.6，迎光方向明显变亮；**相机横移时影子钉在世界空间**、**彩窗纹理有厚度** |
| 回滚 | `σs=0`（`albedo=0`）⇒ 退回 S2；或 `fogMaxLights=0` |
| 常踩 | `cosθ` 符号（`D` 是「眼→点」，`toL` 是「点→光源」，写反会让迎光变暗）；阴影 maxT 用 `1e34`（不能用盒出口，否则盒外的墙挡不住光）；`T_light` 漏乘；**marching 步长过大 → 细遮挡漏采、影子边缘阶梯** |

### S4 全部光源（1.0 d）✅ 已实现（待验收）

> **实施修订（2026-12-02）**：S3 已把「每灯 1 条可见性射线」改成**沿段 marching，每步 1 条**（§4.3 修订）。
> 所以 S4 的「每灯 1 条」应读作「每灯每步 1 条」；点光不再需要 §4.4 的「2 点求积」——
> marching 的每一步天然就是一个求积点，直接在该步求 `1/d²` + `range` 衰减即可（代码量更小）。

| 项 | 内容 |
|---|---|
| 做什么 | 遍历 `cam.lightCount` 全部灯，方向光 / 点光都在 marching 的每一步求值 |
| 验证 | ① 逐灯开关（C# 侧把某盏灯的 color 临时置 0）：其贡献消失、其它不变；② 点光放到雾盒内：盒内出现以灯为中心的亮斑，且被遮挡物切断 |
| 通过判据 | 成本随灯数**线性**增长（§8 表）；灯顺序不影响结果（累加必须可交换）；`lightCount=0` 时退化为纯吸收 |
| 回滚 | `fogMaxLights` 限制只算前 N 盏（建议 4） |
| 常踩 | 点光 `range` 截断造成的亮度台阶（§4.6）；`1/d²` 在采样点靠近灯时爆亮（firefly → 整帧发白） |

### S5 打磨（1.0 d）

| 项 | 内容 |
|---|---|
| 做什么 | ① 调试视图 `debugMode`：0=关 / 1=T / 2=S / 3=盒 mask / 4=仅可见性；② 可见性抗锯齿：对 `S` 做**掩码归一化的 3×3 平滑**（`S = blur(S·mask)/max(blur(mask),ε)`，避免把 `S` 糊到盒外）；③ 全局参数资产（照 `PostGraphSettings`）：雾开关 / `debugMode` / `fogMaxLights`，**盒参数留在 `PtFogBox` 组件上**；④ 曝光与实际亮度对齐 |
| 验证 | 每张调试图对照 §10；扫视移动 5 m，盒边界不爬行、不闪烁 |
| 通过判据 | §10 全表通过 |
| 回滚 | `debugMode=0` + `fogEnabled=0` |
| 常踩 | 平滑把 `S` 糊出盒外（必须带 mask 归一化）；Bloom 把雾的边缘放大成光晕（顺序错） |

### S6 重叠盒精确分段（迭代，+1.0~1.5 d，可延后）

> 盒列表与 SSBO 已在 S1 建好（§5.7），这里只补「重叠时不能各自乘 T」这一件事。

| 项 | 内容 |
|---|---|
| 做什么 | ① 视线与所有盒求交 → 收集 ≤2N 个边界；② 排序 → 得 ≤2N+1 段，每段内 `σt = Σ` 落在该段的盒（**消光相加**），每段独立 §4.2/§4.3；③ 段数上限保护（`2N+1 ≤ 33`） |
| 验证 | 两个重叠盒的重叠区：`T = exp(-(σt1+σt2)·L)`，不是 `T1·T2`；单盒配置下与 S5 **逐像素一致**（回归保护） |
| 通过判据 | 重叠区亮度正确；盒数从 1 加到 4，结果与手算一致；成本仍随可见盒数线性 |
| 回滚 | 盒列表长度 1 即退化为 S5 的「逐盒相乘」近似 |

---

## 7. 改动点清单

> 行号以当前工作区为准；合并前请复核（历史文档的行号已漂移过一次）。

| 层 | 文件 | 位置 | 改动 |
|---|---|---|---|
| C# 新组件 | `Assets/Scripts/PtFogBox.cs` | 新建 | §5.7.5 的字段 + `TryGetWorldAABB()` + `OnDrawGizmos` + `OnValidate` 警告 |
| C# 收集器 | `Assets/Scripts/FogBoxManager.cs` | 新建 | 照 `LightManager.cs`：`Instance` / `Awake` 收集 / `FogBoxes[]` / 剔除与上限 |
| C# 参数 | `Assets/Scripts/PathTraceRendererFeature.cs` | `:37-70` Inspector | 只放全局开关 + `debugMode`；盒参数在组件上 |
| C# 组装 | 同上 | `:507-532` 填 `camData` | 填 1×vec4（`enabled / debugMode / count / maxLights`） |
| C# 结构 | `Assets/Scripts/NativeBridge.cs` | `:520-530` 附近 | 新增 `VPT_FogBox`（64 B）+ `extern VPT_UpdateFogBoxes(IntPtr, int)`；**补 `Marshal.SizeOf` 断言** |
| C# 结构镜像 | 同上 | `:534-553` `VPT_CameraData` | 追加 1×`float[]`（`fogParams`） |
| C# RT | 同上 | `:884-904` `EnsureRTs` | 新增 `fogRT`（输出分辨率、RGBAHalf、Bilinear） |
| C# 前置段 | 同上 | `:540-552` | `FogBoxManager.RefreshAndUpload()` + `VPT_UpdateFogBoxes()` 必须在 `PrepareDispatch` **之前**；`PrepareDispatch` 多传 `fogRT` |
| C# 后置段 | 同上 | `:603-604` `Present` | 把 `fogRT` 放进 `FrameInputs` |
| C# PostGraph | `Assets/Scripts/Rendering/PostGraph/FrameInputs.cs` | 结构体 | 加 `RenderTexture Fog` |
| C# PostGraph | 同上 | `PostGraphPipeline.cs:34` | `Import(Fog)` → 插 `FogCompositePass`，在 Bloom **之前** |
| C# 新 Pass | 同上 | 新建 `Passes/FogCompositePass.cs` | 照 `TonemapPass.cs` 的写法；一个全屏 shader |
| C# 新 shader | `Assets/Shaders/` | 新建 | `C = C·a + rgb`（一个 `Blit` 材质，无分支） |
| C++ 类型 | `NativePlugin/src/vpt_types.h` | `:120-135` / 新增 | `VPT_CameraData` 追加 1×vec4；新增 `VPT_FogBox`（64 B，`static_assert` 钉死）。**`VPT_SceneUpdate` 不动**——盒走每帧上传（§5.7.4） |
| C++ UBO | `NativePlugin/src/vpt_dispatch.cpp` | `:128` 208 B → 224 B | 追加 1×vec4 |
| C++ 填充 | 同上 | `:439-465` | 逐字段赋值；`memcpy` 字节数跟着改（208 → 224） |
| C++ SSBO | 同上 | `:193` 旁 | `binding 20` 盒数组：`HOST_VISIBLE\|COHERENT`、定长 `16 × 64 B = 1024 B`、永久 map（照 `:342` 的 UBO 写法） |
| C++ 上传 | 同上 | 新增导出 | `VPT_UpdateFogBoxes(const VPT_FogBox*, int)` → `memcpy` + 记 count |
| C++ barrier | 同上 | `:1148` | `uboBarrier` → 2 个 buffer barrier（UBO + 盒数组），`HOST_WRITE → SHADER_READ` |
| C++ 描述符 | 同上 | `:193` 19 → 21 | `binding 19` 雾图 STORAGE_IMAGE、`binding 20` 盒数组 STORAGE_BUFFER（pool 计数同步 +1/+1） |
| C++ 输出槽 | 同上 | `:60/:429/:1157/:1211` | `s_OutputViews`/`kOutputFormats`/barrier 数组 6 → 7 |
| C++ SBT | `NativePlugin/src/vpt_rt.h` | `:69` | `kGroupCount` 5 → 6 + `kGroupFogRaygen` |
| C++ pipeline | `NativePlugin/src/vpt_dispatch.cpp` | `:250-286` | 新 stage + 新 group |
| C++ 派发 | 同上 | `:1191-1207` | 第二次 `TraceRays`（raygen 偏移 + 输出分辨率 extent） |
| Slang | `NativePlugin/shaders/pt.slang` | 新增 | `fogRgen()` 入口 + 盒裁剪 + 闭式积分 |
| Slang | `NativePlugin/shaders/pt_common.slang` | 复用 | `traceShadowTransmission()`、`sampleLightContribution()` |
| 构建 | — | — | **三步全做**：`build_shaders.ps1` → `cmake --build` → DLL 已拷到 `Assets/Plugins/x86_64` |

**UBO 新增字段布局（1×vec4 = 16 B，208 → 224）**

| 偏移 | 字段 | 含义 |
|---|---|---|
| 208 | `fogParams` (vec4) | x = `enabled`，y = `debugMode`，z = `fogBoxCount`，w = `fogMaxLights` |

**雾盒 SSBO 布局（binding 20，64 B / 盒，对齐 GLSL `vec4[4]`）**

| 偏移 | 字段 | 含义 |
|---|---|---|
| 0 | `mn` (vec4) | xyz = 世界 AABB min，w = `sigmaT`（1/m） |
| 16 | `mx` (vec4) | xyz = 世界 AABB max，w = `g`（HG 非对称） |
| 32 | `albedo` (vec4) | rgb = 单次散射反照率（`σs = σt·albedo`），w = 预留（falloff / flags） |
| 48 | `params` (vec4) | x = 固定 T=1 开关（0/1），y = S 整体缩放，zw = 预留 |

> 顺序必须 C# / `vpt_types.h` / `pt_common.slang` 三侧完全一致。std140/std430 下 vec4 天然 16B 对齐，无隐式 padding；`VPT_FogBox` 与 `VPT_Light` 一样用 `static_assert(sizeof(...) == 64)` 钉死。

---

## 8. 性能预算

### 8.1 每像素成本

| 项 | 代价 |
|---|---|
| 盒 slab 测试 | ~20 flops（盒外像素到这里就结束） |
| 段裁剪 + `T` | ~10 flops + 1 `exp` |
| 每盏方向光 | 1 条阴影射线 + 1 `exp`（`T_light`）+ ~25 flops + 1 `pow`（HG） |
| 每盏点光 | 1 条阴影射线 + 2×(1 `sqrt` + 1 `exp` + ~20 flops) |
| 合成 | 1 mul + 1 add（全屏，无分支） |

### 8.2 射线数

| 配置 | 每帧阴影射线 | 备注 |
|---|---|---|
| 只有方向光 | 526k（= 967×544） | 全部平行、命中分散但方向一致，遍历最便宜 |
| +2 点光 | 1.6M | 点光方向逐像素发散，是主要开销 |
| +4 点光 | 2.1M | 建议 `fogMaxLights` 截断 |

> **关系统计**：射线数 ∝ 灯数 × **雾盒在屏幕上的覆盖面积**（不是整屏）。盒只占屏 30% 时，`全部 4 灯` ≈ 0.63M 条。
> 对比基线：现有整帧 ≈ 1.0M 条混合射线（调研 §6.3 推算：主光线 182k + 弹射 ~364k + NEE ~454k）。

### 8.3 预期（**未实测，S0 后用实测替换**）

| 场景 | 预估 |
|---|---|
| 1 方向光 + 盒占屏 30% | PT 段 +3~8% |
| 1 方向光 + 2 点光 + 盒占屏 100% | PT 段 +20~40% |
| 同上但 4 点光 | 可能 +50% 以上 → 用 `fogMaxLights=2` 降级 |

**判定门槛**（沿用调研 §6.5）：PT 段 ≤ +50%，总帧劣化 ≤ 10%，连续 10 分钟无设备丢失（`VPT_GetDeviceStatus()` 保持 0）。

---

## 9. 已知限制（写进美术/策划的口径，不是 bug）

| # | 限制 | 现象 | 缓解 |
|---|---|---|---|
| ① | 不衰减物体受光 | 浓雾里物体边缘「太干净」、不发灰 | σt 控制在 0.01~0.05 /m；或后续在 pass 1 里对直射项乘一次近似透射 |
| ② | 无多次散射 | 浓雾核心偏暗、偏平 | 同上；真要多次散射得回形态 C |
| ③ | 雾不在反射/折射/镜面里 | 镜子里是「无雾世界」 | 教堂场景可接受；后续可在次级射线上再调一次（成本 × 弹射数） |
| ④ | 被玻璃截断 | 隔着彩窗看室外时，窗后的雾丢失 | 盒子放室内侧；或后续让 pass 1 额外写一个「雾深度」 |
| ⑤ | 硬边盒 | 盒子截面是一条可见的硬边（不是「雾墙」，是边界） | 这本来就是决策 ② 要的；若嫌硬，加 falloff 就必然退回 marching（§11） |
| ⑥ | 点光 `range` 硬截断球 | 段跨过 range 边界时亮度有小台阶 | 已知近似；必要时按 range 球面切段 |
| ⑦ | 单采样可见性 | 光柱边缘有像素级锯齿 | S5 的掩码归一化 3×3 平滑 |
| ⑧ | 重叠盒按 τ 相加近似 | 重叠区偏暗（消光被多算一次） | S6 精确分段；v1 里让盒尽量不重叠 |
| ⑨ | **AABB 对非盒形物体外扩** | 挂在教堂/城堡上时雾会漫到墙外、塔楼外 | 用专门的空 GO 当雾体（§5.7.2），不要挂在复杂 mesh 上 |
| ⑩ | `RendererAuto` 模式下旋转会撑大盒 | 转 45° 的盒子雾范围变大 | 组件旋转前先确认；或改用 `ManualLocalBox` 自己摆 |
| ⑪ | 盒数据最多滞后 1 帧 | 高速移动时雾与物体错开半帧 | 与现有 UBO 同一套单缓冲假设；要更严就上 4 份 ring buffer（§5.7.4） |

---

## 10. 验收清单

**客观（逐条可判定）**

1. `fogEnabled=0` 与改动前**逐像素一致**（diff = 0，不是「看起来一样」）；
2. 盒外 `T==1`、`S==0`；盒内 `T` 随距离单调递减；手算校验（`exp(-σt·L)`）误差 ≤1%；
3. **盒边界在屏幕上是一条锐利直线**（决策 ② 的判据，低分辨率方案会直接挂在这里）；
4. 太阳方向 ±15° → 光柱跟随；光柱在窗前截止；把彩窗改成不透光 → 光柱消失；
5. 光束颜色随彩窗颜色变化（验证 `traceShadowTransmission` 真的被复用）；
6. 逐灯开关：某盏灯的贡献可独立消失；
7. 组件级：`contribute=false` 的盒不产生任何雾；把组件挪走/缩放到墙外，雾跟着消失；`boxCount=0` 时画面与关雾一致；
8. **动态**：Play 中拖动雾盒 GO，雾当帧跟随（≤1 帧滞后）、无跳变/撕裂；拖 `sigmaT` 滑杆实时变浓；
9. 静止 60 帧：雾区帧间 RMS ≈ 0（无闪烁）；
10. 相机横移 5 m：盒边界无爬行、无跳变；
11. 性能：PT 段 ≤ +50%，总帧劣化 ≤ 10%；
12. 连续 10 分钟无 `VK_ERROR_DEVICE_LOST`。

**主观（对照观察）**

- 光柱的「体积感」：遮挡物投影切成几段，而不是整束忽明忽暗；
- 雾的亮度在 `L` 方向不应是常数（`T_light` 生效），越靠近光越亮；
- 与关雾基线交替 A/B 10 次，不出现「雾让画面整体发灰/发白」的误判。

---

## 11. 后续迭代（按性价比排序）

| 优先级 | 项 | 理由 |
|---|---|---|
| 高 | `fogMaxLights` + 灯的重要性排序 | 决策 ① 说的「后面再优化」就是把每灯一条射线降到 1~2 条 |
| 高 | 重叠盒精确分段（S6） | 场景需要多个重叠雾团时的唯一正确做法 |
| 中 | OBB（传 3×4 矩阵 + 局部盒） | 旋转的雾盒不再外扩；注意非均匀缩放的 `t` 单位 |
| 中 | 软边 falloff | 观感更接近 UE 的体积雾；但会**退回 marching**，成本模型整个换一套（§4.3 的闭式失效） |
| 中 | 可见性的时间/空间复用 | 光柱边缘更干净，且能降射线数 |
| 低 | 点光 4 点求积 / equiangular | 只在灯很近、段很长时才看得出差别 |
| 低 | 雾参与反射（次级射线再调一次） | 成本 × 弹射数，收益在教堂场景不明显 |

**明确不做**：全局高度雾（决策 ⑤）、把雾盒塞进 TLAS（调研 §12.8 的三处硬冲突）、用 URP 的雾/深度（PT 路径下没有输入，调研 §3.4）。

---

## 12. 参考

- `doc/PT体积雾接入可行性调研.md` — 形态 A~E、介质数学、CPU 探针结果、RR 风险清单（本文多处引用其结论）
- `doc/PT体积散射方程与采样原理.md` — 散射方程与采样推导
- `doc/PT半透明材质渲染流程.md` — 半透明/玻璃透射的现有流程（`traceShadowTransmission` 的语义）
- `doc/RT_pipeline整体切换实现方案.md` — SBT / 描述符 / RT pipeline 的现有结构
- `doc/PT管线RenderGraph接入可行性调研.md` — PostGraph 的定位与插入点
- 代码：`NativePlugin/shaders/pt.slang`、`pt_common.slang`、`NativePlugin/src/vpt_dispatch.cpp`、`vpt_rt.h`、`Assets/Scripts/PathTraceRendererFeature.cs`、`Assets/Scripts/Rendering/PostGraph/`

---

## 13. 实施记录（S1~S3，2026-12-02）

### 13.1 文件清单

**新增**

| 文件 | 作用 |
|---|---|
| `Assets/Scripts/PtFogBox.cs` | 场景侧雾盒组件：`boundsSource`(RendererAuto/ManualLocalBox)、`sigmaT`/`albedo`/`g`/`contribute`；`TryGetWorldAABB()`、Gizmos、OnValidate；`IsFogVolume()` 供 ModelManager 排除雾盒体的 mesh |
| `Assets/Scripts/FogBoxManager.cs` | 收集器：dirty 重扫 + 60 帧兜底、退化盒限频剔除、截断到 16、pinned 缓冲每帧上传；`RefreshAndUpload()` 由 Pass 在 `PrepareDispatch` 之前调用 |
| `Assets/Scripts/Rendering/PostGraph/Passes/FogCompositePass.cs` | `C_out = C_in·T + S`，含 `debugMode` 与 `FogValid` 透传 |
| `Assets/Shaders/PostFogComposite.shader` | 上述 pass 的 shader（`Hidden/URPPT/PostFogComposite`） |
| `Assets/Editor/FogDebugMenu.cs` | 菜单 `URPPT/雾/回读雾图（Play 中）` |
| `Tools/copy_plugin.ps1` | 换 DLL 的标准流程：校验 Unity 未运行 → 拷贝 → 比对 SHA256 → 打印 SPV 指纹 |

**修改**：`pt_common.slang`（binding 19/20、UBO 240B、`VPT_FogBox`、`MAX_FOG_BOXES`/`MAX_FOG_STEPS`）、`pt.slang`（`fogRgen` + 段裁剪 + marching）、`vpt_dispatch.cpp/.h`（21 bindings、7 输出槽、雾盒 SSBO、barrier、第二次 TraceRays、`UpdateFogBoxes`）、`vpt_rt.cpp/.h`（6 groups / 2 条 raygen 记录 / `kRaygenRecord*`）、`vpt_api.cpp/.h`、`vpt_types.h`、`NativeBridge.cs`、`PathTraceRendererFeature.cs`、`FrameInputs.cs`、`PostGraphPipeline.cs`、`ModelManager.cs`（排除雾盒 mesh）。

### 13.2 数据布局（已用 static_assert / Marshal 断言钉死）

| 结构 | 大小 | 关键字段 |
|---|---|---|
| `VPT_CameraData` | 224 B | `fogParams`(208: enabled/debugMode/boxCount/maxLights)、`fogParams2`(224: stepSize) |
| `PathTraceCameraUBO` | 240 B | 同上（+ `fogParams2`）；`static_assert` 校验 208/224 两个偏移 |
| `VPT_FogBox` | 64 B | `mn`(xyz=min, w=σt)、`mx`(xyz=max, w=g)、`albedo`(rgb)、`params`(x=固定 T=1, y=S 缩放) |
| 雾盒 SSBO | 16×64 B | binding 20，`HOST_VISIBLE|COHERENT` 永久 map |

`fogParams.z`（盒数）由 **native 按本帧实际上传数量覆写**，避免 C# 与 SSBO 两个真相来源。

### 13.3 每帧顺序（必须保持）

```
Execute:
  EnsureRTs(w,h,outW,outH)              // 重建 fogRT（输出分辨率）+ fogValidFromFrame
  FogBoxManager.RefreshAndUpload()      // ← 必须在 PrepareDispatch 之前
  camData.fogParams / fogParams2 填充
  NativeBridge.PrepareDispatch(..., fogRT, fogW, fogH)   // UBO + 描述符
  IssuePluginEvent(EventPathTrace)
  MotionVector compute → DLSS RR Evaluate
  Present(...) → PostGraph(FogComposite → Bloom → Tonemap) → Blit
```

native `RenderCallback`：barrier 1（7 图 → GENERAL）→ TraceRays#1（PT）→ **RAW barrier（gbuffer0）** → TraceRays#2（雾）→ barrier 2（7 图 → SHADER_READ_ONLY）。

### 13.4 验收工具

- **F8**（Game 视图聚焦）或菜单 `URPPT/雾/回读雾图`：把雾图 blit 到 ARGBFloat 临时 RT，下一帧回读并打印
  `T min/max/mean`、`T==1`/`T<1` 像素数、`S max/mean`、`center T/S/rgb`、`max|ΔT|`（相邻像素最大跳变，验"无阶梯"）、中心行剖面。
- **`fogDebugMode`**：0 正常合成 / 1 T / 2 S / 3 盒 mask / 4 同 2。

### 13.5 实测记录

| 项 | 数据 |
|---|---|
| S2 手算校验 | 4 m 立方、σt=0.05、`center T=0.81055` ⇒ L=−ln(T)/σt=**4.20 m**，与几何弦长一致 |
| 盒外严格性 | `T==1: 563353 px`、`T<1: 28072 px`，两数相加 = 1025×577，无遗漏 |
| S1 恒等性 | 开关雾逐像素一致；`debugMode=1` 全屏纯白、`=3` 全屏纯黑 |
| 动态 | 拖 GO / 改 σt / 关 `contribute` 当帧生效（`[FogBoxManager]` 日志随数据变化打印，限频 0.25 s） |
| S3 体积感 | 可见性改 marching + **`T_light` 改逐歩**后，`debugMode=2` 下确认"是一根光柱，有体积感"（用户验收通过，2026-12-02） |

### 13.6 待办 / 已知缺口

- S4 点光已接（marching 每步求值），待 Play 验收；S5 的可见性 3×3 掩码平滑尚未接（光柱边缘存在像素级锯齿）。
- 重叠盒仍是「τ 相加」（S6）。
- marching 当前是**纯等步长**，步长由 Inspector 的 `fogStepSize` 控制（默认 0.25 m）。
  曾试过 A（τ 截断）+ C（几何递增步长），因观感不佳已回退，代码也已删除（§14.6）；`fogParams2.y/z` 保留为预留字段。
  **`T_light` 已改为逐歩计算**（2026-12-02，见 §4.5 修订）。剩余优化候选见 §14.4。
- `[PT-GPU]` 里雾的耗时计入「路径追踪」段；S0 跳过，暂无基线数字。已知实测口径：跑满 60 帧会打印分段平均。

---

## 14. marching 优化可行性评估（S3 之后，先评估不实现）

### 14.1 成本模型（现状）

每像素阴影射线数 = `盒数 × 方向光数 × ceil(L / stepSize)`，只对**视线确实穿过雾**的像素计。

- `T` 仍是解析的 → 盒边界锐利性、吸收精度**不受 marching 影响**，优化只可能影响影子/彩窗。
- 步数上限 1024，`h0 = max(stepSize, L/1024)`。

### 14.2 关键观察：精度该按 **光深 τ** 分配，不是按米

单盒、均匀 σt、`vis≈1` 时，段内 `t` 之后的散射能量占比 = `e^(−σt·t)`（因为 `(1−T)` 的尾部正好是这个因子）：

| σt | 37% 能量在 | 5% 在 | 1% 在 |
|---|---|---|---|
| 0.05 | 20 m | 60 m | 92 m |
| 0.3 | 3.3 m | 10 m | 15 m |
| 1.0 | 1 m | 3 m | 4.6 m |

⇒ **「远距离不 marching」的门槛必须写成 τ（例如 τ≥3），不能写成米**。若按米设 `t2=20 m`，在薄雾（σt=0.05）里 t2 之后仍占 63% 能量，把那段退回"单点采样"就等于把"影子随相机游移"的 bug 又放回来——只是换了个地方。

另外，段内只有 `vis` 是高频项；`p`（方向光）沿段恒定，`T_light` 变化最慢，`e^(−τ)` 平滑单调 ⇒ **需要加密的只有 vis 的采样**。

### 14.3 候选方案

| # | 方案 | 原理 | 预期收益 | 风险 | 实现量 |
|---|---|---|---|---|---|
| A | **τ 截断** | `e^(−τ) < ε` 就停止前进（ε≈0.01，即 τ≈4.6）；尾部贡献被 ε 界住 | σt=0.3 时省 40~50%；σt≥1 时省 80%+ | **极低**（误差有严格上界，且尾部本来就暗） | 2 行 + 1 个参数 |
| B | **分档步长（用户方案，τ 阈值化）** | τ<1 用 `h0`；1≤τ<3 用 `4h0`；τ≥3 用解析尾部（单点 vis） | 步数降到 1/4~1/5 | 中：档位边界会出现「采样性格突变」的环状接缝；远档单点采样在小 σt 时仍会游移 | 中，需 2~3 个参数 + 档间混合 |
| C | **几何递增步长** | `h_i = h0·r^i`（r≈1.2），近处固定 h0、远处步长指数增长 | 覆盖 20 m 约 20 步 vs 均匀 200 步（≈10×）；无档位接缝 | 低-中：远段欠采样被 `e^(−τ)` 掩盖；步数随段长离散变化 → 远处可能有轻微"呼吸" | 小（一个循环里改 h 的更新） |
| D | **vis 变化驱动的自适应细分** | 粗 march，发现相邻样本 `vis` 不同就在该区间细分 2~3 级 | 理论最优（射线只花在影子边界上），可能 10×+ | **高**：细于步长的遮挡（细栏杆）会被完全漏掉 → 闪烁；无降噪器时不能靠抖动补救 | 大 |
| E | **半分辨率 S + 掩码双边上采样** | S 在 0.5× 分辨率算（射线数 /4），再按 mask 归一化上采样 | 4× | 中：光柱边缘变软（但 T 与盒边界不受影响）；与 S5 的 3×3 平滑天然重叠 | 中（要一张低分 S RT + 上采样 pass） |
| F | 时间累积 / 抖动采样 | 每帧抖动起点，用运动矢量累积 | 大 | **不建议**：雾在 RR 之后、没有降噪器，抖动会直接变成噪声/火点（§9-⑦ 的教训） | 大 |

### 14.4 结论与建议路线

**可行，但按 τ 而不是米来分档**；且推荐先做 A+C（截断 + 几何递增），把 B（三档）当作它的特例——三档需要额外处理档位接缝，收益并不比 C 高。

1. **阶段 1（低风险，先做）—— 实现后已回退**：A + C 于 2026-12-02 实现（`fogStepMaxOpticalDepth` / `fogStepGrowth` 两个 Inspector 参数），同日因观感不佳回退为纯等步长，细节与可能机理见 §14.6。当前状态：**纯等步长 marching + 可调步长**（`fogStepSize`）。
2. **阶段 2（可选）**：B 的"远段解析尾"。若 τ 截断已经把尾部压到 1% 以下，这一步的收益只剩个位数 %，**优先度低**。
3. **阶段 3（收益最大、风险也最大）**：E（半分辨率 S）。应与 S5 的可见性平滑一起做，因为两者都在处理"S 的空间高频"。
4. **不做**：D（细遮挡漏采 → 闪烁，无降噪器不可控）、F（无降噪器）。

### 14.5 需要实验确认的点

1. 你的场景里雾盒实际覆盖多少屏幕、段长分布如何 → 决定 A/C 的真实收益（可用 F8 的 `max|ΔT|` + 段长统计加一版 dump）。
2. 档位/增长比在**薄雾**（σt=0.01~0.05）下是否出现可见的"呼吸/接缝"——这是 C 与 B 的唯一实质风险。
3. `[PT-GPU]` 的「路径追踪」段在 `fogEnabled` 开/关、`stepSize` 0.5/0.1 下的差值 → 得到真实每步成本，用于给 C 的参数选默认值。
4. 半分辨率 S（E）在彩窗光柱上的边缘软化是否可接受——需要一张 A/B 截图判断，无法用数字定。

### 14.6 A + C 的实现（2026-12-02 实现，**同日回退**）

> **回退记录（2026-12-02）**：A+C 按下面实现并跑通了（SPV 82964），但实测**观感不佳**，已回退为纯等步长 marching。
> 回退方式：先把 C# 参数中性化（`y=1.0`、`z=0`，不需要换 DLL），随后在同日的下一次重建（逐歩 `T_light`）里
> **把这两条分支的代码一并删除**（SPV 82316），`fogParams2.y/z` 保留为预留字段。
>
> **待补充**：具体不佳的表现（是几何递增让远段影子出现大块台阶、采样点随相机漂移导致新的游移，
> 还是 τ 截断让薄雾长段的光柱尾部发暗/截断感）。这条对下一次优化方案的选择很关键。
>
> 可能的机理（供下次参考）：等步长的采样位置是 `s0 + (k+0.5)h`，**间距恒定**，相机移动时采样图案只整体平移；
> 几何递增的采样位置是 `s0 + h0·(r^k−1)/(r−1)`，**间距随距离增大**，相机移动时远段采样点会显著漂移 ⇒
> 远段影子/彩窗边界容易出现"块状跳动"，这恰恰是我们当初把可见性改成 marching 想解决的那类问题。

marching 内层循环（`pt.slang` 的 `fogRgen`，每个「盒 × 方向光」一条，下面为当时启用 A+C 的版本）：

```slang
float3 visSum = 0; float tCur = s0; float hStep = h0;
for (uint si = 0; si < MAX_FOG_STEPS; si++)
{
    if (tCur >= s1 - 1e-5f) break;
    if (sigmaT * (tCur - s0) > tauMax) break;          // A：τ 截断（tauMax <= 0 视为关闭）
    float  h  = min(hStep, s1 - tCur);
    float  tm = tCur + 0.5f * h;
    float  w  = exp(-sigmaT * (tm - s0)) * h;          // 相机→该步的透射 × 步长
    visSum   += traceShadowTransmission(rayOrg + rayDir * tm, toL, 1e34f, false, 0) * w;
    tCur     += h;
    hStep     = min(hStep * stepGrow, 1e6f);           // C：几何递增
}
S += sigmaS * phase * L_sun * T_light * visSum;
```

- `h0 = max(fogStepSize, L / MAX_FOG_STEPS)`：步长下限保护，避免 `stepSize` 设得过小时撞上限后静默欠积分。
- **A 的误差界**：段内 `t` 之后剩余能量占比 = `e^(−σt·(t−s0))`，所以 τ 阈值 4 ⇒ 截掉的尾部 ≤ e⁻⁴ ≈ 1.8%（相对整段），且被截掉的都是最暗的部分。
- **C 的效果**（几何级数求和 `h0·(r^n−1)/(r−1)` 反推步数）：
  - σt=0.3、`stepSize=0.25`、r=1.25 → τ=4（13.3 m）约 **12 步**，等步长需要 53 步（≈4.4×）
  - σt=0.02 → τ=4（200 m）约 **24 步**，等步长需要 800 步（≈33×）
- **不使用 B 的理由**：三档在 τ=1/τ=3 处有"采样性格突变"，会看到一圈环状接缝；C 是指数连续变化，没有接缝，且前几步就是 h0（近处精度不损失）。
- Inspector 参数：`fogStepSize`(0.25 m) / `fogStepGrowth`(1.25) / `fogStepMaxOpticalDepth`(4)。三者都在 `PathTraceRendererFeature` 上，经 UBO `fogParams2.xyz` 传入。
- 验收要点：**`T` 读数必须与 A+C 之前完全一致**（消光仍是解析的，没走 marching）；`S` 的形态不变、只是尾部略暗（≤1.8%）；`fogStepGrowth=1` + `fogStepMaxOpticalDepth=0` 应等价于上一版的纯等步长 marching。

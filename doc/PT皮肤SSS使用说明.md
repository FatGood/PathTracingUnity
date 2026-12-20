# PT 皮肤次表面散射使用说明

项目里无需预放角色。默认材质表为空，所有存量材质仍走原路径。拿到模型后，在编辑模式完成下面的配置再进 Play。

## 首次接入

1. 确认角色尺寸为米制，蒙皮网格开启 Read/Write。使用不透明、关闭 Alpha Clip 的皮肤材质。眼球、牙齿和头发单独分材质。
2. 在场景的 **ModelManager → Skin Materials** 添加一项，拖入角色 Renderer 使用的共享 Material。按材质引用匹配，重复时首项生效。静态和蒙皮网格共用此表。
3. 脸部先只开 **Enable Burley**，权重 1，Distance MM 设为 (1.2, 0.5, 0.25)，Radius Scale 为 1。手臂按需开 **Enable Single Scattering**，从权重 0.5 和 Anisotropy 0.7 开始。耳廓等很薄的区域可另开 **Enable Boundary Transmission**。这些是调试起点。
4. 重新进入 Play。ModelManager 开启 Log Build Stats 时，查看日志中的“皮肤材质”计数。材质表及贴图只在场景构建时打包。
5. 在实际使用的 Renderer 的 **PathTraceRendererFeature** 上切换 Enable Skin SSS、Enable Burley、Enable Single Scattering 和 Enable Boundary Transmission 做对照。全局开关默认允许各分量，只有登记过且启用对应分量的材质才会执行。切换后等待 RR 历史稳定。

## 局部调节

Mask 可留空，等效全白。使用普通线性 RGBA 纹理，关闭 sRGB，沿用 Base Map 的 UV 缩放与偏移，占用现有 MetallicSmoothness 纹理表的一个去重槽位。若无 Alpha 通道，通常采到 1，需关闭不需要的边界透射。

| 通道 | 用途 | 取 0 的效果 |
|---|---|---|
| R | Burley 权重 | 退到局部漫反射，仍可透光 |
| G | 单次散射权重 | 不追踪 HG 散射方向 |
| B | Burley 扩散距离倍率 | 跳过邻点探测 |
| A | 无碰撞穿透权重 | 不选用直接穿过组织的出口 |

例如脸和耳朵共用一张材质时，可在该材质上开启三个分量，脸部涂 (1,0,1,0)，耳廓薄区涂 (1,1,1,1)，在边缘渐变。G 和 A 都为零会跳过内部几何查询。想彻底恢复原 BSDF 应关闭总开关或取消材质登记。

## 路径与限制

- 实现参考 [RTXCR 的组合思路](https://github.com/NVIDIA-RTX/RTXCR/blob/main/docs/RtxcrSssGuide.md)，使用本项目自己的 Slang 着色器。无需额外 SDK、SBT 组或渲染目标。
- 仅相机首命中正面使用完整模型。P0 写 RR 引导图并计算 GGX。漫反射端点在 P0、Burley 邻点或体内路径出口中抽取一个。两个端点分别做直接光采样，后续只选择一条 GGX 或余弦路径。深度 1 起统一使用局部漫反射和 GGX，镜中或隔玻璃看到的皮肤也会简化。
- Burley 使用单轴圆盘投影与首交点近似。探测限定同一 TLAS 实例，跨子网格、开放边界、折叠或擦边失败时回退。头颈材质分缝可能出现不连续，着色颜色沿用 P0 以保留贴图细节。法线应朝外，避免反向面和重叠壳层。
- 体内按 RGB 平均自由程混合抽样。到达对侧之前没有碰撞时可用边界透射；发生一次碰撞时用 HG 抽样，二次碰撞回退到扩散。分量按概率分配漫反射能量。Transmission Scale 调节体内平均自由程，不能替代真实几何厚度。很厚的区域可能几乎看不见透光。
- 每次命中最多一次 Burley 探测和两次内部查询。RR 仍使用 P0 深度、法线、反照率和原有运动矢量，只有 GGX 延续路径写镜面引导。当前运动矢量未包含完整骨骼变形，需用转头、眨眼等动画检查拖影。

## 验证顺序

用斜侧光和靠近脸颊的遮挡物检查投影边缘，逐项对比 Burley 开关。再用背光照耳廓或薄片，分别单开单次散射和边界透射。黑色背景下检查串色、漏光和噪点，最后比较 RR 开关及动画稳定性。性能测试固定内部分辨率、spp、光照与镜头，记录 PT 和 RR 两段耗时。

### 已验证的范围

在独立临时工程的 Windows Vulkan Player 上用四个 1 mm 厚的盒子做静态对照。RTX 3070 Ti Laptop 上分别跑过无 RR、RR Quality 和 RR Ultra Performance。1 spp、深度 4、213×120 重建到 640×360 时确认 RR 创建成功，观察到邻域投影扩散、背光透射与遮罩差异。

随后在主工程 `SampleScene` 接入了真实 PMX 角色（西格莉卡，79,518 顶点、108,179 三角形、43 个材质槽、709 根骨骼），把 `Face_` 与 `Up_Skin` 登记为皮肤材质后在 Vulkan 编辑器内实际 Play 渲染。构建日志确认 `皮肤材质=2、蒙皮实例=43`，43 个蒙皮子网格均注册成功（每个 709 个关节）；截图和接入细节见 [PT西格莉卡皮肤SSS导入记录](PT西格莉卡皮肤SSS导入记录.md)。该角色是静态 T 姿态，没有验证骨骼动画、表情形态键、实时帧预算，也没有做 SSS 开关的定量 A/B；脸和身体属于不同 subMesh，散射探测不跨两者。模型 Readme 禁止非 MMD 视频用途和二次配布，仅限本机验证。

普通路径原有的表面偏移是 5 mm，皮肤首跳使用 0.02 mm，斜光下切换材质会同时改变阴影位置。单看扩散宽度时建议保持皮肤路径开启，通过 Mask R 调节 Burley 权重，避免把偏移变化误判为散射。未启用 RR 时，低采样的透光分支有明显颗粒。

如果独立播放器报告 RR 不可用，可检查 NGX 日志是否提示缺少 vkCreateCuModuleNVX。插件在支持的设备上显式申请 NVX binary import、image view handle 和 KHR push descriptor 扩展，需要在 Vulkan 设备创建前预加载插件。

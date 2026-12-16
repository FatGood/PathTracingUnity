# PT 原始分辨率纹理资源表

场景纹理不再统一缩放为 1024×1024。普通纹理直接引用 Unity 导入的 Texture2D，保留宽高、压缩格式与色彩空间；法线仍转换为 RGBA32 XYZ，但保持源宽高。源图片若已被 Unity Max Size 或平台设置缩小，须调整导入设置才能恢复。

四类纹理各使用 256 个 combined image sampler descriptor。材质 ID 仍是各类表内索引，TEX_NONE 不变。未使用槽位引用该类第一个有效纹理；空类别创建 1×1 占位。超过容量会明确抛错。固定容量避免 runtimeDescriptorArray、partiallyBound、update-after-bind 的额外要求。

NativeBridge 传递四个长期存活的非托管表：首个 pointer-sized 整数为数量，随后为 Texture2D native handles。表在构建时生成，沿用场景退休队列释放。新的导出名 VPT_PrepareDispatchTextures2D 防止旧 DLL 把表地址误读为 Unity 纹理句柄。

设备创建时启用 shaderSampledImageArrayNonUniformIndexing，并检查 descriptor 容量。必须重启 Unity，单纯重新进入 Play 不会重建 Vulkan 设备。Slang 使用 NonUniformResourceIndex 选择独立纹理。当前仍只开放 mip 0，沿用统一 sampler；本改动不实现逐纹理 wrap/filter、纹理流送或 ray-cone LOD。

验证：Slang/SPIR-V 编译、Native Release 编译、C# 项目编译。Unity 实际场景渲染尚需验证：混合 256×256、2048×1024、4096×4096 纹理，法线、金属度、自发光、alpha 裁剪，以及反复进入退出 Play 和重建场景。

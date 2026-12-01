// ══════════════════════════════════════════════════════════════
//  VulkanPathTracePlugin — pt.slang
//
//  Ray Tracing Pipeline 版全场景路径追踪：
//    raygen        2 个：rgenMain（每像素 / 每 sample / 每弹射的迭代循环 + 全部着色）
//                        fogRgen（体积雾合成层，输出分辨率，独立第二次 TraceRays）
//    miss          2 个：天空/环境（rmissMain）、空体穿透（rmissShadow）
//    closest-hit   2 个：主路径只回写命中记录（rchitMain）；阴影被挡置 0（rchitShadow）
//    any-hit       2 个：镂空 alpha cutout（rahitMain）；阴影逐层 Beer + 透射（rahitShadow）
//
//  SBT：maxPipelineRayRecursionDepth = 1（阴影光线从 raygen 发出，不在 CH 里递归）
//       raygen0=rgenMain / raygen1=fogRgen / miss0 / miss1 +
//       hit group 0（CH+AH）/ hit group 1（CH+AH）
//       TraceRay 的 sbtOffset 直接选 group：主路径 0 / 阴影 1
//
//  ｜编译（由 build_shaders.ps1 执行，版本与参数都固定在那里）：
//    slangc pt.slang -target spirv -profile sm_6_6+spirv_1_4 -fvk-use-entrypoint-name
//           -O0 -emit-spirv-directly -o pt.spv
//  ⚠ 必须 -fvk-use-entrypoint-name，否则 8 个入口名被修饰，pName 找不到。
//  ⚠ 不要加 -force-glsl-scalar-layout：会改掉 224B UBO 与 SSBO 的布局。
// ══════════════════════════════════════════════════════════════

#include "pt_common.slang"

// ══════════════════════════════════════════════════════════════
//  G-buffer 写出（Y flip：RA 的 y=0 在顶部，Unity RenderTexture 是自底向上）
// ══════════════════════════════════════════════════════════════

uint2 storeCoordFromPixel(uint2 pixel, uint h)
{
    return uint2(pixel.x, h - 1u - pixel.y);
}

// ══════════════════════════════════════════════════════════════
//  Ray generation — 主循环
// ══════════════════════════════════════════════════════════════

[shader("raygeneration")]
void rgenMain()
{
    uint2 pixel = DispatchRaysIndex().xy;
    // 分辨率只从输出图尺寸取（cam.posFov.w 是 fov，不是宽度）
    uint w = 0u, h = 0u;
    outputImg.GetDimensions(w, h);
    if (pixel.x >= w || pixel.y >= h) return;

    // ── 1. Camera ray generation (with subpixel jitter for DLSS) ──
    // jitterNearFar.xy = Halton jitter in render pixel space [-0.5, 0.5]
    float2 jitter = cam.jitterNearFar.xy;
    float2 uv     = (float2(pixel) + 0.5f + jitter) / float2(w, h);
    float2 ndc    = uv * 2.0f - 1.0f;
    ndc.y         = -ndc.y;

    // row_major 的 UBO 矩阵 → mul(M, v) 等价于 GLSL 的 M * v
    float4 target    = mul(cam.projInv, float4(ndc, 1.0f, 1.0f));
    float3 direction = normalize(mul(cam.viewInv, float4(target.xyz, 0.0f)).xyz);
    float3 origin    = cam.posFov.xyz;

    float nearPlane  = cam.jitterNearFar.z;
    float farPlane   = cam.jitterNearFar.w;
    int   maxDepth   = cam.frameMaxDepth.y;
    uint  frameCount = uint(cam.frameMaxDepth.x);
    uint  spp        = max(cam.samplesPerPixel, 1u);
    float3 ambient   = cam.ambientPad.xyz;
    // HDR 未上传时（占位图是 1×1 黑色）走常数 ambient 回退
    bool  hasEnv     = (cam.frameMaxDepth.z != 0);
    uint  lightCount = cam.lightCount;

    float3 finalRadiance = float3(0.0f);

    // ── DLSS RR specular guide：先把本像素写成「无镜面信息」──
    // 下面只有在 depth 0 真的选中镜面反射 lobe 时才会覆盖它。
    // 写 0 而不是留旧值：guide 每帧被 RR 消费，残留上一帧的距离会让 RR 算错虚拟命中点。
    {
        uint2 guideCoord = storeCoordFromPixel(pixel, h);
        specGuideImg[guideCoord] = float4(0.0f, 0.0f, 0.0f, 0.0f);
    }

    for (uint s = 0u; s < spp; s++)
    {
        float3 rayOrigin    = origin;
        float3 rayDir       = direction;
        uint   seed         = xxhash32(uint3(pixel, frameCount * spp + s));
        float3 radiance     = float3(0.0f);
        float3 throughput   = float3(1.0f);

        // ── Volume 介质状态（每个 sample 独立）──
        // 单介质假设：只支持一层玻璃（教堂窗）；嵌套玻璃/玻璃内水不支持。
        bool   isInsideVolume = false;
        float3 volumeSigma    = float3(0.0f);

        // ── RR specular guide 状态（每个 sample 独立）──
        // depth 0 选中【镜面反射】lobe 时置位并把方向存下来；
        // depth 1 拿到这条射线的命中距离后，两者一起写进 specGuideImg。
        bool   specPending = false;
        float3 specDir     = float3(0.0f);

        for (int depth = 0; depth < maxDepth; depth++)
        {
            // ── Trace primary ray ──
            // tmin：只有相机首段用近裁剪面；后续 bounce 必须从 0 起，
            // 否则 < nearPlane(0.3m) 的几何会被跳过——12mm 玻璃的后表面永远命中不到。
            float tmin = (depth == 0) ? nearPlane : 0.0f;

            RayDesc ray;
            ray.Origin    = rayOrigin;
            ray.Direction = rayDir;
            ray.TMin      = tmin;
            ray.TMax      = farPlane;

            // 不加 RAY_FLAG_FORCE_OPAQUE：镂空材质必须让 any-hit（rahitMain）参与，
            // 否则镂空变实心。不透明实例仍由 TLAS 的实例级 FORCE_OPAQUE 直接 commit，
            // 不产生 any-hit 调用 —— 与旧 ray query 版（不加 Opaque、靠实例标记）一致。
            HitPayload hitPayload;
            hitPayload.hitT = INFINITE_T;
            TraceRay(tlas, RAY_FLAG_NONE, 0xFF, 0, 0, 0, ray, hitPayload);

            bool committed = (hitPayload.hitT != INFINITE_T);

            // ── DLSS RR specular guide 写出 ──
            // 走到这里时 depth>=1，说明这一跳的射线方向是 depth-1 末尾选出来的。
            // 若那次选中的是镜面反射 lobe，hitT 就是「从主表面沿镜面方向到命中点」的距离。
            //   · 只在 s==0 写（与 G-buffer 一致）：spp>1 时 guide 只反映第 0 个 sample；
            //   · miss 写 0：没有可连接的几何，让 RR 退回主表面重投影。
            // ⚠ maxDepth==1 时循环到不了 depth 1 → guide 恒为 0（等于没接）。
            if (depth == 1 && s == 0u && specPending)
            {
                uint2 guideCoord = storeCoordFromPixel(pixel, h);
                specGuideImg[guideCoord] = float4(specDir, committed ? hitPayload.hitT : 0.0f);
            }

            // ── Miss: HDR 环境贴图查找（或常数 ambient fallback）──
            if (!committed)
            {
                if (depth == 0 && s == 0u)
                {
                    uint2 storeCoord = storeCoordFromPixel(pixel, h);
                    gbufferPosDepth[storeCoord]    = float4(0.0f, 0.0f, 0.0f, 0.0f);
                    gbufferNormalRough[storeCoord] = float4(0.0f, 0.0f, 0.0f, 0.0f);
                    // sky albedo 填 0.5（RR Guide 明确建议，常见错误是 sky 未清理）
                    diffuseAlbedoImg[storeCoord]   = float4(0.5f, 0.5f, 0.5f, 1.0f);
                    specularAlbedoImg[storeCoord]  = float4(0.5f, 0.5f, 0.5f, 1.0f);
                }
                // HDR env lookup via sphericalUV；HDR 未上传时回退常数 ambient
                float3 envColor = hasEnv
                    ? envHdrTex.SampleLevel(sphericalUV(rayDir), 0.0f).rgb * cam.envIntensity
                    : ambient;
                radiance += throughput * envColor;
                break;
            }

            // ── Hit: reconstruct attributes（raygen 侧回读 SSBO）──
            HitInfo hit      = reconstructHitInfo(hitPayload);
            float3  N        = hit.normal;
            float3  Ngeo     = hit.geoNormal;
            float3  P        = hit.worldPos;
            VPT_Material mat = materials[hit.materialID];

            bool frontFace = dot(rayDir, N) < 0.0f;
            if (!frontFace)
            {
                N    = -N;
                Ngeo = -Ngeo;
            }

            // ── Texture sampling ──
            float2 finalUV = hit.uv * mat.uvScaleOffset.xy + mat.uvScaleOffset.zw;

            // Sample textures and overwrite mat fields so BSDF functions use textured values
            float3 emission = mat.emissionColor.rgb;

            // ★ URP Lit 语义：_BaseColor * _BaseMap，RGBA 全乘。
            // alpha 必须一起乘进来，否则 mat.albedo.a 恒为 _BaseColor.a(=1)，
            // 后面的 transmission = 1 - albedo.a 会恒为 0（不透明）。
            float4 baseCol = sampleBaseColor(mat, finalUV);
            mat.albedo     = baseCol;

            if ((mat.flags & MAT_HAS_MR) != 0u && mat.metalRoughTexID != TEX_NONE)
            {
                float4 mr    = metallicRoughTex.SampleLevel(float3(finalUV, float(mat.metalRoughTexID)), 0.0f);
                mat.metallic = mr.r;
                mat.roughness = 1.0f - mr.a; // Unity smoothness → roughness
            }

            if ((mat.flags & MAT_HAS_EMISS) != 0u && mat.emissiveTexID != TEX_NONE)
                emission *= emissiveTex.SampleLevel(float3(finalUV, float(mat.emissiveTexID)), 0.0f).rgb;

            // Tangent to world space
            float3 T              = hit.tangent.xyz;
            float  bitangentSign  = hit.tangent.w >= 0.0f ? 1.0f : -1.0f;

            // Normal map perturbation
            if ((mat.flags & MAT_HAS_NORMAL) != 0u && mat.normalTexID != TEX_NONE)
            {
                float3 tangentNormal = normalTex.SampleLevel(float3(finalUV, float(mat.normalTexID)), 0.0f).rgb * 2.0f - 1.0f;
                float3 B             = cross(N, T) * bitangentSign;
                N = normalize(tangentNormal.x * T + tangentNormal.y * B + tangentNormal.z * N);
            }

            float3 N_flat = N; // flat normal for visibility checks

            // ★ Transparent: override transmission from base color alpha
            bool isTransparent = ((mat.flags & MAT_IS_TRANSPARENT) != 0u);
            if (isTransparent)
                mat.transmission = 1.0f - mat.albedo.a;

            // ── Volume：上一表面 → 当前命中的 segment 介质吸收（Beer-Lambert）──
            // 必须在任何着色贡献之前乘到 throughput；体积颜色只在这里乘一次，
            // 表面 tint 已中性化（见 btdfSample / btdfEval）。
            if (isInsideVolume)
                throughput *= exp(-hit.hitT * volumeSigma);

            // G-buffer output (first hit, first sample)
            if (depth == 0 && s == 0u)
            {
                uint2 storeCoord = storeCoordFromPixel(pixel, h);
                gbufferPosDepth[storeCoord]    = float4(P, hit.hitT);
                gbufferNormalRough[storeCoord] = float4(Ngeo, mat.roughness);
                // DLSS RR albedo 分解（RR Guide 3.4）：
                //   Diffuse  = albedo * (1 - metallic)
                //   Specular = EnvBRDFApprox(F0, roughness^2, NdotV)，N 为扰动后 shading normal
                float ndv = max(dot(N, -rayDir), 0.0f);
                float3 F0 = lerp(float3(0.04f), mat.albedo.rgb, mat.metallic);
                diffuseAlbedoImg[storeCoord]  = float4(mat.albedo.rgb * (1.0f - mat.metallic), 1.0f);
                specularAlbedoImg[storeCoord] = float4(EnvBRDFApprox(F0, mat.roughness * mat.roughness, ndv), 1.0f);
            }

            // ── Emissive contribution ──
            if ((mat.flags & MAT_HAS_EMISS) != 0u)
            {
                radiance += throughput * emission;
            }

            float3 V     = -rayDir;
            float  NdotV = max(dot(N, V), 0.0f);

            // Prepare ONB for BTDF (same as sampleBSDF internal)
            float3 T_world = T;
            float3 B_world = cross(N, T_world) * bitangentSign;

            // ── NEE: one-sample MIS（灯 50% / HDR 环境 50%）──
            // 注入逐帧蒙特卡洛噪声使 RR 恢复强累积，消除亮区抖动。
            bool sampleLights = (rand(seed) <= 0.5f);

            if (sampleLights && lightCount > 0u)
            {
                // ── 灯采样分支（原逻辑，加 MIS 权重 ×2）──
                uint li = uint(rand(seed) * float(lightCount)) % lightCount;
                VPT_Light L = lights[li];
                float3 toL;
                float  dist;
                float3 Lcolor;
                sampleLightContribution(L, P, toL, dist, Lcolor);
                float NdotL = dot(N, toL);

                // ★ Transparent: allow backside lighting via BTDF
                bool   lightValid = false;
                float3 bsdf_nee   = float3(0.0f);

                if (isTransparent && NdotL <= 0.0f)
                {
                    float absNdotL = abs(NdotL);
                    bsdf_nee = btdfEval(mat, N, T_world, B_world, V, toL, NdotV, absNdotL, isInsideVolume);
                    lightValid = (dot(N_flat, toL) < 0.0f || NdotL > 0.0f);
                    NdotL = absNdotL;
                }
                else if (NdotL > 0.0f)
                {
                    bsdf_nee = evaluateBSDF(mat, N, toL, V, NdotL, NdotV);
                    lightValid = (dot(N_flat, toL) > 0.0f);
                }

                if (lightValid)
                {
                    float3 shadowOrigin = P + Ngeo * surfaceOffset(mat);
                    // ★ transparent-aware shadows（group 1）
                    float3 shadowTrans = traceShadowTransmission(shadowOrigin, toL, dist,
                                                                 isInsideVolume, volumeSigma);
                    // ×lightCount 补偿单灯选取；×2.0 = MIS 权重（1/0.5）
                    radiance += throughput * bsdf_nee * NdotL * Lcolor * shadowTrans
                              * float(lightCount) * 2.0f;
                }
            }
            else if (hasEnv)
            {
                // ── HDR 环境光分支：importance 采样（alias method）──
                float3 envRand   = float3(rand(seed), rand(seed), rand(seed));
                float3 toL;
                float4 envSample = environmentSample(envHdrTex, envRand, toL);
                float3 envRadiance = envSample.rgb;
                float  envPdf      = max(envSample.w, 1e-6f);
                float  NdotL       = dot(N, toL);

                bool   lightValid = false;
                float3 bsdf_nee   = float3(0.0f);

                if (isTransparent && NdotL <= 0.0f)
                {
                    float absNdotL = abs(NdotL);
                    bsdf_nee = btdfEval(mat, N, T_world, B_world, V, toL, NdotV, absNdotL, isInsideVolume);
                    lightValid = (dot(N_flat, toL) < 0.0f || NdotL > 0.0f);
                    NdotL = absNdotL;
                }
                else if (NdotL > 0.0f)
                {
                    bsdf_nee = evaluateBSDF(mat, N, toL, V, NdotL, NdotV);
                    lightValid = (dot(N_flat, toL) > 0.0f);
                }

                if (lightValid)
                {
                    float3 shadowOrigin = P + Ngeo * surfaceOffset(mat);
                    // 环境在无穷远；遮挡=环境遮蔽（AO）/半影
                    float3 shadowTrans = traceShadowTransmission(shadowOrigin, toL, 1e34f,
                                                                 isInsideVolume, volumeSigma);
                    // ×2.0 = MIS coin weight（1/0.5）；radiance/pdf 为 importance 采样估计
                    radiance += throughput * bsdf_nee * NdotL * (envRadiance / envPdf)
                              * shadowTrans * 2.0f;
                }
            }

            // ── BSDF sampling for indirect bounce ──
            float3 newDir;
            float  pdf;
            float3 bsdf;
            // 本次选中的 lobe；默认漫反射（透射分支不会覆盖它，因此不会误写 guide）
            uint   bsdfLobe = LOBE_DIFFUSE_REFLECTION;

            if (isTransparent)
            {
                int lobe = findLobe(mat, dot(N, V), rand(seed));
                if (lobe == LOBE_SPECULAR_TRANSMISSION || lobe == LOBE_DIFFUSE_TRANSMISSION)
                {
                    if (lobe == LOBE_SPECULAR_TRANSMISSION)
                    {
                        btdfSample(mat, N, T_world, B_world, V, seed, isInsideVolume, newDir, pdf, bsdf);
                    }
                    else
                    {
                        // Diffuse transmission: cosine hemisphere on back side
                        newDir = cosineSampleHemisphere(float2(rand(seed), rand(seed)), T_world, B_world, -N);
                        pdf    = abs(dot(newDir, N)) / PI;
                        bsdf   = mat.albedo.rgb * mat.diffuseTransmission;
                    }
                }
                else
                {
                    bsdf = sampleBSDF(mat, N, V, seed, newDir, pdf, bsdfLobe);
                }
            }
            else
            {
                bsdf = sampleBSDF(mat, N, V, seed, newDir, pdf, bsdfLobe);
            }

            // ── RR specular guide：depth 0 的镜面反射 lobe → 下一跳的距离就是 guide ──
            // 透射材质（玻璃）整体排除：折射方向不是「镜面反射方向」，喂给 RR 会被
            // 当成镜面反射去反推虚拟点 → 反射错位。这类像素保持 0（= 退回主表面重投影）。
            if (depth == 0 && !isTransparent && bsdfLobe == LOBE_SPECULAR_REFLECTION)
            {
                specPending = true;
                specDir     = newDir;
            }

            float NdotL_new = max(dot(N, newDir), 0.0f);
            if (isTransparent) NdotL_new = abs(dot(N, newDir));
            if (pdf <= 0.0f || NdotL_new <= 0.0f) break;
            if (!isTransparent && dot(N_flat, newDir) <= 0.0f) break;
            throughput *= bsdf * NdotL_new / pdf;

            // ── Ray offset: transmission vs reflection ──
            bool isTransmission = (dot(newDir, Ngeo) < 0.0f);

            // ── Volume 边界状态机：进入时捕获 σt，离开时清空 ──
            // 单介质假设：只要还是「体积材质 + 透射」，就按进入/离开翻转。反射不改状态。
            // 体积色取命中点逐像素 baseColor（彩色玻璃马赛克逐格着色）。
            if (isTransmission && materialIsVolume(mat))
            {
                if (!isInsideVolume)
                {
                    volumeSigma    = volumeSigmaT(mat, baseCol.rgb);
                    isInsideVolume = true;
                }
                else
                {
                    isInsideVolume = false;
                    volumeSigma    = float3(0.0f);
                }
            }

            float eps = surfaceOffset(mat);
            if (isTransmission)
                rayOrigin = P - Ngeo * eps;
            else
                rayOrigin = P + Ngeo * eps;
            rayDir = newDir;

            // ── Russian roulette (depth > 3) ──
            if (depth > 3)
            {
                float pcont = min(max(max(throughput.x, throughput.y), throughput.z) + 0.001f, 0.95f);
                if (rand(seed) >= pcont) break;
                throughput /= pcont;
            }
        }

        finalRadiance += radiance;
    }

    finalRadiance /= float(spp);

    // Y flip: raygen pixel.y=0 is top, Unity RenderTexture displays bottom-up
    outputImg[storeCoordFromPixel(pixel, h)] = float4(finalRadiance, 1.0f);
}

// ══════════════════════════════════════════════════════════════
//  Ray generation — 体积雾合成层（AABB 雾盒）
//
//  独立入口 + 独立第二次 TraceRays：dispatch 尺寸 = **雾图尺寸 = 输出分辨率**
//  （1025×577），而不是 rgenMain 的渲染分辨率。这就是「全分辨率解析、不进 RR」的落地方式。
//
//  输出打包（rgba16f）：
//    rgb = 单次散射 S
//    a   = 透射 T
//  合成公式（PostGraph 的 FogComposite pass）：C_out = C_in · T + S
//
//  ⚠ 每帧无条件执行：无雾 / 关闭时写 (0,0,0,1)，合成端恒为恒等操作。
//    恒等性由**数据**保证，所以关雾不需要跨层同步开关，也不会读到上一帧的雾图（§5.4）。
//
//  阶段：S1 = 只写恒等值（资源通路）；S2 = 相机射线 + 段裁剪 + 纯吸收（S=0）；
//        S3 = 太阳单次散射；S4 = 全部光源；S6 = 重叠盒精确分段。
// ══════════════════════════════════════════════════════════════

// 射线-AABB 求交的 slab 区间（6 次 slab）。
// rd 分量为 0 时 1/rd = ±inf：射线在 slab 外会得到 t1 < t0（判无交），
// 在 slab 内则 ±inf 不参与 min/max 的收敛 —— 不需要额外分支。
bool RayBoxInterval(float3 ro, float3 rd, float3 mn, float3 mx,
                    out float t0, out float t1)
{
    float3 inv = 1.0f / rd;
    float3 a   = (mn - ro) * inv;
    float3 b   = (mx - ro) * inv;
    float3 lo  = min(a, b);
    float3 hi  = max(a, b);
    t0 = max(max(lo.x, lo.y), lo.z);
    t1 = min(min(hi.x, hi.y), hi.z);
    return t1 > t0;
}

// 从 G-buffer（**渲染分辨率**）双线性取 hitT（世界单位射线距离，miss 时为 0）。
// 雾图是输出分辨率、G-buffer 是渲染分辨率（DLSS 1.7x），两者不是 1:1，所以必须重采样；
// 最近邻会在物体轮廓上留下与雾图分辨率不符的阶梯，双线性只多 3 次 load。
// uvStore 用**存储坐标系**（与 storeCoordFromPixel 一致、Unity 自底向上），
// 因为 gbuffer0 在写的时候已经翻过 Y 了。
float FetchHitT(float2 uvStore, int2 gSize)
{
    float2 g  = uvStore * float2(gSize) - 0.5f;
    float2 g0 = floor(g);
    float2 f  = g - g0;
    int2   i  = int2(g0);
    int2   hi = gSize - 1;

    int2 c00 = clamp(i + int2(0, 0), int2(0), hi);
    int2 c10 = clamp(i + int2(1, 0), int2(0), hi);
    int2 c01 = clamp(i + int2(0, 1), int2(0), hi);
    int2 c11 = clamp(i + int2(1, 1), int2(0), hi);

    float h00 = gbufferPosDepth[uint2(c00)].w;
    float h10 = gbufferPosDepth[uint2(c10)].w;
    float h01 = gbufferPosDepth[uint2(c01)].w;
    float h11 = gbufferPosDepth[uint2(c11)].w;

    return lerp(lerp(h00, h10, f.x), lerp(h01, h11, f.x), f.y);
}

// Henyey-Greenstein 相函数。g=0 退化为各向同性 1/4π；g>0 前向散射（迎光看更亮）。
// 角度约定：cosTheta = dot(toL, D)，D 是「眼→点」、toL 是「点→光」。
// 两者同向（正对光源看）时 cosTheta=+1，配合 +g 得到峰值 —— 与「迎着太阳看到最亮的雾」一致。
float HGPhase(float cosTheta, float g)
{
    float g2 = g * g;
    float d  = max(1.0f + g2 - 2.0f * g * cosTheta, 1e-4f);   // 只为防 NaN；g∈[-0.9,0.9] 时 d ≥ (1-|g|)² ≥ 0.01
    return (1.0f - g2) / (4.0f * PI * pow(d, 1.5f));
}

// P 在盒内时，沿 dir 走到盒出口的距离（6 个面里最早离开的那个）。
// 用于 §4.5 的「光侧透射」：采样点到光源的那一段也在雾里，必须乘掉，
// 否则靠近光源的光束不会变暗（整条光束亮度是平的，非常假）。
float BoxExitDistance(float3 p, float3 dir, float3 mn, float3 mx)
{
    float3 inv = 1.0f / dir;
    float3 a   = (mn - p) * inv;
    float3 b   = (mx - p) * inv;
    float3 hi  = max(a, b);                       // 每个轴离开 slab 的距离
    return max(min(min(hi.x, hi.y), hi.z), 0.0f); // 最早离开的面就是盒出口
}

[shader("raygeneration")]
void fogRgen()
{
    uint2 pixel = DispatchRaysIndex().xy;
    uint fogW = 0u, fogH = 0u;
    fogImg.GetDimensions(fogW, fogH);
    if (pixel.x >= fogW || pixel.y >= fogH) return;   // 防御：extent 大于图时的越界写

    // 存储坐标（Y 翻转）：与 PT 的 output/gbuffer 同一套约定
    uint2 dstCoord = storeCoordFromPixel(pixel, fogH);

    // 恒等值：(S=0, T=1) ⇒ C_out = C_in
    const float4 IDENTITY = float4(0.0f, 0.0f, 0.0f, 1.0f);

    // ── 开关 / 无盒：直接写恒等（回滚开关就是 fogEnabled=0）──
    if (cam.fogParams.x <= 0.5f) { fogImg[dstCoord] = IDENTITY; return; }
    uint boxCount = (uint)clamp(cam.fogParams.z, 0.0f, (float)MAX_FOG_BOXES);
    if (boxCount == 0u) { fogImg[dstCoord] = IDENTITY; return; }

    // ── 1. 相机射线（输出分辨率，**不加 jitter**：雾是解析层，抖动只会让边缘爬）──
    float2 uv  = (float2(pixel) + 0.5f) / float2(fogW, fogH);
    float2 ndc = uv * 2.0f - 1.0f;
    ndc.y      = -ndc.y;                                  // 与 rgenMain 完全一致
    float4 target = mul(cam.projInv, float4(ndc, 1.0f, 1.0f));
    float3 rayDir = normalize(mul(cam.viewInv, float4(target.xyz, 0.0f)).xyz);
    float3 rayOrg = cam.posFov.xyz;

    float farPlane = cam.jitterNearFar.w;

    // ── 2. 段终点：G-buffer 首命中距离；miss（w==0）当作 farPlane ──
    //   gbuffer0 在 PT miss 时写 (0,0,0,0)，所以 0 只能解释为「无表面」。
    int2   gSize   = int2(0, 0);
    {
        uint gw = 0u, gh = 0u;
        gbufferPosDepth.GetDimensions(gw, gh);
        gSize = int2(gw, gh);
    }
    float2 uvStore = (float2(dstCoord) + 0.5f) / float2(fogW, fogH);
    float  hitT    = FetchHitT(uvStore, gSize);
    float  tEnd    = (hitT > 0.0f) ? min(hitT, farPlane) : farPlane;

    // ── 3. 逐盒：段裁剪 → 消光（S2） + 方向光单次散射（S3）──
    //   T = exp(-Σ σt_i·L_i)   —— 重叠区按 τ 相加（决策 ⑥），精确分段在 S6
    //   S = Σ_boxes Σ_dirLights vis · T_light · σs · p_HG(θ) · L_sun · (1-T_i)/σt_i
    //       σs = σt·albedo ⇒ σs·(1-T)/σt = albedo·(1-T)：
    //       不需要除以 σt，也就不存在 §4.6 的 0/0 兜底 —— σt→0 时 (1-T)→0，
    //       自动退化到光学薄极限（亮度 ∝ 弦长）。
    //   v1 不做盒与盒之间的互相衰减：每个盒按自己的段独立积分（§9-⑧ 已知近似）。
    float  opticalDepth = 0.0f;
    float3 scatterS     = float3(0.0f);

    // fogMaxLights：本帧最多参与计算的光源数（方向光 + 点光一起计数，按 lights[] 顺序取前 N 盏）
    uint lightCap = (uint)clamp(cam.fogParams.w, 0.0f, 8.0f);
    uint lightN   = min(cam.lightCount, 64u);
    // marching 参数（Inspector → UBO fogParams2）：
    //   x = 步长(米)；y/z 预留给"步长调度"类优化，当前必须传中性值（1.0 / 0）。
    // A(τ 截断) + C(几何递增步长) 曾在此实现，因观感不佳已回退（doc §14.6），死代码一并删除。
    float stepSize = max(cam.fogParams2.x, 0.005f);

    for (uint i = 0u; i < boxCount; i++)
    {
        VPT_FogBox box = fogBoxes[i];
        float sigmaT = box.mn.w;
        if (sigmaT <= 0.0f) continue;

        float t0, t1;
        if (!RayBoxInterval(rayOrg, rayDir, box.mn.xyz, box.mx.xyz, t0, t1)) continue;

        // 起点用 0 而不是 nearPlane：near 是投影产物，镜头到近裁剪面之间的雾是真实存在的；
        // 这样逐像素读数才与手算 exp(-σt·L) 严格一致（用 near 会少算 0.3 m ≈ 1.5%）。
        float s0 = max(t0, 0.0f);
        float s1 = min(t1, tEnd);
        if (s1 <= s0) continue;               // 盒外 / 盒在表面之后：T 与 S 都不受影响

        float L    = s1 - s0;
        opticalDepth += sigmaT * L;

        // ── 该盒的单次散射（S3 方向光 / S4 点光）：沿段 ray marching ──
        if (lightCap == 0u || lightN == 0u) continue;

        float3 albedo = max(box.albedo.rgb, float3(0.0f));   // albedo=0 ⇒ σs=0 ⇒ 自动退回纯吸收
        float3 sigmaS = albedo * sigmaT;
        float  g      = box.mx.w;
        float3 boxMin = box.mn.xyz;
        float3 boxMax = box.mx.xyz;

        // 步长：Inspector 里的 fogStepSize（米）。步数上限 1024 —— 超过就自动放大步长，
        // 避免 stepSize=0.01 + 长段时静默欠积分（画面变暗但不报错）。
        float h0 = max(stepSize, L / (float)MAX_FOG_STEPS);

        uint usedLights = 0u;
        for (uint li = 0u; li < lightN && usedLights < lightCap; li++)
        {
            VPT_Light Lt = lights[li];
            const bool isDir = (Lt.type == 1u);

            // 方向光：toL / phase 沿段恒定，先算一次
            float3 dirToL  = float3(0.0f, 0.0f, 0.0f);
            float  dirPhase = 0.0f;
            if (isDir)
            {
                // positionOrDir 是「点→光源」的单位向量（LightManager 写的是 -forward）。
                // 显式归一化 + 零向量保护：退化数据会让 toL 变 NaN，把整片雾染成火点。
                float3 ldir = Lt.positionOrDir;
                float  l2   = dot(ldir, ldir);
                if (l2 < 1e-8f) continue;
                dirToL = ldir * rsqrt(l2);
                // cosθ 用 dot(toL, D)：写反会让「迎着光看」变暗（§6 S3 常踩）
                dirPhase = HGPhase(clamp(dot(dirToL, rayDir), -1.0f, 1.0f), g);
            }
            usedLights++;

            // ★ 沿视线在段内 marching，每步 1 条阴影射线。
            //   每步同时算三件与「体积感」直接相关的事：
            //     · vis     —— 可见性 / 玻璃透射（float3，彩窗颜色就是这么来的）
            //     · T_light —— 该步 → 光源那一段的雾衰减（逐歩，见 §4.5 修订）
            //     · 点光的方向 / 1/d² / range 衰减 / 相函数（S4，逐歩，天然求积）
            //
            //   为什么 vis 必须体积化（原实现只在段中点采 1 次）：
            //     ① 中间物体的影子由「中点处的遮挡」决定 → 影子随相机游移，像贴着相机的面片；
            //     ② 玻璃颜色只取中点那一条射线 → 纹理像投影到一个面上贴住盒面，没有厚度。
            //   为什么 T_light 也必须逐歩算：
            //     段中点取值等于给整条光柱乘一个常数因子。盒子一深（45 m、σt=0.05），
            //     中点可能离盒出口 20 m+ ⇒ 整根柱子被统一乘 e^(−1)≈0.37，梯度被抹平。
            //
            //   积分形式：S = ∫ σs·p(θ(t))·L(t)·vis(t)·T_light(t)·e^(−σt·(t−s0)) dt
            //     方向光且 vis≡1、T_light≡1 时 Σ e^(−σt·t)·h ≡ (1−T)/σt，退化回 §4.3 闭式解。
            float3 radianceSum = float3(0.0f);
            float  tCur        = s0;
            for (uint si = 0u; si < (uint)MAX_FOG_STEPS; si++)
            {
                if (tCur >= s1 - 1e-5f) break;

                float  h  = min(h0, s1 - tCur);
                float  tm = tCur + 0.5f * h;
                float3 P  = rayOrg + rayDir * tm;

                // 相机 → 该步的透射 × 步长（marching 的积分权重）
                float  w  = exp(-sigmaT * (tm - s0)) * h;

                float3 toL;
                float  maxT;       // 阴影射线的最远距离
                float3 Lcolor;     // 已含强度 / 1/d² / range 衰减
                float  phase;
                float  tExit;      // 该步 → 雾出口（或光源）的雾中距离

                if (isDir)
                {
                    toL    = dirToL;
                    phase  = dirPhase;
                    Lcolor = Lt.color;
                    // maxT 用 1e34 而不是盒出口：盒外的墙 / 彩窗必须能挡住光
                    maxT   = 1e34f;
                    tExit  = BoxExitDistance(P, toL, boxMin, boxMax);
                }
                else
                {
                    // ── 点光（S4）：方向 / 1/d² / range / 相函数都随位置变化，逐歩求值 ──
                    float3 d     = Lt.positionOrDir - P;
                    float  dist  = max(sqrt(dot(d, d)), 1e-2f);   // §4.6：距离 → 0 的 firefly 保护
                    toL = d / dist;

                    float atten = 1.0f;
                    if (Lt.range < 1e33f)
                    {
                        float rr = dist / max(Lt.range, 1e-4f);
                        atten = max(0.0f, 1.0f - rr * rr);  // 与 sampleLightContribution 同式
                    }
                    // range 外：该步不贡献（不能 continue —— 必须照常推进 tCur）
                    Lcolor = (atten > 0.0f)
                        ? Lt.color * (atten / (dist * dist))
                        : float3(0.0f);

                    phase = HGPhase(clamp(dot(toL, rayDir), -1.0f, 1.0f), g);
                    maxT  = dist;                           // 只关心到光源为止的遮挡

                    // 光在盒内时只算到光，不能算到盒出口
                    tExit = min(BoxExitDistance(P, toL, boxMin, boxMax), dist);
                }

                float  Tlight = exp(-sigmaT * tExit);

                // 该步完全没有贡献时（点光超出 range / 强度为 0）不必打射线。
                // 用显式 if 而不是三元表达式：SPIR-V 可能把 select 的两边都求值。
                float3 vis = float3(0.0f);
                if (Lcolor.x > 0.0f || Lcolor.y > 0.0f || Lcolor.z > 0.0f)
                    vis = traceShadowTransmission(P, toL, maxT, false, float3(0.0f));

                radianceSum += vis * Tlight * phase * Lcolor * w;
                tCur += h;
            }

            scatterS += sigmaS * radianceSum;
        }
    }

    // ── 4. 输出：rgb = 单次散射 S，a = 透射 T ──
    float T = exp(-opticalDepth);
    fogImg[dstCoord] = float4(scatterS, T);
}

// ══════════════════════════════════════════════════════════════
//  Miss
// ══════════════════════════════════════════════════════════════

[shader("miss")]
void rmissMain(inout HitPayload payload)
{
    payload.hitT = INFINITE_T;
}

[shader("miss")]
void rmissShadow(inout ShadowPayload payload)
{
    // 空体：保留 any-hit 累积的透射率，不清零
}

// ══════════════════════════════════════════════════════════════
//  Closest hit
// ══════════════════════════════════════════════════════════════

// 主路径：只回写命中记录，材质/BSDF/纹理全部留在 raygen（延迟着色）
[shader("closesthit")]
void rchitMain(inout HitPayload payload, in BuiltInTriangleIntersectionAttributes attr)
{
    payload.hitT           = RayTCurrent();
    payload.instanceIndex  = InstanceIndex();
    payload.primitiveIndex = PrimitiveIndex();
    payload.bary           = attr.barycentrics;
}

// 阴影：走到这里说明遍历结束于一个被接受的命中
//   · 不透明实例（实例级 FORCE_OPAQUE，根本没进 rahitShadow）→ 完全遮挡
//   · rahitShadow 已把 totalTransmission 置 0 后 AcceptHitAndEndSearch → 保持 0
//   · rahitShadow 因「层数耗尽」接受（acceptMode == 2）→ 保留已累积值（偏亮，沿用旧行为）
[shader("closesthit")]
void rchitShadow(inout ShadowPayload payload, in BuiltInTriangleIntersectionAttributes attr)
{
    if (payload.acceptMode != 2u)
        payload.totalTransmission = float3(0.0f);
}

// ══════════════════════════════════════════════════════════════
//  Any hit
// ══════════════════════════════════════════════════════════════

// 主路径镂空：alpha < cutoff 的微面直接 IgnoreHit（洞），其余正常返回 = 接受该命中。
// 注意：不透明实例带 FORCE_OPAQUE，不会进这里；透明实例（玻璃）也不带，会以
// 「接受 + 继续找更近命中」的方式参与最近命中竞争，与旧 candidate+Confirm 等价。
[shader("anyhit")]
void rahitMain(inout HitPayload payload, in BuiltInTriangleIntersectionAttributes attr)
{
    uint instanceIndex = InstanceIndex();
    InstanceInfo inst  = instances[instanceIndex];
    VPT_Material mat   = materials[inst.materialID];

    if ((mat.flags & MAT_ALPHA_TEST) != 0u)
    {
        float alpha = sampleHitAlpha(attr.barycentrics, inst, mat, PrimitiveIndex());
        if (alpha < mat.alphaCutoff)
            IgnoreHit();
    }
}

// 阴影透射：逐层 Beer 吸收 + 透射材质透过率。
//   · 不透明实例带 FORCE_OPAQUE，不会进这里（由 rchitShadow 置 0）；
//   · 镂空洞 → IgnoreHit（不更新 prevT，也不做段吸收）；
//   · 实心不透明（异常防御）→ 置 0 后 AcceptHitAndEndSearch；
//   · 透射 → 累积 layerT，IgnoreHit 继续找下一层；
//   · 层数 / 透射率耗尽 → AcceptHitAndEndSearch（区别见 acceptMode）。
[shader("anyhit")]
void rahitShadow(inout ShadowPayload payload, in BuiltInTriangleIntersectionAttributes attr)
{
    uint   instanceIndex  = InstanceIndex();
    uint   primitiveIndex = PrimitiveIndex();
    float  hitT           = RayTCurrent();

    InstanceInfo inst = instances[instanceIndex];
    VPT_Material mat  = materials[inst.materialID];

    const bool isAlphaTest   = (mat.flags & MAT_ALPHA_TEST) != 0u;
    const bool isTransparent = (mat.flags & MAT_IS_TRANSPARENT) != 0u;

    // 层数上限：防止病态场景（上百层玻璃）无底洞；按旧行为返回已累积值（偏亮）
    payload.layerCount++;
    if (payload.layerCount > MAX_SHADOW_LAYERS)
    {
        payload.acceptMode = 2u;
        AcceptHitAndEndSearch();
        return;
    }

    // ── 非透射且非镂空：完全遮挡 ──
    // 正常情况下到不了这里（不透明实例被硬件 commit），留着是防御
    if (!isAlphaTest && !isTransparent)
    {
        payload.totalTransmission = float3(0.0f);
        AcceptHitAndEndSearch();
        return;
    }

    uint i0 = indices[inst.indexOffset + primitiveIndex * 3 + 0];
    uint i1 = indices[inst.indexOffset + primitiveIndex * 3 + 1];
    uint i2 = indices[inst.indexOffset + primitiveIndex * 3 + 2];
    VPT_Vertex v0 = vertices[inst.vertexOffset + i0];
    VPT_Vertex v1 = vertices[inst.vertexOffset + i1];
    VPT_Vertex v2 = vertices[inst.vertexOffset + i2];
    float3 Ngeo = normalize(transformDir(inst,
        normalize(cross(v1.pos - v0.pos, v2.pos - v0.pos))));

    // ── 采样 baseColor：alpha 同时用于镂空判定与透射率 ──
    float2 bary  = attr.barycentrics;
    float2 hitUV = v0.uv * (1.0f - bary.x - bary.y) + v1.uv * bary.x + v2.uv * bary.y;
    float2 uvT   = hitUV * mat.uvScaleOffset.xy + mat.uvScaleOffset.zw;
    float4 base  = sampleBaseColor(mat, uvT);

    // ── Alpha cutout：洞 → 丢弃该层；实心 → 遮挡 ──
    // 洞不是介质边界，不能更新 prevT / 做段吸收，否则玻璃内阴影会被切成错误的段。
    if (isAlphaTest && base.a < mat.alphaCutoff)
    {
        IgnoreHit();
        return;
    }
    if (!isTransparent)
    {
        payload.totalTransmission = float3(0.0f);
        AcceptHitAndEndSearch();
        return;
    }

    // ── 介质段吸收：上一表面 → 当前命中（Beer-Lambert）──
    // abs()：any-hit 不保证按 t 排序，不能让乱序把段长算成负数/0。
    bool inside = (payload.isInside != 0u);
    if (inside)
        payload.totalTransmission *= exp(-abs(hitT - payload.prevHitT) * payload.extinction);
    payload.prevHitT = hitT;

    float trans = 1.0f - base.a;
    if (trans <= MIN_TRANSMISSION)
    {
        payload.totalTransmission = float3(0.0f);
        AcceptHitAndEndSearch();
        return;
    }

    bool isVolume = materialIsVolume(mat);

    // ── Surface-only transmission（体积材质不再乘颜色）──
    float3 layerT = float3(trans);                                              // Factor A
    float  cosTheta = abs(dot(WorldRayDirection(), Ngeo));                      // Factor B
    float  fresnel  = schlickFresnelScalar(mat.ior, cosTheta);
    layerT *= (1.0f - fresnel);
    if (!isVolume)                                                             // Factor C
        layerT *= base.rgb;

    // Factor D: 体积边界状态切换（进入时捕获 σt，离开时清空）
    if (isVolume)
    {
        if (!inside)
        {
            payload.extinction = volumeSigmaT(mat, base.rgb);
            payload.isInside   = 1u;
        }
        else
        {
            payload.isInside   = 0u;
            payload.extinction = float3(0.0f);
        }
    }

    // Factor E: roughness/metallic attenuation
    layerT *= (1.0f - mat.metallic);
    float roughnessEffect = 1.0f - (mat.roughness * mat.roughness);
    layerT *= lerp(0.65f, 1.0f, roughnessEffect);

    payload.totalTransmission *= layerT;

    // Early termination if too low
    float maxComp = max(max(payload.totalTransmission.r, payload.totalTransmission.g), payload.totalTransmission.b);
    if (maxComp <= MIN_TRANSMISSION)
    {
        payload.totalTransmission = float3(0.0f);
        AcceptHitAndEndSearch();
        return;
    }

    // 不 confirm → 该层被丢弃，遍历自动继续到下一层
    IgnoreHit();
}

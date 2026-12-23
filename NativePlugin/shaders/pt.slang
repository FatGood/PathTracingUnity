// ══════════════════════════════════════════════════════════════
//  VulkanPathTracePlugin — pt.slang
//
//  Ray Tracing Pipeline 版全场景路径追踪：
//    raygen        3 个：rgenMain（每像素 / 每 sample / 每弹射的迭代循环 + 全部着色）
//                        fogRgen（体积雾 resolve：解析 T + 累计 S 单采，输出分辨率）
//                        fogMarchRgen（体积雾 marching：每列逐片步进 + 前缀累计，2D extent）
//    miss          2 个：天空/环境（rmissMain）、空体穿透（rmissShadow）
//    closest-hit   2 个：主路径只回写命中记录（rchitMain）；阴影被挡置 0（rchitShadow）
//    any-hit       2 个：镂空 alpha cutout（rahitMain）；阴影逐层 Beer + 透射（rahitShadow）
//
//  SBT：maxPipelineRayRecursionDepth = 1（阴影光线从 raygen 发出，不在 CH 里递归）
//       raygen0=rgenMain / raygen1=fogRgen / raygen2=fogMarchRgen
//       miss0 / miss1 + hit group 0（CH+AH）/ hit group 1（CH+AH）
//       TraceRay 的 sbtOffset 直接选 group：主路径 0 / 阴影 1
//
//  ｜编译（由 build_shaders.ps1 执行，版本与参数都固定在那里）：
//    slangc pt.slang -target spirv -profile sm_6_6+spirv_1_4 -fvk-use-entrypoint-name
//           -O0 -emit-spirv-directly -o pt.spv
//  ⚠ 必须 -fvk-use-entrypoint-name，否则 9 个入口名被修饰，pName 找不到。
//  ⚠ 不要加 -force-glsl-scalar-layout：会改掉 224B UBO 与 SSBO 的布局。
// ══════════════════════════════════════════════════════════════

#include "pt_common.slang"
#include "pt_skin.slang"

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

    // Primary misses represent sky at FP16_MAX.
    {
        uint2 guideCoord = storeCoordFromPixel(pixel, h);
        specGuideImg[guideCoord] = float4(0, 0, 0, 65504.0f);
    }

    for (uint s = 0u; s < spp; s++)
    {
        float3 rayOrigin    = origin;
        float3 rayDir       = direction;
        uint   seed         = xxhash32(uint3(pixel, frameCount * spp + s));
        float3 radiance     = float3(0.0f);
        float3 throughput   = float3(1.0f);
        float  prevBsdfPdf = 0.0f;
        float  prevEnvProb = 0.0f;
        bool   prevWasBsdf = false;

        // ── Volume 介质状态（每个 sample 独立）──
        // 单介质假设：只支持一层玻璃（教堂窗）；嵌套玻璃/玻璃内水不支持。
        bool   isInsideVolume = false;
        float3 volumeSigma    = float3(0.0f);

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

            // ── Miss: HDR 环境贴图查找（或常数 ambient fallback）──
            if (!committed)
            {
                if (depth == 0 && s == 0u)
                {
                    uint2 storeCoord = storeCoordFromPixel(pixel, h);
                    gbufferPosDepth[storeCoord]    = float4(0.0f, 0.0f, 0.0f, 0.0f);
                    gbufferNormalRough[storeCoord] = float4(0.0f, 0.0f, 0.0f, 0.0f);
                    // Sky defaults: diffuse 0.5, specular 0.
                    diffuseAlbedoImg[storeCoord]   = float4(0.5f, 0.5f, 0.5f, 1.0f);
                    specularAlbedoImg[storeCoord]  = float4(0, 0, 0, 1);
                }
                // HDR env lookup via sphericalUV；HDR 未上传时回退常数 ambient
                float3 envColor = hasEnv
                    ? envHdrTex.SampleLevel(sphericalUV(rayDir), 0.0f).rgb * cam.envIntensity
                    : ambient;
                float missWeight = 1.0f;
                if (prevWasBsdf && hasEnv && prevEnvProb > 0.0f)
                {
                    float envPdf = environmentPdf(envHdrTex, rayDir);
                    missWeight = powerHeuristic(prevBsdfPdf, prevEnvProb * envPdf);
                }
                radiance += throughput * envColor * missWeight;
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
                float4 mr    = metallicRoughTex[NonUniformResourceIndex(mat.metalRoughTexID)].SampleLevel(finalUV, 0.0f);
                mat.metallic = mr.r;
                mat.roughness = 1.0f - mr.a; // Unity smoothness → roughness
            }

            if ((mat.flags & MAT_HAS_EMISS) != 0u && mat.emissiveTexID != TEX_NONE)
                emission *= emissiveTex[NonUniformResourceIndex(mat.emissiveTexID)].SampleLevel(finalUV, 0.0f).rgb;

            // Tangent to world space
            float3 T              = hit.tangent.xyz;
            float  bitangentSign  = hit.tangent.w >= 0.0f ? 1.0f : -1.0f;

            float3 skinNormal = N;
            uint skinModes = (mat.flags & MAT_SKIN) != 0u ? (uint(cam.ambientPad.w) & 7u) : 0u;
            if (mat.attenuationColor.w <= 0.0f) skinModes &= ~1u;
            if (mat.attenuationDistance <= 0.0f) skinModes &= ~2u;
            if (mat.thickness <= 0.0f) skinModes &= ~4u;
            if (skinModes != 0u)
            {
                mat.metallic = 0.0f;
                mat.transmission = 0.0f;
            }

            // Normal map perturbation
            if ((mat.flags & MAT_HAS_NORMAL) != 0u && mat.normalTexID != TEX_NONE)
            {
                float3 tangentNormal = normalTex[NonUniformResourceIndex(mat.normalTexID)].SampleLevel(finalUV, 0.0f).rgb * 2.0f - 1.0f;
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
                // RR 需要 shading normal：有法线贴图时是扰动后的 N，无法线贴图时
                // 是顶点插值法线；Ngeo 只用于射线偏移/可见性，不喂给 RR。
                gbufferNormalRough[storeCoord] = float4(N, mat.roughness);

                // A separate mirror ray gives a stable virtual hit even when
                // the path samples diffuse or terminates at the first bounce.
                // It does not consume the path's RNG or contribute radiance.
                float distanceRR = 0.0f;
                float3 mirror = reflect(rayDir, N);
                if ((uint(cam.ambientPad.w) & 8u) != 0u && dot(mirror, Ngeo) > 0)
                {
                    RayDesc guide;
                    guide.Origin = P;
                    guide.Direction = mirror;
                    guide.TMin = surfaceOffset(mat);
                    guide.TMax = farPlane;
                    HitPayload reflected;
                    reflected.hitT = INFINITE_T;
                    TraceRay(tlas, RAY_FLAG_NONE, 0xFF, 0, 0, 0, guide, reflected);
                    distanceRR = reflected.hitT == INFINITE_T ? 65504.0f : min(reflected.hitT, 65504.0f);
                }
                specGuideImg[storeCoord] = float4(hit.worldDelta, distanceRR);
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
            float pLight = (lightCount > 0u) ? (hasEnv ? 0.5f : 1.0f) : 0.0f;
            float pEnv   = (hasEnv) ? (lightCount > 0u ? 0.5f : 1.0f) : 0.0f;
            // Full skin transport is primary-only. Secondary hits use the standard
            // local diffuse/GGX path below. RR data above always belongs to P0.
            if (depth == 0 && skinModes != 0u && frontFace)
            {
                float3 geo = dot(Ngeo, skinNormal) < 0.0f ? -Ngeo : Ngeo;
                bool gloss;
                if (!shadeSkin(mat, finalUV, hitPayload.instanceIndex, skinModes,
                               P, skinNormal, geo, N, V, pEnv, depth + 1 < maxDepth,
                               seed, radiance, throughput, rayOrigin, rayDir, prevBsdfPdf, gloss))
                    break;
                prevEnvProb = pEnv;
                prevWasBsdf = true;
                continue;
            }
            bool sampleLights = (pLight > 0.0f) && (rand(seed) < pLight);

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
                    float pLightFull = max(pLight / float(lightCount), 1e-6f);
                    radiance += throughput * bsdf_nee * NdotL * Lcolor * shadowTrans
                              / pLightFull;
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
                    float pEnvFull = max(pEnv * envPdf, 1e-6f);
                    float pBsdf = evaluateBSDFPdf(mat, N, V, toL);
                    float mis = (pEnv > 0.0f) ? powerHeuristic(pEnvFull, pBsdf) : 1.0f;
                    radiance += throughput * bsdf_nee * NdotL * (envRadiance / pEnvFull)
                              * shadowTrans * mis;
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

            float NdotL_new = max(dot(N, newDir), 0.0f);
            if (isTransparent) NdotL_new = abs(dot(N, newDir));
            if (pdf <= 0.0f || NdotL_new <= 0.0f) break;
            if (!isTransparent && dot(N_flat, newDir) <= 0.0f) break;
            throughput *= bsdf * NdotL_new / pdf;
            prevBsdfPdf = pdf;
            prevEnvProb = pEnv;
            prevWasBsdf = true;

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
//  体积雾 froxel：march（每列步进 + 前缀累计） → resolve（单采）
//
//  T 仍是逐像素解析（exp(-Σσt·L)）；S 是 3D 体积里的**累计量**：
//    march  ：每列从 zNear 走到该列 gbuffer 的最大命中距离；逐 slice 求片内
//             有效 span（与雾盒求交），按 clamp(ceil(span/minStep), 1, maxStepsPerSlice)
//             步进，边步进边做 S/T 前缀累加，texel 写「到该片后边界」的累计量；
//    resolve：每像素按 tFogEnd 取一次累计 S（含半片偏移）+ 解析 T → fogRT (S,T)。
//
//  fogVolume（rgba16f）：xyz = (gridX, gridY, gridZ)
//    rgb = 累计 S（radiance），a = 该片累计 T（仅供调试，resolve 不用）
//
//  fogVolumeFar（fogParams2.z）之外不渲染；resolve 的 T 也只积到
//  tFogEnd = min(表面距离, zFar/cosθ)。
// ══════════════════════════════════════════════════════════════

// 射线-AABB 求交的 slab 区间（6 次 slab）。
// rd 分量为 0 时 1/rd = ±inf：射线在 slab 外会得到 t1 < t0（判无交），
// 在 slab 内则 ±inf 不参与 min/max 的收敛 —— 不需要额外分支。
// 热路径（resolve 的每 tap τ）把 1/rd 提到循环外，用 *Inv 版本避免重复除法。
bool RayBoxIntervalInv(float3 ro, float3 inv, float3 mn, float3 mx,
                       out float t0, out float t1)
{
    float3 a   = (mn - ro) * inv;
    float3 b   = (mx - ro) * inv;
    float3 lo  = min(a, b);
    float3 hi  = max(a, b);
    t0 = max(max(lo.x, lo.y), lo.z);
    t1 = min(min(hi.x, hi.y), hi.z);
    return t1 > t0;
}

bool RayBoxInterval(float3 ro, float3 rd, float3 mn, float3 mx,
                    out float t0, out float t1)
{
    return RayBoxIntervalInv(ro, 1.0f / rd, mn, mx, t0, t1);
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

// ── march：2D raygen，extent = (gridX, gridY, 1)，每线程一列 ─────
// 线程 (u,v) 负责这一列：从 zNear 走到该列 gbuffer 的**最大**命中距离，
// 逐 slice 步进，并把「相机 → 该片后边界」的累计入散射写进 texel (u,v,i)。
//
// 片内步进次数 = clamp(ceil(span / minStep), 1, maxStepsPerSlice)：
//   span = 该片在射线距离上与所有雾盒区间的交集长度；不在盒内的片 0 步，
//   直接复制上一片的累计量（尾部也靠这条复制，保证三线性采样不越界）。
//
// 为什么不是 compute：阴影可见性靠 TraceRay，compute 里没有 TraceRay
// （ray query 是另一套后端，本工程已切到 RT pipeline）。
[shader("raygeneration")]
void fogMarchRgen()
{
    uint2 c = DispatchRaysIndex().xy;
    uint  gridZ  = max((uint)cam.fogParams2.x, 1u);
    uint2 gridXY = uint2((uint)cam.fogParams3.x, (uint)cam.fogParams3.y);
    if (any(c >= gridXY)) return;

    float minStep  = max(cam.fogParams4.x, 1e-3f);
    uint  maxSteps = (uint)clamp(cam.fogParams4.y, 1.0f, 64.0f);
    uint  boxCount = (uint)clamp(cam.fogParams.z, 0.0f, (float)MAX_FOG_BOXES);
    uint  lightCap = (uint)clamp(cam.fogParams.w, 0.0f, 8.0f);
    uint  lightN   = min(cam.lightCount, 64u);

    // 列中心射线（与旧 inject 的 froxel 列同一套 uv，列与像素的对应关系不变）
    float2 uv  = (float2(c) + 0.5f) / float2(gridXY);
    float2 ndc = uv * 2.0f - 1.0f;
    ndc.y      = -ndc.y;
    float4 target = mul(cam.projInv, float4(ndc, 1.0f, 1.0f));
    float3 dir  = normalize(mul(cam.viewInv, float4(target.xyz, 0.0f)).xyz);
    float3 fwd  = normalize(mul(cam.viewInv, float4(0.0f, 0.0f, -1.0f, 0.0f)).xyz);
    float3 ro   = cam.posFov.xyz;
    float  cosT = max(dot(dir, fwd), 1e-4f);
    float3 invD = 1.0f / dir;
    float  farP = cam.jitterNearFar.w;

    // ── 列终点：tile 内最大 hitT ──
    // 一列覆盖 tile×tile 个输出像素，深度不唯一（8×8 = 64 个值）。
    // 取 max 对所有像素都安全：任何像素的 w 都 ≤ max，采样不会落到没步进的片；
    // 取 min 会把同 tile 远处的雾整段切掉（按 tile 的「雾墙」）。
    uint fogW = 0u, fogH = 0u;
    fogImg.GetDimensions(fogW, fogH);
    uint gw = 0u, gh = 0u;
    gbufferPosDepth.GetDimensions(gw, gh);
    int2   gSize = int2(gw, gh);
    uint   tile  = (uint)max(cam.fogParams3.w, 1.0f);
    float  maxHit = 0.0f;       // tile 内最远命中
    float  minHit = farP;       // tile 内最近命中（fogDepthMode=1 用）
    bool   anyMiss = false;
    for (uint ty = 0u; ty < tile; ty++)
    {
        uint py = c.y * tile + ty;
        if (py >= fogH) break;
        for (uint tx = 0u; tx < tile; tx++)
        {
            uint px = c.x * tile + tx;
            if (px >= fogW) break;
            uint2  dst     = storeCoordFromPixel(uint2(px, py), fogH);
            float2 uvStore = (float2(dst) + 0.5f) / float2(fogW, fogH);
            float  h       = FetchHitT(uvStore, gSize);
            if (h <= 0.0f) anyMiss = true;      // 天空 / 未命中
            else { maxHit = max(maxHit, h); minHit = min(minHit, h); }
        }
    }

    // 列的积分终点：
    //   0 = 最远命中（默认）——远像素才拿得到足够的雾；代价是表面所在那片会多走 ≤1 片，
    //       且「近列」的尾部复制值会混进跨列采样的远景像素（轮廓暗边）。
    //   1 = 最近命中（实验）——整列掐在 tile 内最近的表面，消除表面之后的那一片；
    //       代价是同 tile 的远景像素（窗外/天空）只有到最近表面为止的雾。
    // 调试 w>0.5（fogFullRange）：完全忽略几何深度，所有列都积到 fogVolumeFar。
    //   → 列与列在同一个 w 上完全一致（没有 tile 截断、没有尾部复制的混入）。
    //   用来一刀切开「列间不一致」和「玻璃深度语义 / 窗前散射」。
    float repHit = (cam.fogParams4.z > 0.5f) ? minHit : (anyMiss ? farP : maxHit);
    if (cam.fogParams4.w > 0.5f) repHit = 1e30f;
    float tEnd = min(repHit, cam.fogParams2.z / cosT);   // 体积远平面也截断

    // Animate only when a temporal filter is available.
    float2 pixelCenter = float2(c) + 0.5f;
    float phaseXY = frac(52.982f * frac(dot(pixelCenter, float2(0.06711056f, 0.00583715f))));
    float phaseTime = cam.fogParams.x > 2.5f
        ? frac(float(uint(cam.frameMaxDepth.x) & 4095u) * 0.618033989f) : 0.0f;
    float3 S = float3(0.0f);
    float  T = 1.0f;
    float  z0 = SliceToViewZ(0.0f);

    for (uint i = 0u; i < gridZ; i++)
    {
        float z1 = SliceToViewZ(float(i + 1u) / float(gridZ));
        float t0 = z0 / cosT;
        float t1 = z1 / cosT;
        z0 = z1;

        // 本列的代表深度：表面所在的那一片只走到 hit，不再往后多积一片的雾
        float tCap = min(t1, tEnd);
        if (t0 < tCap && boxCount > 0u)
        {
            float3 S0 = S;               // 片起点累计量（表面截断时用来外推）
            // 该片与所有雾盒区间的交集：span 定步数，[lo,hi] 是步进范围
            float span = 0.0f;
            float lo = 1e30f, hi = -1e30f;
            for (uint bi = 0u; bi < boxCount; bi++)
            {
                VPT_FogBox b = fogBoxes[bi];
                if (b.mn.w <= 0.0f) continue;
                float a0, a1;
                if (!RayBoxIntervalInv(ro, invD, b.mn.xyz, b.mx.xyz, a0, a1)) continue;
                float s0 = max(a0, t0);
                float s1 = min(a1, tCap);
                if (s1 > s0) { span += s1 - s0; lo = min(lo, s0); hi = max(hi, s1); }
            }

            if (span > 0.0f)
            {
                // 步数按**有效长度** span 定，步进铺在 [lo,hi]（多盒之间的空隙由
                // 逐点盒测试判空）；单盒时 lo/hi 就是片内有效段，完全精确。
                float n  = clamp(ceil(span / minStep), 1.0f, float(maxSteps));
                float dt = (hi - lo) / n;

                for (uint k = 0u; k < uint(n); k++)
                {
                    float xi = cam.fogParams.x > 1.5f
                        ? frac(phaseXY + phaseTime + float(i) * 0.569840291f + float(k) * 0.754877666f)
                        : 0.5f;
                    float t = lo + (float(k) + xi) * dt;
                    float3 P = ro + dir * t;

                    // 1) 介质：多盒叠加
                    float  sigmaT = 0.0f;
                    float3 sigmaS = float3(0.0f);
                    float  gNum   = 0.0f;
                    for (uint bi = 0u; bi < boxCount; bi++)
                    {
                        VPT_FogBox b = fogBoxes[bi];
                        if (any(P < b.mn.xyz) || any(P > b.mx.xyz)) continue;
                        sigmaT += b.mn.w;
                        // S 整体缩放（params.y）：只缩放该盒的散射源 σs，不影响 σt / T
                        sigmaS += max(b.albedo.rgb, float3(0.0f)) * b.mn.w * max(b.params.y, 0.0f);
                        gNum   += b.mn.w * b.mx.w;
                    }
                    if (sigmaT <= 0.0f) continue;        // 空隙：T 不变

                    float g = gNum / sigmaT;

                    // 2) 每盏灯：1 条阴影透射 + 多盒光侧光深（与旧 inject 同一套）
                    // 光源分两趟：先打完全部平行光（type==1），再用剩余额度打其他光源。
                    // 这样 lightCap 截断时优先保住平行光（主光柱），不会因为灯顺序被点光挤掉。
                    float3 Ls = float3(0.0f);
                    uint   used = 0u;
                    for (uint pass = 0u; pass < 2u && used < lightCap; pass++)
                    for (uint li = 0u; li < lightN && used < lightCap; li++)
                    {
                        VPT_Light Lt = lights[li];
                        const bool isDir = (Lt.type == 1u);
                        if ((pass == 0u) != isDir) continue;

                        float3 toL    = float3(0.0f, 0.0f, 0.0f);
                        float3 Lcolor = float3(0.0f);
                        float  maxT   = 1e34f;
                        float  phase  = 0.0f;

                        if (isDir)
                        {
                            // positionOrDir 是「点→光源」的单位向量（LightManager 写的是 -forward）。
                            float3 ldir = Lt.positionOrDir;
                            float  l2   = dot(ldir, ldir);
                            if (l2 < 1e-8f) continue;
                            toL    = ldir * rsqrt(l2);
                            Lcolor = Lt.color;
                            phase  = HGPhase(clamp(dot(toL, dir), -1.0f, 1.0f), g);
                        }
                        else
                        {
                            float3 d    = Lt.positionOrDir - P;
                            float  dist = max(sqrt(dot(d, d)), 1e-2f);   // 距离 → 0 的 firefly 保护
                            toL = d / dist;

                            float atten = 1.0f;
                            if (Lt.range < 1e33f)
                            {
                                float rr = dist / max(Lt.range, 1e-4f);
                                atten = max(0.0f, 1.0f - rr * rr);
                            }
                            Lcolor = (atten > 0.0f) ? Lt.color * (atten / (dist * dist)) : float3(0.0f);
                            phase  = HGPhase(clamp(dot(toL, dir), -1.0f, 1.0f), g);
                            maxT   = dist;                               // 只关心到光源为止的遮挡
                        }
                        used++;

                        // 光侧光深：沿「步进点 → 光源」对所有盒求和（重叠区正确）
                        float3 invToL = 1.0f / toL;
                        float tauL = 0.0f;
                        for (uint j = 0u; j < boxCount; j++)
                        {
                            float a0, a1;
                            if (!RayBoxIntervalInv(P, invToL, fogBoxes[j].mn.xyz, fogBoxes[j].mx.xyz, a0, a1)) continue;
                            float loL = max(a0, 0.0f), hiL = min(a1, maxT);
                            if (hiL > loL) tauL += fogBoxes[j].mn.w * (hiL - loL);
                        }

                        float3 vis = float3(0.0f);
                        if (Lcolor.x > 0.0f || Lcolor.y > 0.0f || Lcolor.z > 0.0f)
                            vis = traceShadowTransmission(P, toL, maxT, false, float3(0.0f));

                        Ls += sigmaS * phase * vis * exp(-tauL) * Lcolor;   // radiance / m
                    }

                    // Ls includes sigmaS. Integrate attenuation over the full stratum.
                    float tau = sigmaT * dt;
                    float stepT = exp(-tau);
                    float integral = tau < 1e-3f ? dt * (1.0f - 0.5f * tau)
                                                 : (1.0f - stepT) / sigmaT;
                    S += T * Ls * integral;
                    T *= stepT;
                }
            }

            // 这一片被表面截断（tEnd 落在片内）且截断点仍在雾里：把片内平均密度
            // 外推到片尾，让三线性重建在 tEnd 处正好等于 S(tEnd)，同时不把「表面之后」
            // 的雾带进来。若盒子在表面之前就结束了（hi < tCap），外推会把雾延伸到盒外，
            // 所以那种情况保持原值（代价是表面附近最多欠一片的雾）。
            if (tCap < t1 && tCap > t0 && hi >= tCap - 1e-4f)
            {
                float k = (t1 - t0) / (tCap - t0);
                S = S0 + (S - S0) * k;
            }
        }

        // 写「到 b_{i+1}」的累计量；t0 ≥ tEnd 的片落在这里 = 尾部复制
        fogVolume[uint3(c, i)] = float4(S, T);
    }
}

// ── resolve：输出分辨率 raygen，写 fogRT (rgb=S, a=T) ─────────
// T 逐像素解析；S 只按 tFogEnd 在累计体积里取一次（含半片偏移）。
[shader("raygeneration")]
void fogRgen()
{
    uint2 pixel = DispatchRaysIndex().xy;
    uint fogW = 0u, fogH = 0u;
    fogImg.GetDimensions(fogW, fogH);
    if (pixel.x >= fogW || pixel.y >= fogH) return;

    uint2 dstCoord = storeCoordFromPixel(pixel, fogH);
    const float4 IDENTITY = float4(0.0f, 0.0f, 0.0f, 1.0f);

    uint boxCount = (uint)clamp(cam.fogParams.z, 0.0f, (float)MAX_FOG_BOXES);
    if (cam.fogParams.x <= 0.5f || boxCount == 0u || cam.fogParams3.z <= 0.5f)
    {
        fogImg[dstCoord] = IDENTITY;
        return;
    }

    // 相机射线（输出分辨率，无 jitter）
    float2 uv  = (float2(pixel) + 0.5f) / float2(fogW, fogH);
    float2 ndc = uv * 2.0f - 1.0f;
    ndc.y      = -ndc.y;
    float4 target = mul(cam.projInv, float4(ndc, 1.0f, 1.0f));
    float3 rayDir = normalize(mul(cam.viewInv, float4(target.xyz, 0.0f)).xyz);
    float3 rayOrg = cam.posFov.xyz;
    float3 camFwd = normalize(mul(cam.viewInv, float4(0.0f, 0.0f, -1.0f, 0.0f)).xyz);
    float3 invRayDir = 1.0f / rayDir;
    float  farPlane = cam.jitterNearFar.w;

    // 段终点：G-buffer 首命中距离；miss 当作 farPlane
    int2 gSize = int2(0, 0);
    {
        uint gw = 0u, gh = 0u;
        gbufferPosDepth.GetDimensions(gw, gh);
        gSize = int2(gw, gh);
    }
    float2 uvStore = (float2(dstCoord) + 0.5f) / float2(fogW, fogH);
    float  hitT    = FetchHitT(uvStore, gSize);
    float  tEnd    = (hitT > 0.0f) ? min(hitT, farPlane) : farPlane;

    // fogVolumeFar 之外不渲染：T 与 S 都夹到 tFogEnd
    float cosT    = max(dot(rayDir, camFwd), 1e-4f);
    float tFar    = cam.fogParams2.z / cosT;
    float tFogEnd = min(tEnd, tFar);

    // 解析 T（多盒 τ 相加；只积到 tFogEnd），同时记下第一个盒入口 tMed0
    float opticalDepth = 0.0f;
    float tMed0 = 1e30f;
    for (uint i = 0u; i < boxCount; i++)
    {
        VPT_FogBox box = fogBoxes[i];
        float sigmaT = box.mn.w;
        if (sigmaT <= 0.0f) continue;

        float t0, t1;
        if (!RayBoxIntervalInv(rayOrg, invRayDir, box.mn.xyz, box.mx.xyz, t0, t1)) continue;
        float s0 = max(t0, 0.0f);
        float s1 = min(t1, tFogEnd);
        if (s1 <= s0) continue;
        // params.x：固定透射率 T=1 —— 该盒不参与 T 的消光累加（S 仍照常贡献）
        if (box.params.x <= 0.5f)
            opticalDepth += sigmaT * (s1 - s0);
        tMed0 = min(tMed0, s0);
    }
    float T = exp(-opticalDepth);

    // 调试 5：雾深度（tFogEnd / farPlane，灰度）—— 用来确认玻璃/天空像素拿到的是哪个深度
    if (cam.fogParams.y > 4.5f)
    {
        float d = saturate(tFogEnd / max(farPlane, 1e-3f));
        fogImg[dstCoord] = float4(d, d, d, 1.0f);
        return;
    }

    // S：体积里存的是「相机 → 该片后边界」的累计量，按表面深度取一次。
    // 半片偏移：texel i 存的是到 b_{i+1} 的累计，而硬件把 texel i 的中心当作
    // (i+0.5)/N，所以 w = s(z) − 0.5/N 才对应「深度 z 处」的累计值。
    // 深度在盒入口之前 → 直接 0：体积的线性重建会把入口那片的雾往前溢一点。
    uint  gridZ = max((uint)cam.fogParams2.x, 1u);
    float3 S = float3(0.0f);
    float  zEnd = tFogEnd * cosT;
    if (tFogEnd > tMed0 && zEnd > cam.fogParams2.y)   // 表面比 zNear 还近 → 体积里没有能量
    {
        float w = ViewZToSlice(zEnd) - 0.5f / float(gridZ);
        S = fogVolumeTex.SampleLevel(float3(uv, clamp(w, 0.0f, 1.0f)), 0.0f).rgb;
    }

    fogImg[dstCoord] = float4(S, T);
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

    // Factor E: metallic attenuation
    // 不再乘经验性的粗糙度衰减 lerp(0.65, 1, 1-r²)：主路径 BSDF 没有该因子，
    // 保留会让半透明阴影比着色结果偏暗、两侧能量不一致。
    layerT *= (1.0f - mat.metallic);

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

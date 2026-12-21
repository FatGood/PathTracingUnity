// Skin transport for the first camera hit. No additional SBT groups or recursive calls.
// Distances are metres. Only MAT_SKIN uses the opaque material's unused volume slots.
static const float SKIN_EPS = 0.00002f;

struct SkinSite
{
    float3 p;
    float3 n;
    float3 geo;
    float3 weight;
};

float skinMean(float3 v) { return dot(v, float3(1.0f / 3.0f)); }

float3 skinCosine(float3 n, inout uint seed)
{
    float3 t, b;
    createONB(n, t, b);
    return cosineSampleHemisphere(float2(rand(seed), rand(seed)), t, b, n);
}

// First hit only. Never look through hair, adjacent submeshes or another instance
// of the same material. On open meshes / invalid winding the caller keeps P0.
bool skinProbe(float3 origin, float3 dir, float limit, uint instanceID,
               bool exiting, out SkinSite candidate, out float distanceHit)
{
    candidate = (SkinSite)0;
    distanceHit = 0.0f;
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = dir;
    ray.TMin = 0.0f;
    ray.TMax = limit;
    HitPayload hp;
    hp.hitT = INFINITE_T;
    TraceRay(tlas, RAY_FLAG_NONE, 0xFF, 0, 0, 0, ray, hp);
    if (hp.hitT == INFINITE_T || hp.instanceIndex != instanceID) return false;

    HitInfo h = reconstructHitInfo(hp);
    // Align triangle winding with the authored outward normals.
    float3 geo = dot(h.geoNormal, h.normal) < 0.0f ? -h.geoNormal : h.geoNormal;
    if ((exiting ? 1.0f : -1.0f) * dot(geo, dir) <= 0.001f) return false;
    candidate.p = h.worldPos;
    candidate.n = h.normal;
    candidate.geo = geo;
    candidate.weight = float3(1.0f);
    distanceHit = hp.hitT;
    return true;
}

// Radial density 2*pi*r*R(r), with reflectance applied once at P0.
float3 skinRadialPdf(float r, float3 d)
{
    return (exp(-r / d) + exp(-r / (3.0f * d))) / (4.0f * d);
}

void sampleSkinDiffusion(inout SkinSite site, float3 d, uint instanceID, inout uint seed)
{
    // Uniform channel mixture; normalized Burley has exponential masses 1/4 and 3/4.
    float scale = d[uint(rand(seed) * 3.0f)] * (rand(seed) < 0.25f ? 1.0f : 3.0f);
    float r = -scale * log(1.0f - rand(seed));
    // Rejection depends on r. Keep the RGB likelihood ratio even when
    // the sample stays at P0, including the short and long radius tails.
    float3 incoming = site.weight;
    float3 radial = skinRadialPdf(r, d);
    float pdf = skinMean(radial);
    site.weight = incoming * (radial / max(pdf, 1e-20f));

    float reach = 12.0f * max(d.x, max(d.y, d.z));
    if (r < SKIN_EPS || r >= reach) return;

    float3 t, b;
    createONB(site.n, t, b);
    float phi = 2.0f * PI * rand(seed);
    float3 q = site.p + r * (cos(phi) * t + sin(phi) * b);
    float height = sqrt(max(0.0f, reach * reach - r * r));
    SkinSite other;
    float unused;
    if (!skinProbe(q + height * site.n, -site.n, 2.0f * height,
                   instanceID, false, other, unused)) return;

    // Single-axis approximation; reject folds and grazing projections instead of
    // amplifying their Jacobian without bound. Fall back to local diffuse.
    float projection = dot(other.geo, site.n);
    float distance3D = length(other.p - site.p);
    if (projection < 0.5f || distance3D < SKIN_EPS || distance3D > 2.0f * r) return;
    // Replace the fallback estimate; do not apply its ratio a second time.
    other.weight = incoming * skinRadialPdf(distance3D, d) * r /
                   max(pdf * distance3D * projection, 1e-12f);
    site = other;
}

float3 skinHG(float3 axis, float g, inout uint seed)
{
    float u = rand(seed);
    float c = 2.0f * u - 1.0f;
    if (abs(g) > 0.001f)
    {
        float k = (1.0f - g * g) / (1.0f - g + 2.0f * g * u);
        c = clamp((1.0f + g * g - k * k) / (2.0f * g), -1.0f, 1.0f);
    }
    float3 t, b;
    createONB(axis, t, b);
    float phi = 2.0f * PI * rand(seed);
    return normalize(c * axis + sqrt(max(0.0f, 1.0f - c*c)) * (cos(phi)*t + sin(phi)*b));
}

// Sample zero or one collision. Remaining paths use the diffusion approximation.
// The RGB mixture likelihood ratio accounts for channel selection, including
// on fallback paths. HG and cosine boundary terms cancel their sampling PDFs.
bool sampleSkinTransmission(inout SkinSite site, uint instanceID, float3 mfp,
                            float g, float single, float boundary, inout uint seed)
{
    float3 dir = skinCosine(-site.geo, seed);
    float3 origin = site.p - site.geo * SKIN_EPS;
    float limit = 16.0f * max(mfp.x, max(mfp.y, mfp.z));
    SkinSite exitSite;
    float D;
    if (!skinProbe(origin, dir, limit, instanceID, true, exitSite, D)) return false;

    float travel = -mfp[uint(rand(seed) * 3.0f)] * log(1.0f - rand(seed));
    if (travel >= D)
    {
        float3 tr = exp(-D / mfp);
        site.weight *= tr / max(skinMean(tr), 1e-20f);
        if (rand(seed) >= boundary) return false;
    }
    else
    {
        float3 density = exp(-travel / mfp) / mfp;
        site.weight *= density / max(skinMean(density), 1e-20f);
        if (rand(seed) >= single) return false;

        float3 scatterDir = skinHG(dir, g, seed);
        float second;
        if (!skinProbe(origin + dir * travel, scatterDir, limit, instanceID,
                       true, exitSite, second)) return false;
        // Sample survival on segment two. A second collision belongs to Burley.
        float3 survival = exp(-second / mfp);
        float p = skinMean(survival);
        if (p <= 0.0f) return false;
        if (rand(seed) >= p)
        {
            site.weight *= (1.0f - survival) / max(1.0f - p, 1e-7f);
            return false;
        }
        site.weight *= survival / p;
    }
    exitSite.weight = site.weight;
    site = exitSite;
    return true;
}

SkinSite sampleSkinSite(VPT_Material mat, float2 uv, uint instanceID, uint modes,
                        float3 p, float3 smooth, float3 geo, inout uint seed)
{
    SkinSite site;
    site.p = p;
    site.n = smooth;
    site.geo = geo;
    site.weight = float3(1.0f);

    float4 mask = float4(1.0f);
    if (mat.volumeFlags != TEX_NONE)
        mask = saturate(metallicRoughTex[NonUniformResourceIndex(mat.volumeFlags)].SampleLevel(uv, 0.0f));
    float burley = (modes & 1u) != 0u ? mat.attenuationColor.w * mask.r : 0.0f;
    float single = (modes & 2u) != 0u ? mat.attenuationDistance * mask.g : 0.0f;
    float boundary = (modes & 4u) != 0u ? mat.thickness * mask.a : 0.0f;

    // A zero mask skips all internal rays. Russian selection mixes lobes instead
    // of adding another full copy of the diffuse energy.
    float chance = max(single, boundary);
    if (chance > 0.0f && rand(seed) < chance)
    {
        float3 mfp = clamp(mat.attenuationColor.rgb * mat.ior, 0.00005f, 0.05f);
        if (sampleSkinTransmission(site, instanceID, mfp, mat.diffuseTransmission,
                                   single / chance, boundary / chance, seed)) return site;
    }
    if (burley > 0.0f && mask.b > 0.0f && rand(seed) < burley)
        sampleSkinDiffusion(site, clamp(mat.attenuationColor.rgb * mask.b, 0.00001f, 0.05f),
                            instanceID, seed);
    return site;
}

// One NEE sample per endpoint. MIS against the actual continuation PDF,
// including the probability of continuing at this endpoint.
float3 skinDirect(SkinSite site, VPT_Material spec, float3 V, bool gloss,
                  float continueProb, float pEnv, inout uint seed)
{
    float3 L, Li;
    float dist = 1e34f;
    float pdf;
    bool env = pEnv > 0.0f && rand(seed) < pEnv;
    if (env)
    {
        float4 e = environmentSample(envHdrTex, float3(rand(seed),rand(seed),rand(seed)), L);
        Li = e.rgb;
        pdf = pEnv * e.w;
    }
    else
    {
        if (cam.lightCount == 0u) return float3(0.0f);
        uint index = uint(rand(seed) * float(cam.lightCount)) % cam.lightCount;
        sampleLightContribution(lights[index], site.p, L, dist, Li);
        pdf = (1.0f - pEnv) / float(cam.lightCount);
    }
    float nl = dot(site.n, L);
    if (nl <= 0.0f || dot(site.geo, L) <= 0.0f || pdf <= 0.0f) return float3(0.0f);
    float3 f = float3(1.0f / PI);
    float dirPdf = nl / PI;
    if (gloss)
    {
        float nv = dot(site.n, V);
        if (nv <= 0.0f) return float3(0.0f);
        f = evaluateBSDF(spec, site.n, L, V, nl, nv);
        dirPdf = evaluateBSDFPdf(spec, site.n, V, L);
    }
    float mis = env ? powerHeuristic(pdf, continueProb * dirPdf) : 1.0f;
    float3 vis = traceShadowTransmission(site.p + SKIN_EPS * site.geo, L, dist, false, float3(0.0f));
    return site.weight * f * nl * Li * vis * (mis / pdf);
}

// Both direct terms but only ONE continuation. P0 retains the GGX guide;
// the diffuse ray starts at the sampled surface with a cosine direction.
bool shadeSkin(VPT_Material mat, float2 uv, uint instanceID, uint modes,
               float3 p, float3 smooth, float3 geo, float3 n, float3 V,
               float pEnv, bool canContinue, inout uint seed, inout float3 radiance,
               inout float3 throughput, out float3 origin, out float3 dir,
               out float pathPdf, out bool gloss)
{
    SkinSite surface;
    surface.p = p;
    surface.geo = geo;
    surface.n = n;
    surface.weight = float3(1.0f);
    SkinSite diffuse = sampleSkinSite(mat, uv, instanceID, modes, p, smooth, geo, seed);
    float F = F_Schlick(float3(0.04f), saturate(dot(n, V))).x;
    diffuse.weight *= (1.0f - F) * saturate(mat.albedo.rgb);

    // Pure GGX using the shared evaluator / sampler, with dielectric F0.
    VPT_Material spec = mat;
    spec.metallic = 1.0f;
    spec.albedo.rgb = float3(0.04f);
    spec.roughness = max(mat.roughness, 0.03f);
    float q = clamp(F, 0.1f, 0.9f);
    float3 direct = skinDirect(surface, spec, V, true, canContinue ? q : 0.0f, pEnv, seed);
    direct += skinDirect(diffuse, spec, V, false, canContinue ? 1.0f - q : 0.0f, pEnv, seed);
    radiance += throughput * direct;

    origin = p;
    dir = n;
    pathPdf = 0.0f;
    gloss = false;
    if (!canContinue) return false;
    gloss = rand(seed) < q;
    if (gloss)
    {
        uint lobe;
        float3 bsdf = sampleBSDF(spec, n, V, seed, dir, pathPdf, lobe);
        pathPdf *= q;
        if (pathPdf <= 0.0f || dot(dir, geo) <= 0.0f || dot(n, V) <= 0.0f) return false;
        throughput *= bsdf * max(dot(n, dir), 0.0f) / pathPdf;
        origin = p + geo * SKIN_EPS;
    }
    else
    {
        dir = skinCosine(diffuse.n, seed);
        if (dot(dir, diffuse.geo) <= 0.0f) return false;
        pathPdf = (1.0f - q) * max(dot(dir, diffuse.n), 0.0f) / PI;
        throughput *= diffuse.weight / (1.0f - q);
        origin = diffuse.p + diffuse.geo * SKIN_EPS;
    }
    return true;
}

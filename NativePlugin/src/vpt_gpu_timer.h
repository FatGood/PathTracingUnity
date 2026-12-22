#pragma once

#include "vpt_api.h"
#include <vulkan/vulkan.h>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <mutex>

namespace VPTGpuTimer
{
// 阶段名表示区间终点。只写实际执行的区间，不能用 query 下标推断阶段。
enum Stage : uint32_t
{
    Skin, Blas, InstanceUpload, Tlas,
    PtMain, FogMarch, FogResolve,
    Guides, Dlss,
    FogComposite, Bloom, Tonemap, Present,
    Count
};

constexpr uint32_t kBlocks = 8;
constexpr uint32_t kMarks = 16;  // 起点 + 最多 13 个阶段终点
constexpr uint32_t kPoolSize = kBlocks * kMarks;
constexpr uint32_t kLegacy = UINT32_MAX;
static_assert(Count + 1 <= kMarks && Count <= 32);
static_assert(sizeof(VPT_GpuTimingInfo) == 24);

struct Sample
{
    VPT_GpuTimingInfo info{};
    float ms[Count]{};
};

struct Block
{
    uint64_t frame = 0;          // Unity Vulkan 资源生命周期序号
    uint32_t count = 0;          // 包含起点
    Stage ends[kMarks]{};
    bool complete = false;
    Sample sample{};
};

struct State
{
    VkDevice device = VK_NULL_HANDLE;
    VkQueryPool pool = VK_NULL_HANDLE;
    double tickToMs = 0;
    uint64_t tickMask = 0;
    std::atomic<bool> enabled{false};

    // 仅渲染线程维护在途查询。被中止的块也必须等 GPU 用完。
    Block blocks[kBlocks]{};
    uint32_t head = 0, used = 0;
    Block* active = nullptr;
    uint32_t token = 0, sequence = 0, dropped = 0;

    // 渲染线程发布，C# 主线程消费。GPU 查询期间不持锁。
    std::mutex mutex;
    Sample ready[kBlocks]{};
    uint32_t read = 0, size = 0;
};

inline State& S()
{
    static State s;
    return s;
}

inline bool Init(VkDevice device, VkPhysicalDevice physicalDevice, uint32_t queueFamilyIndex)
{
    State& s = S();
    if (s.pool != VK_NULL_HANDLE)
        return true;
    if (device == VK_NULL_HANDLE || physicalDevice == VK_NULL_HANDLE)
        return false;

    VkPhysicalDeviceProperties props{};
    vkGetPhysicalDeviceProperties(physicalDevice, &props);
    if (props.limits.timestampPeriod <= 0.0f)
    {
        fprintf(stderr, "[VPT-GPU] timestampPeriod = 0, GPU 计时不可用\n");
        return false;
    }

    // timestampValidBits 必须非 0，否则写进去全是 0
    uint32_t qCount = 0;
    vkGetPhysicalDeviceQueueFamilyProperties(physicalDevice, &qCount, nullptr);
    uint32_t validBits = 0;
    if (qCount > 0 && queueFamilyIndex < qCount)
    {
        VkQueueFamilyProperties* all = new VkQueueFamilyProperties[qCount];
        vkGetPhysicalDeviceQueueFamilyProperties(physicalDevice, &qCount, all);
        validBits = all[queueFamilyIndex].timestampValidBits;
        delete[] all;
    }
    if (validBits == 0)
    {
        fprintf(stderr, "[VPT-GPU] queue family %u 不支持 timestamp，GPU 计时不可用\n", queueFamilyIndex);
        return false;
    }

    VkQueryPoolCreateInfo ci{ VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO };
    ci.queryType  = VK_QUERY_TYPE_TIMESTAMP;
    ci.queryCount = kPoolSize;
    if (vkCreateQueryPool(device, &ci, nullptr, &s.pool) != VK_SUCCESS)
    {
        fprintf(stderr, "[VPT-GPU] vkCreateQueryPool 失败\n");
        s.pool = VK_NULL_HANDLE;
        return false;
    }

    s.device     = device;
    s.tickToMs   = props.limits.timestampPeriod / 1000000.0;
    s.tickMask   = UINT64_MAX >> (64 - validBits);
    s.enabled    = true;
    fprintf(stderr, "[VPT-GPU] timestampPeriod = %.3f ns, %u blocks x %u timestamps\n",
            props.limits.timestampPeriod, kBlocks, kMarks);
    return true;
}

inline void Shutdown()
{
    State& s = S();
    s.enabled = false;
    if (s.pool && s.device)
        vkDestroyQueryPool(s.device, s.pool, nullptr);
    s.pool = VK_NULL_HANDLE;
    s.device = VK_NULL_HANDLE;
    s.active = nullptr;
    s.head = s.used = s.token = s.sequence = s.dropped = 0;
    std::lock_guard<std::mutex> guard(s.mutex);
    s.read = s.size = 0;
}

inline void SetEnabled(bool on) { S().enabled = on; }

inline void Abort()
{
    State& s = S();
    if (s.active)
    {
        ++s.dropped;
        s.active = nullptr;
    }
}

inline bool Has(const Block& b, Stage stage)
{
    return (b.sample.info.validMask & (1u << stage)) != 0;
}

// 每次 PT 事件都先断开上一帧，包括暂停、场景重建等在 T0 之前返回的路径。
// 旧版 C# 没有 Present 事件，在下一个 PT 事件到来时收尾。
inline void StartSubmission(uint32_t token)
{
    State& s = S();
    if (s.active && s.token == kLegacy && Has(*s.active, FogResolve)
        && Has(*s.active, Guides) == Has(*s.active, Dlss))
    {
        s.active->complete = true;
        s.active = nullptr;
    }
    Abort();
    s.token = s.enabled ? token : 0;
}

inline void Publish(Sample& sample)
{
    State& s = S();
    std::lock_guard<std::mutex> guard(s.mutex);
    if (s.size == kBlocks)
    {
        s.read = (s.read + 1) % kBlocks;
        --s.size;
        ++s.dropped;
    }
    // 查询池与输出队列为所有相机共享，累计值不归因给恰好下一个完成的相机。
    sample.info.totalDropped = s.dropped;
    s.ready[(s.read + s.size) % kBlocks] = sample;
    ++s.size;
}

inline void Poll(uint64_t safeFrame)
{
    State& s = S();
    while (s.used)
    {
        Block& b = s.blocks[s.head];
        // availability 本身不能区分上轮旧值和本轮尚未执行的 Reset。
        if (b.frame > safeFrame || &b == s.active) break;
        if (b.complete)
        {
            uint64_t ticks[kMarks]{};
            VkResult r = vkGetQueryPoolResults(s.device, s.pool, s.head * kMarks, b.count,
                sizeof(ticks), ticks, sizeof(uint64_t), VK_QUERY_RESULT_64_BIT);
            if (r == VK_NOT_READY) break;   // 不使用 WAIT_BIT
            if (r == VK_SUCCESS)
            {
                for (uint32_t i = 1; i < b.count; ++i)
                {
                    uint64_t delta = (ticks[i] - ticks[i - 1]) & s.tickMask;
                    b.sample.ms[b.ends[i]] = static_cast<float>(delta * s.tickToMs);
                }
                Publish(b.sample);
            }
            else ++s.dropped;
        }
        s.head = (s.head + 1) % kBlocks;
        --s.used;
    }
}

inline void BeginFrame(VkCommandBuffer cmd, uint64_t frame, uint64_t safeFrame)
{
    State& s = S();
    if (!s.token || !s.pool || !cmd) return;
    Poll(safeFrame);
    if (s.used == kBlocks)
    {
        ++s.dropped;
        return;
    }
    const uint32_t index = (s.head + s.used) % kBlocks;
    ++s.used;
    Block& b = s.blocks[index];
    b = {};
    b.frame = frame;
    b.sample.info.token = s.token;
    b.sample.info.frameId = ++s.sequence;
    s.active = &b;
    vkCmdResetQueryPool(cmd, s.pool, index * kMarks, kMarks);
    vkCmdWriteTimestamp(cmd, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, s.pool, index * kMarks);
    b.count = 1;
}

inline bool MatchSubmission(uint32_t token)
{
    if (!S().active) return false;
    if (S().token == token) return true;
    Abort();
    return false;
}

inline bool ActiveFor(uint64_t frame)
{
    Block* b = S().active;
    if (!b) return false;
    if (b->frame == frame) return true;
    Abort();
    return false;
}

inline void Mark(VkCommandBuffer cmd, Stage stage)
{
    State& s = S();
    Block* b = s.active;
    if (!b) return;
    if (!cmd || stage >= Count || b->count >= kMarks
        || (b->count > 1 && stage <= b->ends[b->count - 1]))
    {
        Abort();
        return;
    }
    const uint32_t base = static_cast<uint32_t>(b - s.blocks) * kMarks;
    vkCmdWriteTimestamp(cmd, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, s.pool, base + b->count);
    b->ends[b->count++] = stage;
    b->sample.info.validMask |= 1u << stage;

    if (stage == Present)
    {
        const bool rr = (s.token & 1u) != 0;
        if (!Has(*b, PtMain) || !Has(*b, FogResolve)
            || Has(*b, Guides) != rr || Has(*b, Dlss) != rr)
        {
            Abort();
            return;
        }
        b->complete = true;
        s.active = nullptr;
    }
}

inline void MarkBlas(VkCommandBuffer cmd, uint32_t updates, uint32_t rebuilds)
{
    if (Block* b = S().active)
    {
        b->sample.info.blasUpdates = updates;
        b->sample.info.blasRebuilds = rebuilds;
        Mark(cmd, Blas);
    }
}

inline bool Pop(Sample& sample)
{
    State& s = S();
    std::lock_guard<std::mutex> guard(s.mutex);
    if (!s.size) return false;
    sample = s.ready[s.read];
    s.read = (s.read + 1) % kBlocks;
    --s.size;
    return true;
}

inline bool GetStatsV2(float* outMs, int32_t maxCount, VPT_GpuTimingInfo* info)
{
    Sample sample;
    if (!outMs || !info || maxCount < static_cast<int32_t>(Count) || !Pop(sample)) return false;
    memcpy(outMs, sample.ms, sizeof(sample.ms));
    *info = sample.info;
    return true;
}

inline bool GetStats(float* outMs, int32_t maxCount, uint32_t* outFrameId)
{
    Sample sample;
    if (!outMs || maxCount <= 0 || !Pop(sample)) return false;
    const float* m = sample.ms;
    float ms[] = {m[Skin], m[Blas], m[InstanceUpload] + m[Tlas],
                  m[PtMain] + m[FogMarch] + m[FogResolve], m[Guides], m[Dlss], 0};
    for (int i = 0; i < 6; ++i) ms[6] += ms[i];
    for (int i = 0; i < 7 && i < maxCount; ++i) outMs[i] = ms[i];
    if (outFrameId) *outFrameId = sample.info.frameId;
    return true;
}

} // namespace VPTGpuTimer

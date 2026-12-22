using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;
using URPPT.Rendering;
using Stage = NativeBridge.GpuInterval;

/// <summary>只在主线程收集已完成的 GPU 样本。每个相机、每种配置独立累计。</summary>
internal sealed class PtGpuTiming
{
    // 事件和 token 随 Unity 命令缓冲一起排队，不给渲染线程传托管内存地址。
    internal readonly struct Recorder
    {
        readonly IntPtr _callback, _token;

        internal Recorder(IntPtr callback, uint token)
        {
            _callback = callback;
            _token = new IntPtr((long)token);
        }

        internal void Dispatch(CommandBuffer cmd, IntPtr legacy, int id)
        {
            if (_callback == IntPtr.Zero)
                cmd.IssuePluginEvent(legacy, id);
            else
                cmd.IssuePluginEventAndData(_callback, id, _token);
        }

        internal void Mark(CommandBuffer cmd, NativeBridge.GpuEvent id)
        {
            if (_token != IntPtr.Zero)
                cmd.IssuePluginEventAndData(_callback, (int)id, _token);
        }
    }

    const int Count = (int)Stage.Count;
    readonly float[] _ms = new float[Count];
    readonly Dictionary<int, Window> _cameras = new Dictionary<int, Window>();
    // 所有 Renderer 共用同一个原生结果队列。按 token 路由，避免旧分辨率或旧相机串样。
    static readonly Dictionary<uint, Window> s_windows = new Dictionary<uint, Window>();
    static uint s_nextId;
    IntPtr _callback;
    bool _checked;
    int _emptyFrames;

    internal Recorder Begin(PathTraceRendererFeature feature, Camera camera, int w, int h, bool rr, int skinModes, bool skip)
    {
        if (!_checked)
        {
            _checked = true;
            try { _callback = NativeBridge.VPT_GpuTimer_GetCallback(); }
            catch (EntryPointNotFoundException)
            {
                Debug.LogWarning("[PT-GPU] 旧版插件不支持分段计时，请替换 VulkanPathTracePlugin.dll 后重启。");
            }
        }
        if (_callback == IntPtr.Zero) return default;
        if (!feature.logGpuTiming)
        {
            if (_cameras.Count != 0) Clear();
            return new Recorder(_callback, 0);
        }
        if (skip) return new Recorder(_callback, 0);

        int id = camera.GetInstanceID();
        var settings = feature.postGraphSettings != null ? feature.postGraphSettings : PostGraphSettings.Default;
        int topology = PostGraphConfig.Enabled ? settings.TopologyHash() : 0;
        int samples = Mathf.Clamp(feature.gpuTimingLogInterval, 1, 300);
        int fog = feature.fogEnabled
            ? HashCode.Combine(feature.fogVolumeTilePx, feature.fogVolumeSlices, feature.fogMinStep,
                               feature.fogVolumeFar, feature.fogMaxStepsPerSlice, feature.fogMaxLights,
                               feature.fogDepthMode, feature.fogFullRange)
            : 0;
        var config = (w, h, camera.pixelWidth, camera.pixelHeight, Mathf.Max(1, feature.samplesPerPixel),
                      Mathf.Max(1, feature.maxDepth), rr, topology, samples, fog, feature.packedReflectionGuide, skinModes);
        if (!_cameras.TryGetValue(id, out Window window) || window.Config != config)
        {
            if (window != null) s_windows.Remove(window.Token);
            uint token = (++s_nextId << 1) | (rr ? 1u : 0u);
            window = new Window(camera.name, token, samples) { Config = config };
            _cameras[id] = window;
            s_windows[token] = window;
        }
        return new Recorder(_callback, window.Token);
    }

    internal void Poll()
    {
        if (_cameras.Count == 0) return;
        bool received = false;
        while (NativeBridge.VPT_GpuTimer_GetStatsV2(_ms, Count, out var info) != 0)
        {
            if (!s_windows.TryGetValue(info.token, out var window)) continue;
            window.Add(_ms, info);
            received = true;
        }
        if (received) _emptyFrames = 0;
        else if (++_emptyFrames == 180)
            Debug.LogWarning("[PT-GPU] 连续 180 帧未取得完整样本，请检查插件、时间戳支持和渲染事件。");
    }

    internal void Clear()
    {
        foreach (var window in _cameras.Values) s_windows.Remove(window.Token);
        _cameras.Clear();
        _emptyFrames = 0;
    }

    sealed class Window
    {
        internal readonly uint Token;
        internal (int w, int h, int outW, int outH, int spp, int depth, bool rr, int topology,
                  int samples, int fog, bool packed, int skinModes) Config;

        static readonly string[] Names =
        {
            "GPU Skinning", "BLAS Update / Rebuild", "Instance Upload", "TLAS Build",
            "PT Main", "Fog March", "Fog Resolve", "RR Guides", "DLSS RR",
            "Fog Composite", "Bloom", "Tonemap", "Present Blit"
        };
        static readonly (string name, Stage first, Stage last)[] Groups =
        {
            ("Scene Update", Stage.Skin, Stage.Tlas),
            ("Ray Tracing", Stage.PtMain, Stage.FogResolve),
            ("Reconstruction", Stage.Guides, Stage.Dlss),
            ("Post Processing", Stage.FogComposite, Stage.Present)
        };

        readonly string _camera;
        readonly float[][] _values = new float[Count + Groups.Length + 1][];
        readonly int[] _runs = new int[Count + Groups.Length];
        int _samples, _rebuildFrames;
        uint _updates, _rebuilds;
        float _rebuildPeak;

        internal Window(string camera, uint token, int capacity)
        {
            _camera = camera;
            Token = token;
            for (int i = 0; i < _values.Length; i++) _values[i] = new float[capacity];
        }

        internal void Add(float[] ms, NativeBridge.GpuTimingInfo info)
        {
            // 先算每个样本的小计和总计再取分位数，不能直接相加各项的 P95 或 Max。
            float total = 0;
            for (int g = 0; g < Groups.Length; g++)
            {
                float sum = 0;
                bool executed = false;
                for (int i = (int)Groups[g].first; i <= (int)Groups[g].last; i++)
                {
                    if ((info.validMask & (1u << i)) != 0)
                    {
                        executed = true;
                        ++_runs[i];
                    }
                    _values[i][_samples] = ms[i];
                    sum += ms[i];
                }
                if (executed) ++_runs[Count + g];
                _values[Count + g][_samples] = sum;
                total += sum;
            }
            _values[_values.Length - 1][_samples] = total;
            _updates += info.blasUpdates;
            _rebuilds += info.blasRebuilds;
            if (info.blasRebuilds != 0)
            {
                ++_rebuildFrames;
                _rebuildPeak = Mathf.Max(_rebuildPeak, ms[(int)Stage.Blas]);
            }
            if (++_samples < Config.samples) return;
            Log(info.totalDropped);
            Array.Clear(_runs, 0, _runs.Length);
            _samples = _rebuildFrames = 0;
            _updates = _rebuilds = 0;
            _rebuildPeak = 0;
        }

        void Log(uint totalDropped)
        {
            int last = _values.Length - 1;
            double total = 0;
            foreach (float value in _values[last]) total += value;
            var sb = new StringBuilder(1500);
            sb.Append($"[PT-GPU] {_camera} | {_samples} samples | Avg {total / _samples:F3} ms | ")
              .Append($"{Config.w}x{Config.h} -> {Config.outW}x{Config.outH} | ")
              .Append($"{Config.spp} spp | depth={Config.depth} | RR={(Config.rr ? "on" : "off")} | ")
              .AppendLine($"全局累计丢样={totalDropped}")
              .AppendLine("GPU 区间 (ms)    Avg / P95 / Max    占比    执行次数");
            Row(sb, "PT GPU Total", last, _samples, total);
            for (int g = 0; g < Groups.Length; g++)
            {
                var group = Groups[g];
                Row(sb, "  " + group.name, Count + g, _runs[Count + g], total);
                for (int i = (int)group.first; i <= (int)group.last; i++)
                    Row(sb, "    " + Names[i], i, _runs[i], total);
            }
            sb.Append($"BLAS | {_updates} update, {_rebuilds} rebuild");
            if (_rebuildFrames > 0)
                sb.Append($" | {_rebuildFrames} 重建帧，重建帧 BLAS 峰值 {_rebuildPeak:F3} ms");
            Debug.Log(sb.ToString());
        }

        void Row(StringBuilder sb, string name, int index, int runs, double total)
        {
            sb.Append(name);
            if (runs == 0)
            {
                sb.AppendLine("    — 未执行");
                return;
            }
            // 缺席的阶段贡献 0，保证 Avg 与占比可加。额外列出执行时均值。
            float[] values = _values[index];
            Array.Sort(values);
            double sum = 0;
            foreach (float value in values) sum += value;
            float p95 = values[(95 * _samples - 1) / 100];
            double pct = total > 0 ? sum / total * 100 : 0;
            sb.AppendFormat("    {0:F3} / {1:F3} / {2:F3}    {3:F1}%", sum / _samples,
                            p95, values[_samples - 1], pct);
            if (index < Count) sb.Append("    ").Append(runs);
            if (runs < _samples) sb.AppendFormat(" (执行时均值 {0:F3} ms)", sum / runs);
            sb.AppendLine();
        }
    }
}

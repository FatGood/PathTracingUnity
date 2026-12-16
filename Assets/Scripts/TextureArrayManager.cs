using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;

// Independent, native-size textures. Each table is count followed by native handles.
// Table memory and owned textures live until the existing retired-scene fence releases them.
public class TextureArrayManager : IDisposable
{
    public const uint TEX_NONE = 0xFFFFFFFFu;
    public const int Capacity = 256; // Must match native and Slang.
    public IntPtr BaseColorArray { get; private set; }
    public IntPtr MetallicSmoothArray { get; private set; }
    public IntPtr NormalArray { get; private set; }
    public IntPtr EmissiveArray { get; private set; }
    private bool _disposed;
    private readonly List<Texture2D> _owned = new List<Texture2D>();
    private readonly List<IntPtr> _tables = new List<IntPtr>();
    private readonly Dictionary<Texture2D, uint> _baseColorMap = new Dictionary<Texture2D, uint>();
    private readonly List<Texture2D> _baseColorList = new List<Texture2D>();
    private readonly Dictionary<Texture2D, uint> _metallicSmoothMap = new Dictionary<Texture2D, uint>();
    private readonly List<Texture2D> _metallicSmoothList = new List<Texture2D>();
    private readonly Dictionary<Texture2D, uint> _normalMap = new Dictionary<Texture2D, uint>();
    private readonly List<Texture2D> _normalList = new List<Texture2D>();
    private readonly Dictionary<Texture2D, uint> _emissiveMap = new Dictionary<Texture2D, uint>();
    private readonly List<Texture2D> _emissiveList = new List<Texture2D>();
    /// <summary>注册 BaseColor 纹理，返回 slice 索引（去重）。</summary>
    public uint RegisterBaseColor(Texture2D tex)
    {
        if (tex == null) return TEX_NONE;
        if (_baseColorMap.TryGetValue(tex, out uint idx)) return idx;
        if (_disposed) throw new System.ObjectDisposedException(nameof(TextureArrayManager));
        idx = (uint)_baseColorList.Count;
        _baseColorMap[tex] = idx;
        _baseColorList.Add(tex);
        return idx;
    }

    /// <summary>注册 MetallicSmoothness 纹理，返回 slice 索引（去重）。</summary>
    public uint RegisterMetallicSmoothness(Texture2D tex)
    {
        if (tex == null) return TEX_NONE;
        if (_metallicSmoothMap.TryGetValue(tex, out uint idx)) return idx;
        if (_disposed) throw new System.ObjectDisposedException(nameof(TextureArrayManager));
        idx = (uint)_metallicSmoothList.Count;
        _metallicSmoothMap[tex] = idx;
        _metallicSmoothList.Add(tex);
        return idx;
    }

    /// <summary>注册 Normal 纹理，返回 slice 索引（去重）。</summary>
    public uint RegisterNormal(Texture2D tex)
    {
        if (tex == null) return TEX_NONE;
        if (_normalMap.TryGetValue(tex, out uint idx)) return idx;
        if (_disposed) throw new System.ObjectDisposedException(nameof(TextureArrayManager));
        idx = (uint)_normalList.Count;
        _normalMap[tex] = idx;
        _normalList.Add(tex);
        return idx;
    }

    /// <summary>注册 Emissive 纹理，返回 slice 索引（去重）。</summary>
    public uint RegisterEmissive(Texture2D tex)
    {
        if (tex == null) return TEX_NONE;
        if (_emissiveMap.TryGetValue(tex, out uint idx)) return idx;
        if (_disposed) throw new System.ObjectDisposedException(nameof(TextureArrayManager));
        idx = (uint)_emissiveList.Count;
        _emissiveMap[tex] = idx;
        _emissiveList.Add(tex);
        return idx;
    }


    public void Build()
    {
        if (_tables.Count != 0 || _disposed) throw new InvalidOperationException("Texture tables already built or disposed.");
        foreach (var list in new[] { _baseColorList, _metallicSmoothList, _normalList, _emissiveList })
            if (list.Count > Capacity) throw new InvalidOperationException($"PT texture category exceeds {Capacity} textures.");
        BaseColorArray = BuildTable(_baseColorList, false, false);
        MetallicSmoothArray = BuildTable(_metallicSmoothList, false, true);
        NormalArray = BuildTable(_normalList, true, true);
        EmissiveArray = BuildTable(_emissiveList, false, false);
    }

    private IntPtr BuildTable(List<Texture2D> sources, bool normal, bool linear)
    {
        int count = Math.Max(1, sources.Count);
        IntPtr table = Marshal.AllocHGlobal((count + 1) * IntPtr.Size);
        _tables.Add(table);
        Marshal.WriteIntPtr(table, new IntPtr(count));
        for (int i = 0; i < count; ++i)
        {
            Texture2D tex;
            if (sources.Count == 0)
            {
                tex = new Texture2D(1, 1, TextureFormat.RGBA32, false, linear);
                _owned.Add(tex);
                tex.SetPixel(0, 0, normal ? new Color(0.5f, 0.5f, 1, 1) : Color.white);
                tex.Apply(false, true);
            }
            else if (!normal) tex = sources[i]; // Preserve imported dimensions, format and color space.
            else tex = ConvertNormal(sources[i]);
            Marshal.WriteIntPtr(table, (i + 1) * IntPtr.Size, tex.GetNativeTexturePtr());
        }
        return table;
    }

    private Texture2D ConvertNormal(Texture2D src)
    {
        // Read packed channels without sRGB decoding; normal maps must be imported as linear data.
        var rt = RenderTexture.GetTemporary(src.width, src.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
        var old = RenderTexture.active;
        Texture2D tex = new Texture2D(src.width, src.height, TextureFormat.RGBA32, false, true);
        _owned.Add(tex);
        try
        {
            Graphics.Blit(src, rt);
            RenderTexture.active = rt;
            tex.ReadPixels(new Rect(0, 0, src.width, src.height), 0, 0);
            Color[] pixels = tex.GetPixels();
            bool dxt = src.format == TextureFormat.DXT5 || src.format == TextureFormat.DXT5Crunched;
            for (int i = 0; i < pixels.Length; ++i)
            {
                Color c = pixels[i];
                float x = (dxt ? c.a : c.r) * 2 - 1;
                float y = c.g * 2 - 1;
                float z = Mathf.Sqrt(Mathf.Max(0, 1 - x*x - y*y));
                pixels[i] = new Color(x*0.5f+0.5f, y*0.5f+0.5f, z*0.5f+0.5f, 1);
            }
            tex.SetPixels(pixels);
            tex.Apply(false, true);
            return tex;
        }
        finally { RenderTexture.active = old; RenderTexture.ReleaseTemporary(rt); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var table in _tables) Marshal.FreeHGlobal(table);
        foreach (var tex in _owned) UnityEngine.Object.DestroyImmediate(tex);
        _tables.Clear(); _owned.Clear();
        BaseColorArray = MetallicSmoothArray = NormalArray = EmissiveArray = IntPtr.Zero;
    }
}

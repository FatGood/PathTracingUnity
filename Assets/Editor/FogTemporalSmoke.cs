using System;
using UnityEngine;
using UnityEngine.Rendering;
using URPPT.Rendering;

// Run in a fresh Unity batch session with -force-vulkan -executeMethod FogTemporalSmoke.Run.
public static class FogTemporalSmoke
{
    public static void Run()
    {
        const int n = 9;
        var go = new GameObject("Fog test", typeof(Camera));
        var camera = go.GetComponent<Camera>();
        RenderTexture Target() => RenderTexture.GetTemporary(n,n,0,RenderTextureFormat.ARGBFloat,RenderTextureReadWrite.Linear);
        var src = Target();
        var fog = Target();
        var hit = Target();
        var output = Target();
        var handle = RTHandles.Alloc(output);
        camera.targetTexture = output;
        var pixels = new Texture2D(n,n,TextureFormat.RGBAFloat,false,true);
        var mat = new PostGraphMaterials {
            FogTemporal = new Material(Shader.Find("Hidden/URPPT/PostFogTemporal")),
            FogComposite = new Material(Shader.Find("Hidden/URPPT/PostFogComposite"))
        };
        var f = new FrameInputs {
            Color=src, Fog=fog, GBuffer0=hit, FogValid=true, FogTemporal=true,
            View=Matrix4x4.identity, Proj=camera.projectionMatrix, PrevViewProj=camera.projectionMatrix, FogFar=16
        };
        using var graph = new PostGraph((g,i) => PostGraphPipeline.Build(g,i,mat,null));
        using var cmd = new CommandBuffer();
        var saved = RenderTexture.active;
        try
        {
            void Fill(RenderTexture rt, Color c)
            {
                RenderTexture.active = rt;
                GL.Clear(false,true,c);
            }
            Fill(src, Color.green);
            void Check(float s, float depth, float expected)
            {
                Fill(hit,new Color(0,0,0,depth));
                float t = s > 0.5f ? 0.25f : 0.75f;
                for(int y=0;y<n;y++)
                    for(int x=0;x<n;x++)
                        pixels.SetPixel(x,y,new Color(x==4 ? s : 1-s,0,0,t));
                pixels.Apply();
                Graphics.Blit(pixels,fog);
                f.FrameIndex++;
                cmd.Clear();
                if (!graph.Execute(cmd,default,camera,f,handle)) throw new Exception("Graph failed");
                Graphics.ExecuteCommandBuffer(cmd);
                RenderTexture.active = output;
                pixels.ReadPixels(new Rect(0,0,n,n),0,0);
                Color c = pixels.GetPixel(4,4);
                if (!(Mathf.Abs(c.r-expected)<0.01f && Mathf.Abs(c.g-t)<0.01f))
                    throw new Exception($"Frame {f.FrameIndex} got {c}, expected {expected}, {t}");
            }
            Check(1,4,1);
            Check(0,4,0.5f);
            Check(1,4,2f/3);
            Check(0,8,0);
            f.FogReset=true;
            Check(1,8,1);
            f.FogReset=false;
            f.FogSignature++;
            Check(0,8,0);
            f.FrameIndex++;
            Check(1,8,1);
            f.FogTemporal=false;
            Check(0,8,0);
            f.FogTemporal=true;
            Check(1,8,1);
            // Shift the center lookup to the neighboring dark pixel. Sampling
            // history at the current UV instead would give red = 0.5.
            var shift = Matrix4x4.identity;
            shift.m03 = 2f/n;
            f.PrevViewProj = shift * camera.projectionMatrix;
            Check(0,8,0);
            shift.m03 = 2f;
            f.PrevViewProj = shift * camera.projectionMatrix;
            Check(1,8,1);
            Debug.Log("FogTemporalSmoke PASS " + SystemInfo.graphicsDeviceType);
        }
        finally
        {
            RenderTexture.active=saved;
            camera.targetTexture=null;
            handle.Release();
            foreach (var rt in new[]{src,fog,hit,output}) RenderTexture.ReleaseTemporary(rt);
            foreach (var obj in new UnityEngine.Object[]{pixels,go,mat.FogTemporal,mat.FogComposite})
                UnityEngine.Object.DestroyImmediate(obj);
        }
    }
}

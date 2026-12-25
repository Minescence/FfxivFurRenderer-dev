using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace FurRenderer.Harness;

internal sealed record StageTelemetry(
    int Width,
    int Height,
    double FurCoveragePct,
    double FurMeanAlpha,
    double SurfaceLightValidPct,
    double SurfaceLightMeanLuma,
    double SurfaceLightP95Luma,
    double OverlaidActivePct,
    double OverlaidMeanDepthM,
    int MotionActivePixels,
    double MotionP95Px,
    int UniqueVisibleStrands);

/// <summary>
/// GPU-accelerated diagnostic visualizer for Renderer's internal intermediate render targets (SurfaceLight, Overlaid,
/// SceneLuma, FurResolved, History, Motion, StrandIds, Depth) plus quantitative stage telemetry. Works with zero modifications to Fur.hlsl!
/// </summary>
internal sealed unsafe class Diagnostics : IDisposable
{
    private const string Shader = """
        cbuffer VisCb : register(b0)
        {
            uint Mode;
            uint Mip;
            float Scale;
            uint Samples;
        };
        Texture2D<float4> Tex4 : register(t0);
        Texture2D<float> Tex1 : register(t1);
        Texture2DMS<float2> TexMs2 : register(t2);
        Texture2DMS<uint> TexMsU : register(t3);
        Texture2DMS<float> TexMs1 : register(t4);

        float4 VS(uint id : SV_VertexID) : SV_Position
        {
            float2 uv = float2((id << 1) & 2, id & 2);
            return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
        }

        float3 Heat(float t)
        {
            t = saturate(t);
            return saturate(float3(1.5 - abs(4 * t - 3), 1.5 - abs(4 * t - 2), 1.5 - abs(4 * t - 1)));
        }

        float4 PS(float4 pos : SV_Position) : SV_Target
        {
            int2 p = int2(pos.xy);
            if (Mode == 0) // SceneLuma: R=sqrt(luma), G=depth/15m, B=valid
            {
                float4 s = Tex4.Load(int3(p, 0));
                if (s.y <= 0) return float4(0.05, 0.02, 0.08, 1);
                return float4(sqrt(saturate(s.x * Scale)), saturate(s.y / 15.0), 0.35, 1);
            }
            if (Mode == 1) // SurfaceLight brightness (light/cov); p >> Mip renders coarse mips crisp at full size
            {
                float4 s = Tex4.Load(int3(p >> Mip, Mip));
                if (s.y <= 1e-5) return float4(0.04, 0.04, 0.06, 1);
                float l = s.x / s.y;
                float tr = s.z / max(s.x, 1e-5);
                float tb = s.w / max(s.x, 1e-5);
                float tg = max(0, (1.0 - 0.2126 * tr - 0.0722 * tb) / 0.7152);
                return float4(sqrt(saturate(l * float3(tr, tg, tb) * Scale)), 1);
            }
            if (Mode == 2) // SurfaceLight coverage heatmap
            {
                float4 s = Tex4.Load(int3(p >> Mip, Mip));
                return float4(s.y <= 1e-5 ? float3(0.03, 0.03, 0.05) : Heat(s.y), 1);
            }
            if (Mode == 3) // Overlaid: R=overlaid share, G=depth(m)/10m
            {
                float4 s = Tex4.Load(int3(p >> Mip, Mip));
                if (s.x <= 1e-5) return float4(0.03, 0.03, 0.05, 1);
                float invD = s.y / max(s.x, 1e-5);
                float depth = invD > 1e-4 ? 1.0 / invD : 0;
                return float4(saturate(s.x), saturate(depth / 8.0), 0.25, 1);
            }
            if (Mode == 4) // FurResolved / History RGB (premultiplied)
            {
                float4 s = Tex4.Load(int3(p, 0));
                return float4(saturate(s.rgb), 1);
            }
            if (Mode == 5) // FurResolved / History Alpha
            {
                float a = Tex4.Load(int3(p, 0)).a;
                return float4(a, a, a, 1);
            }
            if (Mode == 6) // Scene Depth (D24 reverse-Z -> sqrt)
            {
                float d = Tex1.Load(int3(p, 0));
                float v = sqrt(saturate(d * 8.0));
                return float4(v, v, v, 1);
            }
            if (Mode == 7) // Motion MSAA magnitude heatmap (pixels)
            {
                float best = 0;
                for (uint s = 0; s < Samples; s++) best = max(best, length(TexMs2.Load(p, s)));
                return float4(best < 1e-4 ? float3(0.03, 0.03, 0.05) : Heat(best / 8.0), 1);
            }
            if (Mode == 8) // StrandIds MSAA: hashed strand color + sample coverage
            {
                uint hit = 0, firstId = 0;
                for (uint s = 0; s < Samples; s++)
                {
                    uint id = TexMsU.Load(p, s);
                    if (id != 0) { hit++; if (firstId == 0) firstId = id; }
                }
                if (hit == 0) return float4(0.03, 0.03, 0.05, 1);
                uint h = firstId * 747796405u + 2891336453u;
                h = ((h >> ((h >> 28u) + 4u)) ^ h) * 277803737u;
                float3 col = float3((h & 255) / 255.0, ((h >> 8) & 255) / 255.0, ((h >> 16) & 255) / 255.0);
                return float4(lerp(float3(0.15, 0.15, 0.15), col, (float)hit / max(Samples, 1u)), 1);
            }
            if (Mode == 9) // FurDepth MSAA
            {
                float best = 0;
                for (uint s = 0; s < Samples; s++) best = max(best, TexMs1.Load(p, s));
                float v = sqrt(saturate(best * 8.0));
                return float4(v, v, v, 1);
            }
            if (Mode == 10) // Motion MSAA raw max magnitude (pixels) into R32F
            {
                float best = 0;
                for (uint s = 0; s < Samples; s++) best = max(best, length(TexMs2.Load(p, s)));
                return float4(best, 0, 0, 1);
            }
            return float4(1, 0, 1, 1);
        }

        uint PSFirstStrand(float4 pos : SV_Position) : SV_Target
        {
            int2 p = int2(pos.xy);
            for (uint s = 0; s < Samples; s++)
            {
                uint id = TexMsU.Load(p, s);
                if (id != 0) return id;
            }
            return 0;
        }
        """;

    [StructLayout(LayoutKind.Sequential)]
    private struct VisCb { public uint Mode, Mip; public float Scale; public uint Samples; }

    private readonly Gpu gpu;
    private readonly ID3D11VertexShader* vs;
    private readonly ID3D11PixelShader* ps;
    private readonly ID3D11PixelShader* psUint;
    private readonly ID3D11Buffer* cb;

    public Diagnostics(Gpu gpu)
    {
        this.gpu = gpu;
        var code = Encoding.ASCII.GetBytes(Shader);
        var vsCode = Renderer.Compile(code, "DiagVis.hlsl", "VS", "vs_5_0");
        var psCode = Renderer.Compile(code, "DiagVis.hlsl", "PS", "ps_5_0");
        var psUCode = Renderer.Compile(code, "DiagVis.hlsl", "PSFirstStrand", "ps_5_0");
        ID3D11VertexShader* v;
        ID3D11PixelShader* p, pu;
        fixed (byte* b = vsCode) Gpu.Check(gpu.Device->CreateVertexShader(b, (nuint)vsCode.Length, null, &v), "DiagVS");
        fixed (byte* b = psCode) Gpu.Check(gpu.Device->CreatePixelShader(b, (nuint)psCode.Length, null, &p), "DiagPS");
        fixed (byte* b = psUCode) Gpu.Check(gpu.Device->CreatePixelShader(b, (nuint)psUCode.Length, null, &pu), "DiagPSUint");
        vs = v; ps = p; psUint = pu;
        var desc = new D3D11_BUFFER_DESC { ByteWidth = 16, Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT, BindFlags = (uint)D3D11_BIND_CONSTANT_BUFFER };
        ID3D11Buffer* buf;
        Gpu.Check(gpu.Device->CreateBuffer(&desc, null, &buf), "DiagCb");
        cb = buf;
    }

    public (List<(string Name, string File, Image Img)> Panels, StageTelemetry? Telemetry) DumpAll(string outDir, Renderer renderer, Image sceneBefore, Image finalImage,
        ID3D11ShaderResourceView* sceneDepthView, ID3D11ShaderResourceView* sceneAlbedoView, bool cropToFur = false)
    {
        Directory.CreateDirectory(outDir);
        var bounds = cropToFur ? Image.FurBounds(sceneBefore, finalImage) : (0, 0, finalImage.Width, finalImage.Height);
        var panels = new List<(string Name, string File, Image Img)>();
        void Add(string name, string file, Image img)
        {
            var outImg = img;
            if (cropToFur && img.Width == finalImage.Width && img.Height == finalImage.Height)
                outImg = img.Crop(bounds.Item1, bounds.Item2, bounds.Item3, bounds.Item4);
            else if (cropToFur && (img.Width != finalImage.Width || img.Height != finalImage.Height))
            {
                var sx = (double)img.Width / finalImage.Width;
                var sy = (double)img.Height / finalImage.Height;
                outImg = img.Crop((int)(bounds.Item1 * sx), (int)(bounds.Item2 * sy), Math.Max(1, (int)(bounds.Item3 * sx)), Math.Max(1, (int)(bounds.Item4 * sy)));
            }
            var path = Path.Combine(outDir, file);
            outImg.SavePng(path);
            panels.Add((name, file, outImg));
        }

        Add("01 SCENE BEFORE", "01_scene_before.png", sceneBefore);
        if (sceneDepthView != null) Add("02 SCENE DEPTH", "02_scene_depth.png", RenderVisView(sceneDepthView, mode: 6, slot: 1));
        if (sceneAlbedoView != null) Add("03 GBUFFER2 ALBEDO", "03_scene_albedo.png", RenderVisView(sceneAlbedoView, mode: 4, slot: 0));
        StageTelemetry? telemetry = null;
#if DEV_TOOLS
        if (renderer.SceneLumaTexture != null)
            Add("04 SCENE LUMA", "04_scene_luma.png", RenderVis(renderer.SceneLumaTexture, DXGI_FORMAT_R32G32B32A32_FLOAT, mode: 0, slot: 0, scale: 1.0f));
        if (renderer.SurfaceLightTexture != null)
        {
            Add("05 SURFLIGHT MIP0", "05_surface_light_mip0.png", RenderVis(renderer.SurfaceLightTexture, DXGI_FORMAT_R16G16B16A16_FLOAT, mode: 1, slot: 0, mip: 0, scale: 0.5f));
            Add("06 SURFLIGHT COV", "06_surface_light_cov.png", RenderVis(renderer.SurfaceLightTexture, DXGI_FORMAT_R16G16B16A16_FLOAT, mode: 2, slot: 0, mip: 0));
            Add("07 SURFLIGHT MIP4", "07_surface_light_mip4.png", RenderVis(renderer.SurfaceLightTexture, DXGI_FORMAT_R16G16B16A16_FLOAT, mode: 1, slot: 0, mip: 4, scale: 0.5f));
        }
        if (renderer.OverlaidTexture != null)
            Add("08 OVERLAID MAP", "08_overlaid.png", RenderVis(renderer.OverlaidTexture, DXGI_FORMAT_R16G16_FLOAT, mode: 3, slot: 0, mip: 0));
        if (renderer.FurResolvedTexture != null)
        {
            Add("09 FUR RESOLVED RGB", "09_fur_resolved_rgb.png", RenderVis(renderer.FurResolvedTexture, DXGI_FORMAT_R8G8B8A8_UNORM, mode: 4, slot: 0));
            Add("10 FUR ALPHA", "10_fur_resolved_alpha.png", RenderVis(renderer.FurResolvedTexture, DXGI_FORMAT_R8G8B8A8_UNORM, mode: 5, slot: 0));
        }
        if (renderer.HistoryTexture != null)
            Add("11 TEMPORAL HISTORY", "11_fur_history.png", RenderVis(renderer.HistoryTexture, DXGI_FORMAT_R16G16B16A16_FLOAT, mode: 4, slot: 0));
        if (renderer.MotionTexture != null)
            Add("12 MOTION VECTORS", "12_motion.png", RenderVis(renderer.MotionTexture, DXGI_FORMAT_R16G16_FLOAT, mode: 7, slot: 2, samples: renderer.LastSampleCount));
        if (renderer.StrandIdTexture != null)
            Add("13 STRAND IDS", "13_strand_ids.png", RenderVis(renderer.StrandIdTexture, DXGI_FORMAT_R32_UINT, mode: 8, slot: 3, samples: renderer.LastSampleCount));
        telemetry = CollectTelemetry(renderer, finalImage.Width, finalImage.Height);
        File.WriteAllText(Path.Combine(outDir, "inspect.json"), JsonConvert.SerializeObject(telemetry, Formatting.Indented));
#endif
        Add("14 FINAL OUTPUT", "14_fur_final.png", finalImage);

        var overview = Image.MakeGrid(panels.Select(p => (p.Name, p.Img)).ToList(), columns: 4, targetPanelWidth: 420);
        overview.SavePng(Path.Combine(outDir, "00_overview_sheet.png"));
        return (panels, telemetry);
    }

#if DEV_TOOLS
    private StageTelemetry CollectTelemetry(Renderer renderer, int w, int h)
    {
        double furCovPct = 0, furMeanAlpha = 0;
        if (renderer.FurResolvedTexture != null)
        {
            var resolved = gpu.ReadImage(renderer.FurResolvedTexture);
            long cov = 0;
            double alphaSum = 0;
            var n = resolved.Width * resolved.Height;
            for (var i = 0; i < n; i++)
            {
                var a = resolved.Rgba[i * 4 + 3] / 255.0;
                if (a > 0.01) { cov++; alphaSum += a; }
            }
            furCovPct = n > 0 ? 100.0 * cov / n : 0;
            furMeanAlpha = cov > 0 ? alphaSum / cov : 0;
        }

        double slValidPct = 0, slMean = 0, slP95 = 0;
        if (renderer.SurfaceLightTexture != null)
        {
            D3D11_TEXTURE2D_DESC d;
            renderer.SurfaceLightTexture->GetDesc(&d);
            var (tw, th) = (d.Width, d.Height);
            var lumas = new List<float>((int)(tw * th / 8));
            double sum = 0;
            long valid = 0, total = (long)tw * th;
            gpu.Read(renderer.SurfaceLightTexture, 0, (row, _) =>
            {
                var halfs = MemoryMarshal.Cast<byte, Half>(row);
                for (var x = 0; x < tw; x++)
                {
                    var cov = (float)halfs[x * 4 + 1];
                    if (cov <= 1e-5f) continue;
                    var l = (float)halfs[x * 4] / cov;
                    if (!float.IsFinite(l)) continue;
                    valid++;
                    sum += l;
                    lumas.Add(l);
                }
            });
            slValidPct = total > 0 ? 100.0 * valid / total : 0;
            slMean = valid > 0 ? sum / valid : 0;
            if (lumas.Count > 0) { lumas.Sort(); slP95 = lumas[(int)Math.Clamp(lumas.Count * 0.95, 0, lumas.Count - 1)]; }
        }

        double ovPct = 0, ovDepth = 0;
        if (renderer.OverlaidTexture != null)
        {
            D3D11_TEXTURE2D_DESC d;
            renderer.OverlaidTexture->GetDesc(&d);
            var (tw, th) = (d.Width, d.Height);
            long active = 0, total = (long)tw * th;
            double depthSum = 0;
            gpu.Read(renderer.OverlaidTexture, 0, (row, _) =>
            {
                var halfs = MemoryMarshal.Cast<byte, Half>(row);
                for (var x = 0; x < tw; x++)
                {
                    var share = (float)halfs[x * 2];
                    if (share <= 1e-4f) continue;
                    active++;
                    var invD = (float)halfs[x * 2 + 1] / share;
                    if (invD > 1e-4f && float.IsFinite(invD)) depthSum += 1.0 / invD;
                }
            });
            ovPct = total > 0 ? 100.0 * active / total : 0;
            ovDepth = active > 0 ? depthSum / active : 0;
        }

        // Motion & unique visible strands: resolve MSAA via a fast 1-sample R32F / R32U GPU copy? Use existing Motion & StrandId textures directly via 2x down-read or GPU resolve.
        // We already have Mode 7 (Motion) and Mode 8 (StrandIds); compute motion magnitude via a float render target and unique strands via Resolve? Even simpler: inspect MotionTexture & StrandIdTexture with tiny compute/PS?
        // Actually reading StrandIdTexture directly works only on non-MSAA; for MSAA, run a small 1-pass PS to output max motion (R32F) and sample-0 strand ID (R32U) for exact telemetry!
        int motionActive = 0, uniqueStrands = 0;
        double motionP95 = 0;
        if (renderer.MotionTexture != null)
        {
            var mags = ReadMotionMagnitudes(renderer.MotionTexture, renderer.LastSampleCount);
            motionActive = mags.Count;
            if (mags.Count > 0) { mags.Sort(); motionP95 = mags[(int)Math.Clamp(mags.Count * 0.95, 0, mags.Count - 1)]; }
        }
        if (renderer.StrandIdTexture != null)
            uniqueStrands = CountUniqueStrands(renderer.StrandIdTexture, renderer.LastSampleCount);

        return new StageTelemetry(w, h, furCovPct, furMeanAlpha, slValidPct, slMean, slP95, ovPct, ovDepth, motionActive, motionP95, uniqueStrands);
    }

    private List<float> ReadMotionMagnitudes(ID3D11Texture2D* msaaMotion, uint samples)
    {
        D3D11_TEXTURE2D_DESC d;
        msaaMotion->GetDesc(&d);
        var (tw, th) = (d.Width, d.Height);
        var outTex = gpu.Texture(new D3D11_TEXTURE2D_DESC
        {
            Width = tw, Height = th, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT_R32_FLOAT,
            BindFlags = (uint)D3D11_BIND_RENDER_TARGET,
        });
        var outRtv = gpu.Rtv(outTex);
        var srv = gpu.View(msaaMotion, DXGI_FORMAT_R16G16_FLOAT);
        var mags = new List<float>();
        try
        {
            RunPass(outRtv, tw, th, srv, mode: 10, slot: 2, samples: samples);
            gpu.Read(outTex, 0, (row, _) =>
            {
                var vals = MemoryMarshal.Cast<byte, float>(row);
                for (var x = 0; x < tw; x++)
                    if (vals[x] > 1e-4f && float.IsFinite(vals[x])) mags.Add(vals[x]);
            });
        }
        finally { srv->Release(); outRtv->Release(); outTex->Release(); }
        return mags;
    }

    private int CountUniqueStrands(ID3D11Texture2D* msaaIds, uint samples)
    {
        D3D11_TEXTURE2D_DESC d;
        msaaIds->GetDesc(&d);
        var (tw, th) = (d.Width, d.Height);
        var outTex = gpu.Texture(new D3D11_TEXTURE2D_DESC
        {
            Width = tw, Height = th, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT_R32_UINT,
            BindFlags = (uint)D3D11_BIND_RENDER_TARGET,
        });
        var outRtv = gpu.Rtv(outTex);
        var srv = gpu.View(msaaIds, DXGI_FORMAT_R32_UINT);
        var set = new HashSet<uint>();
        try
        {
            var ctx = gpu.Context;
            var c = new VisCb { Mode = 11, Samples = samples };
            ctx->UpdateSubresource((ID3D11Resource*)cb, 0, null, &c, 0, 0);
            ctx->OMSetRenderTargets(1, &outRtv, null);
            var vp = new D3D11_VIEWPORT { Width = tw, Height = th, MaxDepth = 1 };
            ctx->RSSetViewports(1, &vp);
            ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            ctx->VSSetShader(vs, null, 0);
            ctx->PSSetShader(psUint, null, 0);
            var cbuf = cb;
            ctx->PSSetConstantBuffers(0, 1, &cbuf);
            ctx->PSSetShaderResources(3, 1, &srv);
            ctx->Draw(3, 0);
            ctx->ClearState();
            gpu.Read(outTex, 0, (row, _) =>
            {
                var vals = MemoryMarshal.Cast<byte, uint>(row);
                for (var x = 0; x < tw; x++) if (vals[x] != 0) set.Add(vals[x]);
            });
        }
        finally { srv->Release(); outRtv->Release(); outTex->Release(); }
        return set.Count;
    }
#endif

    private Image RenderVisView(ID3D11ShaderResourceView* srv, uint mode, uint slot, uint mip = 0, float scale = 1f, uint samples = 1)
    {
        ID3D11Resource* res;
        srv->GetResource(&res);
        D3D11_TEXTURE2D_DESC d;
        ((ID3D11Texture2D*)res)->GetDesc(&d);
        res->Release();
        var w = Math.Max(d.Width, 1u);
        var h = Math.Max(d.Height, 1u);
        var outTex = gpu.Texture(new D3D11_TEXTURE2D_DESC
        {
            Width = w, Height = h, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT_R8G8B8A8_UNORM,
            BindFlags = (uint)D3D11_BIND_RENDER_TARGET,
        });
        var outRtv = gpu.Rtv(outTex);
        try
        {
            RunPass(outRtv, w, h, srv, mode, slot, mip, scale, samples);
            return gpu.ReadImage(outTex);
        }
        finally { outRtv->Release(); outTex->Release(); }
    }

    private Image RenderVis(ID3D11Texture2D* src, DXGI_FORMAT viewFormat, uint mode, uint slot, uint mip = 0, float scale = 1f, uint samples = 1)
    {
        var srv = gpu.View(src, viewFormat);
        try { return RenderVisView(srv, mode, slot, mip, scale, samples); }
        finally { srv->Release(); }
    }

    private void RunPass(ID3D11RenderTargetView* outRtv, uint w, uint h, ID3D11ShaderResourceView* srv,
        uint mode, uint slot, uint mip = 0, float scale = 1f, uint samples = 1)
    {
        var ctx = gpu.Context;
        var c = new VisCb { Mode = mode, Mip = mip, Scale = scale, Samples = samples };
        ctx->UpdateSubresource((ID3D11Resource*)cb, 0, null, &c, 0, 0);
        ctx->OMSetRenderTargets(1, &outRtv, null);
        var vp = new D3D11_VIEWPORT { Width = w, Height = h, MaxDepth = 1 };
        ctx->RSSetViewports(1, &vp);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->VSSetShader(vs, null, 0);
        ctx->PSSetShader(ps, null, 0);
        var cbuf = cb;
        ctx->PSSetConstantBuffers(0, 1, &cbuf);
        ctx->PSSetShaderResources(slot, 1, &srv);
        ctx->Draw(3, 0);
        ctx->ClearState();
    }

    public void Dispose()
    {
        if (vs != null) vs->Release();
        if (ps != null) ps->Release();
        if (psUint != null) psUint->Release();
        if (cb != null) cb->Release();
    }
}

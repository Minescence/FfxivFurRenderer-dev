#if DEV_TOOLS
using System.Numerics;
using System.Runtime.InteropServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D_SRV_DIMENSION;
using static TerraFX.Interop.DirectX.D3D11_CPU_ACCESS_FLAG;
using static TerraFX.Interop.DirectX.D3D11_MAP;
using static TerraFX.Interop.DirectX.D3D11_RESOURCE_DIMENSION;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace FurRenderer;

/// <summary>
/// One frame's renderer inputs, saved for offline replay (debug key "replay"; FurRenderer.Tests ReplayTests re-renders it with
/// any build). The folder gets replay.json (camera, config, key light, draws, texture layouts) and .bin files: the back buffer
/// before and after the fur, scene depth, GBuffer 2, each draw's material textures with every mip, each draw's skin matrices,
/// and for grown items the model file. Baked items are named; their .furasset stays in the plugin's Assets.
/// </summary>
internal sealed unsafe class ReplayCapture
{
    public const int FormatVersion = 1;
    private readonly string dir;
    private readonly JObject manifest = new() { ["version"] = FormatVersion };
    private readonly JObject textures = new();
    private readonly List<(string Name, byte[] Data)> files = [];

    private ReplayCapture(string dir) => this.dir = dir;

    /// <summary>Render thread, right before Renderer.Draw, with its arguments; <paramref name="sources"/> per draw.</summary>
    public static ReplayCapture Before(string dir, ID3D11DeviceContext* ctx, ID3D11Texture2D* backBuffer, ID3D11ShaderResourceView* depth,
        ID3D11ShaderResourceView* albedo, Vector2 depthSize, List<FurDraw> draws, List<Plugin.ItemSource> sources, Matrix4x4 view,
        Matrix4x4 proj, Vector2 jitter, int childCount, uint frameIndex, Configuration cfg)
    {
        var c = new ReplayCapture(dir);
        var m = c.manifest;
        m["plugin"] = typeof(ReplayCapture).Assembly.GetName().Version?.ToString();
        m["view"] = Floats(view);
        m["proj"] = Floats(proj);
        m["jitter"] = new JArray(jitter.X, jitter.Y);
        m["depthSize"] = new JArray(depthSize.X, depthSize.Y);
        m["childCount"] = childCount;
        m["frameIndex"] = frameIndex; // Renderer.FrameIndex for this draw
        m["config"] = JObject.FromObject(cfg); // in effect, with any debug "set" overrides
        m["textures"] = c.textures;
        c.textures["before"] = c.Texture(ctx, (ID3D11Resource*)backBuffer, "before");
        if (depth != null) c.textures["depth"] = c.View(ctx, depth, "depth");
        if (albedo != null) c.textures["albedo"] = c.View(ctx, albedo, "albedo");
        var names = new Dictionary<nint, string>(); // one texture can serve several draws
        var items = new JArray();
        for (var i = 0; i < draws.Count; i++)
        {
            var d = draws[i];
            var used = new JArray();
            foreach (var t in d.Textures)
            {
                if (t == 0) { used.Add(JValue.CreateNull()); continue; }
                if (!names.TryGetValue(t, out var name))
                {
                    names[t] = name = $"material{names.Count}";
                    c.textures[name] = c.View(ctx, (ID3D11ShaderResourceView*)t, name);
                }
                used.Add(name);
            }
            c.files.Add(($"skin{i}.bin", MemoryMarshal.AsBytes(d.Skin.AsSpan()).ToArray()));
            var s = sources[i];
            items.Add(new JObject
            {
                ["asset"] = s.Asset, ["model"] = s.ModelPath, ["furMaterials"] = s.FurMaterials, ["enabledAttributes"] = s.EnabledAttributes,
                ["strandCap"] = s.StrandCap, ["skin"] = $"skin{i}.bin", ["bones"] = d.Skin.Length, ["textures"] = used,
                ["density"] = d.Density, ["recolorUndyed"] = d.RecolorUndyed, ["recolor"] = s.Recolor,
            });
        }
        m["draws"] = items;
        return c;
    }

    /// <summary>Render thread, right after Renderer.Draw: saves the drawn frame and writes the folder. Returns a result line.</summary>
    /// <param name="keyLight">Renderer.KeyLight: the eased light the draw used, which a replay passes as its game light.</param>
    public string After(ID3D11DeviceContext* ctx, ID3D11Texture2D* backBuffer, Vector3? gameLight, Vector3 keyLight, Func<string, byte[]> readModel)
    {
        textures["after"] = Texture(ctx, (ID3D11Resource*)backBuffer, "after");
        manifest["gameLight"] = gameLight is { } g ? new JArray(g.X, g.Y, g.Z) : null;
        manifest["keyLight"] = new JArray(keyLight.X, keyLight.Y, keyLight.Z);
        var draws = (JArray)manifest["draws"]!;
        for (var i = 0; i < draws.Count; i++)
        {
            if (draws[i]["model"]?.Value<string>() is not { } model) continue;
            files.Add(($"model{i}.mdl", readModel(model)));
            draws[i]["modelFile"] = $"model{i}.mdl";
        }
        Directory.CreateDirectory(dir);
        foreach (var (name, data) in files) File.WriteAllBytes(Path.Combine(dir, name), data);
        File.WriteAllText(Path.Combine(dir, "replay.json"), manifest.ToString(Formatting.Indented));
        return $"replay: {draws.Count} item(s), {files.Sum(f => (long)f.Data.Length) >> 20} MB saved in {dir}";
    }

    private JObject View(ID3D11DeviceContext* ctx, ID3D11ShaderResourceView* view, string name)
    {
        D3D11_SHADER_RESOURCE_VIEW_DESC v;
        view->GetDesc(&v);
        if (v.ViewDimension != D3D_SRV_DIMENSION_TEXTURE2D) throw new NotSupportedException($"{name}: view dimension {v.ViewDimension}");
        ID3D11Resource* resource;
        view->GetResource(&resource);
        try
        {
            var t = Texture(ctx, resource, name);
            t["viewFormat"] = (int)v.Format;
            t["viewMostDetailedMip"] = v.Texture2D.MostDetailedMip;
            t["viewMipLevels"] = v.Texture2D.MipLevels;
            return t;
        }
        finally { resource->Release(); }
    }

    // The whole texture through a staging copy: every subresource's rows as mapped, with their pitch.
    private JObject Texture(ID3D11DeviceContext* ctx, ID3D11Resource* resource, string name)
    {
        D3D11_RESOURCE_DIMENSION dimension;
        resource->GetType(&dimension);
        if (dimension != D3D11_RESOURCE_DIMENSION_TEXTURE2D) throw new NotSupportedException($"{name}: {dimension}, not a 2D texture");
        D3D11_TEXTURE2D_DESC desc;
        ((ID3D11Texture2D*)resource)->GetDesc(&desc);
        if (desc.SampleDesc.Count != 1) throw new NotSupportedException($"{name}: multisampled");
        var staging = desc;
        staging.Usage = D3D11_USAGE_STAGING;
        staging.BindFlags = 0;
        staging.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_READ;
        staging.MiscFlags = 0;
        ID3D11Device* device;
        ctx->GetDevice(&device);
        ID3D11Texture2D* copy = null;
        var hr = device->CreateTexture2D(&staging, null, &copy);
        device->Release();
        if (hr.FAILED) throw new InvalidOperationException($"{name}: CreateTexture2D(staging) 0x{hr.Value:X8}");
        try
        {
            ctx->CopyResource((ID3D11Resource*)copy, resource);
            var data = new MemoryStream();
            var subresources = new JArray();
            for (var i = 0u; i < desc.MipLevels * desc.ArraySize; i++)
            {
                D3D11_MAPPED_SUBRESOURCE mapped;
                hr = ctx->Map((ID3D11Resource*)copy, i, D3D11_MAP_READ, 0, &mapped);
                if (hr.FAILED) throw new InvalidOperationException($"{name}: Map({i}) 0x{hr.Value:X8}");
                try
                {
                    var height = Math.Max(desc.Height >> (int)(i % desc.MipLevels), 1u);
                    var rows = BlockCompressed(desc.Format) ? (height + 3) / 4 : height;
                    var size = mapped.RowPitch * rows;
                    subresources.Add(new JObject { ["offset"] = data.Length, ["rowPitch"] = mapped.RowPitch, ["size"] = size });
                    data.Write(new ReadOnlySpan<byte>(mapped.pData, (int)size));
                }
                finally { ctx->Unmap((ID3D11Resource*)copy, i); }
            }
            files.Add(($"{name}.bin", data.ToArray()));
            return new JObject
            {
                ["file"] = $"{name}.bin", ["width"] = desc.Width, ["height"] = desc.Height, ["mipLevels"] = desc.MipLevels,
                ["arraySize"] = desc.ArraySize, ["format"] = (int)desc.Format, ["bindFlags"] = desc.BindFlags, ["subresources"] = subresources,
            };
        }
        finally { copy->Release(); }
    }

    private static bool BlockCompressed(DXGI_FORMAT f)
        => f is >= DXGI_FORMAT_BC1_TYPELESS and <= DXGI_FORMAT_BC5_SNORM or >= DXGI_FORMAT_BC6H_TYPELESS and <= DXGI_FORMAT_BC7_UNORM_SRGB;

    private static JArray Floats(Matrix4x4 m) => new(m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44);
}
#endif

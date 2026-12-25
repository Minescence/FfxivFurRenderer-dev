using System.Numerics;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;

namespace FurRenderer.Harness;

/// <summary>
/// Loads any saved in-game ReplayCapture folder (replay.json + .bin/.mdl) and replays it on the local GPU with any shader
/// bytecode, configuration overrides, frame count, profiling, or diagnostic target dumps.
/// </summary>
internal sealed unsafe class ReplayRunner : IDisposable
{
    public const int FormatVersion = 1;

    private readonly Gpu gpu;
    private readonly string dir;
    public string Name { get; }
    public JObject Manifest { get; }
    public Image Before { get; }
    public Image After { get; }
    public Configuration CapturedConfig { get; }
    public int Width { get; }
    public int Height { get; }
    public int ItemCount => items.Count;
    public long TotalStrands => items.Sum(i => (long)i.Asset.StrandCount);

    private readonly Matrix4x4 view, proj;
    private readonly Vector2 jitter, depthSize;
    private readonly Vector3 keyLight;
    private ID3D11Texture2D* backBuffer, backBufferScene, depth, depthScene, albedoTex;
    private ID3D11ShaderResourceView* depthView, albedoView;
    private readonly List<nint> materials = [];
    private readonly List<(FurAsset Asset, Matrix4x4[] Skin, nint[] Textures, float Density, bool Recolor)> items = [];

    public ID3D11Texture2D* BackBuffer => backBuffer;
    public ID3D11Texture2D* DepthTexture => depth;
    public ID3D11Texture2D* AlbedoTexture => albedoTex;
    public ID3D11ShaderResourceView* DepthView => depthView;
    public ID3D11ShaderResourceView* AlbedoView => albedoView;

    public ReplayRunner(Gpu gpu, string dir)
    {
        this.gpu = gpu;
        this.dir = dir;
        Name = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
        Manifest = JObject.Parse(File.ReadAllText(Path.Combine(dir, "replay.json")));
        if ((int?)Manifest["version"] != FormatVersion)
            throw new InvalidDataException($"{dir}: replay format {Manifest["version"]}, expected {FormatVersion}");
        CapturedConfig = Manifest["config"]!.ToObject<Configuration>()!;
        view = Matrix((JArray)Manifest["view"]!);
        proj = Matrix((JArray)Manifest["proj"]!);
        jitter = Vec2((JArray)Manifest["jitter"]!);
        depthSize = Vec2((JArray)Manifest["depthSize"]!);
        var k = (JArray)Manifest["keyLight"]!;
        keyLight = new Vector3((float)k[0], (float)k[1], (float)k[2]);
        try
        {
            var textures = (JObject)Manifest["textures"]!;
            var before = (JObject)textures["before"]!;
            Width = (int)before["width"]!;
            Height = (int)before["height"]!;
            backBuffer = Load(before, BindFlags(before), withData: false);
            backBufferScene = Load(before, 0, withData: true);
            Before = gpu.ReadImage(backBufferScene);
            After = ReadTextureImage((JObject)textures["after"]!);
            if (textures["depth"] is JObject d)
            {
                depth = Load(d, BindFlags(d), withData: false);
                depthScene = Load(d, 0, withData: true);
                depthView = View(d, depth);
            }
            if (textures["albedo"] is JObject a)
            {
                albedoTex = Load(a, (uint)D3D11_BIND_SHADER_RESOURCE, withData: true);
                albedoView = View(a, albedoTex);
            }
            var byName = new Dictionary<string, nint>();
            foreach (var draw in (JArray)Manifest["draws"]!)
            {
                var used = new nint[Renderer.MaterialTextures];
                var names = (JArray)draw["textures"]!;
                for (var i = 0; i < used.Length; i++)
                {
                    if ((string?)names[i] is not { } n) continue;
                    if (!byName.TryGetValue(n, out used[i]))
                    {
                        var t = (JObject)textures[n]!;
                        materials.Add(byName[n] = used[i] = (nint)View(t, Load(t, (uint)D3D11_BIND_SHADER_RESOURCE, withData: true), release: true));
                    }
                }
                var skin = MemoryMarshal.Cast<byte, Matrix4x4>(File.ReadAllBytes(Path.Combine(dir, (string)draw["skin"]!))).ToArray();
                items.Add((LoadAsset((JObject)draw), skin, used, (float)draw["density"]!, (bool)draw["recolor"]!));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public Configuration MergeConfig(JObject? overrides)
    {
        var settings = (JObject)Manifest["config"]!.DeepClone();
        if (overrides != null) settings.Merge(overrides, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
        return settings.ToObject<Configuration>()!;
    }

    public Image Render(IReadOnlyDictionary<string, byte[]> shaders, JObject? overrides = null, int frames = 3,
        Action<Renderer>? afterDraw = null, bool collectPerf = false)
    {
        var cfg = MergeConfig(overrides);
        using var renderer = new Renderer(gpu.Device, shaders) { IgnoreHistoryTimeout = true };
#if DEV_TOOLS
        renderer.CollectDetailedPerf = collectPerf;
#endif
        var draws = new List<FurDraw>(items.Count);
        try
        {
            foreach (var (asset, skin, textures, density, recolor) in items)
                draws.Add(new FurDraw(renderer.CreateBuffers(asset), skin, textures, ScaleDensity(density, cfg), cfg.RecolorUndyed && recolor));
            renderer.FrameIndex = (uint)Manifest["frameIndex"]! - (uint)(frames - 1);
            for (var f = 0; f < frames; f++)
            {
                gpu.Context->CopyResource((ID3D11Resource*)backBuffer, (ID3D11Resource*)backBufferScene);
                if (depth != null) gpu.Context->CopyResource((ID3D11Resource*)depth, (ID3D11Resource*)depthScene);
                renderer.Draw(gpu.Context, backBuffer, depthView, albedoView, depthSize, draws, view, proj, jitter, keyLight, cfg.ChildCount, cfg);
            }
            afterDraw?.Invoke(renderer);
            return gpu.ReadImage(backBuffer);
        }
        finally
        {
            foreach (var d in draws) d.Buffers.Dispose();
        }
    }

    public List<FurDraw> CreateDraws(Renderer renderer, Configuration cfg)
    {
        var draws = new List<FurDraw>(items.Count);
        foreach (var (asset, skin, textures, density, recolor) in items)
            draws.Add(new FurDraw(renderer.CreateBuffers(asset), skin, textures, ScaleDensity(density, cfg), cfg.RecolorUndyed && recolor));
        return draws;
    }

    public void DrawOneFrame(Renderer renderer, List<FurDraw> draws, Configuration cfg)
    {
        gpu.Context->CopyResource((ID3D11Resource*)backBuffer, (ID3D11Resource*)backBufferScene);
        if (depth != null) gpu.Context->CopyResource((ID3D11Resource*)depth, (ID3D11Resource*)depthScene);
        renderer.Draw(gpu.Context, backBuffer, depthView, albedoView, depthSize, draws, view, proj, jitter, keyLight, cfg.ChildCount, cfg);
    }

    private float ScaleDensity(float density, Configuration cfg)
    {
        var lod = CapturedConfig.Density > 0 && CapturedConfig.DistanceLod ? density / Math.Clamp(CapturedConfig.Density, 0f, 1f) : 1f;
        return Math.Clamp(cfg.Density, 0f, 1f) * (cfg.DistanceLod ? lod : 1f);
    }

    private FurAsset LoadAsset(JObject draw)
    {
        if ((string?)draw["asset"] is { } name)
        {
            var assetsDir = ProceduralAssets.FindUp(Path.Combine("FurRenderer", "Assets"))
                ?? throw new FileNotFoundException($"{Name}: FurRenderer/Assets not found for baked {name}");
            return FurAsset.Load(Path.Combine(assetsDir, name));
        }
        var model = File.ReadAllBytes(Path.Combine(dir, (string)draw["modelFile"]!));
        return FurGrower.Grow(model, (uint)draw["furMaterials"]!, (uint)draw["enabledAttributes"]!, (int?)draw["strandCap"])
            ?? throw new InvalidDataException($"{Name}: {draw["model"]} grew no fur");
    }

    private static uint BindFlags(JObject t)
        => (uint)t["bindFlags"]! & (uint)(D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET | D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_UNORDERED_ACCESS);

    private ID3D11Texture2D* Load(JObject t, uint bindFlags, bool withData)
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)t["width"]!, Height = (uint)t["height"]!, MipLevels = (uint)t["mipLevels"]!, ArraySize = (uint)t["arraySize"]!,
            Format = (DXGI_FORMAT)(int)t["format"]!, BindFlags = bindFlags,
        };
        if (!withData) return gpu.Texture(desc);
        var bytes = File.ReadAllBytes(Path.Combine(dir, (string)t["file"]!));
        var subresources = (JArray)t["subresources"]!;
        fixed (byte* p = bytes)
        {
            var data = new D3D11_SUBRESOURCE_DATA[subresources.Count];
            for (var i = 0; i < data.Length; i++)
            {
                var s = subresources[i];
                data[i] = new D3D11_SUBRESOURCE_DATA
                {
                    pSysMem = p + (long)s["offset"]!, SysMemPitch = (uint)s["rowPitch"]!, SysMemSlicePitch = (uint)(long)s["size"]!,
                };
            }
            return gpu.Texture(desc, data);
        }
    }

    private ID3D11ShaderResourceView* View(JObject t, ID3D11Texture2D* texture, bool release = false)
    {
        try { return gpu.View(texture, (DXGI_FORMAT)(int)t["viewFormat"]!, (uint)t["viewMostDetailedMip"]!, (uint)t["viewMipLevels"]!); }
        finally { if (release) texture->Release(); }
    }

    private Image ReadTextureImage(JObject t)
    {
        var tex = Load(t, 0, withData: true);
        try { return gpu.ReadImage(tex); }
        finally { tex->Release(); }
    }

    private static Matrix4x4 Matrix(JArray m)
    {
        var f = m.Select(v => (float)v).ToArray();
        return new Matrix4x4(f[0], f[1], f[2], f[3], f[4], f[5], f[6], f[7], f[8], f[9], f[10], f[11], f[12], f[13], f[14], f[15]);
    }

    private static Vector2 Vec2(JArray v) => new((float)v[0], (float)v[1]);

    public void Dispose()
    {
        foreach (var m in materials) ((ID3D11ShaderResourceView*)m)->Release();
        materials.Clear();
        Gpu.Release(ref depthView); Gpu.Release(ref albedoView);
        Gpu.Release(ref backBuffer); Gpu.Release(ref backBufferScene);
        Gpu.Release(ref depth); Gpu.Release(ref depthScene);
        Gpu.Release(ref albedoTex);
    }
}

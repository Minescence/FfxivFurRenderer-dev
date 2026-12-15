using System.Numerics;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;

namespace FurRenderer.Tests;

/// <summary>
/// A frame captured in game by ReplayCapture (debug key "replay"), rebuilt on the test device and drawn again by this build's
/// Renderer with the captured inputs. The scene (back buffer, depth) is put back before every frame, as the game redraws it.
/// </summary>
internal sealed unsafe class Replay : IDisposable
{
    public const int FormatVersion = 1; // ReplayCapture.FormatVersion
    private static readonly Lazy<Dictionary<string, byte[]>> Compiled =
        new(() => Renderer.CompileShaders(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fur.hlsl")), "Fur.hlsl"));
    /// <summary>Fur.hlsl compiled as the plugin does, once a test run.</summary>
    public static IReadOnlyDictionary<string, byte[]> Shaders => Compiled.Value;
    private static readonly Dictionary<string, FurAsset> Baked = []; // by file: the coats are 100+ MB

    private readonly Gpu gpu;
    private readonly string dir;
    public string Name { get; }
    public JObject Manifest { get; }
    /// <summary>The back buffer before and after the fur, as captured.</summary>
    public Image Before { get; }
    public Image After { get; }
    private readonly Configuration captured;
    private readonly Matrix4x4 view, proj;
    private readonly Vector2 jitter, depthSize;
    private readonly Vector3 keyLight;
    private ID3D11Texture2D* backBuffer, backBufferScene, depth, depthScene;
    private ID3D11ShaderResourceView* depthView, albedoView;
    private readonly List<nint> materials = []; // views; their textures are released with them
    private readonly List<(FurAsset Asset, Matrix4x4[] Skin, nint[] Textures, float Density, bool Recolor)> items = [];

    public Replay(Gpu gpu, string dir)
    {
        this.gpu = gpu;
        this.dir = dir;
        Name = Path.GetFileName(dir);
        Manifest = JObject.Parse(File.ReadAllText(Path.Combine(dir, "replay.json")));
        if ((int?)Manifest["version"] != FormatVersion) throw new InvalidDataException($"{dir}: replay format {Manifest["version"]}, these tests read {FormatVersion}");
        captured = Manifest["config"]!.ToObject<Configuration>()!;
        view = Matrix((JArray)Manifest["view"]!);
        proj = Matrix((JArray)Manifest["proj"]!);
        jitter = Vector2((JArray)Manifest["jitter"]!);
        depthSize = Vector2((JArray)Manifest["depthSize"]!);
        var k = (JArray)Manifest["keyLight"]!;
        keyLight = new Vector3((float)k[0], (float)k[1], (float)k[2]);
        try
        {
            var textures = (JObject)Manifest["textures"]!;
            var before = (JObject)textures["before"]!;
            backBuffer = Load(before, BindFlags(before), withData: false);
            backBufferScene = Load(before, 0, withData: true);
            Before = gpu.ReadImage(backBufferScene);
            After = Image((JObject)textures["after"]!);
            if (textures["depth"] is JObject d)
            {
                depth = Load(d, BindFlags(d), withData: false);
                depthScene = Load(d, 0, withData: true);
                depthView = View(d, depth);
            }
            if (textures["albedo"] is JObject a) albedoView = View(a, Load(a, (uint)D3D11_BIND_SHADER_RESOURCE, withData: true), release: true);
            var byName = new Dictionary<string, nint>(); // a texture can serve several draws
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
                items.Add((Asset((JObject)draw), skin, used, (float)draw["density"]!, (bool)draw["recolor"]!));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// Draws the frame <paramref name="frames"/> times with a new Renderer, the last at the captured FrameIndex, and returns the
    /// back buffer. The frames before give it the state the game's had from its last frames: the seen-strand flags and the
    /// temporal history (the same as in game when the capture was frozen).
    /// </summary>
    /// <param name="preset">Settings over the captured ones (Configuration properties), or null.</param>
    public Image Render(JObject? preset = null, int frames = 3)
    {
        var settings = (JObject)Manifest["config"]!.DeepClone();
        if (preset != null) settings.Merge(preset, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
        var cfg = settings.ToObject<Configuration>()!;
        using var renderer = new Renderer(gpu.Device, Shaders) { IgnoreHistoryTimeout = true };
        var draws = new List<FurDraw>();
        try
        {
            foreach (var (asset, skin, textures, density, recolor) in items)
                draws.Add(new FurDraw(renderer.CreateBuffers(asset), skin, textures, Density(density, cfg), cfg.RecolorUndyed && recolor));
            renderer.FrameIndex = (uint)Manifest["frameIndex"]! - (uint)(frames - 1);
            for (var f = 0; f < frames; f++)
            {
                gpu.Context->CopyResource((ID3D11Resource*)backBuffer, (ID3D11Resource*)backBufferScene);
                if (depth != null) gpu.Context->CopyResource((ID3D11Resource*)depth, (ID3D11Resource*)depthScene);
                // The light the captured draw used, eased already: a new Renderer takes its first light as it is.
                renderer.Draw(gpu.Context, backBuffer, depthView, albedoView, depthSize, draws, view, proj, jitter, keyLight, cfg.ChildCount, cfg);
            }
            return gpu.ReadImage(backBuffer);
        }
        finally
        {
            foreach (var d in draws) d.Buffers.Dispose();
        }
    }

    // The captured density over the captured config's Density is the item's distance LOD; a preset's Density scales it.
    // shortcut: a preset's LOD settings (DistanceLod on, LodDistance, LodBias) aren't replayed, as the item's distance isn't
    // captured; capture its root position if a preset needs them.
    private float Density(float density, Configuration cfg)
    {
        var lod = captured.Density > 0 && captured.DistanceLod ? density / Math.Clamp(captured.Density, 0f, 1f) : 1f;
        return Math.Clamp(cfg.Density, 0f, 1f) * (cfg.DistanceLod ? lod : 1f);
    }

    private FurAsset Asset(JObject draw)
    {
        if ((string?)draw["asset"] is { } name)
        {
            var path = Path.Combine(ReplayData.AssetsDir ?? throw new FileNotFoundException($"{Name}: no FurRenderer/Assets folder for the baked {name}"), name);
            lock (Baked)
            {
                if (!Baked.TryGetValue(path, out var asset)) Baked[path] = asset = FurAsset.Load(path);
                return asset;
            }
        }
        var model = File.ReadAllBytes(Path.Combine(dir, (string)draw["modelFile"]!));
        return FurGrower.Grow(model, (uint)draw["furMaterials"]!, (uint)draw["enabledAttributes"]!, (int?)draw["strandCap"])
            ?? throw new InvalidDataException($"{Name}: {draw["model"]} grew no fur, but it was drawn in game");
    }

    // What the captured texture was bound as (render target, depth stencil, shader resource): the Renderer makes views of it.
    private static uint BindFlags(JObject t) => (uint)t["bindFlags"]! & (uint)(D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET | D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_UNORDERED_ACCESS);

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
        if (subresources.Count != desc.MipLevels * desc.ArraySize) throw new InvalidDataException($"{Name}: {t["file"]} has {subresources.Count} subresources");
        fixed (byte* p = bytes)
        {
            var data = new D3D11_SUBRESOURCE_DATA[subresources.Count];
            for (var i = 0; i < data.Length; i++)
            {
                var s = subresources[i];
                var (offset, size) = ((long)s["offset"]!, (long)s["size"]!);
                if (offset < 0 || offset + size > bytes.Length) throw new InvalidDataException($"{Name}: {t["file"]} is cut short");
                data[i] = new D3D11_SUBRESOURCE_DATA { pSysMem = p + offset, SysMemPitch = (uint)s["rowPitch"]!, SysMemSlicePitch = (uint)size };
            }
            return gpu.Texture(desc, data);
        }
    }

    // The view the game gave the renderer. release: the view keeps the texture, which is released here.
    private ID3D11ShaderResourceView* View(JObject t, ID3D11Texture2D* texture, bool release = false)
    {
        try { return gpu.View(texture, (DXGI_FORMAT)(int)t["viewFormat"]!, (uint)t["viewMostDetailedMip"]!, (uint)t["viewMipLevels"]!); }
        finally { if (release) texture->Release(); }
    }

    private Image Image(JObject t)
    {
        var texture = Load(t, 0, withData: true);
        try { return gpu.ReadImage(texture); }
        finally { texture->Release(); }
    }

    private static Matrix4x4 Matrix(JArray m)
    {
        var f = m.Select(v => (float)v).ToArray();
        return new Matrix4x4(f[0], f[1], f[2], f[3], f[4], f[5], f[6], f[7], f[8], f[9], f[10], f[11], f[12], f[13], f[14], f[15]);
    }

    private static Vector2 Vector2(JArray v) => new((float)v[0], (float)v[1]);

    public void Dispose()
    {
        foreach (var m in materials) ((ID3D11ShaderResourceView*)m)->Release();
        materials.Clear();
        Gpu.Release(ref depthView);
        Gpu.Release(ref albedoView);
        Gpu.Release(ref backBuffer);
        Gpu.Release(ref backBufferScene);
        Gpu.Release(ref depth);
        Gpu.Release(ref depthScene);
    }
}

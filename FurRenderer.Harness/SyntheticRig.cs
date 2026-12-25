using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace FurRenderer.Harness;

internal enum JitterMode { None, Fixed, Halton }

internal sealed record CameraSpec(float YawDeg = 18f, float PitchDeg = -10f, float Distance = 2.4f, float TargetY = 0.95f, float FovDeg = 45f)
{
    public Matrix4x4 ViewMatrix()
    {
        var yaw = YawDeg * MathF.PI / 180f;
        var pitch = PitchDeg * MathF.PI / 180f;
        var cp = MathF.Cos(pitch);
        var eye = new Vector3(
            MathF.Sin(yaw) * cp * Distance,
            TargetY - MathF.Sin(pitch) * Distance,
            MathF.Cos(yaw) * cp * Distance);
        return Matrix4x4.CreateLookAt(eye, new Vector3(0, TargetY, 0), Vector3.UnitY);
    }

    public Matrix4x4 ProjMatrix(int width, int height)
    {
        var focal = 1f / MathF.Tan(FovDeg * 0.5f * MathF.PI / 180f);
        // FFXIV infinite reverse-Z projection (near plane 0.1 m).
        return new Matrix4x4(focal * height / width, 0, 0, 0, 0, focal, 0, 0, 0, 0, 0, -1, 0, 0, 0.1f, 0);
    }
}

internal sealed record ScenarioPreset(
    string Name,
    string Description,
    string AssetSource, // "auto-coat", "procedural", "baked", "multi"
    string DefaultDye,
    CameraSpec DefaultCamera,
    Vector3 SunDirection,
    float SunIntensity,
    float Ambient,
    Vector3 SunTint,
    Vector3 AmbientTint,
    bool ShadowBand,
    bool HasTail,
    bool HasLegs,
    bool HasPillar,
    bool HasBrightProp,
    bool WetRainNoise,
    float SwayAmplitude = 0f);

/// <summary>
/// Full headless 3D FFXIV-accurate game-frame generator on D3D11:
/// - Infinite reverse-Z D24 depth and GBuffer 2 (sqrt albedo) drawn WITH TAA/DLSS subpixel jitter
/// - Display-encoded color back buffer drawn unjittered (post-TAA/DLSS, as FFXIV hands it to FurRenderer)
/// - Skinned multi-material fur item meshes (same 8-bone skinning palette as FurRenderer) + realistic occluders
///   (tail on coat, legs behind trims, retainer/pillar, bright adjacent prop, sliding shadow band, rainy wet surface).
/// </summary>
internal sealed unsafe class SyntheticRig : IDisposable
{
    public static readonly Dictionary<string, ScenarioPreset> Scenarios = new(StringComparer.OrdinalIgnoreCase)
    {
        ["coat-grown"] = new(
            "coat-grown", "Grown release path (local coat .mdl if present, else procedural puff coat), daylight front 3/4 with shadow band",
            "auto-coat", "red-white", new(18f, -8f, 2.3f, 0.95f),
            Vector3.Normalize(new(-0.7f, 0.45f, 0.55f)), 0.78f, 0.24f, Vector3.One, new(0.85f, 0.90f, 1.0f),
            ShadowBand: true, HasTail: false, HasLegs: true, HasPillar: false, HasBrightProp: false, WetRainNoise: false),
        ["coat-baked"] = new(
            "coat-baked", "Baked coat_ril_m.furasset (or procedural fallback) with low sun, shadow band and pillar",
            "baked", "undyed", new(14f, -7f, 2.45f, 1.0f),
            Vector3.Normalize(new(-0.7f, 0.45f, 0.55f)), 0.75f, 0.25f, Vector3.One, Vector3.One,
            ShadowBand: true, HasTail: false, HasLegs: false, HasPillar: true, HasBrightProp: false, WetRainNoise: false),
        ["procedural-coat"] = new(
            "procedural-coat", "Clean-clone procedural two-tone puff coat (8 bones, rolls, collar, cuffs, trims)",
            "procedural", "red-white", new(20f, -8f, 2.2f, 0.90f),
            Vector3.Normalize(new(-0.7f, 0.45f, 0.55f)), 0.78f, 0.24f, Vector3.One, new(0.85f, 0.90f, 1.0f),
            ShadowBand: true, HasTail: false, HasLegs: true, HasPillar: false, HasBrightProp: false, WetRainNoise: false),
        ["tail-occluder"] = new(
            "tail-occluder", "Back view with a dark tail resting 1.5-3.5 cm over the coat and a deep contact shadow rim (k4s.40 / k4s.42)",
            "auto-coat", "ruby-red", new(180f, -6f, 2.0f, 0.95f),
            Vector3.Normalize(new(0.6f, 0.55f, -0.55f)), 0.80f, 0.20f, Vector3.One, new(0.85f, 0.9f, 1f),
            ShadowBand: false, HasTail: true, HasLegs: false, HasPillar: false, HasBrightProp: false, WetRainNoise: false),
        ["legs-behind-trims"] = new(
            "legs-behind-trims", "Two-tone red/white front trims with legs 25 cm behind the lining (k4s.58 Overlaid depth discrimination)",
            "procedural", "red-white", new(8f, -6f, 2.1f, 0.85f),
            Vector3.Normalize(new(-0.8f, 0.35f, 0.35f)), 0.85f, 0.16f, Vector3.One, new(0.8f, 0.85f, 1f),
            ShadowBand: true, HasTail: false, HasLegs: true, HasPillar: false, HasBrightProp: false, WetRainNoise: false),
        ["retainer-pillar"] = new(
            "retainer-pillar", "Opaque occluder pillar blocking half the coat plus bright cyan adjacent prop (SurfaceLight / OtherHue)",
            "auto-coat", "ruby-red", new(14f, -8f, 2.4f, 0.95f),
            Vector3.Normalize(new(-0.65f, 0.5f, 0.55f)), 0.78f, 0.22f, Vector3.One, Vector3.One,
            ShadowBand: true, HasTail: false, HasLegs: false, HasPillar: true, HasBrightProp: true, WetRainNoise: false),
        ["distance-trims"] = new(
            "distance-trims", "Two-tone red/white trims at 12 m in dim light (k4s.57 flat trims & k4s.67 distance jitter flicker)",
            "auto-coat", "red-white-noisy", new(18f, -10f, 12.0f, 0.95f),
            Vector3.Normalize(new(-0.75f, 0.3f, 0.45f)), 0.42f, 0.14f, new(0.75f, 0.82f, 1.0f), new(0.65f, 0.72f, 0.95f),
            ShadowBand: true, HasTail: false, HasLegs: true, HasPillar: false, HasBrightProp: false, WetRainNoise: false),
        ["night-rain"] = new(
            "night-rain", "Dim blue moonlight with wet specular/noisy dark patches and bright rim (2026-12-15 rain flash stress test)",
            "auto-coat", "red-white-noisy", new(22f, -10f, 2.6f, 0.95f),
            Vector3.Normalize(new(-0.5f, 0.75f, 0.4f)), 0.30f, 0.08f, new(0.55f, 0.70f, 1.0f), new(0.45f, 0.55f, 0.85f),
            ShadowBand: true, HasTail: true, HasLegs: true, HasPillar: false, HasBrightProp: true, WetRainNoise: true),
        ["multi-item"] = new(
            "multi-item", "Two fur coats side-by-side (player + other player with RecolorUndyed=false) testing multi-item rendering",
            "multi", "red-white", new(12f, -10f, 3.3f, 0.95f),
            Vector3.Normalize(new(-0.65f, 0.5f, 0.55f)), 0.78f, 0.22f, Vector3.One, Vector3.One,
            ShadowBand: true, HasTail: false, HasLegs: false, HasPillar: false, HasBrightProp: false, WetRainNoise: false),
    };

    private const string SceneShader = """
        #pragma pack_matrix(row_major)
        cbuffer SceneCb : register(b0)
        {
            row_major float4x4 ViewProj;
            float3 Camera; float Ambient;
            float3 Sun; float SunIntensity;
            float3 SunTint; float ShadowPhase;
            float3 AmbientTint; float Flags; // bit 0: shadowBand, bit 1: tailShadow, bit 2: wetNoise
            float3 Mat0Color; float Time;
            float3 Mat1Color; float IsSkinned;
        };

        struct StaticVert { float3 pos; float3 normal; float3 albedo; };
        struct MeshVert { float3 pos; float3 normal; };
        struct SkinData { uint2 bones; float4 w0, w1; };
        struct SurfaceData { uint material; uint uv; };

        StructuredBuffer<StaticVert> StaticVerts : register(t0);
        StructuredBuffer<MeshVert> SkinnedVerts : register(t1);
        StructuredBuffer<SkinData> SkinnedSkins : register(t2);
        StructuredBuffer<float4> Bones : register(t3);
        StructuredBuffer<SurfaceData> SkinnedSurfaces : register(t4);

        struct VsOut { float4 pos : SV_Position; float3 world : WORLD; float3 normal : NORMAL; float3 albedo : ALBEDO; };

        float4x4 Bone(uint b) { return float4x4(Bones[b * 4], Bones[b * 4 + 1], Bones[b * 4 + 2], Bones[b * 4 + 3]); }

        VsOut VSStatic(uint id : SV_VertexID)
        {
            StaticVert v = StaticVerts[id];
            VsOut o;
            o.pos = mul(float4(v.pos, 1), ViewProj);
            o.world = v.pos;
            o.normal = v.normal;
            o.albedo = v.albedo;
            return o;
        }

        VsOut VSSkinned(uint id : SV_VertexID)
        {
            MeshVert v = SkinnedVerts[id];
            SkinData s = SkinnedSkins[id];
            float w[8] = { s.w0.x, s.w0.y, s.w0.z, s.w0.w, s.w1.x, s.w1.y, s.w1.z, s.w1.w };
            float4x4 m = 0;
            [unroll] for (uint k = 0; k < 8; k++)
                m += Bone((s.bones[k / 4] >> (k % 4 * 8)) & 0xFF) * w[k];
            float3 wp = mul(float4(v.pos, 1), m).xyz;
            float3 wn = normalize(mul(v.normal, (float3x3)m));
            uint mat = SkinnedSurfaces[id].material & 0xFFFF;
            VsOut o;
            o.pos = mul(float4(wp, 1), ViewProj);
            o.world = wp;
            o.normal = wn;
            o.albedo = (mat == 0) ? Mat0Color : Mat1Color;
            return o;
        }

        float Hash21(float2 p)
        {
            p = frac(p * float2(123.34, 456.21));
            p += dot(p, p + 45.32);
            return frac(p.x * p.y);
        }

        float Shade(float3 p)
        {
            uint flags = (uint)Flags;
            float s = 1.0;
            if ((flags & 1u) != 0u)
            {
                float d = dot(p, float3(0.447, 0.894, 0)) + ShadowPhase;
                if (d > 0.72 && d < 0.94) s = min(s, 0.14);
            }
            if ((flags & 2u) != 0u)
            {
                // Deep contact shadow rim cast on the coat's back along the resting tail curve.
                float ty = 0.98 - 0.35 * sin((p.x + 0.12) * 3.8);
                float dist = length(float2((p.x - 0.02) * 0.45, p.y - ty));
                if (p.z < -0.10 && dist < 0.11)
                    s = min(s, lerp(0.05, 1.0, smoothstep(0.045, 0.11, dist)));
            }
            return s;
        }

        void PS(VsOut i, out float4 color : SV_Target0, out float4 albedo : SV_Target1)
        {
            float3 n = normalize(i.normal);
            float3 vdir = normalize(Camera - i.world);
            if (dot(n, vdir) < 0) n = -n;
            float sky = Ambient * (0.65 + 0.35 * n.y);
            float ndl = saturate(dot(n, Sun));
            float3 light = AmbientTint * sky + SunTint * (SunIntensity * ndl * Shade(i.world));
            uint flags = (uint)Flags;
            if ((flags & 4u) != 0u)
            {
                // Rain wet micro-glints and damp darkening on exposed surfaces (use 3D coords so floor & walls alike stay isotropic).
                float2 wp = abs(n.y) > 0.7 ? i.world.xz : i.world.xy + i.world.zz * 0.73;
                float3 h = normalize(Sun + vdir);
                float glint = pow(saturate(dot(n, h)), 48.0) * (0.45 + 0.55 * Hash21(floor(wp * 180.0) + floor(Time * 15.0)));
                light += SunTint * glint * 1.4;
                light *= 0.85 + 0.30 * Hash21(floor(wp * 40.0));
            }
            color = float4(pow(saturate(i.albedo * light), 1.0 / 2.2), 1);
            albedo = float4(sqrt(saturate(i.albedo)), 1);
        }
        """;

    [StructLayout(LayoutKind.Sequential)]
    private struct StaticVertex(Vector3 pos, Vector3 normal, Vector3 albedo)
    {
        public Vector3 Pos = pos, Normal = normal, Albedo = albedo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SceneConstants
    {
        public Matrix4x4 ViewProj;
        public Vector3 Camera; public float Ambient;
        public Vector3 Sun; public float SunIntensity;
        public Vector3 SunTint; public float ShadowPhase;
        public Vector3 AmbientTint; public float Flags;
        public Vector3 Mat0Color; public float Time;
        public Vector3 Mat1Color; public float IsSkinned;
    }

    internal sealed class RigItem : IDisposable
    {
        public required string Name { get; init; }
        public required FurAsset Asset { get; init; }
        public required Renderer.FurBuffers FurBuffers { get; init; }
        public required nint[] Textures { get; init; }
        public required List<nint> OwnedCom { get; init; }
        public required Matrix4x4[] BaseSkin { get; init; }
        public required Matrix4x4 WorldOffset { get; init; }
        public required Vector3 Mat0Color { get; init; }
        public required Vector3 Mat1Color { get; init; }
        public bool RecolorUndyed { get; init; } = true;

        public void Dispose()
        {
            FurBuffers.Dispose();
            for (var i = OwnedCom.Count - 1; i >= 0; i--) ((IUnknown*)OwnedCom[i])->Release();
            OwnedCom.Clear();
        }
    }

    private readonly Gpu gpu;
    private readonly List<nint> owned = [];
    private readonly List<RigItem> items = [];
    private readonly ID3D11RenderTargetView* backRtv, albedoRtv;
    private readonly ID3D11DepthStencilView* depthDsv;
    private readonly ID3D11ShaderResourceView* staticVertsSrv;
    private readonly ID3D11Buffer* staticIndices, sceneCb, bonesBuf;
    private readonly ID3D11ShaderResourceView* bonesSrv;
    private readonly uint staticIndexCount;
    private readonly ID3D11VertexShader* vsStatic, vsSkinned;
    private readonly ID3D11PixelShader* ps;
    private readonly ID3D11RasterizerState* raster;
    private readonly ID3D11DepthStencilState* depthState;

    public Gpu Gpu => gpu;
    public int Width { get; }
    public int Height { get; }
    public ScenarioPreset Scenario { get; }
    public DyePalette Dye { get; }
    public Renderer Renderer { get; }
    public ID3D11Texture2D* BackBuffer { get; }
    public ID3D11Texture2D* DepthTexture { get; }
    public ID3D11Texture2D* AlbedoTexture { get; }
    public ID3D11ShaderResourceView* DepthView { get; }
    public ID3D11ShaderResourceView* AlbedoView { get; }
    public IReadOnlyList<RigItem> Items => items;

    public SyntheticRig(Gpu gpu, IReadOnlyDictionary<string, byte[]> shaders, ScenarioPreset scenario, int width, int height,
        DyePalette? dyeOverride = null, string? mdlPath = null, uint furMaterials = 0b11u, uint enabledAttributes = uint.MaxValue,
        string? bakedAssetPath = null, string? skinFilePath = null)
    {
        this.gpu = gpu;
        Scenario = scenario;
        Width = width;
        Height = height;
        Dye = dyeOverride ?? ProceduralAssets.GetDye(scenario.DefaultDye);
        var device = gpu.Device;

        try
        {
            var colorDesc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
                Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                BindFlags = (uint)(D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE),
            };
            BackBuffer = Keep(gpu.Texture(colorDesc));
            backRtv = Keep(gpu.Rtv(BackBuffer));
            AlbedoTexture = Keep(gpu.Texture(colorDesc with { Format = DXGI_FORMAT_R8G8B8A8_UNORM }));
            albedoRtv = Keep(gpu.Rtv(AlbedoTexture));
            AlbedoView = Keep(gpu.View(AlbedoTexture, DXGI_FORMAT_R8G8B8A8_UNORM));
            DepthTexture = Keep(gpu.Texture(colorDesc with { Format = DXGI_FORMAT_R24G8_TYPELESS, BindFlags = (uint)(D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_SHADER_RESOURCE) }));
            var dsvDesc = new D3D11_DEPTH_STENCIL_VIEW_DESC { Format = DXGI_FORMAT_D24_UNORM_S8_UINT, ViewDimension = D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2D };
            ID3D11DepthStencilView* dsv;
            Gpu.Check(device->CreateDepthStencilView((ID3D11Resource*)DepthTexture, &dsvDesc, &dsv), "CreateDepthStencilView");
            depthDsv = Keep(dsv);
            DepthView = Keep(gpu.View(DepthTexture, DXGI_FORMAT_R24_UNORM_X8_TYPELESS));

            var code = Encoding.ASCII.GetBytes(SceneShader);
            var vsStaticCode = Renderer.Compile(code, "SyntheticRig.hlsl", "VSStatic", "vs_5_0");
            var vsSkinnedCode = Renderer.Compile(code, "SyntheticRig.hlsl", "VSSkinned", "vs_5_0");
            var psCode = Renderer.Compile(code, "SyntheticRig.hlsl", "PS", "ps_5_0");
            ID3D11VertexShader* vs1, vs2;
            ID3D11PixelShader* p;
            fixed (byte* c = vsStaticCode) Gpu.Check(device->CreateVertexShader(c, (nuint)vsStaticCode.Length, null, &vs1), "VSStatic");
            fixed (byte* c = vsSkinnedCode) Gpu.Check(device->CreateVertexShader(c, (nuint)vsSkinnedCode.Length, null, &vs2), "VSSkinned");
            fixed (byte* c = psCode) Gpu.Check(device->CreatePixelShader(c, (nuint)psCode.Length, null, &p), "PS");
            vsStatic = Keep(vs1); vsSkinned = Keep(vs2); ps = Keep(p);

            var cbDesc = new D3D11_BUFFER_DESC { ByteWidth = (uint)((sizeof(SceneConstants) + 15) & ~15), Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT, BindFlags = (uint)D3D11_BIND_CONSTANT_BUFFER };
            ID3D11Buffer* cb;
            Gpu.Check(device->CreateBuffer(&cbDesc, null, &cb), "CreateBuffer(sceneCb)");
            sceneCb = Keep(cb);

            var boneDesc = new D3D11_BUFFER_DESC
            {
                ByteWidth = (uint)(Renderer.MaxBones * 4 * sizeof(Vector4)), Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
                BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE, CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
                MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED, StructureByteStride = (uint)sizeof(Vector4),
            };
            ID3D11Buffer* bb;
            ID3D11ShaderResourceView* bsrv;
            Gpu.Check(device->CreateBuffer(&boneDesc, null, &bb), "CreateBuffer(sceneBones)");
            bonesBuf = Keep(bb);
            Gpu.Check(device->CreateShaderResourceView((ID3D11Resource*)bb, null, &bsrv), "CreateSRV(sceneBones)");
            bonesSrv = Keep(bsrv);

            var rasterDesc = new D3D11_RASTERIZER_DESC { FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID, CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE, DepthClipEnable = true };
            ID3D11RasterizerState* r;
            Gpu.Check(device->CreateRasterizerState(&rasterDesc, &r), "CreateRasterizerState");
            raster = Keep(r);
            var depthDesc = new D3D11_DEPTH_STENCIL_DESC
            {
                DepthEnable = true, DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL,
                DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER,
            };
            ID3D11DepthStencilState* ds;
            Gpu.Check(device->CreateDepthStencilState(&depthDesc, &ds), "CreateDepthStencilState");
            depthState = Keep(ds);

            staticIndexCount = BuildStaticGeometry(out staticVertsSrv, out staticIndices);

            Renderer = new Renderer(device, shaders) { IgnoreHistoryTimeout = true };
            LoadItems(mdlPath, furMaterials, enabledAttributes, bakedAssetPath, skinFilePath);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void LoadItems(string? mdlPath, uint furMaterials, uint enabledAttributes, string? bakedAssetPath, string? skinFilePath)
    {
        FurAsset LoadPrimary(out string name)
        {
            if (mdlPath != null)
            {
                name = Path.GetFileName(mdlPath);
                return FurGrower.Grow(File.ReadAllBytes(mdlPath), furMaterials, enabledAttributes, 4_000_000)
                    ?? throw new InvalidDataException($"{mdlPath}: grew no fur for furMaterials=0x{furMaterials:X}");
            }
            if (bakedAssetPath != null)
            {
                name = Path.GetFileName(bakedAssetPath);
                return FurAsset.Load(bakedAssetPath);
            }
            if (Scenario.AssetSource == "baked" && ProceduralAssets.FindBakedCoatAsset() is { } baked)
            {
                name = Path.GetFileName(baked);
                return FurAsset.Load(baked);
            }
            if (Scenario.AssetSource is "auto-coat" or "multi" && ProceduralAssets.FindLocalCoatMdl() is { } local)
            {
                name = Path.GetFileName(local.Path) + " (grown)";
                return FurGrower.Grow(File.ReadAllBytes(local.Path), local.FurMaterials, local.EnabledAttributes, 4_000_000)!;
            }
            name = "procedural-coat (grown)";
            return FurGrower.Grow(ProceduralAssets.BuildProceduralCoatMdl(), 0b11u, uint.MaxValue, 4_000_000)!;
        }

        Matrix4x4[] LoadSkin(FurAsset asset, Matrix4x4 worldOffset)
        {
            var skin = new Matrix4x4[asset.BoneNames.Length];
            if (skinFilePath != null && File.Exists(skinFilePath))
            {
                var loaded = MemoryMarshal.Cast<byte, Matrix4x4>(File.ReadAllBytes(skinFilePath)).ToArray();
                for (var i = 0; i < skin.Length; i++) skin[i] = (i < loaded.Length ? loaded[i] : Matrix4x4.Identity) * worldOffset;
                return skin;
            }
            for (var i = 0; i < skin.Length; i++) skin[i] = worldOffset;
            return skin;
        }

        var primary = LoadPrimary(out var primaryName);
        if (Scenario.AssetSource == "multi")
        {
            var (tA, oA) = ProceduralAssets.CreateMaterialTextures(gpu, Dye);
            var offsetA = Matrix4x4.CreateTranslation(-0.52f, 0, 0);
            items.Add(new RigItem
            {
                Name = primaryName + " (player)", Asset = primary, FurBuffers = Renderer.CreateBuffers(primary),
                Textures = tA, OwnedCom = oA, BaseSkin = LoadSkin(primary, offsetA), WorldOffset = offsetA,
                Mat0Color = Dye.Material0, Mat1Color = Dye.Material1, RecolorUndyed = true,
            });
            var secondPalette = ProceduralAssets.GetDye("undyed");
            var (tB, oB) = ProceduralAssets.CreateMaterialTextures(gpu, secondPalette);
            var offsetB = Matrix4x4.CreateTranslation(0.52f, 0, -0.15f);
            var second = FurGrower.Grow(ProceduralAssets.BuildProceduralCoatMdl(), 0b11u, uint.MaxValue, 4_000_000)!;
            items.Add(new RigItem
            {
                Name = "other-player-coat", Asset = second, FurBuffers = Renderer.CreateBuffers(second),
                Textures = tB, OwnedCom = oB, BaseSkin = LoadSkin(second, offsetB), WorldOffset = offsetB,
                Mat0Color = secondPalette.Material0, Mat1Color = secondPalette.Material1, RecolorUndyed = false,
            });
        }
        else
        {
            var (tex, ownedCom) = ProceduralAssets.CreateMaterialTextures(gpu, Dye);
            items.Add(new RigItem
            {
                Name = primaryName, Asset = primary, FurBuffers = Renderer.CreateBuffers(primary),
                Textures = tex, OwnedCom = ownedCom, BaseSkin = LoadSkin(primary, Matrix4x4.Identity), WorldOffset = Matrix4x4.Identity,
                Mat0Color = Dye.Material0, Mat1Color = Dye.Material1, RecolorUndyed = true,
            });
        }
    }

    /// <summary>Builds animated bone palette with realistic gentle coat sway (hem, sleeves, upper torso).</summary>
    public static Matrix4x4[] ComputeSkin(RigItem item, float timeSec, float swayAmplitude)
    {
        if (swayAmplitude <= 1e-6f) return item.BaseSkin;
        var result = new Matrix4x4[item.BaseSkin.Length];
        var angleHem = MathF.Sin(timeSec * 3.2f) * swayAmplitude;
        var angleArm = MathF.Sin(timeSec * 2.1f + 0.8f) * swayAmplitude * 0.75f;
        var angleTorso = MathF.Sin(timeSec * 1.6f) * swayAmplitude * 0.35f;
        var pivotHem = new Vector3(0, 0.85f, 0);
        var pivotTorso = new Vector3(0, 0.90f, 0);
        for (var i = 0; i < result.Length; i++)
        {
            var name = item.Asset.BoneNames[i];
            Matrix4x4 delta;
            if (name.Contains("sk_", StringComparison.OrdinalIgnoreCase) || name.Contains("kosi", StringComparison.OrdinalIgnoreCase))
                delta = Matrix4x4.CreateTranslation(-pivotHem) * Matrix4x4.CreateRotationZ(angleHem) * Matrix4x4.CreateRotationX(angleHem * 0.5f) * Matrix4x4.CreateTranslation(pivotHem);
            else if (name.Contains("ude", StringComparison.OrdinalIgnoreCase) || name.Contains("kata", StringComparison.OrdinalIgnoreCase))
                delta = Matrix4x4.CreateTranslation(-pivotTorso) * Matrix4x4.CreateRotationZ(angleArm) * Matrix4x4.CreateTranslation(pivotTorso);
            else
                delta = Matrix4x4.CreateTranslation(-pivotTorso) * Matrix4x4.CreateRotationY(angleTorso) * Matrix4x4.CreateTranslation(pivotTorso);
            result[i] = delta * item.BaseSkin[i];
        }
        return result;
    }

    public static Vector2 ComputeJitter(JitterMode mode, int frame, int width, int height)
    {
        static float Halton(int index, int b)
        {
            float f = 1f, r = 0f;
            while (index > 0) { f /= b; r += f * (index % b); index /= b; }
            return r;
        }
        return mode switch
        {
            JitterMode.None => Vector2.Zero,
            JitterMode.Fixed => new Vector2(0.3f * 2f / width, -0.2f * 2f / height),
            JitterMode.Halton => new Vector2((Halton((frame % 16) + 1, 2) - 0.5f) * 2f / width, -(Halton((frame % 16) + 1, 3) - 0.5f) * 2f / height),
            _ => Vector2.Zero,
        };
    }

    public List<FurDraw> BuildDraws(Configuration cfg, float timeSec, float swayAmplitude, CameraSpec? camera = null)
    {
        var draws = new List<FurDraw>(items.Count);
        var baseDensity = Math.Clamp(cfg.Density, 0f, 1f);
        var eye = Vector3.Zero;
        var zoom = 1f;
        if (cfg.DistanceLod && camera != null)
        {
            Matrix4x4.Invert(camera.ViewMatrix(), out var invView);
            eye = invView.Translation;
            const float defaultFocal = 2.4142137f; // 45 deg FOV
            zoom = MathF.Max(0.1f, camera.ProjMatrix(Width, Height).M22 / defaultFocal);
        }
        foreach (var item in items)
        {
            var skin = ComputeSkin(item, timeSec, swayAmplitude);
            var itemDensity = baseDensity;
            if (cfg.DistanceLod && camera != null)
            {
                var itemPos = item.WorldOffset.Translation + new Vector3(0, 0.95f, 0);
                var distance = Vector3.Distance(eye, itemPos) / zoom;
                var lodDistance = Math.Max(0f, cfg.LodDistance);
                if (distance > lodDistance)
                    itemDensity *= Math.Max(cfg.LodMinDensity, MathF.Pow(lodDistance / distance, cfg.LodBias));
            }
            draws.Add(new FurDraw(item.FurBuffers, skin, item.Textures, itemDensity, cfg.RecolorUndyed && item.RecolorUndyed));
        }
        return draws;
    }

    /// <summary>Renders the game's frame (unjittered post-TAA color + jittered D24 depth &amp; GBuffer 2).</summary>
    public void DrawScene(CameraSpec camera, Vector2 jitter, List<FurDraw> draws, float shadowPhase = 0f, float timeSec = 0f, Vector3? sunOverride = null)
    {
        var view = camera.ViewMatrix();
        var proj = camera.ProjMatrix(Width, Height);
        var black = stackalloc float[4] { 0, 0, 0, 1 };
        gpu.Context->ClearRenderTargetView(backRtv, black);
        gpu.Context->ClearRenderTargetView(albedoRtv, black);
        RenderPass(view, proj, Vector2.Zero, backRtv, null, draws, shadowPhase, timeSec, sunOverride);
        RenderPass(view, proj, jitter, null, albedoRtv, draws, shadowPhase, timeSec, sunOverride);
    }

    public void DrawFur(CameraSpec camera, Vector2 jitter, List<FurDraw> draws, Configuration cfg, Vector3? sunOverride = null)
    {
        var view = camera.ViewMatrix();
        var proj = camera.ProjMatrix(Width, Height);
        Renderer.Draw(gpu.Context, BackBuffer, DepthView, AlbedoView, new Vector2(Width, Height), draws, view, proj, jitter, sunOverride ?? Scenario.SunDirection, cfg.ChildCount, cfg);
    }

    public Image ReadBackBuffer() => gpu.ReadImage(BackBuffer);

    /// <summary>Draws scene + fur for N frames (so temporal history and seen-strand feedback settle) and returns the before/after images.</summary>
    public (Image SceneBefore, Image Final) RenderFrame(CameraSpec camera, Configuration cfg, int settleFrames = 4, JitterMode jitterMode = JitterMode.Fixed,
        float swayAmplitude = 0f, float shadowPhase = 0f, Vector3? sunOverride = null, uint startFrameIndex = 100)
    {
        Renderer.FrameIndex = startFrameIndex;
        Image? before = null;
        for (var f = 0; f < Math.Max(1, settleFrames); f++)
        {
            var t = f / 60f;
            var jitter = ComputeJitter(jitterMode, f, Width, Height);
            var draws = BuildDraws(cfg, t, swayAmplitude, camera);
            DrawScene(camera, jitter, draws, shadowPhase, t, sunOverride);
            if (f == settleFrames - 1) before = gpu.ReadImage(BackBuffer);
            DrawFur(camera, jitter, draws, cfg, sunOverride);
        }
        return (before!, gpu.ReadImage(BackBuffer));
    }

    private void RenderPass(Matrix4x4 view, Matrix4x4 proj, Vector2 jitter, ID3D11RenderTargetView* color, ID3D11RenderTargetView* albedo,
        List<FurDraw> draws, float shadowPhase, float timeSec, Vector3? sunOverride)
    {
        var ctx = gpu.Context;
        var shift = Matrix4x4.Identity;
        (shift.M41, shift.M42) = (jitter.X, jitter.Y);
        Matrix4x4.Invert(view, out var invView);
        uint flags = (Scenario.ShadowBand ? 1u : 0u) | (Scenario.HasTail ? 2u : 0u) | (Scenario.WetRainNoise ? 4u : 0u);
        var cb = new SceneConstants
        {
            ViewProj = view * proj * shift,
            Camera = invView.Translation,
            Ambient = Scenario.Ambient,
            Sun = sunOverride ?? Scenario.SunDirection,
            SunIntensity = Scenario.SunIntensity,
            SunTint = Scenario.SunTint,
            ShadowPhase = shadowPhase,
            AmbientTint = Scenario.AmbientTint,
            Flags = flags,
            Time = timeSec,
        };
        ctx->ClearDepthStencilView(depthDsv, (uint)D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH, 0, 0);
        var targets = stackalloc ID3D11RenderTargetView*[2] { color, albedo };
        ctx->OMSetRenderTargets(2, targets, depthDsv);
        ctx->OMSetDepthStencilState(depthState, 0);
        ctx->RSSetState(raster);
        var vp = new D3D11_VIEWPORT { Width = Width, Height = Height, MaxDepth = 1 };
        ctx->RSSetViewports(1, &vp);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        var cbuf = sceneCb;
        ctx->VSSetConstantBuffers(0, 1, &cbuf);
        ctx->PSSetConstantBuffers(0, 1, &cbuf);
        ctx->PSSetShader(ps, null, 0);

        // 1) Static background, floor, pillar, tail, legs, bright prop.
        ctx->UpdateSubresource((ID3D11Resource*)sceneCb, 0, null, &cb, 0, 0);
        ctx->VSSetShader(vsStatic, null, 0);
        var sv = staticVertsSrv;
        ctx->VSSetShaderResources(0, 1, &sv);
        ctx->IASetIndexBuffer(staticIndices, DXGI_FORMAT_R32_UINT, 0);
        ctx->DrawIndexed(staticIndexCount, 0, 0);

        // 2) Each fur item's skinned base mesh (exact same skinning palette & vertex positions as FurRenderer's undercoat!).
        ctx->VSSetShader(vsSkinned, null, 0);
        var bs = bonesSrv;
        ctx->VSSetShaderResources(3, 1, &bs);
        var srvs = stackalloc ID3D11ShaderResourceView*[4];
        for (var i = 0; i < items.Count && i < draws.Count; i++)
        {
            var item = items[i];
            if (item.FurBuffers.MeshIndices == null) continue;
            cb.Mat0Color = item.Mat0Color;
            cb.Mat1Color = item.Mat1Color;
            cb.IsSkinned = 1f;
            ctx->UpdateSubresource((ID3D11Resource*)sceneCb, 0, null, &cb, 0, 0);
            D3D11_MAPPED_SUBRESOURCE mapped;
            if (ctx->Map((ID3D11Resource*)bonesBuf, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped).SUCCEEDED)
            {
                var count = Math.Min(draws[i].Skin.Length, Renderer.MaxBones);
                fixed (Matrix4x4* p = draws[i].Skin) Buffer.MemoryCopy(p, mapped.pData, count * sizeof(Matrix4x4), count * sizeof(Matrix4x4));
                ctx->Unmap((ID3D11Resource*)bonesBuf, 0);
            }
            srvs[0] = item.FurBuffers.MeshVerticesSrv;
            srvs[1] = item.FurBuffers.MeshSkinsSrv;
            srvs[2] = bonesSrv;
            srvs[3] = item.FurBuffers.MeshSurfacesSrv;
            ctx->VSSetShaderResources(1, 4, srvs);
            ctx->IASetIndexBuffer(item.FurBuffers.MeshIndices, DXGI_FORMAT_R32_UINT, 0);
            ctx->DrawIndexed(item.FurBuffers.MeshIndexCount, 0, 0);
        }
        ctx->ClearState();
    }

    private uint BuildStaticGeometry(out ID3D11ShaderResourceView* vertsSrv, out ID3D11Buffer* idxBuf)
    {
        var verts = new List<StaticVertex>();
        var idx = new List<uint>();

        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 n, Vector3 col)
        {
            var first = (uint)verts.Count;
            verts.AddRange([new(a, n, col), new(b, n, col), new(c, n, col), new(d, n, col)]);
            idx.AddRange([first, first + 1, first + 2, first, first + 2, first + 3]);
        }

        void Cylinder(Vector3 p0, Vector3 p1, float r0, float r1, Vector3 col, int segU = 18, int segV = 8)
        {
            var first = (uint)verts.Count;
            var axis = Vector3.Normalize(p1 - p0);
            var side = Vector3.Normalize(Vector3.Cross(axis, MathF.Abs(axis.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX));
            var fwd = Vector3.Cross(side, axis);
            for (var iv = 0; iv <= segV; iv++)
            {
                var v = iv / (float)segV;
                var c = Vector3.Lerp(p0, p1, v);
                var r = r0 + (r1 - r0) * v;
                for (var iu = 0; iu <= segU; iu++)
                {
                    var a = iu / (float)segU * 2f * MathF.PI;
                    var n = side * MathF.Cos(a) + fwd * MathF.Sin(a);
                    verts.Add(new StaticVertex(c + n * r, n, col));
                }
            }
            var stride = (uint)(segU + 1);
            for (var iv = 0; iv < segV; iv++)
                for (var iu = 0; iu < segU; iu++)
                {
                    var a = first + (uint)iv * stride + (uint)iu;
                    idx.AddRange([a, a + 1, a + stride + 1, a, a + stride + 1, a + stride]);
                }
        }

        void CurvedTube(Func<float, Vector3> curve, Func<float, float> radius, Vector3 col, int segU = 16, int segV = 28)
        {
            var first = (uint)verts.Count;
            for (var iv = 0; iv <= segV; iv++)
            {
                var v = iv / (float)segV;
                var c = curve(v);
                var t = Vector3.Normalize(curve(Math.Min(1f, v + 0.01f)) - curve(Math.Max(0f, v - 0.01f)));
                var side = Vector3.Normalize(Vector3.Cross(t, MathF.Abs(t.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX));
                var up = Vector3.Cross(side, t);
                var r = radius(v);
                for (var iu = 0; iu <= segU; iu++)
                {
                    var a = iu / (float)segU * 2f * MathF.PI;
                    var n = side * MathF.Cos(a) + up * MathF.Sin(a);
                    verts.Add(new StaticVertex(c + n * r, n, col));
                }
            }
            var stride = (uint)(segU + 1);
            for (var iv = 0; iv < segV; iv++)
                for (var iu = 0; iu < segU; iu++)
                {
                    var a = first + (uint)iv * stride + (uint)iu;
                    idx.AddRange([a, a + 1, a + stride + 1, a, a + stride + 1, a + stride]);
                }
        }

        // Backdrop room (floor + rear & front walls so back views have a background too).
        var wallCol = Scenario.WetRainNoise ? new Vector3(0.14f, 0.17f, 0.24f) : new Vector3(0.30f, 0.36f, 0.45f);
        var floorCol = Scenario.WetRainNoise ? new Vector3(0.18f, 0.19f, 0.22f) : new Vector3(0.42f, 0.38f, 0.33f);
        Quad(new(-25, 0, -25), new(25, 0, -25), new(25, 0, 25), new(-25, 0, 25), Vector3.UnitY, floorCol);
        Quad(new(-25, 0, -8), new(25, 0, -8), new(25, 20, -8), new(-25, 20, -8), Vector3.UnitZ, wallCol);
        Quad(new(-25, 0, 18), new(25, 0, 18), new(25, 20, 18), new(-25, 20, 18), -Vector3.UnitZ, wallCol * 0.9f);

        // Legs standing ~25 cm behind the front trims (and visible below the coat hem).
        if (Scenario.HasLegs)
        {
            var legCol = new Vector3(0.76f, 0.60f, 0.52f);
            Cylinder(new(-0.095f, 0.0f, 0.04f), new(-0.095f, 0.92f, 0.02f), 0.052f, 0.072f, legCol);
            Cylinder(new(0.095f, 0.0f, 0.04f), new(0.095f, 0.92f, 0.02f), 0.052f, 0.072f, legCol);
            // Simple torso/head mannequin inside the collar so the silhouette reads naturally.
            Cylinder(new(0f, 0.90f, 0.0f), new(0f, 1.38f, 0.0f), 0.12f, 0.07f, new Vector3(0.24f, 0.18f, 0.20f));
            Cylinder(new(0f, 1.40f, 0.01f), new(0f, 1.62f, 0.01f), 0.075f, 0.085f, legCol);
        }

        // Dark curved tail resting 1.5-3.5 cm in front of the coat's back (-Z side), exercising HideBuried & Overlaid!
        if (Scenario.HasTail)
        {
            CurvedTube(
                v => new Vector3(-0.24f + v * 0.52f, 0.96f - 0.32f * MathF.Sin(v * MathF.PI * 1.15f), -0.375f - 0.025f * MathF.Sin(v * MathF.PI)),
                v => 0.038f * (1f - 0.45f * v),
                new Vector3(0.11f, 0.09f, 0.10f));
        }

        // Opaque dark pillar standing directly in front of the coat's right side (forces SurfaceLight fallback).
        if (Scenario.HasPillar)
        {
            Cylinder(new(0.26f, 0f, 0.95f), new(0.26f, 2.4f, 0.95f), 0.13f, 0.13f, new Vector3(0.12f, 0.11f, 0.11f));
        }

        // Bright other-hue prop right next to the coat surface (tests BrighterThanItem & OtherHue rejection).
        if (Scenario.HasBrightProp)
        {
            Cylinder(new(-0.32f, 0.55f, 0.32f), new(-0.18f, 1.15f, 0.34f), 0.045f, 0.035f, new Vector3(0.75f, 0.95f, 0.98f));
        }

        var device = gpu.Device;
        ID3D11Buffer* vb, ib;
        ID3D11ShaderResourceView* srv;
        var vbDesc = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(verts.Count * sizeof(StaticVertex)), Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
            BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE,
            MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
            StructureByteStride = (uint)sizeof(StaticVertex),
        };
        fixed (StaticVertex* p = verts.ToArray())
        {
            var init = new D3D11_SUBRESOURCE_DATA { pSysMem = p };
            Gpu.Check(device->CreateBuffer(&vbDesc, &init, &vb), "CreateBuffer(staticVerts)");
        }
        Keep(vb);
        Gpu.Check(device->CreateShaderResourceView((ID3D11Resource*)vb, null, &srv), "CreateSRV(staticVerts)");
        var ibDesc = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(idx.Count * sizeof(uint)), Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE, BindFlags = (uint)D3D11_BIND_INDEX_BUFFER,
        };
        fixed (uint* p = idx.ToArray())
        {
            var init = new D3D11_SUBRESOURCE_DATA { pSysMem = p };
            Gpu.Check(device->CreateBuffer(&ibDesc, &init, &ib), "CreateBuffer(staticIndices)");
        }
        vertsSrv = Keep(srv);
        idxBuf = Keep(ib);
        return (uint)idx.Count;
    }

    private T* Keep<T>(T* p) where T : unmanaged { owned.Add((nint)p); return p; }

    public void Dispose()
    {
        foreach (var item in items) item.Dispose();
        items.Clear();
        Renderer?.Dispose();
        gpu.Context->ClearState();
        for (var i = owned.Count - 1; i >= 0; i--) ((IUnknown*)owned[i])->Release();
        owned.Clear();
    }
}

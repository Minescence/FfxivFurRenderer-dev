using System.Numerics;
using System.Text;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace FurRenderer.Tests;

/// <summary>
/// A game frame made up here: the baked male ring coat in its bind pose on a floor before a wall, a pillar in front of its right
/// side, lit by a sun with a hard-edged shadow band across the coat. Drawn as the game draws: depth (D24, reverse Z, near plane
/// 0.1 m) and GBuffer 2 (the square root of the diffuse colour) with the frame's camera jitter, the colour (display encoded)
/// as its TAA or upscaler leaves it.
/// So the fur takes the coat's light, shadow and pillar from it as from the game's frame. Made-up material textures: a colour
/// table, an index map and a BC1 diffuse map with mips (a baked asset has no UVs, so only the table's row 0 colours it).
/// SyntheticCapture captures it.
/// </summary>
internal sealed unsafe class SyntheticScene : IDisposable
{
    public const int Width = 1280, Height = 720;
    public const string Asset = "coat_ril_m.furasset";
    private const float Focal = 2.4142137f; // 1 / tan(45 degrees / 2)
    /// <summary>The game's projection: infinite, reverse Z.</summary>
    public static readonly Matrix4x4 Proj = new(Focal * Height / Width, 0, 0, 0, 0, Focal, 0, 0, 0, 0, 0, -1, 0, 0, 0.1f, 0);
    /// <summary>2.5 m before the coat, a little above.</summary>
    public static readonly Matrix4x4 Near = Matrix4x4.CreateLookAt(new Vector3(0.6f, 1.3f, 2.4f), new Vector3(0, 1.0f, 0), Vector3.UnitY);
    /// <summary>Low, from the camera's left: each roll of the coat lit on one side and shaded on the other, as a game sun leaves
    /// it. A sun from high in front lit every roll about alike, and the fur read as one flat sheet (user, 2026-12-01).</summary>
    public static readonly Vector3 Sun = Vector3.Normalize(new Vector3(-0.7f, 0.45f, 0.55f));
    /// <summary>The coat's diffuse colour: the colour table's row 0, as the scene's GBuffer 2 holds it.</summary>
    private static readonly Vector3 CoatColor = new(0.98f, 0.62f, 0.6f);

    public static bool Available => ReplayData.AssetsDir is { } dir && File.Exists(Path.Combine(dir, Asset));

    private const string Shader = """
        cbuffer Scene : register(b0)
        {
            row_major float4x4 ViewProj; // with the frame's jitter, as the game draws
            float3 Camera; float Ambient;
            float3 Sun; float SunIntensity;
        };
        struct Vertex { float3 position; float3 normal; float3 albedo; };
        StructuredBuffer<Vertex> Vertices : register(t0);
        struct Out { float4 pos : SV_Position; float3 world : WORLD; float3 normal : NORMAL; float3 albedo : ALBEDO; };

        Out VS(uint id : SV_VertexID)
        {
            Vertex v = Vertices[id];
            Out o;
            o.pos = mul(float4(v.position, 1), ViewProj);
            o.world = v.position;
            o.normal = v.normal;
            o.albedo = v.albedo;
            return o;
        }

        // A hard-edged shadow band across the coat, sloped so its edges cross the pixel grid at every offset.
        float Shade(float3 p)
        {
            float d = dot(p, float3(0.447, 0.894, 0));
            return d > 0.75 && d < 0.95 ? 0.15 : 1;
        }

        void PS(Out i, out float4 color : SV_Target0, out float4 albedo : SV_Target1)
        {
            float3 n = normalize(i.normal);
            n *= dot(n, Camera - i.world) < 0 ? -1 : 1;
            float sky = Ambient * (0.65 + 0.35 * n.y); // more from the sky above than from the ground
            float light = sky + SunIntensity * saturate(dot(n, Sun)) * Shade(i.world);
            color = float4(pow(saturate(i.albedo * light), 1 / 2.2), 1);
            albedo = float4(sqrt(i.albedo), 1);
        }
        """;

    private struct SceneVertex(Vector3 position, Vector3 normal, Vector3 albedo)
    {
        public Vector3 Position = position, Normal = normal, Albedo = albedo;
    }

    private struct Constants
    {
        public Matrix4x4 ViewProj;
        public Vector3 Camera;
        public float Ambient;
        public Vector3 Sun;
        public float SunIntensity;
    }

    private readonly Gpu gpu;
    private readonly List<nint> created = []; // released in Dispose, last first
    private readonly Renderer.FurBuffers buffers;
    private readonly ID3D11RenderTargetView* backRtv, albedoRtv;
    private readonly ID3D11DepthStencilView* depthDsv;
    private readonly ID3D11ShaderResourceView* sceneVerticesSrv;
    private readonly ID3D11Buffer* sceneIndices, constants;
    private readonly uint indexCount;
    private readonly ID3D11VertexShader* vs;
    private readonly ID3D11PixelShader* ps;
    private readonly ID3D11RasterizerState* raster;
    private readonly ID3D11DepthStencilState* depthState;

    public Renderer Renderer { get; }
    public List<FurDraw> Draws { get; }
    public ID3D11Texture2D* BackBuffer { get; }
    public ID3D11ShaderResourceView* DepthView { get; }
    public ID3D11ShaderResourceView* AlbedoView { get; }
    public static Vector2 Size => new(Width, Height);

    public SyntheticScene(Gpu gpu)
    {
        this.gpu = gpu;
        var device = gpu.Device;
        try
        {
            var color = new D3D11_TEXTURE2D_DESC
            {
                Width = Width, Height = Height, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                BindFlags = (uint)(D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE),
            };
            BackBuffer = Keep(gpu.Texture(color));
            backRtv = Keep(Rtv(BackBuffer));
            var albedo = Keep(gpu.Texture(color with { Format = DXGI_FORMAT_R8G8B8A8_UNORM }));
            albedoRtv = Keep(Rtv(albedo));
            AlbedoView = Keep(gpu.View(albedo, DXGI_FORMAT_R8G8B8A8_UNORM));
            var depth = Keep(gpu.Texture(color with { Format = DXGI_FORMAT_R24G8_TYPELESS, BindFlags = (uint)(D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_SHADER_RESOURCE) }));
            var dsvDesc = new D3D11_DEPTH_STENCIL_VIEW_DESC { Format = DXGI_FORMAT_D24_UNORM_S8_UINT, ViewDimension = D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2D };
            ID3D11DepthStencilView* dsv;
            Gpu.Check(device->CreateDepthStencilView((ID3D11Resource*)depth, &dsvDesc, &dsv), "CreateDepthStencilView");
            depthDsv = Keep(dsv);
            DepthView = Keep(gpu.View(depth, DXGI_FORMAT_R24_UNORM_X8_TYPELESS));

            var asset = FurAsset.Load(Path.Combine(ReplayData.AssetsDir!, Asset));
            indexCount = Geometry(asset, out sceneVerticesSrv, out sceneIndices);
            var code = Encoding.ASCII.GetBytes(Shader);
            var vsCode = Renderer.Compile(code, "SyntheticScene.hlsl", "VS", "vs_5_0");
            var psCode = Renderer.Compile(code, "SyntheticScene.hlsl", "PS", "ps_5_0");
            ID3D11VertexShader* v;
            ID3D11PixelShader* p;
            fixed (byte* c = vsCode) Gpu.Check(device->CreateVertexShader(c, (nuint)vsCode.Length, null, &v), "CreateVertexShader");
            vs = Keep(v);
            fixed (byte* c = psCode) Gpu.Check(device->CreatePixelShader(c, (nuint)psCode.Length, null, &p), "CreatePixelShader");
            ps = Keep(p);
            var cb = new D3D11_BUFFER_DESC { ByteWidth = (uint)sizeof(Constants), Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT, BindFlags = (uint)D3D11_BIND_CONSTANT_BUFFER };
            ID3D11Buffer* b;
            Gpu.Check(device->CreateBuffer(&cb, null, &b), "CreateBuffer(constants)");
            constants = Keep(b);
            var rasterDesc = new D3D11_RASTERIZER_DESC { FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID, CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE, DepthClipEnable = true };
            ID3D11RasterizerState* r;
            Gpu.Check(device->CreateRasterizerState(&rasterDesc, &r), "CreateRasterizerState");
            raster = Keep(r);
            var depthDesc = new D3D11_DEPTH_STENCIL_DESC
            {
                DepthEnable = true, DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL, DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER,
            };
            ID3D11DepthStencilState* d;
            Gpu.Check(device->CreateDepthStencilState(&depthDesc, &d), "CreateDepthStencilState");
            depthState = Keep(d);

            var textures = Material();
            var skin = Enumerable.Repeat(Matrix4x4.Identity, asset.BoneNames.Length).ToArray(); // bind pose at the origin
            Renderer = new Renderer(device, Replay.Shaders);
            buffers = Renderer.CreateBuffers(asset);
            var cfg = new Configuration();
            Draws = [new FurDraw(buffers, skin, textures, cfg.Density, cfg.RecolorUndyed)];
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Draws the game's frame for this view and jitter (the NDC offset GameInterop.TryGetCamera reports). Depth and
    /// GBuffer 2 with the jitter, as the game draws them; the colour without: the fur draws after the game's TAA or upscaler,
    /// whose result holds still (an unjittered draw stands in for it).</summary>
    public void DrawScene(Matrix4x4 view, Vector2 jitter)
    {
        var black = stackalloc float[4] { 0, 0, 0, 1 };
        gpu.Context->ClearRenderTargetView(backRtv, black);
        gpu.Context->ClearRenderTargetView(albedoRtv, black);
        Pass(view, Vector2.Zero, backRtv, null);
        Pass(view, jitter, null, albedoRtv);
    }

    private void Pass(Matrix4x4 view, Vector2 jitter, ID3D11RenderTargetView* color, ID3D11RenderTargetView* albedo)
    {
        var ctx = gpu.Context;
        var shift = Matrix4x4.Identity;
        (shift.M41, shift.M42) = (jitter.X, jitter.Y); // the projection the game draws with: NDC moved by the jitter
        Matrix4x4.Invert(view, out var inverse);
        var c = new Constants { ViewProj = view * Proj * shift, Camera = inverse.Translation, Ambient = 0.25f, Sun = Sun, SunIntensity = 0.75f }; // at most 1: no clipped highlights
        ctx->UpdateSubresource((ID3D11Resource*)constants, 0, null, &c, 0, 0);
        ctx->ClearDepthStencilView(depthDsv, (uint)D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH, 0, 0); // reverse Z: 0 is infinitely far
        var targets = stackalloc ID3D11RenderTargetView*[2] { color, albedo };
        ctx->OMSetRenderTargets(2, targets, depthDsv);
        ctx->OMSetDepthStencilState(depthState, 0);
        ctx->RSSetState(raster);
        var viewport = new D3D11_VIEWPORT { Width = Width, Height = Height, MaxDepth = 1 };
        ctx->RSSetViewports(1, &viewport);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->IASetIndexBuffer(sceneIndices, DXGI_FORMAT_R32_UINT, 0);
        var srv = sceneVerticesSrv;
        var cb = constants;
        ctx->VSSetShader(vs, null, 0);
        ctx->VSSetShaderResources(0, 1, &srv);
        ctx->VSSetConstantBuffers(0, 1, &cb);
        ctx->PSSetShader(ps, null, 0);
        ctx->PSSetConstantBuffers(0, 1, &cb);
        ctx->DrawIndexed(indexCount, 0, 0);
        ctx->ClearState(); // unbinds the depth, which the fur reads
    }

    public void DrawFur(Matrix4x4 view, Vector2 jitter, Configuration cfg)
        => Renderer.Draw(gpu.Context, BackBuffer, DepthView, AlbedoView, Size, Draws, view, Proj, jitter, Sun, cfg.ChildCount, cfg);

    public Image Read() => gpu.ReadImage(BackBuffer);

    /// <summary>The coat's undercoat where the renderer skins it (identity bones: the position times its weights' sum), then
    /// the wall, the floor and the pillar.</summary>
    private uint Geometry(FurAsset asset, out ID3D11ShaderResourceView* verticesSrv, out ID3D11Buffer* indexBuffer)
    {
        var vertices = new List<SceneVertex>(asset.MeshVertices.Length + 12);
        for (var i = 0; i < asset.MeshVertices.Length; i++)
        {
            var (v, s) = (asset.MeshVertices[i], asset.MeshSkins[i]);
            var weights = s.W0.X + s.W0.Y + s.W0.Z + s.W0.W + s.W1.X + s.W1.Y + s.W1.Z + s.W1.W;
            vertices.Add(new SceneVertex(v.Position * weights, v.Normal, CoatColor));
        }
        var indices = new List<uint>(asset.MeshIndices);
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 normal, Vector3 albedo)
        {
            var first = (uint)vertices.Count;
            vertices.AddRange([new(a, normal, albedo), new(b, normal, albedo), new(c, normal, albedo), new(d, normal, albedo)]);
            indices.AddRange([first, first + 1, first + 2, first, first + 2, first + 3]);
        }
        Quad(new(-20, 0, -1.5f), new(20, 0, -1.5f), new(20, 20, -1.5f), new(-20, 20, -1.5f), Vector3.UnitZ, new(0.30f, 0.36f, 0.45f)); // wall
        Quad(new(-20, 0, -1.5f), new(20, 0, -1.5f), new(20, 0, 30), new(-20, 0, 30), Vector3.UnitY, new(0.42f, 0.38f, 0.33f)); // floor
        // The pillar: 1.5 m before the Near camera, over 62-70% of its frame's width, upright in its view.
        Matrix4x4.Invert(Near, out var nearToWorld);
        float x0 = 0.24f * 1.5f / Proj.M11, x1 = 0.40f * 1.5f / Proj.M11;
        Vector3 At(float x, float y) => Vector3.Transform(new Vector3(x, y, -1.5f), nearToWorld);
        Quad(At(x0, -3), At(x1, -3), At(x1, 3), At(x0, 3), Vector3.TransformNormal(Vector3.UnitZ, nearToWorld), new(0.12f, 0.11f, 0.11f));

        var device = gpu.Device;
        ID3D11Buffer* vertexBuffer, ib;
        ID3D11ShaderResourceView* srv;
        var desc = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(vertices.Count * sizeof(SceneVertex)), Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE, BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE,
            MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED, StructureByteStride = (uint)sizeof(SceneVertex),
        };
        fixed (SceneVertex* p = vertices.ToArray())
        {
            var init = new D3D11_SUBRESOURCE_DATA { pSysMem = p };
            Gpu.Check(device->CreateBuffer(&desc, &init, &vertexBuffer), "CreateBuffer(scene vertices)");
        }
        Keep(vertexBuffer);
        Gpu.Check(device->CreateShaderResourceView((ID3D11Resource*)vertexBuffer, null, &srv), "CreateShaderResourceView(scene vertices)");
        desc = new D3D11_BUFFER_DESC { ByteWidth = (uint)(indices.Count * sizeof(uint)), Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE, BindFlags = (uint)D3D11_BIND_INDEX_BUFFER };
        fixed (uint* p = indices.ToArray())
        {
            var init = new D3D11_SUBRESOURCE_DATA { pSysMem = p };
            Gpu.Check(device->CreateBuffer(&desc, &init, &ib), "CreateBuffer(scene indices)");
        }
        verticesSrv = Keep(srv);
        indexBuffer = Keep(ib);
        return (uint)indices.Count;
    }

    /// <summary>Material 0's textures: a colour table (8 x 32 half floats, row 0 <see cref="CoatColor"/>), an index map and a BC1
    /// diffuse map with mips; laid out as FurDraw's.</summary>
    private nint[] Material()
    {
        var table = new Half[8 * 32 * 4];
        for (var i = 0; i < table.Length; i++) table[i] = (Half)(i % 4 == 3 ? 1f : 0.5f + 0.4f * MathF.Sin(i * 0.37f));
        (table[0], table[1], table[2]) = ((Half)CoatColor.X, (Half)CoatColor.Y, (Half)CoatColor.Z);
        var tableBytes = new byte[table.Length * 2];
        Buffer.BlockCopy(table.Select(BitConverter.HalfToUInt16Bits).ToArray(), 0, tableBytes, 0, tableBytes.Length);
        var tableDesc = new D3D11_TEXTURE2D_DESC { Width = 8, Height = 32, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT_R16G16B16A16_FLOAT, BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE };
        var tableView = Keep(gpu.View(Keep(Fill(tableDesc, tableBytes, 8 * 8)), DXGI_FORMAT_R16G16B16A16_FLOAT));
        var random = new Random(7);
        var index = new byte[64 * 64 * 4];
        random.NextBytes(index);
        var indexDesc = tableDesc with { Width = 64, Height = 64, Format = DXGI_FORMAT_B8G8R8A8_UNORM };
        var indexView = Keep(gpu.View(Keep(Fill(indexDesc, index, 64 * 4)), DXGI_FORMAT_B8G8R8A8_UNORM));
        const int mips = 9; // 256 .. 1
        var blocks = new byte[mips][];
        for (var m = 0; m < mips; m++) random.NextBytes(blocks[m] = new byte[Side(m) * Side(m) * 8]);
        static int Side(int mip) => Math.Max((256 >> mip) / 4, 1); // in 4x4 blocks of 8 bytes
        var handles = blocks.Select(b => System.Runtime.InteropServices.GCHandle.Alloc(b, System.Runtime.InteropServices.GCHandleType.Pinned)).ToArray();
        ID3D11Texture2D* diffuse;
        try
        {
            var data = handles.Select((h, m) => new D3D11_SUBRESOURCE_DATA { pSysMem = (void*)h.AddrOfPinnedObject(), SysMemPitch = (uint)(Side(m) * 8) }).ToArray();
            diffuse = Keep(gpu.Texture(tableDesc with { Width = 256, Height = 256, MipLevels = mips, Format = DXGI_FORMAT_BC1_UNORM }, data));
        }
        finally
        {
            foreach (var h in handles) h.Free();
        }
        var diffuseView = Keep(gpu.View(diffuse, DXGI_FORMAT_BC1_UNORM));
        var textures = new nint[Renderer.MaterialTextures];
        (textures[0], textures[Renderer.MaxMaterials], textures[2 * Renderer.MaxMaterials]) = ((nint)tableView, (nint)indexView, (nint)diffuseView);
        return textures;
    }

    private ID3D11RenderTargetView* Rtv(ID3D11Texture2D* texture)
    {
        ID3D11RenderTargetView* rtv;
        Gpu.Check(gpu.Device->CreateRenderTargetView((ID3D11Resource*)texture, null, &rtv), "CreateRenderTargetView");
        return rtv;
    }

    private ID3D11Texture2D* Fill(D3D11_TEXTURE2D_DESC desc, byte[] data, int pitch)
    {
        fixed (byte* p = data) return gpu.Texture(desc, [new D3D11_SUBRESOURCE_DATA { pSysMem = p, SysMemPitch = (uint)pitch }]);
    }

    private T* Keep<T>(T* p) where T : unmanaged
    {
        created.Add((nint)p);
        return p;
    }

    public void Dispose()
    {
        buffers?.Dispose();
        Renderer?.Dispose();
        gpu.Context->ClearState();
        for (var i = created.Count - 1; i >= 0; i--) ((IUnknown*)created[i])->Release();
        created.Clear();
    }
}

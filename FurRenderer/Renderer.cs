using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D11_BLEND;
using static TerraFX.Interop.DirectX.D3D11_COMPARISON_FUNC;
using static TerraFX.Interop.DirectX.D3D11_CPU_ACCESS_FLAG;
using static TerraFX.Interop.DirectX.D3D11_CULL_MODE;
using static TerraFX.Interop.DirectX.D3D11_DEPTH_WRITE_MASK;
using static TerraFX.Interop.DirectX.D3D11_FILL_MODE;
using static TerraFX.Interop.DirectX.D3D11_MAP;
using static TerraFX.Interop.DirectX.D3D11_RESOURCE_MISC_FLAG;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.D3D_PRIMITIVE_TOPOLOGY;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace FurRenderer;

[StructLayout(LayoutKind.Sequential)]
internal struct FrameConstants
{
    public Matrix4x4 ViewProj;
    public Matrix4x4 Proj;
    public Vector3 CameraPos; public float MinPixelWidth;
    public Vector2 ViewportSize; public Vector2 DepthUvScale;
    public Vector3 LightDir; public float LightIntensity;
    public Vector3 BaseColor; public float RootDarken;
    public Vector3 AmbientColor; public float Opacity;
    public float LengthScale, WidthScale, DepthBiasMeters, Specular;
    public float FadeStart, OutputGamma, HueJitter; public uint FrameIndex;
    public uint UseSceneDepth, TemporalDither, DebugSolid; public float Gravity;
    public float SurfaceLighting, SceneLighting, SceneGain; public uint HasSceneColor;
    public float Exposure, AgxToneMap; public uint ChildCount; public float ChildSpread;
    public float Absorption, FacingDepth, CoverageScale; public uint SampleCount;
    public float UndercoatDarken; public uint TableMask, DrawnStrands, CullFlags;
    public uint HiZWidth, HiZHeight, HiZLevels, ArgsOffset;
    public uint RecolorUndyed; public float TemporalBlend; public uint HideBuried; public float SceneSmoothing;
    public Matrix4x4 LastViewProj;
    public uint SeenBase, SeenDrawn, SurfaceLightWidth, SurfaceLightHeight;
    public Vector2 SceneJitter;
    public uint FurStyle; public float WallPileScale;
}

/// <summary>
/// One item's fur for a frame: its skin palette, its fur materials' textures (SRVs, 0 = none: per material k the live colour
/// table at k, the index map at MaxMaterials + k, the diffuse map at 2 MaxMaterials + k), the share of its strands to draw and
/// whether its undyed materials take the configured fur colour.
/// </summary>
internal readonly record struct FurDraw(Renderer.FurBuffers Buffers, Matrix4x4[] Skin, nint[] Textures, float Density, bool RecolorUndyed);

/// <summary>
/// Draws fur assets (undercoat, then strands) into one multisampled fur layer and blends the resolved layer over the swap-chain
/// back buffer.
/// </summary>
internal sealed unsafe class Renderer : IDisposable
{
    private readonly ID3D11Device* device;
    private ID3D11VertexShader* vs;
    private ID3D11PixelShader* ps;
    private ID3D11VertexShader* vsUnder;
    private ID3D11PixelShader* psUnder;
    private ID3D11VertexShader* vsWall;
    private ID3D11PixelShader* psWall;
    private ID3D11VertexShader* vsUnderWall;
    private ID3D11PixelShader* psUnderWall;
    private ID3D11VertexShader* vsComposite;
    private ID3D11PixelShader* psComposite;
    private ID3D11PixelShader* psTemporal;
    private ID3D11PixelShader* psTemporal1x;
    private ID3D11PixelShader* psDepth;
    private ID3D11PixelShader* psDepth1x;
    private ID3D11PixelShader* psSceneLuma;
    private ID3D11PixelShader* psSurfaceLight;
    private ID3D11PixelShader* psOverlaid;
    private ID3D11SamplerState* linearClamp, linearWrap;
    private ID3D11ComputeShader* csStrandMatrices;
    private ID3D11ComputeShader* csHiZFirst;
    private ID3D11ComputeShader* csBucketOffsets, csScatter;
    private ID3D11Buffer* buckets;
    private ID3D11UnorderedAccessView* bucketsUav;
    private ID3D11ComputeShader* csHiZDown;
    // Seen-strand feedback: per fur layer sample the strand that won it (SeenBase + strand + 1, 0 = none), and per strand of all
    // drawn items whether it won any or wasn't tested (CSSeen, CSStrandMatrices), copied into each item's LastSeen for the next frame.
    private ID3D11ComputeShader* csSeen;
    private ID3D11ComputeShader* csSeen1x;
    private ID3D11Texture2D* idTarget;
    private ID3D11RenderTargetView* idRtv;
    private ID3D11ShaderResourceView* idSrv;
    private ID3D11Buffer* seenNow;
    private ID3D11UnorderedAccessView* seenNowUav;
    private uint idW, idH, idSamples, seenCapacity;
    // Hi-Z of the scene depth (see Fur.hlsl), rebuilt every frame for culling: all mips, and each mip on its own.
    private ID3D11Texture2D* hiZ;
    private ID3D11ShaderResourceView* hiZSrv;
    private ID3D11ShaderResourceView*[] hiZLevelSrvs = [];
    private ID3D11UnorderedAccessView*[] hiZLevelUavs = [];
    private uint hiZW, hiZH;
    // DrawInstancedIndirect arguments, 16 bytes per item, and copies the CPU reads a few frames late for the visible count.
    private ID3D11Buffer* drawArgs;
    private ID3D11UnorderedAccessView* drawArgsUav;
    private int drawArgsCapacity;
    private readonly ID3D11Buffer*[] argsStaging = new ID3D11Buffer*[QueryFrames];
    private readonly int[] argsItems = new int[QueryFrames];
    private readonly long[] argsTotal = new long[QueryFrames];
    private ID3D11Buffer* constants;
    private ID3D11Buffer* bones;
    private ID3D11ShaderResourceView* bonesSrv;
    private ID3D11BlendState* blend;
    private ID3D11BlendState* compositeBlend;
    private ID3D11BlendState* compositeBlendHdr;
    private ID3D11BlendState* maxBlend;
    private ID3D11RasterizerState* raster;
    private ID3D11DepthStencilState* depthState;
    private ID3D11DepthStencilState* depthWriteState;
    private bool depthStateReverse;
    // Fur layer: multisampled colour (premultiplied once resolved) and depth, and its single-sample resolve.
    private uint sampleCount;
    private uint maxSampleCount; // 8 where the GPU has it
    private bool supports2x;
    private uint maxSampleCountHdr;
    private bool supports2xHdr;
    private bool ownTargetHdr;
    private ID3D11Texture2D* furColor;
    private ID3D11RenderTargetView* furColorRtv;
    private ID3D11Texture2D* ownDepth;
    private ID3D11DepthStencilView* ownDepthDsv;
    private ID3D11ShaderResourceView* ownDepthSrv;
    // The game's scene depth as a target, for writing the fur's depth into it.
    private ID3D11DepthStencilView* sceneDepthDsv; // only during the depth write at the end of Draw
    private ID3D11Texture2D* furResolved;
    private ID3D11ShaderResourceView* furResolvedSrv;
    // PSTemporal's results, alternating: each frame reads the last one and writes the other. historyTime 0 = none yet.
    private ID3D11Texture2D* history0, history1;
    private ID3D11RenderTargetView* historyRtv0, historyRtv1;
    private ID3D11ShaderResourceView* historySrv0, historySrv1;
    private bool historyFlip;
    private long historyTime;
    private Vector3 keyLight; // LightDir as eased towards GameInterop.KeyLightDirection; keyLightTime 0 = not yet
    private long keyLightTime;
    private Matrix4x4 lastViewProj;
    private (uint, uint) lastSize; // the rendered size then
    // Per fur layer sample, where it was on screen last frame (PSTemporal follows it there).
    private ID3D11Texture2D* motion;
    private ID3D11RenderTargetView* motionRtv;
    private ID3D11ShaderResourceView* motionSrv;
    private uint ownDepthW, ownDepthH;
    private ID3D11RenderTargetView* rtv; // the frame's target (back buffer or ToneAdjustSource), during Draw only
    private uint frameIndex;
    /// <summary>When true, temporal history is kept regardless of wall-clock gaps between draws (for deterministic offline replays).</summary>
    internal bool IgnoreHistoryTimeout { get; set; }
    private ID3D11Texture2D* sceneCopy;
    private ID3D11ShaderResourceView* sceneCopySrv;
    private ID3D11Texture2D* sceneLuma;
    private ID3D11RenderTargetView* sceneLumaRtv;
    private ID3D11ShaderResourceView* sceneLumaSrv;
    // The back buffer's size rounded down to powers of two: GenerateMips then halves exactly and the 1x1 level averages the whole
    // screen (at 320x180 it lost what the 5x2 level held, and strands beside a retainer in front of the coat got no light at all),
    // and each level averages every pixel under it. At 1/8 size each texel took one pixel, and strands lit from it flickered as
    // the coat moved under that pixel (measured with a burst of consecutive frames).
    private static uint SurfaceLightSide(uint backBuffer) => 1u << BitOperations.Log2(Math.Max(backBuffer, 1));
    private ID3D11Texture2D* surfaceLight;
    private ID3D11RenderTargetView* surfaceLightRtv;
    private ID3D11ShaderResourceView* surfaceLightSrv;
    private ID3D11Texture2D* overlaid; // SurfaceLight's size, R16G16: where an item's surface lies under something, 1 / its depth (PSOverlaid)
    private ID3D11RenderTargetView* overlaidRtv;
    private ID3D11ShaderResourceView* overlaidSrv;

    // GPU time and shader invocations of the fur pass, read back a few frames late so nothing waits for the GPU.
    private const int QueryFrames = 4;
    private readonly ID3D11Query*[] disjointQueries = new ID3D11Query*[QueryFrames];
    private readonly ID3D11Query*[] startQueries = new ID3D11Query*[QueryFrames];
    private readonly ID3D11Query*[] endQueries = new ID3D11Query*[QueryFrames];
    private readonly ID3D11Query*[] statsQueries = new ID3D11Query*[QueryFrames];
    private readonly bool[] queryIssued = new bool[QueryFrames];
    private int queryFrame;
#if DEV_TOOLS
    // Opt-in per-pass GPU profiling and intermediate render-target inspection for the headless harness and tests.
    // Compiled out of public releases and zero-overhead unless CollectDetailedPerf is set.
    internal sealed record FrameProfile(double TotalMs, IReadOnlyDictionary<string, double> Passes,
        ulong VsInvocations, ulong PsInvocations, ulong CsInvocations, ulong Primitives, long DrawnInstances, long TotalInstances)
    {
        public double DrawnShare => TotalInstances > 0 ? (double)DrawnInstances / TotalInstances : 0;
    }

    private const int MaxMarks = 128;
    private ID3D11Query*[,]? markQueries;
    private string[,]? markNames;
    private readonly int[] markCount = new int[QueryFrames];
    private int markSlot;
    private int lastQuerySlot = -1;

    internal bool CollectDetailedPerf { get; set; }
    internal Action<FrameProfile>? OnProfile { get; set; }
    internal FrameProfile? LastProfile { get; private set; }
    internal ID3D11Texture2D* SurfaceLightTexture => surfaceLight;
    internal ID3D11Texture2D* OverlaidTexture => overlaid;
    internal ID3D11Texture2D* SceneLumaTexture => sceneLuma;
    internal ID3D11Texture2D* FurResolvedTexture => furResolved;
    internal ID3D11Texture2D* HistoryTexture => historyFlip ? history0 : history1;
    internal ID3D11Texture2D* OwnDepthTexture => ownDepth;
    internal ID3D11Texture2D* MotionTexture => motion;
    internal ID3D11Texture2D* StrandIdTexture => idTarget;
    internal ID3D11Texture2D* HiZTexture => hiZ;
    internal uint LastSampleCount => sampleCount;

    internal void ResetTemporalHistory()
    {
        historyTime = 0;
        keyLightTime = 0;
    }

    internal static void ResetItemHistory(IEnumerable<FurDraw> draws)
    {
        foreach (var d in draws) (d.Buffers.SeenFrame, d.Buffers.SeenDrawn, d.Buffers.LastSkin) = (-2, 0, null);
    }

    private void EnsureMarkQueries()
    {
        if (markQueries != null) return;
        markQueries = new ID3D11Query*[QueryFrames, MaxMarks];
        markNames = new string[QueryFrames, MaxMarks];
        var queryDesc = new D3D11_QUERY_DESC { Query = D3D11_QUERY.D3D11_QUERY_TIMESTAMP };
        for (var i = 0; i < QueryFrames; i++)
            for (var m = 0; m < MaxMarks; m++)
            {
                ID3D11Query* q;
                Check(device->CreateQuery(&queryDesc, &q), "CreateQuery(mark)");
                markQueries[i, m] = q;
            }
    }

    private void Mark(ID3D11DeviceContext* ctx, string name)
    {
        if (!CollectDetailedPerf || markQueries == null || markNames == null) return;
        var n = markCount[markSlot];
        if (n >= MaxMarks) return;
        ctx->End((ID3D11Asynchronous*)markQueries[markSlot, n]);
        markNames[markSlot, n] = name;
        markCount[markSlot] = n + 1;
    }

    /// <summary>Reads the query slot, optionally blocking until the GPU finishes (for deterministic headless benchmarks).</summary>
    private FrameProfile? ReadProfileSlot(ID3D11DeviceContext* ctx, int slot, bool wait)
    {
        if (!queryIssued[slot]) return null;
        var flags = wait ? 0u : (uint)D3D11_ASYNC_GETDATA_FLAG.D3D11_ASYNC_GETDATA_DONOTFLUSH;
        bool Get<T>(ID3D11Query* q, out T data) where T : unmanaged
        {
            T value = default;
            while (true)
            {
                var hr = ctx->GetData((ID3D11Asynchronous*)q, &value, (uint)sizeof(T), flags);
                if (hr.Value == 0) { data = value; return true; }
                if (!wait || hr.Value != 1) { data = default; return false; } // S_FALSE (1) = still busy
                Thread.Yield();
            }
        }
        if (!Get(disjointQueries[slot], out D3D11_QUERY_DATA_TIMESTAMP_DISJOINT disjoint)
            || !Get(startQueries[slot], out ulong start)
            || !Get(endQueries[slot], out ulong end)
            || !Get(statsQueries[slot], out D3D11_QUERY_DATA_PIPELINE_STATISTICS stats)
            || disjoint.Disjoint || disjoint.Frequency == 0)
            return null;

        var passes = new Dictionary<string, double>();
        if (markQueries != null && markNames != null)
        {
            var last = start;
            for (var i = 0; i < markCount[slot]; i++)
            {
                if (!Get(markQueries[slot, i], out ulong t)) return null;
                var ms = t >= last ? (t - last) * 1000.0 / disjoint.Frequency : 0;
                var key = markNames[slot, i];
                passes[key] = passes.GetValueOrDefault(key) + ms;
                last = t;
            }
        }
        long instances = 0;
        D3D11_MAPPED_SUBRESOURCE mapped;
        var mapFlags = wait ? 0u : (uint)D3D11_MAP_FLAG.D3D11_MAP_FLAG_DO_NOT_WAIT;
        if (argsStaging[slot] != null && ctx->Map((ID3D11Resource*)argsStaging[slot], 0, D3D11_MAP_READ, mapFlags, &mapped).SUCCEEDED)
        {
            for (var k = 0; k < argsItems[slot]; k++) instances += ((uint*)mapped.pData)[k * 4 + 1];
            ctx->Unmap((ID3D11Resource*)argsStaging[slot], 0);
        }
        var profile = new FrameProfile((end - start) * 1000.0 / disjoint.Frequency, passes,
            stats.VSInvocations, stats.PSInvocations, stats.CSInvocations, stats.CPrimitives, instances, argsTotal[slot]);
        LastProfile = profile;
        PerfInfo = $"GPU {profile.TotalMs:F2} ms; {profile.VsInvocations / 1e6:F1}M vertices, {profile.PsInvocations / 1e6:F1}M fragments; {profile.DrawnShare * 100.0:F0}% of strands drawn";
        return profile;
    }

    /// <summary>Flushes and reads all pending in-flight query slots in issue order, invoking <see cref="OnProfile"/> for each.</summary>
    internal List<FrameProfile> DrainProfiles(ID3D11DeviceContext* ctx)
    {
        ctx->Flush();
        var list = new List<FrameProfile>();
        var first = queryFrame >= QueryFrames ? queryFrame % QueryFrames : 0;
        var count = Math.Min(queryFrame, QueryFrames);
        for (var i = 0; i < count; i++)
        {
            var slot = (first + i) % QueryFrames;
            if (!queryIssued[slot]) continue;
            if (ReadProfileSlot(ctx, slot, wait: true) is { } p)
            {
                list.Add(p);
                OnProfile?.Invoke(p);
            }
            queryIssued[slot] = false;
        }
        return list;
    }

    /// <summary>Flushes and reads the most recently issued frame's profile.</summary>
    internal FrameProfile? ReadLastProfile(ID3D11DeviceContext* ctx)
    {
        if (lastQuerySlot < 0 || !queryIssued[lastQuerySlot]) return LastProfile;
        ctx->Flush();
        var p = ReadProfileSlot(ctx, lastQuerySlot, wait: true);
        queryIssued[lastQuerySlot] = false;
        return p;
    }
#endif

    /// <summary>GPU time and shader invocations of a recent fur draw (for the settings window and debug results).</summary>
    public string PerfInfo { get; private set; } = "";

    public const int MaxBones = 256;
    public const int MaxMaterials = 4; // fur materials per item: ColorTable0..3, IndexMap0..3, DiffuseMap0..3 in Fur.hlsl
    public const int MaterialTextures = 3 * MaxMaterials;
    internal const int StrandMatrixStride = 8 * 12 + 12; // Fur.hlsl StrandMatrix: 4 x float3, uint3 colour, 4 x float3 (last frame's)
    private const float AssetDensityFraction = 0.10f; // tools/grow_coat_fur.py AMOUNT used for the baked assets, and FurGrower's density

    /// <param name="code">Bytecode per entry point, from <see cref="CompileShaders"/>.</param>
    public Renderer(ID3D11Device* device, IReadOnlyDictionary<string, byte[]> code)
    {
        this.device = device;
        device->AddRef();
        // A failing Create call would otherwise leak the device and everything created before it.
        try { Create(code); }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Create(IReadOnlyDictionary<string, byte[]> code)
    {
        Vertex(code, "VSMain", ref vs);
        Pixel(code, "PSMain", ref ps);
        Vertex(code, "VSUnder", ref vsUnder);
        Pixel(code, "PSUnder", ref psUnder);
        if (code.ContainsKey("VSMainWall")) Vertex(code, "VSMainWall", ref vsWall);
        if (code.ContainsKey("PSMainWall")) Pixel(code, "PSMainWall", ref psWall);
        if (code.ContainsKey("VSUnderWall")) Vertex(code, "VSUnderWall", ref vsUnderWall);
        if (code.ContainsKey("PSUnderWall")) Pixel(code, "PSUnderWall", ref psUnderWall);
        Vertex(code, "VSComposite", ref vsComposite);
        Pixel(code, "PSComposite", ref psComposite);
        Pixel(code, "PSTemporal", ref psTemporal);
        if (code.ContainsKey("PSTemporal1x")) Pixel(code, "PSTemporal1x", ref psTemporal1x);
        Pixel(code, "PSDepth", ref psDepth);
        if (code.ContainsKey("PSDepth1x")) Pixel(code, "PSDepth1x", ref psDepth1x);
        Pixel(code, "PSSceneLuma", ref psSceneLuma);
        Pixel(code, "PSSurfaceLight", ref psSurfaceLight);
        Pixel(code, "PSOverlaid", ref psOverlaid);
        var samplerDesc = new D3D11_SAMPLER_DESC
        {
            Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
            AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP, AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP, AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            MaxLOD = float.MaxValue,
        };
        fixed (ID3D11SamplerState** out_ = &linearClamp) Check(device->CreateSamplerState(&samplerDesc, out_), "CreateSamplerState");
        samplerDesc.AddressU = samplerDesc.AddressV = samplerDesc.AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP; // material UVs can lie outside 0..1
        fixed (ID3D11SamplerState** out_ = &linearWrap) Check(device->CreateSamplerState(&samplerDesc, out_), "CreateSamplerState(wrap)");
        Compute(code, "CSStrandMatrices", ref csStrandMatrices);
        Compute(code, "CSBucketOffsets", ref csBucketOffsets);
        Compute(code, "CSScatter", ref csScatter);
        CreateUavBuffer(2 * 256, ref buckets, ref bucketsUav); // Fur.hlsl DepthBuckets
        Compute(code, "CSHiZFirst", ref csHiZFirst);
        Compute(code, "CSSeen", ref csSeen);
        if (code.ContainsKey("CSSeen1x")) Compute(code, "CSSeen1x", ref csSeen1x);
        Compute(code, "CSHiZDown", ref csHiZDown);
        // 4x is guaranteed for these formats at feature level 11; probe 2x and 8x.
        uint colorLevels, depthLevels;
        supports2x = device->CheckMultisampleQualityLevels(DXGI_FORMAT_R8G8B8A8_UNORM, 2, &colorLevels).SUCCEEDED && colorLevels > 0
            && device->CheckMultisampleQualityLevels(DXGI_FORMAT_D32_FLOAT, 2, &depthLevels).SUCCEEDED && depthLevels > 0;
        sampleCount = device->CheckMultisampleQualityLevels(DXGI_FORMAT_R8G8B8A8_UNORM, 8, &colorLevels).SUCCEEDED && colorLevels > 0
            && device->CheckMultisampleQualityLevels(DXGI_FORMAT_D32_FLOAT, 8, &depthLevels).SUCCEEDED && depthLevels > 0 ? 8u : 4u;
        maxSampleCount = sampleCount;
        supports2xHdr = device->CheckMultisampleQualityLevels(DXGI_FORMAT_R16G16B16A16_FLOAT, 2, &colorLevels).SUCCEEDED && colorLevels > 0
            && device->CheckMultisampleQualityLevels(DXGI_FORMAT_D32_FLOAT, 2, &depthLevels).SUCCEEDED && depthLevels > 0;
        maxSampleCountHdr = device->CheckMultisampleQualityLevels(DXGI_FORMAT_R16G16B16A16_FLOAT, 8, &colorLevels).SUCCEEDED && colorLevels > 0
            && device->CheckMultisampleQualityLevels(DXGI_FORMAT_D32_FLOAT, 8, &depthLevels).SUCCEEDED && depthLevels > 0 ? 8u : 4u;

        var cbDesc = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)((Unsafe.SizeOf<FrameConstants>() + 15) & ~15),
            Usage = D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_CONSTANT_BUFFER,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_WRITE,
        };
        fixed (ID3D11Buffer** out_ = &constants) Check(device->CreateBuffer(&cbDesc, null, out_), "CreateBuffer(constants)");
        CreateStructured(null, 2 * MaxBones * 4, sizeof(Vector4), dynamic: true, ref bones, ref bonesSrv); // this frame's, last frame's

        // Stochastic transparency writes opaque samples into the fur layer (alpha = 1 marks covered samples), so blending is off.
        var blendDesc = new D3D11_BLEND_DESC();
        blendDesc.RenderTarget[0].BlendEnable = false;
        blendDesc.RenderTarget[0].SrcBlend = D3D11_BLEND_ONE;
        blendDesc.RenderTarget[0].DestBlend = D3D11_BLEND_ZERO;
        blendDesc.RenderTarget[0].BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD;
        blendDesc.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND_ONE;
        blendDesc.RenderTarget[0].DestBlendAlpha = D3D11_BLEND_ZERO;
        blendDesc.RenderTarget[0].BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD;
        blendDesc.RenderTarget[0].RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL;
        fixed (ID3D11BlendState** out_ = &blend) Check(device->CreateBlendState(&blendDesc, out_), "CreateBlendState");
        // The resolved layer is premultiplied by coverage: frame = layer + frame * (1 - coverage). The frame's alpha is faded
        // out under the fur: the game leaves it high on bright surfaces (about the red channel), and ReShade's KeepUI skips
        // effects where alpha >= 0.8, so fur over the pale coat went ungraded while fur over the background was graded.
        blendDesc.RenderTarget[0].BlendEnable = true;
        blendDesc.RenderTarget[0].DestBlend = D3D11_BLEND_INV_SRC_ALPHA;
        blendDesc.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND_ZERO;
        blendDesc.RenderTarget[0].DestBlendAlpha = D3D11_BLEND_INV_SRC_ALPHA;
        fixed (ID3D11BlendState** out_ = &compositeBlend) Check(device->CreateBlendState(&blendDesc, out_), "CreateBlendState(composite)");
        // HDR scene buffer composite: premultiplied RGB blend while preserving the scene target's alpha channel untouched.
        blendDesc.RenderTarget[0].DestBlendAlpha = D3D11_BLEND_ONE;
        fixed (ID3D11BlendState** out_ = &compositeBlendHdr) Check(device->CreateBlendState(&blendDesc, out_), "CreateBlendState(composite hdr)");
        // Overlaid: PSOverlaid draws every hidden layer of the item without a depth test; MAX keeps the nearest (1 / depth).
        blendDesc.RenderTarget[0].BlendOp = blendDesc.RenderTarget[0].BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_MAX;
        blendDesc.RenderTarget[0].DestBlend = blendDesc.RenderTarget[0].DestBlendAlpha = D3D11_BLEND_ONE;
        blendDesc.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND_ONE;
        fixed (ID3D11BlendState** out_ = &maxBlend) Check(device->CreateBlendState(&blendDesc, out_), "CreateBlendState(max)");

        var rasterDesc = new D3D11_RASTERIZER_DESC
        {
            FillMode = D3D11_FILL_SOLID,
            CullMode = D3D11_CULL_NONE,
            DepthClipEnable = true,
        };
        fixed (ID3D11RasterizerState** out_ = &raster) Check(device->CreateRasterizerState(&rasterDesc, out_), "CreateRasterizerState");

        for (var i = 0; i < QueryFrames; i++)
        {
            var queryDesc = new D3D11_QUERY_DESC { Query = D3D11_QUERY.D3D11_QUERY_TIMESTAMP_DISJOINT };
            fixed (ID3D11Query** out_ = &disjointQueries[i]) Check(device->CreateQuery(&queryDesc, out_), "CreateQuery(disjoint)");
            queryDesc.Query = D3D11_QUERY.D3D11_QUERY_TIMESTAMP;
            fixed (ID3D11Query** out_ = &startQueries[i]) Check(device->CreateQuery(&queryDesc, out_), "CreateQuery(start)");
            fixed (ID3D11Query** out_ = &endQueries[i]) Check(device->CreateQuery(&queryDesc, out_), "CreateQuery(end)");
            queryDesc.Query = D3D11_QUERY.D3D11_QUERY_PIPELINE_STATISTICS;
            fixed (ID3D11Query** out_ = &statsQueries[i]) Check(device->CreateQuery(&queryDesc, out_), "CreateQuery(statistics)");
        }
    }

    // Results of the queries issued QueryFrames draws ago, if the GPU has them; never waits.
    private void ReadPerf(ID3D11DeviceContext* ctx, int slot)
    {
        if (!queryIssued[slot]) return;
        const uint noFlush = (uint)D3D11_ASYNC_GETDATA_FLAG.D3D11_ASYNC_GETDATA_DONOTFLUSH;
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT disjoint;
        D3D11_QUERY_DATA_PIPELINE_STATISTICS stats;
        ulong start, end;
        if (ctx->GetData((ID3D11Asynchronous*)disjointQueries[slot], &disjoint, (uint)sizeof(D3D11_QUERY_DATA_TIMESTAMP_DISJOINT), noFlush).Value != 0
            || ctx->GetData((ID3D11Asynchronous*)startQueries[slot], &start, sizeof(ulong), noFlush).Value != 0
            || ctx->GetData((ID3D11Asynchronous*)endQueries[slot], &end, sizeof(ulong), noFlush).Value != 0
            || ctx->GetData((ID3D11Asynchronous*)statsQueries[slot], &stats, (uint)sizeof(D3D11_QUERY_DATA_PIPELINE_STATISTICS), noFlush).Value != 0
            || disjoint.Disjoint)
            return;
        var drawnShare = "";
        D3D11_MAPPED_SUBRESOURCE mapped;
        // The copy precedes the queries' end, so it is done; DO_NOT_WAIT anyway.
        if (argsStaging[slot] != null && ctx->Map((ID3D11Resource*)argsStaging[slot], 0, D3D11_MAP_READ, (uint)D3D11_MAP_FLAG.D3D11_MAP_FLAG_DO_NOT_WAIT, &mapped).SUCCEEDED)
        {
            long instances = 0;
            for (var k = 0; k < argsItems[slot]; k++) instances += ((uint*)mapped.pData)[k * 4 + 1];
            ctx->Unmap((ID3D11Resource*)argsStaging[slot], 0);
            drawnShare = $"; {instances * 100.0 / Math.Max(argsTotal[slot], 1):F0}% of strands drawn";
        }
        PerfInfo = $"GPU {(end - start) * 1000.0 / disjoint.Frequency:F2} ms; {stats.VSInvocations / 1e6:F1}M vertices, {stats.PSInvocations / 1e6:F1}M fragments{drawnShare}";
    }

    private void EnsureDrawArgs(int items)
    {
        if (drawArgs != null && drawArgsCapacity >= items) return;
        ReleaseDrawArgs();
        var capacity = Math.Max(items, 16);
        var desc = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(capacity * 16),
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_UNORDERED_ACCESS,
            MiscFlags = (uint)(D3D11_RESOURCE_MISC_DRAWINDIRECT_ARGS | D3D11_RESOURCE_MISC_BUFFER_ALLOW_RAW_VIEWS),
        };
        fixed (ID3D11Buffer** out_ = &drawArgs) Check(device->CreateBuffer(&desc, null, out_), "CreateBuffer(draw arguments)");
        var uavDesc = new D3D11_UNORDERED_ACCESS_VIEW_DESC { Format = DXGI_FORMAT_R32_TYPELESS, ViewDimension = D3D11_UAV_DIMENSION.D3D11_UAV_DIMENSION_BUFFER };
        uavDesc.Buffer.NumElements = (uint)(capacity * 4);
        uavDesc.Buffer.Flags = (uint)D3D11_BUFFER_UAV_FLAG.D3D11_BUFFER_UAV_FLAG_RAW;
        fixed (ID3D11UnorderedAccessView** out_ = &drawArgsUav) Check(device->CreateUnorderedAccessView((ID3D11Resource*)drawArgs, &uavDesc, out_), "CreateUnorderedAccessView(draw arguments)");
        desc = new D3D11_BUFFER_DESC { ByteWidth = desc.ByteWidth, Usage = D3D11_USAGE_STAGING, CPUAccessFlags = (uint)D3D11_CPU_ACCESS_READ };
        for (var i = 0; i < QueryFrames; i++)
        {
            fixed (ID3D11Buffer** out_ = &argsStaging[i]) Check(device->CreateBuffer(&desc, null, out_), "CreateBuffer(draw arguments copy)");
            queryIssued[i] = false; // the copies are new and empty
        }
        drawArgsCapacity = capacity;
    }

    private void ReleaseDrawArgs()
    {
        Release(ref drawArgsUav); Release(ref drawArgs);
        for (var i = 0; i < QueryFrames; i++) Release(ref argsStaging[i]);
        drawArgsCapacity = 0;
    }

    // Builds the Hi-Z of this frame's scene depth and binds it for CSStrandMatrices (t18). False if it can't be made.
    private bool BuildHiZ(ID3D11DeviceContext* ctx, ID3D11ShaderResourceView* sceneDepth, Vector2 depthSize)
    {
        uint dw = (uint)depthSize.X, dh = (uint)depthSize.Y;
        if (dw == 0 || dh == 0) return false;
        // A power of two, so every mip halves exactly and each depth texel p lands in texel p >> (L + 1) of mip L.
        uint w = BitOperations.RoundUpToPowerOf2((dw + 1) / 2), h = BitOperations.RoundUpToPowerOf2((dh + 1) / 2);
        if (hiZ == null || hiZW != w || hiZH != h)
        {
            ReleaseHiZ();
            (hiZW, hiZH) = (w, h);
            var levels = BitOperations.Log2(Math.Max(hiZW, hiZH)) + 1;
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = hiZW, Height = hiZH, MipLevels = (uint)levels, ArraySize = 1, Format = DXGI_FORMAT_R32_FLOAT,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }, Usage = D3D11_USAGE_DEFAULT,
                BindFlags = (uint)(D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS),
            };
            var created = false;
            fixed (ID3D11Texture2D** out_ = &hiZ) created = device->CreateTexture2D(&desc, null, out_).SUCCEEDED;
            if (created) fixed (ID3D11ShaderResourceView** out_ = &hiZSrv) created = device->CreateShaderResourceView((ID3D11Resource*)hiZ, null, out_).SUCCEEDED;
            hiZLevelSrvs = new ID3D11ShaderResourceView*[levels];
            hiZLevelUavs = new ID3D11UnorderedAccessView*[levels];
            for (var l = 0; created && l < levels; l++)
            {
                var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC { Format = DXGI_FORMAT_R32_FLOAT, ViewDimension = D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2D };
                srvDesc.Texture2D.MostDetailedMip = (uint)l;
                srvDesc.Texture2D.MipLevels = 1;
                var uavDesc = new D3D11_UNORDERED_ACCESS_VIEW_DESC { Format = DXGI_FORMAT_R32_FLOAT, ViewDimension = D3D11_UAV_DIMENSION.D3D11_UAV_DIMENSION_TEXTURE2D };
                uavDesc.Texture2D.MipSlice = (uint)l;
                fixed (ID3D11ShaderResourceView** out_ = &hiZLevelSrvs[l]) created = device->CreateShaderResourceView((ID3D11Resource*)hiZ, &srvDesc, out_).SUCCEEDED;
                if (created) fixed (ID3D11UnorderedAccessView** out_ = &hiZLevelUavs[l]) created = device->CreateUnorderedAccessView((ID3D11Resource*)hiZ, &uavDesc, out_).SUCCEEDED;
            }
            if (!created) { ReleaseHiZ(); return false; }
        }
        ctx->CSSetShader(csHiZFirst, null, 0);
        ctx->CSSetShaderResources(3, 1, &sceneDepth);
        for (var l = 0; l < hiZLevelUavs.Length; l++)
        {
            // The mip being written first: binding the one below for reading while it is still the target nulls the view.
            var uav = hiZLevelUavs[l];
            ctx->CSSetUnorderedAccessViews(3, 1, &uav, null);
            if (l == 1) ctx->CSSetShader(csHiZDown, null, 0);
            if (l > 0) { var below = hiZLevelSrvs[l - 1]; ctx->CSSetShaderResources(19, 1, &below); }
            ctx->Dispatch((Math.Max(hiZW >> l, 1u) + 7) / 8, (Math.Max(hiZH >> l, 1u) + 7) / 8, 1);
        }
        ID3D11UnorderedAccessView* noUav = null;
        ID3D11ShaderResourceView* noSrv = null;
        ctx->CSSetUnorderedAccessViews(3, 1, &noUav, null);
        ctx->CSSetShaderResources(19, 1, &noSrv);
        ctx->CSSetShaderResources(3, 1, &noSrv); // the scene depth becomes a depth target later in the frame
        var all = hiZSrv;
        ctx->CSSetShaderResources(18, 1, &all);
        return true;
    }

    private void ReleaseHiZ()
    {
        for (var l = 0; l < hiZLevelSrvs.Length; l++) Release(ref hiZLevelSrvs[l]);
        for (var l = 0; l < hiZLevelUavs.Length; l++) Release(ref hiZLevelUavs[l]);
        hiZLevelSrvs = [];
        hiZLevelUavs = [];
        Release(ref hiZSrv); Release(ref hiZ);
    }

    /// <summary>The GPU side of one fur asset. Render thread only.</summary>
    internal sealed class FurBuffers : IDisposable
    {
        public ID3D11Buffer* Points, Skins, StrandSurfaces, MeshVertices, MeshSurfaces, MeshSkins, MeshIndices, StrandMatrices, VisibleStrands;
        public ID3D11ShaderResourceView* PointsSrv, SkinsSrv, StrandSurfacesSrv, MeshVerticesSrv, MeshSurfacesSrv, MeshSkinsSrv, StrandMatricesSrv, VisibleStrandsSrv;
        public ID3D11UnorderedAccessView* StrandMatricesUav, VisibleStrandsUav, StrandKeysUav;
        public ID3D11Buffer* StrandKeys;
        public Matrix4x4[]? LastSkin; // the skin palette drawn last frame
        public ID3D11Buffer* LastSeen; // per strand: whether it won a fur sample or wasn't tested, in the frame drawn at SeenFrame
        public ID3D11ShaderResourceView* LastSeenSrv;
        public long SeenFrame = -2;
        public uint SeenDrawn; // the strands drawn then (DrawnStrands): the rest weren't tested
        public int StrandCount;
        public uint MeshIndexCount;
        public float DensityScale = 1f; // FurAsset.DensityScale: strands grown / strands the item's area wanted

        public void Dispose()
        {
            Release(ref PointsSrv); Release(ref Points);
            Release(ref SkinsSrv); Release(ref Skins);
            Release(ref StrandSurfacesSrv); Release(ref StrandSurfaces);
            Release(ref MeshVerticesSrv); Release(ref MeshVertices);
            Release(ref MeshSurfacesSrv); Release(ref MeshSurfaces);
            Release(ref MeshSkinsSrv); Release(ref MeshSkins);
            Release(ref MeshIndices);
            Release(ref StrandMatricesUav); Release(ref StrandMatricesSrv); Release(ref StrandMatrices);
            Release(ref VisibleStrandsUav); Release(ref VisibleStrandsSrv); Release(ref VisibleStrands);
            Release(ref StrandKeysUav); Release(ref StrandKeys);
            Release(ref LastSeenSrv); Release(ref LastSeen);
        }
    }

    public FurBuffers CreateBuffers(FurAsset asset)
    {
        var b = new FurBuffers { StrandCount = asset.StrandCount, MeshIndexCount = (uint)asset.MeshIndices.Length, DensityScale = asset.DensityScale };
        try
        {
            fixed (StrandPoint* p = asset.Points)
                CreateStructured(p, asset.Points.Length, sizeof(StrandPoint), dynamic: false, ref b.Points, ref b.PointsSrv);
            fixed (StrandSkin* p = asset.Skins)
                CreateStructured(p, asset.Skins.Length, sizeof(StrandSkin), dynamic: false, ref b.Skins, ref b.SkinsSrv);
            fixed (StrandSurface* p = asset.StrandSurfaces)
                CreateStructured(p, asset.StrandSurfaces.Length, sizeof(StrandSurface), dynamic: false, ref b.StrandSurfaces, ref b.StrandSurfacesSrv);
            var matricesDesc = new D3D11_BUFFER_DESC
            {
                ByteWidth = checked((uint)(asset.StrandCount * StrandMatrixStride)),
                Usage = D3D11_USAGE_DEFAULT,
                BindFlags = (uint)(D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS),
                MiscFlags = (uint)D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
                StructureByteStride = StrandMatrixStride,
            };
            fixed (ID3D11Buffer** out_ = &b.StrandMatrices) Check(device->CreateBuffer(&matricesDesc, null, out_), "CreateBuffer(strand matrices)");
            fixed (ID3D11ShaderResourceView** out_ = &b.StrandMatricesSrv)
                Check(device->CreateShaderResourceView((ID3D11Resource*)b.StrandMatrices, null, out_), "CreateShaderResourceView(strand matrices)");
            fixed (ID3D11UnorderedAccessView** out_ = &b.StrandMatricesUav)
                Check(device->CreateUnorderedAccessView((ID3D11Resource*)b.StrandMatrices, null, out_), "CreateUnorderedAccessView(strand matrices)");
            matricesDesc.ByteWidth = checked((uint)(asset.StrandCount * sizeof(uint)));
            matricesDesc.StructureByteStride = sizeof(uint);
            fixed (ID3D11Buffer** out_ = &b.VisibleStrands) Check(device->CreateBuffer(&matricesDesc, null, out_), "CreateBuffer(visible strands)");
            fixed (ID3D11ShaderResourceView** out_ = &b.VisibleStrandsSrv)
                Check(device->CreateShaderResourceView((ID3D11Resource*)b.VisibleStrands, null, out_), "CreateShaderResourceView(visible strands)");
            fixed (ID3D11UnorderedAccessView** out_ = &b.VisibleStrandsUav)
                Check(device->CreateUnorderedAccessView((ID3D11Resource*)b.VisibleStrands, null, out_), "CreateUnorderedAccessView(visible strands)");
            CreateUavBuffer(asset.StrandCount, ref b.StrandKeys, ref b.StrandKeysUav);
            matricesDesc.BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE; // a copy target (see Draw), read by CSStrandMatrices
            fixed (ID3D11Buffer** out_ = &b.LastSeen) Check(device->CreateBuffer(&matricesDesc, null, out_), "CreateBuffer(last seen)");
            fixed (ID3D11ShaderResourceView** out_ = &b.LastSeenSrv)
                Check(device->CreateShaderResourceView((ID3D11Resource*)b.LastSeen, null, out_), "CreateShaderResourceView(last seen)");
            if (asset.MeshIndices.Length > 0)
            {
                fixed (MeshVertex* p = asset.MeshVertices)
                    CreateStructured(p, asset.MeshVertices.Length, sizeof(MeshVertex), dynamic: false, ref b.MeshVertices, ref b.MeshVerticesSrv);
                fixed (StrandSurface* p = asset.MeshSurfaces)
                    CreateStructured(p, asset.MeshSurfaces.Length, sizeof(StrandSurface), dynamic: false, ref b.MeshSurfaces, ref b.MeshSurfacesSrv);
                fixed (StrandSkin* p = asset.MeshSkins)
                    CreateStructured(p, asset.MeshSkins.Length, sizeof(StrandSkin), dynamic: false, ref b.MeshSkins, ref b.MeshSkinsSrv);
                fixed (uint* p = asset.MeshIndices)
                {
                    var desc = new D3D11_BUFFER_DESC
                    {
                        ByteWidth = checked((uint)(asset.MeshIndices.Length * sizeof(uint))),
                        Usage = D3D11_USAGE_IMMUTABLE,
                        BindFlags = (uint)D3D11_BIND_INDEX_BUFFER,
                    };
                    var init = new D3D11_SUBRESOURCE_DATA { pSysMem = p };
                    fixed (ID3D11Buffer** out_ = &b.MeshIndices) Check(device->CreateBuffer(&desc, &init, out_), "CreateBuffer(indices)");
                }
            }
            return b;
        }
        catch
        {
            b.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Row 0 diffuse of a material's live colour table (dye applied), for the log: the shaders read it themselves. Calls
    /// <paramref name="done"/> on the render thread a few frames later (null if it can't be read): mapping the copy at once
    /// waited for the GPU, 7-24 ms per item on a dye change.
    /// </summary>
    public void ReadTableDiffuse(ID3D11DeviceContext* ctx, ID3D11ShaderResourceView* view, Action<Vector3?> done)
    {
        ID3D11Resource* resource;
        view->GetResource(&resource);
        D3D11_TEXTURE2D_DESC desc;
        ((ID3D11Texture2D*)resource)->GetDesc(&desc);
        ID3D11Texture2D* staging = null;
        if (desc.Format == DXGI_FORMAT_R16G16B16A16_FLOAT)
        {
            desc.Width = desc.Height = desc.MipLevels = desc.ArraySize = 1;
            desc.SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 };
            desc.Usage = D3D11_USAGE_STAGING;
            desc.BindFlags = 0;
            desc.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_READ;
            desc.MiscFlags = 0;
            if (device->CreateTexture2D(&desc, null, &staging).FAILED) staging = null;
        }
        if (staging != null)
        {
            var box = new D3D11_BOX { right = 1, bottom = 1, back = 1 };
            ctx->CopySubresourceRegion((ID3D11Resource*)staging, 0, 0, 0, 0, resource, 0, &box);
            tableReads.Add(((nint)staging, done));
        }
        resource->Release();
        if (staging == null) done(null);
    }

    private readonly List<(nint Staging, Action<Vector3?> Done)> tableReads = [];

    // The table copies the GPU has made by now.
    private void FinishTableReads(ID3D11DeviceContext* ctx)
    {
        for (var i = tableReads.Count - 1; i >= 0; i--)
        {
            var (staging, done) = tableReads[i];
            D3D11_MAPPED_SUBRESOURCE mapped;
            var hr = ctx->Map((ID3D11Resource*)staging, 0, D3D11_MAP_READ, (uint)D3D11_MAP_FLAG.D3D11_MAP_FLAG_DO_NOT_WAIT, &mapped);
            if (hr == DXGI.DXGI_ERROR_WAS_STILL_DRAWING) continue;
            Vector3? diffuse = null;
            if (hr.SUCCEEDED)
            {
                var texel = (Half*)mapped.pData;
                diffuse = new Vector3((float)texel[0], (float)texel[1], (float)texel[2]);
                ctx->Unmap((ID3D11Resource*)staging, 0);
            }
            ((ID3D11Texture2D*)staging)->Release();
            tableReads.RemoveAt(i);
            done(diffuse);
        }
    }

    /// <summary>Whether <see cref="CreateBuffers"/> may run off the render thread (the device isn't single-threaded).</summary>
    public bool FreeThreaded => (device->GetCreationFlags() & (uint)D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_SINGLETHREADED) == 0;

    /// <summary>A texture view's size, format and mips (for the log).</summary>
    public static string Describe(ID3D11ShaderResourceView* view)
    {
        D3D11_SHADER_RESOURCE_VIEW_DESC desc;
        view->GetDesc(&desc);
        ID3D11Resource* resource;
        view->GetResource(&resource);
        D3D11_TEXTURE2D_DESC tex;
        ((ID3D11Texture2D*)resource)->GetDesc(&tex);
        resource->Release();
        return $"{tex.Width}x{tex.Height} {desc.Format}, {desc.Texture2D.MipLevels} mips";
    }

    /// <summary>Back buffer, depth mode and camera of the last draw (for the debug log).</summary>
    public string LastDrawInfo { get; private set; } = "";

    /// <summary>The key light the last draw used, after easing: what a replay passes as its game light.</summary>
    public Vector3 KeyLight => keyLight;

    /// <summary>The next draw's FrameIndex (it picks which hidden strands are retested): a replay capture saves it, a replay sets it.</summary>
    internal uint FrameIndex { get => frameIndex; set => frameIndex = value; }

    /// <summary>Draws each item's <see cref="FurDraw.Density"/> of its strands.</summary>
    /// <param name="depthSize">The part of the scene depth and GBuffer 2 the game rendered, from the top left: smaller than their textures
    /// with dynamic resolution or an upscaler. An HDR target is rendered at the same size, an LDR one always in full.</param>
    /// <param name="sceneAlbedo">GBuffer 2, see <see cref="GameInterop.GetSceneAlbedo"/>; without it SceneLit can't tell other surfaces from the item.</param>
    /// <param name="gameLight">The game's sun or moon (<see cref="GameInterop.KeyLightDirection"/>), null for the configured direction. A
    /// parameter so the renderer reads no game memory and can replay captured frames offline (FurRenderer.Tests ReplayTests).</param>
    public void Draw(ID3D11DeviceContext* ctx, ID3D11Texture2D* backBuffer, ID3D11ShaderResourceView* sceneDepth, ID3D11ShaderResourceView* sceneAlbedo,
        Vector2 depthSize, List<FurDraw> draws, Matrix4x4 view, Matrix4x4 proj, Vector2 jitter, Vector3? gameLight, int childCount, Configuration cfg,
        bool skipTemporal = false)
    {
        FinishTableReads(ctx);
        if (draws.Count == 0) return;
        D3D11_TEXTURE2D_DESC bbDesc;
        backBuffer->GetDesc(&bbDesc);
        var isHdrTarget = bbDesc.Format is DXGI_FORMAT_R16G16B16A16_FLOAT or DXGI_FORMAT_R11G11B10_FLOAT;
        var (width, height) = isHdrTarget && depthSize.X > 0 && depthSize.Y > 0
            ? (Math.Min((uint)depthSize.X, bbDesc.Width), Math.Min((uint)depthSize.Y, bbDesc.Height))
            : (bbDesc.Width, bbDesc.Height);
        if (lastSize != (width, height)) (lastSize, historyTime) = ((width, height), 0); // the last frame's pixels are elsewhere
        var samples = ResolveSampleCount(cfg.EffectiveMsaaSamples(), isHdrTarget);
        if (samples != sampleCount || isHdrTarget != ownTargetHdr) (sampleCount, ownDepthW) = (samples, 0); // remakes the fur targets
        EnsureTargets(bbDesc, isHdrTarget);
        var reverse = IsReverseZ(proj);
        EnsureDepthState(reverse);
        if (cfg.SceneLighting > 0 && EnsureSceneCopy(bbDesc))
            ctx->CopyResource((ID3D11Resource*)sceneCopy, (ID3D11Resource*)backBuffer);

        // Constants
        Matrix4x4.Invert(view, out var invView);
        var lightTarget = gameLight ?? (cfg.LightDirection.LengthSquared() > 0 ? Vector3.Normalize(cfg.LightDirection) : Vector3.UnitY);
        // Eased over about a second: the game's light jumps between moon and sun at 06:00 and 18:00, and the fur would pop.
        var now = Stopwatch.GetTimestamp();
        var step = keyLightTime != 0 ? 1f - MathF.Exp(-3f * (float)Stopwatch.GetElapsedTime(keyLightTime, now).TotalSeconds) : 1f;
        var eased = keyLightTime != 0 && Vector3.DistanceSquared(keyLight, lightTarget) >= 1e-12f ? Vector3.Lerp(keyLight, lightTarget, step) : lightTarget;
        (keyLight, keyLightTime) = (eased.LengthSquared() > 1e-6f ? Vector3.Normalize(eased) : lightTarget, now);
        var light = keyLight;
        var autoUv = new Vector2(depthSize.X / width, depthSize.Y / height);
        var isWall = cfg.Style == FurStyle.WallFur && vsWall != null && psWall != null && vsUnderWall != null && psUnderWall != null;
        var wallPileScale = Math.Clamp(cfg.WallPileScale, 0.05f, 1.0f);
        var fc = new FrameConstants
        {
            ViewProj = view * proj,
            LastViewProj = historyTime != 0 ? lastViewProj : view * proj,
            Proj = proj,
            CameraPos = invView.Translation,
            MinPixelWidth = cfg.MinPixelWidth,
            ViewportSize = new Vector2(width, height),
            SceneJitter = new Vector2(jitter.X * width * 0.5f, -jitter.Y * height * 0.5f), // clip space -> pixels (y down)
            FurStyle = (isWall ? 1u : 0u) | (isHdrTarget ? 2u : 0u),
            WallPileScale = wallPileScale,
            SurfaceLightWidth = SurfaceLightSide(bbDesc.Width),
            SurfaceLightHeight = SurfaceLightSide(bbDesc.Height),
            DepthUvScale = autoUv,
            LightDir = light,
            LightIntensity = cfg.LightIntensity,
            BaseColor = cfg.BaseColor, // RecolorUndyed is per item: BindMaterials
            // Without a recent result (none yet, resized, or the fur not drawn for a while), or when the game's own TAA/upscaler
            // resolves jittered HDR fur downstream, start from this frame without Catmull-Rom feedback blending.
            TemporalBlend = !skipTemporal && historyTime != 0 && (IgnoreHistoryTimeout || Stopwatch.GetElapsedTime(historyTime).TotalSeconds < 0.5) ? 1f - Math.Clamp(cfg.TemporalSmoothing, 0f, 0.9f) : 1f,
            RootDarken = cfg.RootDarken,
            UndercoatDarken = cfg.UndercoatDarken,
            AmbientColor = cfg.AmbientColor,
            Opacity = cfg.Opacity,
            // In Wall Fur mode, LengthScale feeds SceneLit's strand reach and HideBuried's thickness (0.05 * LengthScale ≈ 0.30 * WallPileScale).
            LengthScale = isWall ? Math.Clamp(wallPileScale * 6.0f, 0.2f, 6.0f) : cfg.LengthScale,
            WidthScale = cfg.WidthScale,
            DepthBiasMeters = cfg.DepthBiasMeters,
            Specular = cfg.Specular,
            FadeStart = Math.Clamp(cfg.FadeStart, 0f, 0.99f),
            OutputGamma = Math.Max(cfg.OutputGamma, 0.1f),
            HueJitter = cfg.HueJitter,
            FrameIndex = frameIndex++,
            UseSceneDepth = cfg.UseSceneDepth && sceneDepth != null ? 1u : 0u,
            HideBuried = cfg.HideBuriedStrands ? 1u : 0u,
            SceneSmoothing = Math.Clamp(cfg.SceneSmoothing, 0f, 1f),
            TemporalDither = cfg.TemporalDither ? 1u : 0u,
            DebugSolid = cfg.DebugSolid ? 1u : 0u,
            Gravity = cfg.Gravity,
            SurfaceLighting = cfg.SurfaceLighting,
            SceneLighting = cfg.SceneLighting,
            SceneGain = cfg.SceneGain,
            HasSceneColor = sceneCopySrv != null && cfg.SceneLighting > 0 ? 1u : 0u,
            Exposure = cfg.Exposure,
            AgxToneMap = Math.Clamp(cfg.AgxToneMap, 0f, 1f),
            ChildCount = (uint)Math.Clamp(childCount, 1, 16),
            ChildSpread = cfg.ChildSpread,
            Absorption = cfg.Absorption,
            FacingDepth = cfg.FacingDepthEnabled ? cfg.FacingDepth : 0f,
            SampleCount = sampleCount,
        };
        LastDrawInfo = $"backbuffer {bbDesc.Width}x{bbDesc.Height} {bbDesc.Format}; reverseZ(proj) {reverse}; sceneDepth {(fc.UseSceneDepth != 0 ? "on" : "off")}";
        Upload(ctx, (ID3D11Resource*)constants, &fc, sizeof(FrameConstants));

        using var saved = new SavedState(ctx);
        var querySlot = queryFrame++ % QueryFrames;
#if DEV_TOOLS
        if (CollectDetailedPerf)
        {
            EnsureMarkQueries();
            if (queryIssued[querySlot] && ReadProfileSlot(ctx, querySlot, wait: OnProfile != null) is { } prof)
                OnProfile?.Invoke(prof);
            (markSlot, markCount[querySlot]) = (querySlot, 0);
        }
        else
#endif
        ReadPerf(ctx, querySlot);
        ctx->Begin((ID3D11Asynchronous*)disjointQueries[querySlot]);
        ctx->End((ID3D11Asynchronous*)startQueries[querySlot]);
        ctx->Begin((ID3D11Asynchronous*)statsQueries[querySlot]);
        var transparent = stackalloc float[4];
        ctx->ClearRenderTargetView(furColorRtv, transparent);
        ctx->ClearRenderTargetView(motionRtv, transparent);
        ctx->ClearDepthStencilView(ownDepthDsv, (uint)D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH, reverse ? 0f : 1f, 0);
        // Seen-strand feedback (see LastSeen in Fur.hlsl): which strands won a fur layer sample, for leaving out fur hidden by fur.
        var feedback = cfg.CullHiddenStrands;
        var seenBases = stackalloc uint[draws.Count];
        for (var d = 1; d < draws.Count; d++) seenBases[d] = seenBases[d - 1] + (uint)draws[d - 1].Buffers.StrandCount;
        if (feedback)
        {
            EnsureSeen(bbDesc, seenBases[draws.Count - 1] + (uint)draws[^1].Buffers.StrandCount);
            ctx->ClearRenderTargetView(idRtv, transparent);
            var none = stackalloc uint[4];
            ctx->ClearUnorderedAccessViewUint(seenNowUav, none);
        }
#if DEV_TOOLS
        Mark(ctx, "clear");
#endif
        var furRtvCount = feedback ? 3u : 2u;
        var furRtvs = stackalloc ID3D11RenderTargetView*[3] { furColorRtv, motionRtv, feedback ? idRtv : null };
        ctx->OMSetRenderTargets(furRtvCount, furRtvs, ownDepthDsv);
        var viewport = new D3D11_VIEWPORT { Width = width, Height = height, MaxDepth = 1 };
        ctx->RSSetViewports(1, &viewport);
        ctx->RSSetState(raster);
        var blendFactor = stackalloc float[4];
        ctx->OMSetBlendState(blend, blendFactor, 0xFFFFFFFF);
        ctx->OMSetDepthStencilState(depthState, 0);
        ctx->IASetInputLayout(null);
        ctx->GSSetShader(null, null, 0); // a geometry or tessellation stage left bound would run on the fur draws
        ctx->HSSetShader(null, null, 0);
        ctx->DSSetShader(null, null, 0);
        var cb = constants;
        ctx->VSSetConstantBuffers(0, 1, &cb);
        ctx->PSSetConstantBuffers(0, 1, &cb);
        ctx->CSSetConstantBuffers(0, 1, &cb);
        var wrap = linearWrap; // SurfaceColor
        ctx->CSSetSamplers(1, 1, &wrap);
        ctx->PSSetSamplers(1, 1, &wrap);
        if (fc.HasSceneColor != 0)
        {
            ctx->PSSetShaderResources(29, 1, &sceneAlbedo); // SceneLit and PSSurfaceLight
            ctx->VSSetShaderResources(29, 1, &sceneAlbedo); // VSMain's SceneLit at strand roots
            // Before the fur pass binds the result for reading.
            var lumaRtv = sceneLumaRtv;
            ctx->OMSetRenderTargets(1, &lumaRtv, null);
            ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            ctx->VSSetShader(vsComposite, null, 0);
            ctx->PSSetShader(psSceneLuma, null, 0);
            ctx->PSSetShaderResources(3, 1, &sceneDepth);
            var copy = sceneCopySrv;
            ctx->PSSetShaderResources(10, 1, &copy);
            ctx->Draw(3, 0);
#if DEV_TOOLS
            Mark(ctx, "luma");
#endif
            if (fc.UseSceneDepth != 0)
            {
                var lightViewport = viewport;
                lightViewport.Width = fc.SurfaceLightWidth;
                lightViewport.Height = fc.SurfaceLightHeight;
                ctx->RSSetViewports(1, &lightViewport);
                ctx->VSSetShader(vsUnder, null, 0);
                var boneSrv = bonesSrv;
                ctx->VSSetShaderResources(2, 1, &boneSrv);
                var meshSrvs = stackalloc ID3D11ShaderResourceView*[2];
                // The light on the items' surfaces, then where those surfaces lie under something (PSOverlaid reads the first).
                for (var pass = 0; pass < 2; pass++)
                {
                    var rtv = pass == 0 ? surfaceLightRtv : overlaidRtv;
                    ctx->OMSetRenderTargets(1, &rtv, null);
                    ctx->ClearRenderTargetView(rtv, transparent);
                    ctx->PSSetShader(pass == 0 ? psSurfaceLight : psOverlaid, null, 0);
                    ctx->OMSetBlendState(pass == 0 ? blend : maxBlend, blendFactor, 0xFFFFFFFF);
                    // Bound after the target: before it SceneLuma was still the target, and D3D nulls a view of a bound target.
                    var luma = sceneLumaSrv;
                    ctx->PSSetShaderResources(4, 1, &luma);
                    if (pass == 1)
                    {
                        var lightSrv0 = surfaceLightSrv;
                        ctx->PSSetShaderResources(11, 1, &lightSrv0);
                    }
                    foreach (var draw in draws)
                    {
                        var item = draw.Buffers;
                        if (item.MeshIndices == null) continue;
                        if (pass == 0) // PSOverlaid reads neither, and VSUnder no per-item constant
                        {
                            BindMaterials(ctx, draw, ref fc); // PSSurfaceLight leaves out other surfaces by the item's colour
                            Upload(ctx, (ID3D11Resource*)constants, &fc, sizeof(FrameConstants));
                        }
                        UploadBones(ctx, draw);
                        meshSrvs[0] = item.MeshVerticesSrv;
                        meshSrvs[1] = item.MeshSkinsSrv;
                        ctx->VSSetShaderResources(5, 2, meshSrvs);
                        var meshSurfaces = item.MeshSurfacesSrv;
                        ctx->VSSetShaderResources(20, 1, &meshSurfaces);
                        ctx->IASetIndexBuffer(item.MeshIndices, DXGI_FORMAT_R32_UINT, 0);
                        ctx->DrawIndexed(item.MeshIndexCount, 0, 0);
                    }
#if DEV_TOOLS
                    Mark(ctx, pass == 0 ? "surfaceLight" : "overlaid");
#endif
                }
                ctx->RSSetViewports(1, &viewport);
                ctx->OMSetBlendState(blend, blendFactor, 0xFFFFFFFF);
                ctx->OMSetRenderTargets(furRtvCount, furRtvs, ownDepthDsv); // or the maps can't be read: D3D nulls a view of a bound target
                ID3D11ShaderResourceView* unbound = null;
                ctx->PSSetShaderResources(11, 1, &unbound); // PSOverlaid's input, not left bound while GenerateMips writes the mips
                ctx->GenerateMips(surfaceLightSrv);
#if DEV_TOOLS
                Mark(ctx, "surfaceLight");
#endif
                ctx->GenerateMips(overlaidSrv);
#if DEV_TOOLS
                Mark(ctx, "overlaid");
#endif
                var lightSrv = surfaceLightSrv;
                ctx->PSSetShaderResources(11, 1, &lightSrv);
                ctx->VSSetShaderResources(11, 1, &lightSrv); // VSMain reads the light at strand roots
                var overlaidView = overlaidSrv;
                ctx->PSSetShaderResources(32, 1, &overlaidView);
                ctx->VSSetShaderResources(32, 1, &overlaidView);
                var sampler = linearClamp;
                ctx->PSSetSamplers(0, 1, &sampler);
                ctx->VSSetSamplers(0, 1, &sampler);
            }
            else ctx->OMSetRenderTargets(furRtvCount, furRtvs, ownDepthDsv);
        }
        var psSrvs = stackalloc ID3D11ShaderResourceView*[2] { sceneDepth, sceneLumaSrv };
        ctx->PSSetShaderResources(3, 2, psSrvs);

        // Culling: each item has a draw argument, starting at 8 vertices and no instances; CSBucketOffsets stores how many it keeps.
        EnsureDrawArgs(draws.Count);
        var args = stackalloc uint[draws.Count * 4];
        for (var k = 0; k < draws.Count; k++) (args[k * 4], args[k * 4 + 1], args[k * 4 + 2], args[k * 4 + 3]) = (8, 0, 0, 0);
        var argsBox = new D3D11_BOX { right = (uint)(draws.Count * 16), bottom = 1, back = 1 };
        ctx->UpdateSubresource((ID3D11Resource*)drawArgs, 0, &argsBox, args, 0, 0);
        fc.CullFlags = cfg.CullHiddenStrands ? 1u : 0u;
        if (fc.CullFlags != 0 && fc.UseSceneDepth != 0 && BuildHiZ(ctx, sceneDepth, depthSize))
            (fc.CullFlags, fc.HiZWidth, fc.HiZHeight, fc.HiZLevels) = (3u, hiZW, hiZH, (uint)hiZLevelUavs.Length);
        if (feedback) fc.CullFlags |= 4u;
#if DEV_TOOLS
        Mark(ctx, "hiZ");
#endif
        long strandInstances = 0;

        var csSrvs = stackalloc ID3D11ShaderResourceView*[3];
        var csUavs = stackalloc ID3D11UnorderedAccessView*[8];
        var zeros = stackalloc uint[4];
        var vsSrvs = stackalloc ID3D11ShaderResourceView*[7];
        ctx->CSSetShader(csStrandMatrices, null, 0);
        for (var d = 0; d < draws.Count; d++)
        {
            var draw = draws[d];
            var item = draw.Buffers;
            var drawn = (uint)(item.StrandCount * Math.Clamp(draw.Density, 0f, 1f));
            if (drawn == 0) continue;
            var argsAt = (uint)(d * 16);
            (fc.DrawnStrands, fc.ArgsOffset, fc.SeenBase) = (drawn, argsAt, seenBases[d]);
            // Without last frame's flags (a new item, or not drawn last frame) every strand in view is drawn.
            fc.SeenDrawn = item.SeenFrame + 1 == fc.FrameIndex ? item.SeenDrawn : 0;
            if (feedback) (item.SeenFrame, item.SeenDrawn) = (fc.FrameIndex, drawn);
            strandInstances += drawn * fc.ChildCount;
            BindMaterials(ctx, draw, ref fc);
            // Assets hold 10% of the reference strand density (Interpolate amount 0.10); thicken coverage by the shortfall so
            // silhouettes stay as solid as the reference instead of showing the background between strands. An item thinned to
            // the strand cap (DensityScale < 1) is short by that much more.
            fc.CoverageScale = Math.Max(1f, item.StrandCount / (AssetDensityFraction * drawn * item.DensityScale * fc.ChildCount));
            Upload(ctx, (ID3D11Resource*)constants, &fc, sizeof(FrameConstants));
            UploadBones(ctx, draw);

            csSrvs[0] = item.PointsSrv;
            csSrvs[1] = item.SkinsSrv;
            csSrvs[2] = bonesSrv;
            ctx->CSSetShaderResources(0, 3, csSrvs);
            csUavs[0] = item.StrandMatricesUav;
            csUavs[1] = drawArgsUav;
            csUavs[2] = item.VisibleStrandsUav;
            csUavs[3] = null;
            csUavs[4] = item.StrandKeysUav;
            csUavs[5] = bucketsUav;
            csUavs[6] = null;
            csUavs[7] = feedback ? seenNowUav : null;
            ctx->ClearUnorderedAccessViewUint(bucketsUav, zeros);
            ctx->CSSetUnorderedAccessViews(0, 8, csUavs, null);
            var lastSeen = item.LastSeenSrv;
            ctx->CSSetShaderResources(35, 1, &lastSeen);
            ctx->Dispatch((drawn + 63) / 64, 1, 1);
            ctx->CSSetShader(csBucketOffsets, null, 0);
            ctx->Dispatch(1, 1, 1);
            ctx->CSSetShader(csScatter, null, 0);
            ctx->Dispatch((drawn + 63) / 64, 1, 1);
            ctx->CSSetShader(csStrandMatrices, null, 0);
#if DEV_TOOLS
            Mark(ctx, "cs");
#endif
            for (var u = 0; u < 8; u++) csUavs[u] = null;
            ctx->CSSetUnorderedAccessViews(0, 8, csUavs, null); // or the VS can't read them and the draw can't take its arguments

            vsSrvs[0] = item.PointsSrv;
            vsSrvs[1] = null;
            vsSrvs[2] = bonesSrv;
            vsSrvs[3] = sceneDepth;   // VSMain: the light at strand roots
            vsSrvs[4] = sceneLumaSrv;
            vsSrvs[5] = item.MeshVerticesSrv;
            vsSrvs[6] = item.MeshSkinsSrv;
            ctx->VSSetShaderResources(0, 7, vsSrvs);
            var matrices = item.StrandMatricesSrv;
            ctx->VSSetShaderResources(9, 1, &matrices);
            var visible = item.VisibleStrandsSrv;
            ctx->VSSetShaderResources(17, 1, &visible);
            var meshSurfaces = item.MeshSurfacesSrv;
            ctx->VSSetShaderResources(20, 1, &meshSurfaces);
            // Undercoat first so strands depth-test against it; left out when checking strand placement.
#if DEV_TOOLS
            if (item.MeshIndices != null && !cfg.DebugSolid)
#else
            if (item.MeshIndices != null)
#endif
            {
                ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
                ctx->IASetIndexBuffer(item.MeshIndices, DXGI_FORMAT_R32_UINT, 0);
                ctx->VSSetShader(isWall ? vsUnderWall : vsUnder, null, 0);
                ctx->PSSetShader(isWall ? psUnderWall : psUnder, null, 0);
                ctx->DrawIndexed(item.MeshIndexCount, 0, 0);
#if DEV_TOOLS
                Mark(ctx, "undercoat");
#endif
            }
            ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
            ctx->VSSetShader(isWall ? vsWall : vs, null, 0);
            ctx->PSSetShader(isWall ? psWall : ps, null, 0);
            ctx->DrawInstancedIndirect(drawArgs, argsAt);
#if DEV_TOOLS
            Mark(ctx, "strands");
#endif
        }
        if (feedback)
        {
            ctx->OMSetRenderTargets(2, furRtvs, ownDepthDsv); // the id target is read below
            var ids = idSrv;
            ctx->CSSetShaderResources(34, 1, &ids);
            var seenUav = seenNowUav;
            ctx->CSSetUnorderedAccessViews(7, 1, &seenUav, null);
            ctx->CSSetShader(sampleCount == 1 && csSeen1x != null ? csSeen1x : csSeen, null, 0);
            ctx->Dispatch((width + 7) / 8, (height + 7) / 8, 1);
            ids = null;
            ctx->CSSetShaderResources(34, 1, &ids);
            ctx->CSSetShaderResources(35, 1, &ids);
            seenUav = null;
            ctx->CSSetUnorderedAccessViews(7, 1, &seenUav, null);
            for (var d = 0; d < draws.Count; d++)
            {
                var item = draws[d].Buffers;
                if (item.SeenFrame != fc.FrameIndex) continue; // not drawn
                var box = new D3D11_BOX { left = seenBases[d] * 4, right = (seenBases[d] + (uint)item.StrandCount) * 4, bottom = 1, back = 1 };
                ctx->CopySubresourceRegion((ID3D11Resource*)item.LastSeen, 0, 0, 0, 0, (ID3D11Resource*)seenNow, 0, &box);
            }
#if DEV_TOOLS
            Mark(ctx, "seen");
#endif
        }
        foreach (var draw in draws) draw.Buffers.LastSkin = draw.Skin;
        ctx->CopyResource((ID3D11Resource*)argsStaging[querySlot], (ID3D11Resource*)drawArgs);
        (argsItems[querySlot], argsTotal[querySlot]) = (draws.Count, strandInstances);

        // Resolve the fur layer (or copy when MSAA is off), blend it with the last frames' (PSTemporal) and that over the frame.
        var layerFormat = isHdrTarget ? DXGI_FORMAT_R16G16B16A16_FLOAT : DXGI_FORMAT_R8G8B8A8_UNORM;
        if (sampleCount > 1)
            ctx->ResolveSubresource((ID3D11Resource*)furResolved, 0, (ID3D11Resource*)furColor, 0, layerFormat);
        else
            ctx->CopyResource((ID3D11Resource*)furResolved, (ID3D11Resource*)furColor);
#if DEV_TOOLS
        Mark(ctx, "resolve");
#endif
        var historyRtv = historyFlip ? historyRtv1 : historyRtv0;
        var historySrv = historyFlip ? historySrv1 : historySrv0;
        var lastSrv = historyFlip ? historySrv0 : historySrv1;
        historyFlip = !historyFlip;
        historyTime = skipTemporal ? 0 : Stopwatch.GetTimestamp();
        lastViewProj = fc.ViewProj;
        ctx->OMSetRenderTargets(1, &historyRtv, null);
        ctx->OMSetBlendState(blend, blendFactor, 0xFFFFFFFF);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->VSSetShader(vsComposite, null, 0);
        ctx->PSSetShader(sampleCount == 1 && psTemporal1x != null ? psTemporal1x : psTemporal, null, 0);
        var layer = furResolvedSrv;
        ctx->PSSetShaderResources(7, 1, &layer);
        ctx->PSSetShaderResources(30, 1, &lastSrv);
        var ownDepthView = ownDepthSrv;
        ctx->PSSetShaderResources(8, 1, &ownDepthView);
        var motionView = motionSrv;
        ctx->PSSetShaderResources(31, 1, &motionView);
        var clampSampler = linearClamp;
        ctx->PSSetSamplers(0, 1, &clampSampler);
        ctx->Draw(3, 0);
#if DEV_TOOLS
        Mark(ctx, "temporal");
#endif
        // The back buffer's view, made this late so a throw earlier in Draw can't keep it (released at the end).
        Release(ref rtv); // left over only if the last draw threw below
        fixed (ID3D11RenderTargetView** out_ = &rtv) Check(device->CreateRenderTargetView((ID3D11Resource*)backBuffer, null, out_), "CreateRenderTargetView");
        var target = rtv;
        ctx->OMSetRenderTargets(1, &target, null);
        ctx->OMSetBlendState(isHdrTarget ? compositeBlendHdr : compositeBlend, blendFactor, 0xFFFFFFFF);
        ctx->PSSetShader(psComposite, null, 0);
        ctx->PSSetShaderResources(7, 1, &historySrv); // PSDepth below reads it too
        ctx->Draw(3, 0);
#if DEV_TOOLS
        Mark(ctx, "composite");
#endif

        // Fur depth into the game's depth buffer, for depth-based post effects (ReShade). Only when it maps 1:1 to the frame.
        if (fc.UseSceneDepth != 0 && sceneDepth != null && (uint)depthSize.X == width && (uint)depthSize.Y == height && EnsureSceneDepthDsv(sceneDepth))
        {
            ID3D11ShaderResourceView* none = null;
            ctx->PSSetShaderResources(3, 1, &none); // the scene depth can't be read while it is the target
            ctx->VSSetShaderResources(3, 1, &none);
            ctx->OMSetRenderTargets(0, null, sceneDepthDsv);
            ctx->OMSetDepthStencilState(depthWriteState, 0);
            ctx->PSSetShader(sampleCount == 1 && psDepth1x != null ? psDepth1x : psDepth, null, 0);
            var furDepth = ownDepthSrv;
            ctx->PSSetShaderResources(8, 1, &furDepth);
            ctx->Draw(3, 0);
            ctx->OMSetRenderTargets(0, null, null);
            Release(ref sceneDepthDsv); // a cached view kept the game's old depth texture alive after a resize
#if DEV_TOOLS
            Mark(ctx, "depth");
#endif
        }
        ctx->End((ID3D11Asynchronous*)statsQueries[querySlot]);
        ctx->End((ID3D11Asynchronous*)endQueries[querySlot]);
        ctx->End((ID3D11Asynchronous*)disjointQueries[querySlot]);
        queryIssued[querySlot] = true;
#if DEV_TOOLS
        lastQuerySlot = querySlot;
#endif
#if DEV_TOOLS
        if (cfg.DebugSolid)
        {
            // Shader-independent marker: a magenta box at the top-left proves the back buffer we draw into is what gets presented.
            ID3D11DeviceContext1* ctx1;
            if (ctx->QueryInterface(TerraFX.Interop.Windows.Windows.__uuidof<ID3D11DeviceContext1>(), (void**)&ctx1).SUCCEEDED)
            {
                var color = stackalloc float[4] { 1, 0, 1, 1 };
                var rect = new RECT { left = 50, top = 50, right = 250, bottom = 250 };
                ctx1->ClearView((ID3D11View*)rtv, color, &rect, 1);
                ctx1->Release();
            }
        }
#endif
        // A view of the swap chain's buffer held past the frame would make the game's ResizeBuffers fail.
        Release(ref rtv);
    }

    private static bool IsReverseZ(Matrix4x4 proj)
    {
        static float Ndc(Matrix4x4 p, float z)
        {
            var c = Vector4.Transform(new Vector4(0, 0, z, 1), p);
            return c.Z / c.W;
        }
        // Probe in front of the camera along whichever view axis the projection treats as forward.
        var forward = proj.M34 < 0 ? -1f : 1f;
        return Ndc(proj, forward * 1f) > Ndc(proj, forward * 100f);
    }

    private void EnsureDepthState(bool reverse)
    {
        if (depthState != null && depthStateReverse == reverse) return;
        Release(ref depthState);
        var desc = new D3D11_DEPTH_STENCIL_DESC
        {
            DepthEnable = true,
            DepthWriteMask = D3D11_DEPTH_WRITE_MASK_ALL,
            DepthFunc = reverse ? D3D11_COMPARISON_GREATER : D3D11_COMPARISON_LESS,
        };
        fixed (ID3D11DepthStencilState** out_ = &depthState) Check(device->CreateDepthStencilState(&desc, out_), "CreateDepthStencilState");
        Release(ref depthWriteState);
        desc.DepthFunc = reverse ? D3D11_COMPARISON_GREATER_EQUAL : D3D11_COMPARISON_LESS_EQUAL;
        fixed (ID3D11DepthStencilState** out_ = &depthWriteState) Check(device->CreateDepthStencilState(&desc, out_), "CreateDepthStencilState(write)");
        depthStateReverse = reverse;
    }

    private bool EnsureSceneDepthDsv(ID3D11ShaderResourceView* sceneDepth)
    {
        ID3D11Resource* resource;
        sceneDepth->GetResource(&resource);
        try
        {
            Release(ref sceneDepthDsv); // left over only if the last draw threw before releasing it
            D3D11_TEXTURE2D_DESC desc;
            ((ID3D11Texture2D*)resource)->GetDesc(&desc);
            var dsvDesc = new D3D11_DEPTH_STENCIL_VIEW_DESC
            {
                Format = desc.Format switch
                {
                    DXGI_FORMAT_R24G8_TYPELESS => DXGI_FORMAT_D24_UNORM_S8_UINT,
                    DXGI_FORMAT_R32_TYPELESS => DXGI_FORMAT_D32_FLOAT,
                    DXGI_FORMAT_R32G8X24_TYPELESS => DXGI_FORMAT_D32_FLOAT_S8X24_UINT,
                    _ => DXGI_FORMAT_UNKNOWN,
                },
                ViewDimension = D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2D,
            };
            if (dsvDesc.Format == DXGI_FORMAT_UNKNOWN || desc.SampleDesc.Count != 1) return false;
            fixed (ID3D11DepthStencilView** out_ = &sceneDepthDsv)
                return device->CreateDepthStencilView(resource, &dsvDesc, out_).SUCCEEDED;
        }
        finally
        {
            resource->Release();
        }
    }

    private bool EnsureSceneCopy(D3D11_TEXTURE2D_DESC bb)
    {
        if (sceneCopy != null)
        {
            D3D11_TEXTURE2D_DESC current;
            sceneCopy->GetDesc(&current);
            if (current.Width == bb.Width && current.Height == bb.Height && current.Format == bb.Format) return true;
            ReleaseSceneCopy();
        }
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = bb.Width, Height = bb.Height, MipLevels = 1, ArraySize = 1, Format = bb.Format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }, Usage = D3D11_USAGE_DEFAULT, BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE,
        };
        if (MakeTexture(desc, out sceneCopy, out _, out sceneCopySrv).FAILED) return false; // e.g. typeless back buffer format
        desc.Format = DXGI_FORMAT_R32G32B32A32_FLOAT;
        desc.BindFlags = (uint)(D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE);
        var created = MakeTexture(desc, out sceneLuma, out sceneLumaRtv, out sceneLumaSrv).SUCCEEDED;
        desc.Width = SurfaceLightSide(bb.Width);
        desc.Height = SurfaceLightSide(bb.Height);
        desc.MipLevels = 0;
        desc.Format = DXGI_FORMAT_R16G16B16A16_FLOAT;
        desc.MiscFlags = (uint)D3D11_RESOURCE_MISC_GENERATE_MIPS;
        created = created && MakeTexture(desc, out surfaceLight, out surfaceLightRtv, out surfaceLightSrv).SUCCEEDED;
        desc.Format = DXGI_FORMAT_R16G16_FLOAT;
        created = created && MakeTexture(desc, out overlaid, out overlaidRtv, out overlaidSrv).SUCCEEDED;
        if (!created) ReleaseSceneCopy();
        return created;
    }

    private void ReleaseSceneCopy()
    {
        Release(ref sceneCopySrv); Release(ref sceneCopy);
        Release(ref sceneLumaSrv); Release(ref sceneLumaRtv); Release(ref sceneLuma);
        Release(ref surfaceLightSrv); Release(ref surfaceLightRtv); Release(ref surfaceLight);
        Release(ref overlaidSrv); Release(ref overlaidRtv); Release(ref overlaid);
    }

    private uint ResolveSampleCount(int requested, bool hdr)
    {
        if (requested <= 1) return csSeen1x != null && psTemporal1x != null && psDepth1x != null ? 1u : 4u;
        if (requested <= 2 && (hdr ? supports2xHdr : supports2x)) return 2u;
        if (requested <= 4) return 4u;
        return hdr ? maxSampleCountHdr : maxSampleCount;
    }

    private void EnsureTargets(D3D11_TEXTURE2D_DESC bbDesc, bool isHdr)
    {
        if (ownDepth != null && ownDepthW == bbDesc.Width && ownDepthH == bbDesc.Height && ownTargetHdr == isHdr) return;
        Release(ref ownDepthSrv); Release(ref ownDepthDsv); Release(ref ownDepth);
        Release(ref furColorRtv); Release(ref furColor);
        Release(ref furResolvedSrv); Release(ref furResolved);
        Release(ref motionSrv); Release(ref motionRtv); Release(ref motion);
        ReleaseHistory();
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = bbDesc.Width,
            Height = bbDesc.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_R32_TYPELESS,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = sampleCount },
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_SHADER_RESOURCE),
        };
        fixed (ID3D11Texture2D** out_ = &ownDepth) Check(device->CreateTexture2D(&desc, null, out_), "CreateTexture2D(depth)");
        var ownDsvDesc = new D3D11_DEPTH_STENCIL_VIEW_DESC
        {
            Format = DXGI_FORMAT_D32_FLOAT,
            ViewDimension = sampleCount > 1 ? D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2DMS : D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2D,
        };
        fixed (ID3D11DepthStencilView** out_ = &ownDepthDsv) Check(device->CreateDepthStencilView((ID3D11Resource*)ownDepth, &ownDsvDesc, out_), "CreateDepthStencilView");
        var ownSrvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = DXGI_FORMAT_R32_FLOAT,
            ViewDimension = sampleCount > 1 ? D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2DMS : D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2D,
        };
        if (sampleCount == 1) ownSrvDesc.Texture2D.MipLevels = 1;
        fixed (ID3D11ShaderResourceView** out_ = &ownDepthSrv) Check(device->CreateShaderResourceView((ID3D11Resource*)ownDepth, &ownSrvDesc, out_), "CreateShaderResourceView(depth)");
        var layerFormat = isHdr ? DXGI_FORMAT_R16G16B16A16_FLOAT : DXGI_FORMAT_R8G8B8A8_UNORM;
        desc.Format = layerFormat;
        desc.BindFlags = (uint)D3D11_BIND_RENDER_TARGET;
        Check(MakeTexture(desc, out furColor, out furColorRtv, out _), "MakeTexture(fur layer)");
        desc.Format = DXGI_FORMAT_R16G16_FLOAT;
        desc.BindFlags = (uint)(D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE);
        Check(MakeTexture(desc, out motion, out motionRtv, out motionSrv), "MakeTexture(motion)");
        desc.Format = layerFormat;
        desc.SampleDesc.Count = 1;
        desc.BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE;
        Check(MakeTexture(desc, out furResolved, out _, out furResolvedSrv), "MakeTexture(fur resolve)");
        desc.Format = DXGI_FORMAT_R16G16B16A16_FLOAT; // in 8 bits a 0.2 blend stops short of the frame: its steps round away within 2.5/255
        desc.BindFlags = (uint)(D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE);
        Check(MakeTexture(desc, out history0, out historyRtv0, out historySrv0), "MakeTexture(history)");
        Check(MakeTexture(desc, out history1, out historyRtv1, out historySrv1), "MakeTexture(history)");
        ownDepthW = bbDesc.Width;
        ownDepthH = bbDesc.Height;
        ownTargetHdr = isHdr;
    }

    private void ReleaseHistory()
    {
        Release(ref historySrv0); Release(ref historySrv1); Release(ref historyRtv0); Release(ref historyRtv1);
        Release(ref history0); Release(ref history1);
        historyTime = 0;
    }

    // An item's fur material textures for SurfaceColor (CS and PS), and which of them are bound (TableMask; constants not uploaded).
    private static void BindMaterials(ID3D11DeviceContext* ctx, FurDraw draw, ref FrameConstants fc)
    {
        var colorSrvs = stackalloc ID3D11ShaderResourceView*[1 + MaxMaterials]; // t12: strand surfaces, t13..: colour tables
        var mapSrvs = stackalloc ID3D11ShaderResourceView*[2 * MaxMaterials];   // t21..: index maps, then diffuse maps
        fc.TableMask = 0;
        fc.RecolorUndyed = draw.RecolorUndyed ? 1u : 0u;
        colorSrvs[0] = draw.Buffers.StrandSurfacesSrv;
        for (var k = 0; k < MaterialTextures; k++)
        {
            var srv = (ID3D11ShaderResourceView*)draw.Textures[k];
            if (k < MaxMaterials) colorSrvs[1 + k] = srv;
            else mapSrvs[k - MaxMaterials] = srv;
            if (srv != null) fc.TableMask |= 1u << k;
        }
        ctx->CSSetShaderResources(12, 1 + MaxMaterials, colorSrvs);
        ctx->CSSetShaderResources(21, 2 * MaxMaterials, mapSrvs);
        ctx->PSSetShaderResources(13, MaxMaterials, colorSrvs + 1);
        ctx->PSSetShaderResources(21, 2 * MaxMaterials, mapSrvs);
    }

    // A GPU-only structured buffer of 'count' uints.
    // The strand id target at the fur layer's size and samples, and a flag per strand of all drawn items.
    private void EnsureSeen(D3D11_TEXTURE2D_DESC bb, uint strands)
    {
        if (idTarget == null || idW != bb.Width || idH != bb.Height || idSamples != sampleCount)
        {
            Release(ref idSrv); Release(ref idRtv); Release(ref idTarget);
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = bb.Width, Height = bb.Height, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT_R32_UINT,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = sampleCount }, Usage = D3D11_USAGE_DEFAULT,
                BindFlags = (uint)(D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE),
            };
            Check(MakeTexture(desc, out idTarget, out idRtv, out idSrv), "MakeTexture(strand ids)");
            (idW, idH, idSamples) = (bb.Width, bb.Height, sampleCount);
        }
        if (seenNow != null && seenNowUav != null && seenCapacity >= strands) return;
        Release(ref seenNowUav); Release(ref seenNow);
        var nextCapacity = Math.Max(strands, 1u << 20);
        try
        {
            CreateUavBuffer((int)nextCapacity, ref seenNow, ref seenNowUav);
            seenCapacity = nextCapacity;
        }
        catch
        {
            Release(ref seenNowUav); Release(ref seenNow);
            seenCapacity = 0;
            throw;
        }
    }

    private void CreateUavBuffer(int count, ref ID3D11Buffer* buffer, ref ID3D11UnorderedAccessView* uav)
    {
        var desc = new D3D11_BUFFER_DESC
        {
            ByteWidth = checked((uint)(count * sizeof(uint))),
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_UNORDERED_ACCESS,
            MiscFlags = (uint)D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
            StructureByteStride = sizeof(uint),
        };
        fixed (ID3D11Buffer** out_ = &buffer) Check(device->CreateBuffer(&desc, null, out_), "CreateBuffer(uav)");
        fixed (ID3D11UnorderedAccessView** out_ = &uav) Check(device->CreateUnorderedAccessView((ID3D11Resource*)buffer, null, out_), "CreateUnorderedAccessView");
    }

    private void CreateStructured(void* data, int count, int stride, bool dynamic, ref ID3D11Buffer* buffer, ref ID3D11ShaderResourceView* srv)
    {
        var desc = new D3D11_BUFFER_DESC
        {
            ByteWidth = checked((uint)(count * stride)),
            Usage = dynamic ? D3D11_USAGE_DYNAMIC : D3D11_USAGE_IMMUTABLE,
            BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE,
            CPUAccessFlags = dynamic ? (uint)D3D11_CPU_ACCESS_WRITE : 0,
            MiscFlags = (uint)D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
            StructureByteStride = (uint)stride,
        };
        var init = new D3D11_SUBRESOURCE_DATA { pSysMem = data };
        fixed (ID3D11Buffer** out_ = &buffer) Check(device->CreateBuffer(&desc, data == null ? null : &init, out_), "CreateBuffer(structured)");
        var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = DXGI_FORMAT_UNKNOWN,
            ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_BUFFER,
        };
        srvDesc.Buffer.FirstElement = 0;
        srvDesc.Buffer.NumElements = (uint)count;
        fixed (ID3D11ShaderResourceView** out_ = &srv) Check(device->CreateShaderResourceView((ID3D11Resource*)buffer, &srvDesc, out_), "CreateShaderResourceView");
    }

    // The item's skin palette, then from MaxBones on last frame's (its own again on its first frame), for the motion.
    private void UploadBones(ID3D11DeviceContext* ctx, FurDraw draw)
    {
        D3D11_MAPPED_SUBRESOURCE mapped;
        if (ctx->Map((ID3D11Resource*)bones, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped).FAILED) return;
        var last = draw.Buffers.LastSkin is { } l && l.Length == draw.Skin.Length ? l : draw.Skin;
        var bytes = Math.Min(draw.Skin.Length, MaxBones) * sizeof(Matrix4x4);
        fixed (Matrix4x4* m = draw.Skin) Buffer.MemoryCopy(m, mapped.pData, bytes, bytes);
        fixed (Matrix4x4* m = last) Buffer.MemoryCopy(m, (byte*)mapped.pData + MaxBones * sizeof(Matrix4x4), bytes, bytes);
        ctx->Unmap((ID3D11Resource*)bones, 0);
    }

    private static void Upload(ID3D11DeviceContext* ctx, ID3D11Resource* resource, void* data, int bytes)
    {
        D3D11_MAPPED_SUBRESOURCE mapped;
        if (ctx->Map(resource, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped).FAILED) return;
        Buffer.MemoryCopy(data, mapped.pData, bytes, bytes);
        ctx->Unmap(resource, 0);
    }

    // Every shader entry point in Fur.hlsl; the prefix picks the profile (vs_5_0, ps_5_0, cs_5_0).
    private static readonly string[] Entries =
    [
        "VSMain", "PSMain", "VSUnder", "PSUnder", "VSComposite", "PSComposite", "PSTemporal", "PSDepth", "PSSceneLuma", "PSSurfaceLight", "PSOverlaid",
        "CSStrandMatrices", "CSBucketOffsets", "CSScatter", "CSHiZFirst", "CSSeen", "CSHiZDown",
    ];

    // Optional style entry points: always present in current Fur.hlsl, skipped only when FurRenderer.Harness compiles older git commits.
    private static readonly string[] OptionalEntries =
    [
        "VSMainWall", "PSMainWall", "VSUnderWall", "PSUnderWall",
    ];

    /// <summary>Compiles every entry point to bytecode. CPU only (no device), so the plugin runs it on a worker thread at load:
    /// D3DCompile takes about a second, which froze the game when it ran on the render thread at the first draw.</summary>
    public static Dictionary<string, byte[]> CompileShaders(byte[] source, string path)
    {
        var compiled = Entries.ToDictionary(e => e, e => Compile(source, path, e, e[..2].ToLowerInvariant() + "_5_0"));
        var text = Encoding.UTF8.GetString(source);
        foreach (var e in OptionalEntries)
            if (text.Contains(e, StringComparison.Ordinal))
                compiled[e] = Compile(source, path, e, e[..2].ToLowerInvariant() + "_5_0");
        if (text.Contains("FUR_1X", StringComparison.Ordinal))
        {
            compiled["CSSeen1x"] = Compile(source, path, "CSSeen", "cs_5_0", singleSample: true);
            compiled["PSTemporal1x"] = Compile(source, path, "PSTemporal", "ps_5_0", singleSample: true);
            compiled["PSDepth1x"] = Compile(source, path, "PSDepth", "ps_5_0", singleSample: true);
        }
        return compiled;
    }

    private void Vertex(IReadOnlyDictionary<string, byte[]> code, string entry, ref ID3D11VertexShader* shader)
    {
        fixed (byte* b = code[entry]) fixed (ID3D11VertexShader** out_ = &shader)
            Check(device->CreateVertexShader(b, (nuint)code[entry].Length, null, out_), $"CreateVertexShader({entry})");
    }

    private void Pixel(IReadOnlyDictionary<string, byte[]> code, string entry, ref ID3D11PixelShader* shader)
    {
        fixed (byte* b = code[entry]) fixed (ID3D11PixelShader** out_ = &shader)
            Check(device->CreatePixelShader(b, (nuint)code[entry].Length, null, out_), $"CreatePixelShader({entry})");
    }

    private void Compute(IReadOnlyDictionary<string, byte[]> code, string entry, ref ID3D11ComputeShader* shader)
    {
        fixed (byte* b = code[entry]) fixed (ID3D11ComputeShader** out_ = &shader)
            Check(device->CreateComputeShader(b, (nuint)code[entry].Length, null, out_), $"CreateComputeShader({entry})");
    }

    internal static byte[] Compile(byte[] source, string path, string entry, string target, bool singleSample = false) // internal: SceneLitTests adds an entry point
    {
        ID3DBlob* code = null;
        ID3DBlob* errors = null;
        var nameBytes = Encoding.ASCII.GetBytes(Path.GetFileName(path) + "\0");
        var entryBytes = Encoding.ASCII.GetBytes(entry + "\0");
        var targetBytes = Encoding.ASCII.GetBytes(target + "\0");
        HRESULT hr;
        fixed (byte* src = source)
        fixed (byte* name = nameBytes)
        fixed (byte* e = entryBytes)
        fixed (byte* t = targetBytes)
        {
            if (singleSample)
            {
                var macroName = "FUR_1X\0"u8;
                var macroDef = "1\0"u8;
                fixed (byte* mn = macroName)
                fixed (byte* md = macroDef)
                {
                    var macros = stackalloc D3D_SHADER_MACRO[2];
                    macros[0] = new D3D_SHADER_MACRO { Name = (sbyte*)mn, Definition = (sbyte*)md };
                    macros[1] = default;
                    hr = DirectX.D3DCompile(src, (nuint)source.Length, (sbyte*)name, macros, null, (sbyte*)e, (sbyte*)t,
                        D3DCOMPILE.D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &code, &errors);
                }
            }
            else
            {
                hr = DirectX.D3DCompile(src, (nuint)source.Length, (sbyte*)name, null, null, (sbyte*)e, (sbyte*)t,
                    D3DCOMPILE.D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &code, &errors);
            }
        }
        string message = "";
        if (errors != null)
        {
            message = Marshal.PtrToStringAnsi((nint)errors->GetBufferPointer(), (int)errors->GetBufferSize());
            errors->Release();
        }
        if (hr.FAILED) throw new InvalidOperationException($"Shader compile {entry} failed: {message}");
        try { return new Span<byte>(code->GetBufferPointer(), checked((int)code->GetBufferSize())).ToArray(); }
        finally { code->Release(); }
    }

    // A texture and the views its bind flags ask for (render target, shader resource). On a failure nothing is kept and the
    // failing call's result is returned.
    private HRESULT MakeTexture(D3D11_TEXTURE2D_DESC desc, out ID3D11Texture2D* texture, out ID3D11RenderTargetView* rtv, out ID3D11ShaderResourceView* srv)
    {
        texture = null; rtv = null; srv = null;
        HRESULT hr;
        fixed (ID3D11Texture2D** t = &texture) hr = device->CreateTexture2D(&desc, null, t);
        if (hr.SUCCEEDED && (desc.BindFlags & (uint)D3D11_BIND_RENDER_TARGET) != 0)
            fixed (ID3D11RenderTargetView** v = &rtv) hr = device->CreateRenderTargetView((ID3D11Resource*)texture, null, v);
        if (hr.SUCCEEDED && (desc.BindFlags & (uint)D3D11_BIND_SHADER_RESOURCE) != 0)
            fixed (ID3D11ShaderResourceView** v = &srv) hr = device->CreateShaderResourceView((ID3D11Resource*)texture, null, v);
        if (hr.FAILED) { Release(ref srv); Release(ref rtv); Release(ref texture); }
        return hr;
    }

    private static void Check(HRESULT hr, string what)
    {
        if (hr.FAILED) throw new InvalidOperationException($"{what} failed: 0x{hr.Value:X8}");
    }

    private static void Release<T>(ref T* p) where T : unmanaged
    {
        if (p != null) ((IUnknown*)p)->Release();
        p = null;
    }

    public void Dispose()
    {
        Release(ref vs); Release(ref ps); Release(ref constants);
        Release(ref vsUnder); Release(ref psUnder);
        Release(ref vsWall); Release(ref psWall); Release(ref vsUnderWall); Release(ref psUnderWall); Release(ref vsComposite); Release(ref psComposite); Release(ref psTemporal); Release(ref psTemporal1x); Release(ref psDepth); Release(ref psDepth1x);
        Release(ref psSceneLuma); Release(ref psSurfaceLight); Release(ref psOverlaid); Release(ref linearClamp); Release(ref linearWrap); Release(ref csStrandMatrices);
        Release(ref csHiZFirst); Release(ref csHiZDown);
        Release(ref csSeen); Release(ref csSeen1x); Release(ref idSrv); Release(ref idRtv); Release(ref idTarget); Release(ref seenNowUav); Release(ref seenNow);
        Release(ref csBucketOffsets); Release(ref csScatter); Release(ref bucketsUav); Release(ref buckets);
        ReleaseHiZ();
        ReleaseDrawArgs();
        Release(ref bonesSrv); Release(ref bones);
        Release(ref blend); Release(ref compositeBlend); Release(ref compositeBlendHdr); Release(ref maxBlend); Release(ref raster); Release(ref depthState); Release(ref depthWriteState);
        Release(ref ownDepthSrv); Release(ref ownDepthDsv); Release(ref ownDepth); Release(ref sceneDepthDsv);
        Release(ref furColorRtv); Release(ref furColor);
        Release(ref furResolvedSrv); Release(ref furResolved);
        Release(ref motionSrv); Release(ref motionRtv); Release(ref motion);
        ReleaseHistory();
        Release(ref rtv);
        foreach (var (staging, _) in tableReads) ((ID3D11Texture2D*)staging)->Release();
        tableReads.Clear();
        ReleaseSceneCopy();
        for (var i = 0; i < QueryFrames; i++)
        {
            Release(ref disjointQueries[i]); Release(ref startQueries[i]); Release(ref endQueries[i]); Release(ref statsQueries[i]);
        }
#if DEV_TOOLS
        if (markQueries != null)
        {
            for (var i = 0; i < QueryFrames; i++)
                for (var m = 0; m < MaxMarks; m++)
                    if (markQueries[i, m] != null) { ((IUnknown*)markQueries[i, m])->Release(); markQueries[i, m] = null; }
            markQueries = null;
            markNames = null;
        }
#endif
        device->Release();
    }

    /// <summary>The slots <see cref="SavedState"/> saves and restores, per stage and register kind ("VS t": vertex shader SRVs):
    /// first and end (exclusive). A binding outside them stayed bound in the game's pipeline after the fur pass.
    /// FurRenderer.Tests reflects every entry point and checks its bindings lie inside.</summary>
    internal static readonly Dictionary<string, (int First, int End)> SavedSlots = new()
    {
        ["VS t"] = (0, 33), ["PS t"] = (3, 33), ["CS t"] = (0, 36), ["CS u"] = (0, 8),
        ["VS s"] = (0, 1), ["PS s"] = (0, 2), ["CS s"] = (1, 2),
        ["VS b"] = (0, 1), ["PS b"] = (0, 1), ["CS b"] = (0, 1),
    };

    /// <summary>Captures and restores the pipeline state this renderer touches so Dalamud/game rendering is unaffected.</summary>
    private readonly struct SavedState : IDisposable
    {
        private static readonly (int First, int End) VsT = SavedSlots["VS t"], PsT = SavedSlots["PS t"], CsT = SavedSlots["CS t"],
            CsU = SavedSlots["CS u"], VsS = SavedSlots["VS s"], PsS = SavedSlots["PS s"], CsS = SavedSlots["CS s"];

        private readonly ID3D11DeviceContext* ctx;
        private readonly ID3D11RenderTargetView*[] rtvs = new ID3D11RenderTargetView*[8]; // D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT
        private readonly ID3D11DepthStencilView* dsv;
        private readonly ID3D11RasterizerState* raster;
        private readonly ID3D11BlendState* blend;
        private readonly ID3D11DepthStencilState* depth;
        private readonly uint stencilRef, sampleMask, viewportCount;
        private readonly D3D11_VIEWPORT[] viewports = new D3D11_VIEWPORT[16]; // D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE
        private readonly Vector4 blendFactor;
        private readonly ID3D11InputLayout* layout;
        private readonly D3D_PRIMITIVE_TOPOLOGY topology;
        private readonly ID3D11VertexShader* vs;
        private readonly ID3D11PixelShader* ps;
        private readonly ID3D11GeometryShader* geometry; // GS/HS/DS: Draw nulls them
        private readonly ID3D11HullShader* hull;
        private readonly ID3D11DomainShader* domain;
        private readonly ID3D11Buffer* vsCb, psCb, csCb;
        private readonly ID3D11ShaderResourceView*[] vsSrvs = new ID3D11ShaderResourceView*[VsT.End - VsT.First];
        private readonly ID3D11ShaderResourceView*[] psSrvs = new ID3D11ShaderResourceView*[PsT.End - PsT.First];
        private readonly ID3D11SamplerState*[] psSamplers = new ID3D11SamplerState*[PsS.End - PsS.First];
        private readonly ID3D11SamplerState*[] csSamplers = new ID3D11SamplerState*[CsS.End - CsS.First];
        private readonly ID3D11SamplerState*[] vsSamplers = new ID3D11SamplerState*[VsS.End - VsS.First];
        private readonly ID3D11ComputeShader* cs;
        private readonly ID3D11ShaderResourceView*[] csSrvs = new ID3D11ShaderResourceView*[CsT.End - CsT.First];
        private readonly ID3D11UnorderedAccessView*[] csUavs = new ID3D11UnorderedAccessView*[CsU.End - CsU.First];
        private readonly ID3D11Buffer* indexBuffer;
        private readonly DXGI_FORMAT indexFormat;
        private readonly uint indexOffset;

        public SavedState(ID3D11DeviceContext* ctx)
        {
            this.ctx = ctx;
            ID3D11DepthStencilView* d;
            fixed (ID3D11RenderTargetView** r = rtvs) ctx->OMGetRenderTargets((uint)rtvs.Length, r, &d);
            dsv = d;
            ID3D11RasterizerState* rs; ctx->RSGetState(&rs); raster = rs;
            ID3D11BlendState* bs; Vector4 bf; uint sm;
            ctx->OMGetBlendState(&bs, (float*)&bf, &sm); blend = bs; blendFactor = bf; sampleMask = sm;
            ID3D11DepthStencilState* ds; uint sr; ctx->OMGetDepthStencilState(&ds, &sr); depth = ds; stencilRef = sr;
            uint vc = (uint)viewports.Length;
            fixed (D3D11_VIEWPORT* vp = viewports) ctx->RSGetViewports(&vc, vp);
            viewportCount = vc;
            ID3D11InputLayout* il; ctx->IAGetInputLayout(&il); layout = il;
            D3D_PRIMITIVE_TOPOLOGY tp; ctx->IAGetPrimitiveTopology(&tp); topology = tp;
            ID3D11VertexShader* v; ctx->VSGetShader(&v, null, null); vs = v;
            ID3D11PixelShader* p; ctx->PSGetShader(&p, null, null); ps = p;
            ID3D11GeometryShader* g; ctx->GSGetShader(&g, null, null); geometry = g;
            ID3D11HullShader* h; ctx->HSGetShader(&h, null, null); hull = h;
            ID3D11DomainShader* dm; ctx->DSGetShader(&dm, null, null); domain = dm;
            ID3D11Buffer* c0; ctx->VSGetConstantBuffers(0, 1, &c0); vsCb = c0;
            ID3D11Buffer* c1; ctx->PSGetConstantBuffers(0, 1, &c1); psCb = c1;
            ID3D11Buffer* c2; ctx->CSGetConstantBuffers(0, 1, &c2); csCb = c2;
            fixed (ID3D11ShaderResourceView** vsOut = vsSrvs) ctx->VSGetShaderResources((uint)VsT.First, (uint)vsSrvs.Length, vsOut);
            fixed (ID3D11ShaderResourceView** psOut = psSrvs) ctx->PSGetShaderResources((uint)PsT.First, (uint)psSrvs.Length, psOut);
            fixed (ID3D11SamplerState** ss = psSamplers) ctx->PSGetSamplers((uint)PsS.First, (uint)psSamplers.Length, ss);
            fixed (ID3D11SamplerState** ss = csSamplers) ctx->CSGetSamplers((uint)CsS.First, (uint)csSamplers.Length, ss);
            fixed (ID3D11SamplerState** ss = vsSamplers) ctx->VSGetSamplers((uint)VsS.First, (uint)vsSamplers.Length, ss);
            ID3D11ComputeShader* c; ctx->CSGetShader(&c, null, null); cs = c;
            fixed (ID3D11ShaderResourceView** csOut = csSrvs) ctx->CSGetShaderResources((uint)CsT.First, (uint)csSrvs.Length, csOut);
            fixed (ID3D11UnorderedAccessView** uOut = csUavs) ctx->CSGetUnorderedAccessViews((uint)CsU.First, (uint)csUavs.Length, uOut);
            ID3D11Buffer* ib; DXGI_FORMAT f; uint o; ctx->IAGetIndexBuffer(&ib, &f, &o); indexBuffer = ib; indexFormat = f; indexOffset = o;
        }

        public void Dispose()
        {
            var n = rtvs.Length; // only up to the last bound slot: more would also clear output-merger UAVs in those slots
            while (n > 0 && rtvs[n - 1] == null) n--;
            fixed (ID3D11RenderTargetView** r = rtvs) ctx->OMSetRenderTargets((uint)n, r, dsv);
            ctx->RSSetState(raster);
            var bf = blendFactor;
            ctx->OMSetBlendState(blend, (float*)&bf, sampleMask);
            ctx->OMSetDepthStencilState(depth, stencilRef);
            fixed (D3D11_VIEWPORT* vp = viewports) ctx->RSSetViewports(viewportCount, viewportCount > 0 ? vp : null);
            ctx->IASetInputLayout(layout);
            ctx->IASetPrimitiveTopology(topology);
            ctx->VSSetShader(vs, null, 0);
            ctx->PSSetShader(ps, null, 0);
            ctx->GSSetShader(geometry, null, 0);
            ctx->HSSetShader(hull, null, 0);
            ctx->DSSetShader(domain, null, 0);
            var c0 = vsCb; ctx->VSSetConstantBuffers(0, 1, &c0);
            var c1 = psCb; ctx->PSSetConstantBuffers(0, 1, &c1);
            var c2 = csCb; ctx->CSSetConstantBuffers(0, 1, &c2);
            fixed (ID3D11ShaderResourceView** v = vsSrvs) ctx->VSSetShaderResources((uint)VsT.First, (uint)vsSrvs.Length, v);
            fixed (ID3D11ShaderResourceView** p = psSrvs) ctx->PSSetShaderResources((uint)PsT.First, (uint)psSrvs.Length, p);
            fixed (ID3D11SamplerState** ss = psSamplers) ctx->PSSetSamplers((uint)PsS.First, (uint)psSamplers.Length, ss);
            fixed (ID3D11SamplerState** ss = csSamplers) ctx->CSSetSamplers((uint)CsS.First, (uint)csSamplers.Length, ss);
            fixed (ID3D11SamplerState** ss = vsSamplers) ctx->VSSetSamplers((uint)VsS.First, (uint)vsSamplers.Length, ss);
            ctx->CSSetShader(cs, null, 0);
            fixed (ID3D11ShaderResourceView** c = csSrvs) ctx->CSSetShaderResources((uint)CsT.First, (uint)csSrvs.Length, c);
            var keepCounts = stackalloc uint[csUavs.Length]; // leave append/counter UAVs' hidden counts as they were
            new Span<uint>(keepCounts, csUavs.Length).Fill(uint.MaxValue);
            fixed (ID3D11UnorderedAccessView** u = csUavs) ctx->CSSetUnorderedAccessViews((uint)CsU.First, (uint)csUavs.Length, u, keepCounts);
            ctx->IASetIndexBuffer(indexBuffer, indexFormat, indexOffset);
            ReleaseAll();
        }

        private void ReleaseAll()
        {
            for (var i = 0; i < rtvs.Length; i++) Rel(rtvs[i]);
            Rel(dsv); Rel(raster); Rel(blend); Rel(depth); Rel(layout); Rel(vs); Rel(ps); Rel(geometry); Rel(hull); Rel(domain);
            Rel(vsCb); Rel(psCb); Rel(csCb); Rel(indexBuffer);
            for (var i = 0; i < vsSrvs.Length; i++) Rel(vsSrvs[i]);
            for (var i = 0; i < psSrvs.Length; i++) Rel(psSrvs[i]);
            Rel(cs);
            for (var i = 0; i < psSamplers.Length; i++) Rel(psSamplers[i]);
            for (var i = 0; i < csSamplers.Length; i++) Rel(csSamplers[i]);
            for (var i = 0; i < vsSamplers.Length; i++) Rel(vsSamplers[i]);
            for (var i = 0; i < csSrvs.Length; i++) Rel(csSrvs[i]);
            for (var i = 0; i < csUavs.Length; i++) Rel(csUavs[i]);
        }

        private static void Rel(void* p)
        {
            if (p != null) ((IUnknown*)p)->Release();
        }
    }
}

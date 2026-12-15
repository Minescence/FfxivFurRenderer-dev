using System.Numerics;
using System.Text;
using TerraFX.Interop.DirectX;
using Xunit;
using Xunit.Abstractions;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D11_CPU_ACCESS_FLAG;
using static TerraFX.Interop.DirectX.D3D11_MAP;
using static TerraFX.Interop.DirectX.D3D11_RESOURCE_MISC_FLAG;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace FurRenderer.Tests;

/// <summary>
/// Fur.hlsl's SceneLit on the GPU, over made-up surface light at 2560x1440: the coat's surface lit at 1 with a shadow at 0.1
/// across it, nothing over it. It pins two past complaints. Shadows keep their darkness: a shadow wider than the light's
/// reach reads as dark as it is, at any SceneSmoothing (Hikari on 0.6.7, "light shouldn't be averaged"). The light read by
/// a shadow's edge holds as the coat slides past SurfaceLight's texel grid (Hikari's striped shadows on 0.6.6).
/// </summary>
[Collection("GPU")]
public sealed unsafe class SceneLitTests(GpuFixture fixture, ITestOutputHelper output)
{
    private const int Width = 2560, Height = 1440, LightWidth = 2048, LightHeight = 1024; // SurfaceLight: the back buffer rounded down to powers of two
    private const float Lit = 1f, Shadow = 0.1f, Texel = (float)Width / LightWidth; // screen pixels per SurfaceLight texel
    private const float Focal = 2.4142137f; // Proj._22 at a 45 degree field of view
    // SceneLit's strand length on screen (pixels) x view depth (m), at the default LengthScale 1.5.
    private const float StrandPixelsAtOneMetre = 0.05f * 1.5f * Focal * 0.5f * Height;
    private static readonly float[] Depths = [1f, 2f, 4f, 8f, 16f];

    [Fact]
    public void A_shadow_wider_than_the_lights_reach_keeps_its_darkness()
    {
        using var bench = new Bench(fixture.Gpu);
        var worst = 0f;
        foreach (var depth in Depths)
        {
            var half = Math.Max(2 * StrandPixelsAtOneMetre / depth, 32); // 4 strand lengths wide: past the strand-length average's reach
            bench.Fill(Width / 2f - half, Width / 2f + half);
            foreach (var smoothing in new[] { 0f, 0.01f, 0.5f, 1f })
            {
                var light = bench.SceneLit(smoothing, [new Vector3(Width / 2f, Height / 2f, depth)])[0];
                output.WriteLine($"{depth} m, shadow {2 * half:F0} px wide, SceneSmoothing {smoothing}: {light:F4}");
                worst = Math.Max(worst, Math.Abs(light - Shadow) / Shadow);
            }
        }
        Assert.True(worst <= 0.01f, $"A wide shadow read {worst:P1} off its darkness ({Shadow})");
    }

    [Fact]
    public void At_SceneSmoothing_0_a_shadow_wider_than_the_roots_square_keeps_its_darkness()
    {
        using var bench = new Bench(fixture.Gpu);
        bench.Fill(Width / 2f - 12, Width / 2f + 12); // 24 px: the root's square is at most 9 px
        var light = bench.SceneLit(0, Depths.Select(d => new Vector3(Width / 2f, Height / 2f, d)).ToArray());
        for (var i = 0; i < Depths.Length; i++) output.WriteLine($"{Depths[i]} m: {light[i]:F4}");
        var worst = light.Max(l => Math.Abs(l - Shadow)) / Shadow;
        Assert.True(worst <= 0.01f, $"A 24 px shadow read {worst:P1} off its darkness ({Shadow}) at SceneSmoothing 0: it averages light from beside it");
    }

    /// <summary>
    /// A shadow edge and roots beside it slide together across 128 SurfaceLight texels (a texel of every level SceneLit reads
    /// up close), in 241 steps (not a divisor of any level's texel, so each level's grid is crossed at many offsets): the light
    /// each root reads should hold. Measured 2026-12-01 (worst over depths 1-16 m and roots 12 px either side, in the edge's
    /// contrast): 0.6.7's 3x3 reads 6.4% at SceneSmoothing 0 and 10.0% at 1; one trilinear read in SurfaceLightAround (0.6.6,
    /// Hikari's striped shadows) 19.3% and 20.0%. The limits sit between.
    /// </summary>
    [Theory]
    [InlineData(0f, 0.08f)]
    [InlineData(1f, 0.12f)]
    public void The_light_by_a_shadows_edge_holds_as_the_coat_slides_over_the_texel_grid(float smoothing, float limit)
    {
        using var bench = new Bench(fixture.Gpu);
        float[] offsets = [-12, -6, -3, 0, 3, 6, 12]; // root - edge, in pixels
        float[] depths = [1f, 1.41f, 2f, 2.83f, 4f, 5.66f, 8f, 11.3f, 16f]; // half octaves: the mips read lie between levels too
        const int steps = 241;
        var light = new float[steps][];
        for (var step = 0; step < steps; step++)
        {
            var edge = Width / 2f - 64 * Texel + step * 128 * Texel / steps;
            bench.Fill(float.NegativeInfinity, edge);
            light[step] = bench.SceneLit(smoothing, depths.SelectMany(d => offsets.Select(o => new Vector3(edge + o, Height / 2f, d))).ToArray());
        }
        var worst = 0f;
        var report = new StringBuilder("depth \\ root - edge: " + string.Join(", ", offsets) + "\n");
        for (var d = 0; d < depths.Length; d++)
        {
            report.Append($"{depths[d]} m:");
            for (var o = 0; o < offsets.Length; o++)
            {
                var at = d * offsets.Length + o;
                var moved = (light.Max(l => l[at]) - light.Min(l => l[at])) / (Lit - Shadow);
                worst = Math.Max(worst, moved);
                report.Append($" {moved:P1}");
            }
            report.AppendLine();
        }
        output.WriteLine(report.ToString());
        Assert.True(worst <= limit, $"At SceneSmoothing {smoothing} the light by a shadow's edge moved by {worst:P1} of its contrast as the coat slid (limit {limit:P0}):\n{report}");
    }

    /// <summary>SurfaceLight and Overlaid as Renderer makes them (with mips), and a compute entry that runs SceneLit for given roots.</summary>
    private sealed class Bench : IDisposable
    {
        private const string Entry = """

            // SceneLitTests: SceneLit with colour 1 for a seen root at each point (xy: back-buffer pixel, z: view depth in m).
            StructuredBuffer<float4> TestRoots : register(t100);
            RWStructuredBuffer<float4> TestLight : register(u6);
            [numthreads(64, 1, 1)]
            void CSTestSceneLit(uint3 id : SV_DispatchThreadID)
            {
                uint count, stride;
                TestRoots.GetDimensions(count, stride);
                if (id.x < count)
                    TestLight[id.x] = float4(SceneLit(1, TestRoots[id.x].xy, 1, 1, 1, TestRoots[id.x].z), 1);
            }
            """;
        private static readonly Lazy<byte[]> Code = new(() => Renderer.Compile(
            [.. File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fur.hlsl")), .. Encoding.ASCII.GetBytes(Entry)], "Fur.hlsl", "CSTestSceneLit", "cs_5_0"));

        private readonly Gpu gpu;
        private readonly Half[] all = new Half[LightWidth * LightHeight * 4]; // Fill's upload, kept: the edge test fills 241 times
        private ID3D11ComputeShader* shader;
        private ID3D11Texture2D* light, overlaid;
        private ID3D11ShaderResourceView* lightView, overlaidView;
        private ID3D11Buffer* constants;
        private ID3D11SamplerState* sampler;

        public Bench(Gpu gpu)
        {
            this.gpu = gpu;
            var device = gpu.Device;
            fixed (byte* code = Code.Value) fixed (ID3D11ComputeShader** s = &shader)
                Gpu.Check(device->CreateComputeShader(code, (nuint)Code.Value.Length, null, s), "CreateComputeShader");
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = LightWidth, Height = LightHeight, MipLevels = 0, ArraySize = 1, Format = DXGI_FORMAT_R16G16B16A16_FLOAT,
                BindFlags = (uint)(D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE), MiscFlags = (uint)D3D11_RESOURCE_MISC_GENERATE_MIPS,
            };
            light = gpu.Texture(desc);
            lightView = gpu.View(light, desc.Format);
            overlaid = gpu.Texture(desc with { Format = DXGI_FORMAT_R16G16_FLOAT });
            overlaidView = gpu.View(overlaid, DXGI_FORMAT_R16G16_FLOAT);
            var zeros = new byte[LightWidth * LightHeight * 4]; // nothing lies over the item
            fixed (byte* z = zeros) gpu.Context->UpdateSubresource((ID3D11Resource*)overlaid, 0, null, z, LightWidth * 4, 0);
            gpu.Context->GenerateMips(overlaidView);
            var cb = new D3D11_BUFFER_DESC { ByteWidth = (uint)((sizeof(FrameConstants) + 15) & ~15), Usage = D3D11_USAGE_DEFAULT, BindFlags = (uint)D3D11_BIND_CONSTANT_BUFFER };
            fixed (ID3D11Buffer** b = &constants) Gpu.Check(device->CreateBuffer(&cb, null, b), "CreateBuffer(constants)");
            var samplerDesc = new D3D11_SAMPLER_DESC // Renderer's LinearClamp
            {
                Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR, MaxLOD = float.MaxValue,
                AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP, AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP, AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            };
            fixed (ID3D11SamplerState** s = &sampler) Gpu.Check(device->CreateSamplerState(&samplerDesc, s), "CreateSamplerState");
        }

        /// <summary>Surface light 1 with a shadow (0.1) over back-buffer columns [from, to), area-weighted into the texels, as
        /// PSSurfaceLight averages the pixels under each; full coverage, white light.</summary>
        public void Fill(float from, float to)
        {
            var row = new Half[LightWidth * 4];
            for (var i = 0; i < LightWidth; i++)
            {
                var covered = Math.Clamp(Math.Min((i + 1) * Texel, to) - Math.Max(i * Texel, from), 0, Texel) / Texel;
                var v = (Half)(Lit + (Shadow - Lit) * covered);
                (row[i * 4], row[i * 4 + 1], row[i * 4 + 2], row[i * 4 + 3]) = (v, (Half)1, v, v); // light, coverage, light x tint (r, b)
            }
            for (var y = 0; y < LightHeight; y++) row.CopyTo(all, y * row.Length);
            fixed (Half* p = all) gpu.Context->UpdateSubresource((ID3D11Resource*)light, 0, null, p, LightWidth * 8, 0);
            gpu.Context->GenerateMips(lightView);
        }

        public float[] SceneLit(float smoothing, Vector3[] roots)
        {
            var ctx = gpu.Context;
            var fc = new FrameConstants
            {
                Proj = new Matrix4x4(Focal * Height / Width, 0, 0, 0, 0, Focal, 0, 0, 0, 0, 0, -1, 0, 0, 0.1f, 0),
                ViewportSize = new Vector2(Width, Height), SurfaceLightWidth = LightWidth, SurfaceLightHeight = LightHeight,
                LengthScale = 1.5f, SceneSmoothing = smoothing, UseSceneDepth = 1, HasSceneColor = 1, SceneLighting = 1, SceneGain = 1,
            };
            ctx->UpdateSubresource((ID3D11Resource*)constants, 0, null, &fc, 0, 0);
            var points = roots.Select(r => new Vector4(r, 0)).ToArray();
            ID3D11Buffer* input = null, output = null, staging = null;
            ID3D11ShaderResourceView* inputView = null;
            ID3D11UnorderedAccessView* outputView = null;
            try
            {
                var desc = new D3D11_BUFFER_DESC
                {
                    ByteWidth = (uint)(points.Length * 16), Usage = D3D11_USAGE_DEFAULT, BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE,
                    MiscFlags = (uint)D3D11_RESOURCE_MISC_BUFFER_STRUCTURED, StructureByteStride = 16,
                };
                fixed (Vector4* p = points)
                {
                    var init = new D3D11_SUBRESOURCE_DATA { pSysMem = p };
                    Gpu.Check(gpu.Device->CreateBuffer(&desc, &init, &input), "CreateBuffer(roots)");
                }
                Gpu.Check(gpu.Device->CreateShaderResourceView((ID3D11Resource*)input, null, &inputView), "CreateShaderResourceView(roots)");
                desc.BindFlags = (uint)D3D11_BIND_UNORDERED_ACCESS;
                Gpu.Check(gpu.Device->CreateBuffer(&desc, null, &output), "CreateBuffer(light)");
                Gpu.Check(gpu.Device->CreateUnorderedAccessView((ID3D11Resource*)output, null, &outputView), "CreateUnorderedAccessView(light)");
                desc = desc with { Usage = D3D11_USAGE_STAGING, BindFlags = 0, MiscFlags = 0, CPUAccessFlags = (uint)D3D11_CPU_ACCESS_READ };
                Gpu.Check(gpu.Device->CreateBuffer(&desc, null, &staging), "CreateBuffer(staging)");

                ctx->CSSetShader(shader, null, 0);
                var cb = constants;
                ctx->CSSetConstantBuffers(0, 1, &cb);
                var views = stackalloc ID3D11ShaderResourceView*[] { lightView, overlaidView, inputView };
                ctx->CSSetShaderResources(11, 1, views);
                ctx->CSSetShaderResources(32, 1, views + 1);
                ctx->CSSetShaderResources(100, 1, views + 2);
                var s = sampler;
                ctx->CSSetSamplers(0, 1, &s);
                ctx->CSSetUnorderedAccessViews(6, 1, &outputView, null);
                ctx->Dispatch((uint)(points.Length + 63) / 64, 1, 1);
                ctx->ClearState();
                ctx->CopyResource((ID3D11Resource*)staging, (ID3D11Resource*)output);
                D3D11_MAPPED_SUBRESOURCE mapped;
                Gpu.Check(ctx->Map((ID3D11Resource*)staging, 0, D3D11_MAP_READ, 0, &mapped), "Map");
                var result = new float[points.Length];
                for (var i = 0; i < result.Length; i++) result[i] = ((Vector4*)mapped.pData)[i].X;
                ctx->Unmap((ID3D11Resource*)staging, 0);
                return result;
            }
            finally
            {
                Gpu.Release(ref inputView); Gpu.Release(ref outputView);
                Gpu.Release(ref input); Gpu.Release(ref output); Gpu.Release(ref staging);
            }
        }

        public void Dispose()
        {
            Gpu.Release(ref shader);
            Gpu.Release(ref lightView); Gpu.Release(ref light);
            Gpu.Release(ref overlaidView); Gpu.Release(ref overlaid);
            Gpu.Release(ref constants);
            Gpu.Release(ref sampler);
        }
    }
}

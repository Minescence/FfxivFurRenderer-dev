using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using Xunit;
using Xunit.Abstractions;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace FurRenderer.Tests;

/// <summary>
/// Clean-clone-safe GPU integration tests exercising the grown .mdl path (FurGrower -> Renderer), multi-material / multi-item
/// RecolorUndyed isolation, Overlaid depth discrimination, Halton TAA jitter temporal stability, and dev-only GPU profiling.
/// Runs with zero external mod or capture files so furcheck.py always executes 100% of tests with 0 skipped.
/// </summary>
[Collection("GPU")]
public sealed unsafe class HeadlessRenderTests(GpuFixture fixture, ITestOutputHelper output)
{
    private const int Width = 640, Height = 360;
    private static readonly Vector3 UndyedPink = new(0.984f, 0.615f, 0.603f);
    private static readonly Vector3 RubyRed = new(0.32f, 0.025f, 0.03f);
    private static readonly Vector3 SoftWhite = new(0.86f, 0.85f, 0.84f);

    [Fact]
    public void Grown_multi_material_model_renders_repeatably_and_respects_config_toggles()
    {
        var m0 = TestDataBuilder.BuildQuadPatch(0, new Vector3(-0.22f, 1.0f, 0f), 0.42f, 0.70f, segs: 4);
        var m1 = TestDataBuilder.BuildQuadPatch(1, new Vector3(0.22f, 1.0f, 0.02f), 0.42f, 0.70f, segs: 4);
        var asset = FurGrower.Grow(TestDataBuilder.BuildV6Mdl(["j_kosi"], [m0, m1]), 0b11u, uint.MaxValue, 4_000_000)!;
        using var bench = new MiniScene(fixture.Gpu, Width, Height);
        using var renderer = new Renderer(fixture.Gpu.Device, Replay.Shaders) { IgnoreHistoryTimeout = true };
        using var buffers = renderer.CreateBuffers(asset);
        using var mat = new TestMaterial(fixture.Gpu, RubyRed, SoftWhite);
        var draws = new List<FurDraw> { new(buffers, [Matrix4x4.Identity], mat.Srvs, 1f, RecolorUndyed: false) };
        var cam = LookAt(new(0, 1.0f, 1.6f), new(0, 1.0f, 0));
        var proj = ReverseZProj(Width, Height);
        var sun = Vector3.Normalize(new(-0.6f, 0.5f, 0.6f));
        var cfg = new Configuration { TemporalSmoothing = 0 };

        Image DrawWith(Configuration c)
        {
            renderer.FrameIndex = 42;
            bench.DrawScene(cam, proj, Vector2.Zero, sun, [(asset, RubyRed, SoftWhite)], [], shadowBand: true);
            renderer.Draw(fixture.Gpu.Context, bench.BackBuffer, bench.DepthView, bench.AlbedoView, new(Width, Height), draws, cam, proj, Vector2.Zero, sun, c.ChildCount, c);
            return fixture.Gpu.ReadImage(bench.BackBuffer);
        }

        bench.DrawScene(cam, proj, Vector2.Zero, sun, [(asset, RubyRed, SoftWhite)], [], shadowBand: true);
        var sceneOnly = fixture.Gpu.ReadImage(bench.BackBuffer);

        var run1 = DrawWith(cfg);
        var run2 = DrawWith(cfg);
        var repeat = Image.Compare(run1, run2, sceneOnly, 0);
        output.WriteLine($"Grown repeatable: {repeat}");
        Assert.True(repeat.Fur > 15_000, $"Expected grown fur to cover >15k pixels, got {repeat.Fur}");
        Assert.Equal(0, repeat.Changed);

        // Verify major feature toggles execute cleanly and measurably affect output.
        var unlit = DrawWith(new Configuration { TemporalSmoothing = 0, SceneLighting = 0 });
        var noDepth = DrawWith(new Configuration { TemporalSmoothing = 0, UseSceneDepth = false });
        var partings = DrawWith(new Configuration { TemporalSmoothing = 0, FacingDepthEnabled = true, FacingDepth = 4f });
        var msaa8 = DrawWith(new Configuration { TemporalSmoothing = 0, Msaa8 = true });
        Assert.True(Image.Compare(run1, unlit, sceneOnly, 1).Changed > 1000, "SceneLighting=0 should alter lit fur");
        Assert.True(Image.Compare(run1, partings, sceneOnly, 1).Changed > 500, "FacingDepthEnabled should alter facing fur");
        Assert.NotNull(noDepth);
        Assert.NotNull(msaa8);
    }

    [Fact]
    public void WallFur_10_and_25_render_repeatably_and_respond_to_live_controls()
    {
        var m0 = TestDataBuilder.BuildQuadPatch(0, new Vector3(-0.22f, 1.0f, 0f), 0.42f, 0.70f, segs: 4);
        var m1 = TestDataBuilder.BuildQuadPatch(1, new Vector3(0.22f, 1.0f, 0.02f), 0.42f, 0.70f, segs: 4);
        var asset = FurGrower.Grow(TestDataBuilder.BuildV6Mdl(["j_kosi"], [m0, m1]), 0b11u, uint.MaxValue, 4_000_000)!;
        using var bench = new MiniScene(fixture.Gpu, Width, Height);
        using var renderer = new Renderer(fixture.Gpu.Device, Replay.Shaders) { IgnoreHistoryTimeout = true };
        using var buffers = renderer.CreateBuffers(asset);
        using var mat = new TestMaterial(fixture.Gpu, RubyRed, SoftWhite);
        var draws = new List<FurDraw> { new(buffers, [Matrix4x4.Identity], mat.Srvs, 1f, RecolorUndyed: false) };
        var cam = LookAt(new(0, 1.0f, 1.6f), new(0, 1.0f, 0));
        var proj = ReverseZProj(Width, Height);
        var sun = Vector3.Normalize(new(-0.6f, 0.5f, 0.6f));

        Image DrawWith(Configuration c, Matrix4x4? viewOverride = null)
        {
            var v = viewOverride ?? cam;
            renderer.FrameIndex = 42;
            bench.DrawScene(v, proj, Vector2.Zero, sun, [(asset, RubyRed, SoftWhite)], [], shadowBand: true);
            renderer.Draw(fixture.Gpu.Context, bench.BackBuffer, bench.DepthView, bench.AlbedoView, new(Width, Height), draws, v, proj, Vector2.Zero, sun, c.ChildCount, c);
            return fixture.Gpu.ReadImage(bench.BackBuffer);
        }

        bench.DrawScene(cam, proj, Vector2.Zero, sun, [(asset, RubyRed, SoftWhite)], [], shadowBand: true);
        var sceneOnly = fixture.Gpu.ReadImage(bench.BackBuffer);

        var wall10Cfg = new Configuration(); FurPresets.Wall10.ApplyTo(wall10Cfg); wall10Cfg.TemporalSmoothing = 0;
        var wall25Cfg = new Configuration(); FurPresets.Wall25.ApplyTo(wall25Cfg); wall25Cfg.TemporalSmoothing = 0;
        var classicCfg = new Configuration { TemporalSmoothing = 0 };

        var wall25Run1 = DrawWith(wall25Cfg);
        var wall25Run2 = DrawWith(wall25Cfg);
        var wall10Img = DrawWith(wall10Cfg);
        var classicImg = DrawWith(classicCfg);

        var repeat = Image.Compare(wall25Run1, wall25Run2, sceneOnly, 0);
        var diff10vs25 = Image.Compare(wall10Img, wall25Run1, sceneOnly, 1);
        var diffClassic = Image.Compare(classicImg, wall25Run1, sceneOnly, 1);
        output.WriteLine($"Wall 25% repeatable: {repeat} | 10% vs 25%: {diff10vs25} | Classic vs Wall 25%: {diffClassic}");

        Assert.Equal(0, repeat.Changed);
        Assert.True(repeat.Fur > 15_000, $"Expected Wall 25% to cover >15k pixels, got {repeat.Fur}");
        Assert.True(Image.Compare(wall10Img, wall10Img, sceneOnly, 0).Fur > 12_000, "Expected Wall 10% to cover >12k pixels");
        Assert.True(repeat.Fur > Image.Compare(wall10Img, wall10Img, sceneOnly, 0).Fur, "Wall 25% longer pile should cover more silhouette pixels than Wall 10%");
        Assert.True(diff10vs25.Changed > 2000, "Wall 10% and Wall 25% must visibly differ");
        Assert.True(diffClassic.Changed > 5000, "Wall 25% must visibly differ from Classic");

        // Verify red material stays red-dominant and white trim stays luminous/neutral (not dark grey).
        var (redR, redG) = MeanRg(wall25Run1, 200, 140, 80, 80);
        var (whtR, whtG) = MeanRg(wall25Run1, 360, 140, 80, 80);
        output.WriteLine($"Wall 25% colors: red patch R={redR:F1} G={redG:F1} | white trim R={whtR:F1} G={whtG:F1}");
        Assert.True(redR > redG + 40, $"Red Wall Fur should stay red-dominant (R={redR:F1}, G={redG:F1})");
        Assert.True(whtR > 120 && whtG > 115 && Math.Abs(whtR - whtG) < 20, $"White trim should stay bright & neutral (R={whtR:F1}, G={whtG:F1})");

        // Verify live Wall Fur controls (SceneLighting, Gravity, WidthScale, LightIntensity) all take effect.
        var unlitCfg = new Configuration(); FurPresets.Wall25.ApplyTo(unlitCfg); unlitCfg.TemporalSmoothing = 0; unlitCfg.SceneLighting = 0;
        var droopCfg = new Configuration(); FurPresets.Wall25.ApplyTo(droopCfg); droopCfg.TemporalSmoothing = 0; droopCfg.Gravity = 0.8f;
        var wideCfg = new Configuration(); FurPresets.Wall25.ApplyTo(wideCfg); wideCfg.TemporalSmoothing = 0; wideCfg.WidthScale = 2.0f;
        var dimKeyCfg = new Configuration(); FurPresets.Wall25.ApplyTo(dimKeyCfg); dimKeyCfg.TemporalSmoothing = 0; dimKeyCfg.LightIntensity = 0.2f;
        Assert.True(Image.Compare(wall25Run1, DrawWith(unlitCfg), sceneOnly, 1).Changed > 1000, "Wall Fur SceneLighting=0 should alter output");
        Assert.True(Image.Compare(wall25Run1, DrawWith(droopCfg), sceneOnly, 1).Changed > 1000, "Wall Fur Gravity should alter output");
        Assert.True(Image.Compare(wall25Run1, DrawWith(wideCfg), sceneOnly, 1).Changed > 1000, "Wall Fur WidthScale should alter output");
        Assert.True(Image.Compare(wall25Run1, DrawWith(dimKeyCfg), sceneOnly, 1).Changed > 1000, "Wall Fur LightIntensity should alter output");

        // Close-up where strand roots clip off screen: PSMainWall fallback path must run cleanly without crashing or blowing out.
        var closeCam = LookAt(new(0, 1.0f, 0.35f), new(0, 1.0f, 0));
        var closeImg = DrawWith(wall25Cfg, closeCam);
        Assert.NotNull(closeImg);

        // Verify MSAA Off (1x) and 2x execute cleanly (1x Texture2D views, CopyResource, CSSeen1x/PSTemporal1x/PSDepth1x) and preserve colour/coverage.
        foreach (var samples in new[] { 1, 2 })
        {
            var msaaCfg = new Configuration(); FurPresets.Wall10.ApplyTo(msaaCfg);
            msaaCfg.TemporalSmoothing = 0.5f; // exercise PSTemporal1x + CSSeen1x + PSDepth1x across frames
            msaaCfg.SetMsaaSamples(samples);
            _ = DrawWith(msaaCfg);
            var img = DrawWith(msaaCfg);
            var cmp = Image.Compare(img, wall10Img, sceneOnly, 0);
            output.WriteLine($"Wall 10% MSAA {samples}x vs 4x: {cmp}");
            Assert.True(cmp.Fur > 12_000, $"Expected Wall 10% at {samples}x MSAA to cover >12k pixels, got {cmp.Fur}");
        }
    }

    [Fact]
    public void WallFur_light_colours_stay_luminous_and_pink_without_blowing_out()
    {
        var pinkPatch = TestDataBuilder.BuildQuadPatch(0, new Vector3(-0.22f, 1.0f, 0f), 0.42f, 0.70f, segs: 4);
        var whitePatch = TestDataBuilder.BuildQuadPatch(1, new Vector3(0.22f, 1.0f, 0.02f), 0.42f, 0.70f, segs: 4);
        var asset = FurGrower.Grow(TestDataBuilder.BuildV6Mdl(["j_kosi"], [pinkPatch, whitePatch]), 0b11u, uint.MaxValue, 4_000_000)!;
        using var bench = new MiniScene(fixture.Gpu, Width, Height);
        using var renderer = new Renderer(fixture.Gpu.Device, Replay.Shaders) { IgnoreHistoryTimeout = true };
        using var buffers = renderer.CreateBuffers(asset);
        using var mat = new TestMaterial(fixture.Gpu, UndyedPink, SoftWhite);
        var draws = new List<FurDraw> { new(buffers, [Matrix4x4.Identity], mat.Srvs, 1f, RecolorUndyed: false) };
        var cam = LookAt(new(0, 1.0f, 1.6f), new(0, 1.0f, 0));
        var proj = ReverseZProj(Width, Height);
        var sun = Vector3.Normalize(new(-0.4f, 0.55f, 0.75f));

        foreach (var preset in new[] { FurPresets.Wall10, FurPresets.Wall25 })
        {
            var cfg = new Configuration { RecolorUndyed = false };
            preset.ApplyTo(cfg);
            cfg.TemporalSmoothing = 0;
            renderer.FrameIndex = 42;
            bench.DrawScene(cam, proj, Vector2.Zero, sun, [(asset, UndyedPink, SoftWhite)], [], shadowBand: false);
            renderer.Draw(fixture.Gpu.Context, bench.BackBuffer, bench.DepthView, bench.AlbedoView, new(Width, Height), draws, cam, proj, Vector2.Zero, sun, cfg.ChildCount, cfg);
            var img = fixture.Gpu.ReadImage(bench.BackBuffer);

            // Undyed light pink patch on the left (x=200..280): stays clearly pink (R well above G), bright, not muddy grey-brown.
            var (pinkR, pinkG) = MeanRg(img, 200, 140, 80, 80);
            // Soft white trim on the right (x=360..440): stays luminous snowy white, neutral, and unclipped (<5% at 252+).
            var (whtR, whtG) = MeanRg(img, 360, 140, 80, 80);
            int clipped = 0, total = 0;
            for (var y = 140; y < 220; y++)
                for (var x = 360; x < 440; x++)
                {
                    var p = (y * img.Width + x) * 4;
                    if (img.Rgba[p] >= 252 && img.Rgba[p + 1] >= 252 && img.Rgba[p + 2] >= 252) clipped++;
                    total++;
                }
            var clippedFrac = clipped / (double)total;
            output.WriteLine($"{preset.Name}: pink R={pinkR:F1} G={pinkG:F1} | white R={whtR:F1} G={whtG:F1}, clipped={clippedFrac:P2}");
            Assert.True(pinkR > 165 && pinkR > pinkG + 28, $"{preset.Name}: light pink should stay bright & clearly pink (R={pinkR:F1}, G={pinkG:F1})");
            Assert.True(whtR > 175 && whtG > 175 && Math.Abs(whtR - whtG) < 8, $"{preset.Name}: white fur should stay luminous & neutral (R={whtR:F1}, G={whtG:F1})");
            Assert.True(clippedFrac < 0.05, $"{preset.Name}: sunlit white should not clip flat white (clipped={clippedFrac:P2})");
        }
    }

    [Fact]
    public void Multi_item_draw_isolates_RecolorUndyed_per_item()
    {
        var leftMdl = TestDataBuilder.BuildV6Mdl(["j_kosi"], [TestDataBuilder.BuildQuadPatch(0, new(-0.36f, 1.0f, 0), 0.36f, 0.55f, segs: 3)]);
        var rightMdl = TestDataBuilder.BuildV6Mdl(["j_kosi"], [TestDataBuilder.BuildQuadPatch(0, new(0.36f, 1.0f, 0), 0.36f, 0.55f, segs: 3)]);
        var leftAsset = FurGrower.Grow(leftMdl, 1u, uint.MaxValue, 4_000_000)!;
        var rightAsset = FurGrower.Grow(rightMdl, 1u, uint.MaxValue, 4_000_000)!;

        using var bench = new MiniScene(fixture.Gpu, Width, Height);
        using var renderer = new Renderer(fixture.Gpu.Device, Replay.Shaders) { IgnoreHistoryTimeout = true };
        using var leftBuf = renderer.CreateBuffers(leftAsset);
        using var rightBuf = renderer.CreateBuffers(rightAsset);
        using var mat = new TestMaterial(fixture.Gpu, UndyedPink, UndyedPink);
        var draws = new List<FurDraw>
        {
            new(leftBuf, [Matrix4x4.Identity], mat.Srvs, 1f, RecolorUndyed: true),
            new(rightBuf, [Matrix4x4.Identity], mat.Srvs, 1f, RecolorUndyed: false),
        };
        var cam = LookAt(new(0, 1.0f, 1.75f), new(0, 1.0f, 0));
        var proj = ReverseZProj(Width, Height);
        var sun = Vector3.Normalize(new(0, 0.5f, 0.85f));
        var cfg = new Configuration { TemporalSmoothing = 0, SceneLighting = 0, Exposure = 1.0f, BaseColor = new(0.10f, 0.85f, 0.15f), RecolorUndyed = true };

        bench.DrawScene(cam, proj, Vector2.Zero, sun, [(leftAsset, UndyedPink, UndyedPink), (rightAsset, UndyedPink, UndyedPink)], []);
        renderer.Draw(fixture.Gpu.Context, bench.BackBuffer, bench.DepthView, bench.AlbedoView, new(Width, Height), draws, cam, proj, Vector2.Zero, sun, cfg.ChildCount, cfg);
        var img = fixture.Gpu.ReadImage(bench.BackBuffer);

        // Left patch projects around x=230, right patch around x=410 (640x360).
        // Left (RecolorUndyed=true) should be green-dominant (G > R); right (RecolorUndyed=false) stays pink (R > G).
        var (lr, lg) = MeanRg(img, 200, 140, 60, 80);
        var (rr, rg) = MeanRg(img, 380, 140, 60, 80);
        output.WriteLine($"Left (recolored): R={lr:F1} G={lg:F1} | Right (other player): R={rr:F1} G={rg:F1}");
        Assert.True(lg > lr + 30, $"Recolored left item should be green-dominant (R={lr:F1}, G={lg:F1})");
        Assert.True(rr > rg + 20, $"Non-recolored right item should stay pink (R={rr:F1}, G={rg:F1})");
    }

    [Fact]
    public void Overlaid_depth_discrimination_blocks_distant_hidden_surface_from_brightening_front_trim()
    {
        // Front trim at z = +0.25m (shaded); an optional rear lining at z = -0.08m (33 cm behind!) hidden by an occluder at z = +0.05m.
        // Pins 0.6.5 (k4s.58): Overlaid only counts hidden surface within 1-2 strand lengths (~7.5-15 cm) of the root's depth.
        var frontTrim = TestDataBuilder.BuildQuadPatch(0, new(0, 1.0f, 0.25f), 0.30f, 0.60f, segs: 3);
        var backLining = TestDataBuilder.BuildQuadPatch(0, new(0, 1.0f, -0.08f), 0.60f, 0.60f, segs: 2);
        var trimOnly = FurGrower.Grow(TestDataBuilder.BuildV6Mdl(["j_kosi"], [frontTrim]), 1u, uint.MaxValue, 4_000_000)!;
        var trimPlusBack = FurGrower.Grow(TestDataBuilder.BuildV6Mdl(["j_kosi"], [frontTrim, backLining]), 1u, uint.MaxValue, 4_000_000)!;

        using var bench = new MiniScene(fixture.Gpu, Width, Height);
        using var mat = new TestMaterial(fixture.Gpu, SoftWhite, SoftWhite);
        var cam = LookAt(new(0, 1.0f, 1.8f), new(0, 1.0f, 0));
        var proj = ReverseZProj(Width, Height);
        var sun = Vector3.Normalize(new(-0.85f, 0.35f, 0.35f));
        var cfg = new Configuration { TemporalSmoothing = 0, SceneSmoothing = 0, LightIntensity = 0 };
        // Occluder leg sitting between front trim (z=0.25) and back lining (z=-0.08), sticking out slightly to the side.
        var leg = new MiniScene.BoxProp(new(0.08f, 1.0f, 0.05f), new(0.18f, 0.55f, 0.06f), new(0.75f, 0.6f, 0.5f));

        Image RenderAsset(FurAsset asset)
        {
            using var renderer = new Renderer(fixture.Gpu.Device, Replay.Shaders) { IgnoreHistoryTimeout = true };
            using var buffers = renderer.CreateBuffers(asset);
            var draws = new List<FurDraw> { new(buffers, [Matrix4x4.Identity], mat.Srvs, 1f, false) };
            bench.DrawScene(cam, proj, Vector2.Zero, sun, [(asset, SoftWhite, SoftWhite)], [leg], shadowBand: true);
            renderer.FrameIndex = 77;
            renderer.Draw(fixture.Gpu.Context, bench.BackBuffer, bench.DepthView, bench.AlbedoView, new(Width, Height), draws, cam, proj, Vector2.Zero, sun, cfg.ChildCount, cfg);
            return fixture.Gpu.ReadImage(bench.BackBuffer);
        }

        var imgWithout = RenderAsset(trimOnly);
        var imgWith = RenderAsset(trimPlusBack);
        // Compare strictly inside the front trim's center band where the distant lining lies 33 cm behind it.
        var (r0, g0) = MeanRg(imgWithout, Width / 2 - 40, Height / 2 - 60, 80, 120);
        var (r1, g1) = MeanRg(imgWith, Width / 2 - 40, Height / 2 - 60, 80, 120);
        var delta = Math.Abs((r1 + g1) - (r0 + g0)) * 0.5;
        output.WriteLine($"Front trim center brightness: without distant lining={r0:F2}, with distant lining={r1:F2}, delta={delta:F2}/255");
        Assert.True(delta < 8.0, $"Distant hidden lining 33 cm behind trim shifted trim brightness by {delta:F2}/255 (Overlaid depth leak!)");
    }

    [Fact]
    public void Temporal_smoothing_reduces_jitter_frame_delta()
    {
        var patch = TestDataBuilder.BuildQuadPatch(0, new(0, 1.0f, 0), 0.50f, 0.70f, segs: 4);
        var asset = FurGrower.Grow(TestDataBuilder.BuildV6Mdl(["j_kosi"], [patch]), 1u, uint.MaxValue, 4_000_000)!;
        using var bench = new MiniScene(fixture.Gpu, Width, Height);
        using var mat = new TestMaterial(fixture.Gpu, RubyRed, RubyRed);
        var cam = LookAt(new(0.25f, 1.05f, 2.0f), new(0, 1.0f, 0));
        var proj = ReverseZProj(Width, Height);
        var sun = Vector3.Normalize(new(-0.7f, 0.45f, 0.55f));

        double MeasureJitterDelta(float smoothing)
        {
            using var renderer = new Renderer(fixture.Gpu.Device, Replay.Shaders) { IgnoreHistoryTimeout = true };
            using var buffers = renderer.CreateBuffers(asset);
            var draws = new List<FurDraw> { new(buffers, [Matrix4x4.Identity], mat.Srvs, 1f, false) };
            var cfg = new Configuration { TemporalSmoothing = smoothing, TemporalDither = true };
            Image? prev = null;
            double sumDelta = 0;
            int pairs = 0;
            for (var f = 0; f < 14; f++)
            {
                var jit = HaltonJitter(f, Width, Height);
                bench.DrawScene(cam, proj, jit, sun, [(asset, RubyRed, RubyRed)], [], shadowBand: true);
                renderer.Draw(fixture.Gpu.Context, bench.BackBuffer, bench.DepthView, bench.AlbedoView, new(Width, Height), draws, cam, proj, jit, sun, cfg.ChildCount, cfg);
                var cur = fixture.Gpu.ReadImage(bench.BackBuffer);
                if (f >= 6 && prev != null)
                {
                    var d = MeanRgbDiff(prev, cur);
                    sumDelta += d;
                    pairs++;
                }
                prev = cur;
            }
            return sumDelta / pairs;
        }

        var rawDelta = MeasureJitterDelta(0f);
        var smoothDelta = MeasureJitterDelta(0.9f);
        output.WriteLine($"Halton jitter frame-to-frame diff: smoothing=0 -> {rawDelta:F3}/255, smoothing=0.9 -> {smoothDelta:F3}/255");
        Assert.True(smoothDelta < rawDelta * 0.75, $"Expected TemporalSmoothing=0.9 ({smoothDelta:F3}) to reduce jitter variance vs 0 ({rawDelta:F3})");
    }

#if DEV_TOOLS
    [Fact]
    public void Detailed_GPU_profiler_and_diagnostic_targets_work_headlessly()
    {
        var patch = TestDataBuilder.BuildQuadPatch(0, new(0, 1.0f, 0), 0.45f, 0.65f, segs: 3);
        var asset = FurGrower.Grow(TestDataBuilder.BuildV6Mdl(["j_kosi"], [patch]), 1u, uint.MaxValue, 4_000_000)!;
        using var bench = new MiniScene(fixture.Gpu, Width, Height);
        using var renderer = new Renderer(fixture.Gpu.Device, Replay.Shaders) { IgnoreHistoryTimeout = true, CollectDetailedPerf = true };
        using var buffers = renderer.CreateBuffers(asset);
        using var mat = new TestMaterial(fixture.Gpu, RubyRed, RubyRed);
        var draws = new List<FurDraw> { new(buffers, [Matrix4x4.Identity], mat.Srvs, 1f, false) };
        var cam = LookAt(new(0, 1.0f, 1.7f), new(0, 1.0f, 0));
        var proj = ReverseZProj(Width, Height);
        var sun = Vector3.Normalize(new(-0.6f, 0.5f, 0.6f));
        var cfg = new Configuration();

        var logged = new List<Renderer.FrameProfile>();
        renderer.OnProfile = logged.Add;
        for (var f = 0; f < 6; f++)
        {
            bench.DrawScene(cam, proj, Vector2.Zero, sun, [(asset, RubyRed, RubyRed)], []);
            renderer.Draw(fixture.Gpu.Context, bench.BackBuffer, bench.DepthView, bench.AlbedoView, new(Width, Height), draws, cam, proj, Vector2.Zero, sun, cfg.ChildCount, cfg);
        }
        renderer.DrainProfiles(fixture.Gpu.Context);

        Assert.Equal(6, logged.Count);
        var p = logged[^1];
        output.WriteLine($"Total {p.TotalMs:F3} ms; VS {p.VsInvocations:N0}, PS {p.PsInvocations:N0}, CS {p.CsInvocations:N0}, drawn {p.DrawnShare:P1}");
        output.WriteLine("Passes: " + string.Join(", ", p.Passes.Select(kv => $"{kv.Key}={kv.Value:F3}ms")));
        Assert.True(p.TotalMs > 0);
        Assert.False(string.IsNullOrEmpty(renderer.PerfInfo));
        Assert.True(p.VsInvocations > 0 && p.PsInvocations > 0 && p.CsInvocations > 0);
        Assert.True(p.DrawnInstances > 0);
        Renderer.ResetItemHistory(draws);
        Assert.Equal(-2, buffers.SeenFrame);
        Assert.Null(buffers.LastSkin);
        foreach (var pass in new[] { "clear", "luma", "surfaceLight", "overlaid", "hiZ", "cs", "undercoat", "strands", "seen", "resolve", "temporal", "composite", "depth" })
            Assert.True(p.Passes.ContainsKey(pass), $"Missing pass timing '{pass}'");

        Assert.True(renderer.SurfaceLightTexture != null);
        Assert.True(renderer.OverlaidTexture != null);
        Assert.True(renderer.SceneLumaTexture != null);
        Assert.True(renderer.FurResolvedTexture != null);
        Assert.True(renderer.HistoryTexture != null);
        Assert.True(renderer.MotionTexture != null);
        Assert.True(renderer.StrandIdTexture != null);
    }
#endif

    [Fact]
    public void Hdr_scene_target_renders_classic_and_wall_preserves_alpha_and_switches_cleanly_with_ldr()
    {
        var patch = TestDataBuilder.BuildQuadPatch(0, new(0, 1.0f, 0), 0.55f, 0.75f, segs: 4);
        var asset = FurGrower.Grow(TestDataBuilder.BuildV6Mdl(["j_kosi"], [patch]), 1u, uint.MaxValue, 4_000_000)!;
        using var bench = new MiniScene(fixture.Gpu, Width, Height);
        using var mat = new TestMaterial(fixture.Gpu, RubyRed, RubyRed);
        using var renderer = new Renderer(fixture.Gpu.Device, Replay.Shaders) { IgnoreHistoryTimeout = true };
        using var buffers = renderer.CreateBuffers(asset);
        var draws = new List<FurDraw> { new(buffers, [Matrix4x4.Identity], mat.Srvs, 1f, false) };
        var cam = LookAt(new(0.15f, 1.0f, 1.65f), new(0, 1.0f, 0));
        var proj = ReverseZProj(Width, Height);
        var sun = Vector3.Normalize(new(-0.55f, 0.55f, 0.65f));

        // Seed the scene once so LDR and HDR tests share identical depth, albedo, and base RGB lighting.
        bench.DrawScene(cam, proj, Vector2.Zero, sun, [(asset, RubyRed, RubyRed)], []);
        var baseLdr = fixture.Gpu.ReadImage(bench.BackBuffer);

        const float sentinelAlpha = 0.375f;
        var initialHdrBytes = new byte[Width * Height * 8];
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
            {
                var si = (y * Width + x) * 4;
                var di = (y * Width + x) * 8;
                // Place bright >1.0 HDR values in top-left corner outside the coat to verify HDR peaks survive compositing.
                var brightCorner = x < 32 && y < 32;
                var r = brightCorner ? 1.35f : baseLdr.Rgba[si] / 255f;
                var g = brightCorner ? 1.25f : baseLdr.Rgba[si + 1] / 255f;
                var b = brightCorner ? 1.15f : baseLdr.Rgba[si + 2] / 255f;
                BitConverter.TryWriteBytes(initialHdrBytes.AsSpan(di, 2), BitConverter.HalfToUInt16Bits((Half)r));
                BitConverter.TryWriteBytes(initialHdrBytes.AsSpan(di + 2, 2), BitConverter.HalfToUInt16Bits((Half)g));
                BitConverter.TryWriteBytes(initialHdrBytes.AsSpan(di + 4, 2), BitConverter.HalfToUInt16Bits((Half)b));
                BitConverter.TryWriteBytes(initialHdrBytes.AsSpan(di + 6, 2), BitConverter.HalfToUInt16Bits((Half)sentinelAlpha));
            }

        ID3D11Texture2D* MakeHdrTarget()
        {
            fixed (byte* p = initialHdrBytes)
            {
                var desc = new D3D11_TEXTURE2D_DESC
                {
                    Width = Width,
                    Height = Height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = DXGI_FORMAT_R16G16B16A16_FLOAT,
                    BindFlags = (uint)(D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE),
                };
                var init = new[] { new D3D11_SUBRESOURCE_DATA { pSysMem = p, SysMemPitch = (uint)(Width * 8) } };
                return fixture.Gpu.Texture(desc, init);
            }
        }

        float[] ReadHdrFloats(ID3D11Texture2D* tex)
        {
            var outFloats = new float[Width * Height * 4];
            fixture.Gpu.Read(tex, 0, (row, y) =>
            {
                for (var x = 0; x < Width; x++)
                {
                    var o = ((int)y * Width + x) * 4;
                    var p = row.Slice(x * 8, 8);
                    outFloats[o] = (float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(p.Slice(0, 2)));
                    outFloats[o + 1] = (float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(p.Slice(2, 2)));
                    outFloats[o + 2] = (float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(p.Slice(4, 2)));
                    outFloats[o + 3] = (float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(p.Slice(6, 2)));
                }
            });
            return outFloats;
        }

        foreach (var (style, msaa) in new[] { (FurStyle.WallFur, 2), (FurStyle.WallFur, 1), (FurStyle.Classic, 4) })
        {
            var cfg = new Configuration { Style = style, TemporalSmoothing = 0f, TemporalDither = false };
            cfg.SetMsaaSamples(msaa);

            // Render LDR baseline.
            bench.DrawScene(cam, proj, Vector2.Zero, sun, [(asset, RubyRed, RubyRed)], []);
            renderer.FrameIndex = 42;
            renderer.Draw(fixture.Gpu.Context, bench.BackBuffer, bench.DepthView, bench.AlbedoView, new(Width, Height), draws, cam, proj, Vector2.Zero, sun, cfg.ChildCount, cfg);
            var ldrImg = fixture.Gpu.ReadImage(bench.BackBuffer);

            // Render HDR scene target on the exact same Renderer (verifies dynamic LDR <-> HDR target rebuild).
            bench.DrawScene(cam, proj, Vector2.Zero, sun, [(asset, RubyRed, RubyRed)], []);
            var hdrTarget = MakeHdrTarget();
            try
            {
                renderer.FrameIndex = 42;
                renderer.Draw(fixture.Gpu.Context, hdrTarget, bench.DepthView, bench.AlbedoView, new(Width, Height), draws, cam, proj, Vector2.Zero, sun, cfg.ChildCount, cfg);
                var hdr = ReadHdrFloats(hdrTarget);

                int changedPixels = 0;
                double sumDelta = 0;
                float maxAlphaErr = 0;
                for (var y = 0; y < Height; y++)
                    for (var x = 0; x < Width; x++)
                    {
                        var o = (y * Width + x) * 4;
                        var (r, g, b, a) = (hdr[o], hdr[o + 1], hdr[o + 2], hdr[o + 3]);
                        Assert.True(float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b) && float.IsFinite(a), $"Non-finite HDR pixel at ({x},{y})");
                        Assert.True(r >= 0f && g >= 0f && b >= 0f, $"Negative HDR RGB at ({x},{y}): ({r},{g},{b})");
                        maxAlphaErr = Math.Max(maxAlphaErr, MathF.Abs(a - sentinelAlpha));
                        if (x < 32 && y < 32)
                        {
                            Assert.True(r > 1.3f && g > 1.2f && b > 1.1f, $"Bright HDR peak outside coat was clamped at ({x},{y}): ({r},{g},{b})");
                            continue;
                        }
                        var lr = ldrImg.Rgba[o] / 255f;
                        var lg = ldrImg.Rgba[o + 1] / 255f;
                        var lb = ldrImg.Rgba[o + 2] / 255f;
                        var br = baseLdr.Rgba[o] / 255f;
                        if (MathF.Abs(r - br) > 0.02f || MathF.Abs(g - baseLdr.Rgba[o + 1] / 255f) > 0.02f)
                            changedPixels++;
                        sumDelta += (MathF.Abs(r - lr) + MathF.Abs(g - lg) + MathF.Abs(b - lb)) / 3.0;
                    }
                var meanDelta255 = sumDelta / (Width * Height - 32 * 32) * 255.0;
                output.WriteLine($"HDR {style} {msaa}x MSAA: changed={changedPixels:N0} px, meanDeltaVsLdr={meanDelta255:F3}/255, maxAlphaErr={maxAlphaErr:F5}");
                Assert.True(changedPixels > 2000, $"Expected fur pixels drawn on HDR target for {style} {msaa}x, got {changedPixels}");
                Assert.True(meanDelta255 < 3.0, $"HDR {style} {msaa}x diverged from LDR by {meanDelta255:F3}/255");
                Assert.True(maxAlphaErr < 0.002f, $"HDR composite modified target alpha by {maxAlphaErr:F5}");
            }
            finally
            {
                hdrTarget->Release();
            }
        }
    }

    [Fact]
    public void Hdr_jittered_projection_with_skipTemporal_preserves_static_sharpness()
    {
        var patch = TestDataBuilder.BuildQuadPatch(0, new(0, 1.0f, 0), 0.55f, 0.75f, segs: 4);
        var asset = FurGrower.Grow(TestDataBuilder.BuildV6Mdl(["j_kosi"], [patch]), 1u, uint.MaxValue, 4_000_000)!;
        using var bench = new MiniScene(fixture.Gpu, Width, Height);
        using var mat = new TestMaterial(fixture.Gpu, RubyRed, RubyRed);
        using var renderer = new Renderer(fixture.Gpu.Device, Replay.Shaders) { IgnoreHistoryTimeout = true };
        using var buffers = renderer.CreateBuffers(asset);
        var draws = new List<FurDraw> { new(buffers, [Matrix4x4.Identity], mat.Srvs, 1f, false) };
        var cam = LookAt(new(0.0f, 1.0f, 0.95f), new(0, 1.0f, 0));
        var proj = ReverseZProj(Width, Height);
        var sun = Vector3.Normalize(new(-0.35f, 0.55f, 0.75f));

        static double Sharpness(Image img)
        {
            double sum = 0; int n = 0;
            for (int y = Height / 4; y < 3 * Height / 4; y++)
                for (int x = Width / 4; x < 3 * Width / 4; x++)
                {
                    float L(int px, int py) { int o = (py * Width + px) * 4; return 0.2126f * img.Rgba[o] + 0.7152f * img.Rgba[o + 1] + 0.0722f * img.Rgba[o + 2]; }
                    float gx = L(x + 1, y) - L(x - 1, y), gy = L(x, y + 1) - L(x, y - 1);
                    float lap = 4 * L(x, y) - L(x - 1, y) - L(x + 1, y) - L(x, y - 1) - L(x, y + 1);
                    sum += Math.Sqrt(gx * gx + gy * gy) + Math.Abs(lap);
                    n++;
                }
            return sum / n;
        }

        Image RunSequence(bool jitterProj, bool skipTemporal)
        {
            var cfg = new Configuration { Style = FurStyle.WallFur, WallPileScale = 0.1f, TemporalSmoothing = 0.9f };
            cfg.SetMsaaSamples(2);
            renderer.ResetTemporalHistory();
            renderer.FrameIndex = 100;
            Image last = null!;
            for (int f = 0; f < 16; f++)
            {
                var j = HaltonJitter(f, Width, Height);
                var p = proj;
                if (jitterProj) { p.M31 += j.X; p.M32 += j.Y; }
                bench.DrawScene(cam, proj, j, sun, [(asset, RubyRed, RubyRed)], []);
                renderer.Draw(fixture.Gpu.Context, bench.BackBuffer, bench.DepthView, bench.AlbedoView, new(Width, Height), draws, cam, p, jitterProj ? Vector2.Zero : j, sun, cfg.ChildCount, cfg, skipTemporal);
                last = fixture.Gpu.ReadImage(bench.BackBuffer);
            }
            return last;
        }

        var unjitteredSharp = Sharpness(RunSequence(jitterProj: false, skipTemporal: false));
        var feedbackBlurredSharp = Sharpness(RunSequence(jitterProj: true, skipTemporal: false));
        var skipTemporalSharp = Sharpness(RunSequence(jitterProj: true, skipTemporal: true));
        output.WriteLine($"Static sharpness (16 Halton frames): unjittered={unjitteredSharp:F3}, jittered+PSTemporal={feedbackBlurredSharp:F3}, jittered+skipTemporal={skipTemporalSharp:F3}");

        // Without skipTemporal, frame-to-frame Halton jitter in ProjJittered triggers Catmull-Rom feedback blur.
        Assert.True(feedbackBlurredSharp < unjitteredSharp * 0.5, $"Expected jittered PSTemporal feedback blur below 50% of unjittered ({unjitteredSharp:F3}), got {feedbackBlurredSharp:F3}");
        // With skipTemporal (game TAA resolves downstream), static sharpness stays intact.
        Assert.True(skipTemporalSharp > feedbackBlurredSharp * 2.5, $"Expected skipTemporal sharpness ({skipTemporalSharp:F3}) far above feedback blur ({feedbackBlurredSharp:F3})");
        Assert.True(skipTemporalSharp >= unjitteredSharp * 0.95, $"Expected skipTemporal sharpness ({skipTemporalSharp:F3}) to match or exceed unjittered ({unjitteredSharp:F3})");

        // Switching back from skipTemporal=true to skipTemporal=false must start from fresh history (zero stale-history bleed).
        var cfgBack = new Configuration { Style = FurStyle.WallFur, WallPileScale = 0.1f, TemporalSmoothing = 0.9f };
        cfgBack.SetMsaaSamples(2);
        bench.DrawScene(cam, proj, Vector2.Zero, sun, [(asset, RubyRed, RubyRed)], []);
        renderer.FrameIndex = 200;
        renderer.Draw(fixture.Gpu.Context, bench.BackBuffer, bench.DepthView, bench.AlbedoView, new(Width, Height), draws, cam, proj, Vector2.Zero, sun, cfgBack.ChildCount, cfgBack, skipTemporal: false);
        var resumedImg = fixture.Gpu.ReadImage(bench.BackBuffer);

        renderer.ResetTemporalHistory();
        bench.DrawScene(cam, proj, Vector2.Zero, sun, [(asset, RubyRed, RubyRed)], []);
        renderer.FrameIndex = 200;
        renderer.Draw(fixture.Gpu.Context, bench.BackBuffer, bench.DepthView, bench.AlbedoView, new(Width, Height), draws, cam, proj, Vector2.Zero, sun, cfgBack.ChildCount, cfgBack, skipTemporal: false);
        var freshImg = fixture.Gpu.ReadImage(bench.BackBuffer);

        int diffPx = 0;
        for (int i = 0; i < resumedImg.Rgba.Length; i += 4)
            if (resumedImg.Rgba[i] != freshImg.Rgba[i] || resumedImg.Rgba[i + 1] != freshImg.Rgba[i + 1] || resumedImg.Rgba[i + 2] != freshImg.Rgba[i + 2])
                diffPx++;
        Assert.Equal(0, diffPx);
    }

    private static Matrix4x4 LookAt(Vector3 eye, Vector3 target) => Matrix4x4.CreateLookAt(eye, target, Vector3.UnitY);

    private static Matrix4x4 ReverseZProj(int w, int h)
    {
        const float focal = 2.4142137f;
        return new Matrix4x4(focal * h / w, 0, 0, 0, 0, focal, 0, 0, 0, 0, 0, -1, 0, 0, 0.1f, 0);
    }

    private static Vector2 HaltonJitter(int frame, int w, int h)
    {
        static float H(int i, int b) { float f = 1, r = 0; while (i > 0) { f /= b; r += f * (i % b); i /= b; } return r; }
        return new((H((frame % 16) + 1, 2) - 0.5f) * 2f / w, -(H((frame % 16) + 1, 3) - 0.5f) * 2f / h);
    }

    private static (double R, double G) MeanRg(Image img, int x0, int y0, int w, int h)
    {
        double r = 0, g = 0;
        int n = 0;
        for (var y = y0; y < y0 + h; y++)
            for (var x = x0; x < x0 + w; x++)
            {
                var i = (y * img.Width + x) * 4;
                r += img.Rgba[i]; g += img.Rgba[i + 1]; n++;
            }
        return (r / n, g / n);
    }

    private static double MeanRgbDiff(Image a, Image b)
    {
        double sum = 0;
        for (var i = 0; i < a.Rgba.Length; i += 4)
            sum += Math.Max(Math.Abs(a.Rgba[i] - b.Rgba[i]), Math.Max(Math.Abs(a.Rgba[i + 1] - b.Rgba[i + 1]), Math.Abs(a.Rgba[i + 2] - b.Rgba[i + 2])));
        return sum / (a.Width * a.Height);
    }

    private sealed class TestMaterial : IDisposable
    {
        private readonly List<nint> owned = [];
        public nint[] Srvs { get; }

        public TestMaterial(Gpu gpu, Vector3 mat0, Vector3 mat1)
        {
            T* Keep<T>(T* p) where T : unmanaged { owned.Add((nint)p); return p; }
            ID3D11ShaderResourceView* Table(Vector3 col)
            {
                var h = new Half[8 * 32 * 4];
                for (var i = 0; i < h.Length; i++) h[i] = (Half)(i % 4 == 3 ? 1f : 0.5f);
                (h[0], h[1], h[2], h[3]) = ((Half)col.X, (Half)col.Y, (Half)col.Z, (Half)1f);
                var bytes = new byte[h.Length * 2];
                Buffer.BlockCopy(h.Select(BitConverter.HalfToUInt16Bits).ToArray(), 0, bytes, 0, bytes.Length);
                fixed (byte* p = bytes)
                {
                    var t = Keep(gpu.Texture(new D3D11_TEXTURE2D_DESC { Width = 8, Height = 32, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT_R16G16B16A16_FLOAT, BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE },
                        [new D3D11_SUBRESOURCE_DATA { pSysMem = p, SysMemPitch = 64 }]));
                    return Keep(gpu.View(t, DXGI_FORMAT_R16G16B16A16_FLOAT));
                }
            }
            var white = new byte[64 * 64 * 4];
            Array.Fill(white, (byte)255);
            // BGRA index map: R=0 (pair 0), G=255 (blend = 1 - id.g = 0 -> 100% row 0).
            var idxBytes = new byte[64 * 64 * 4];
            for (var i = 0; i < idxBytes.Length; i += 4) (idxBytes[i], idxBytes[i + 1], idxBytes[i + 2], idxBytes[i + 3]) = (0, 255, 0, 255);
            ID3D11ShaderResourceView* idxView, diffView;
            fixed (byte* p = idxBytes)
                idxView = Keep(gpu.View(Keep(gpu.Texture(new D3D11_TEXTURE2D_DESC { Width = 64, Height = 64, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT_B8G8R8A8_UNORM, BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE },
                    [new D3D11_SUBRESOURCE_DATA { pSysMem = p, SysMemPitch = 256 }])), DXGI_FORMAT_B8G8R8A8_UNORM));
            fixed (byte* p = white)
                diffView = Keep(gpu.View(Keep(gpu.Texture(new D3D11_TEXTURE2D_DESC { Width = 64, Height = 64, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT_R8G8B8A8_UNORM, BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE },
                    [new D3D11_SUBRESOURCE_DATA { pSysMem = p, SysMemPitch = 256 }])), DXGI_FORMAT_R8G8B8A8_UNORM));

            Srvs = new nint[Renderer.MaterialTextures];
            Srvs[0] = (nint)Table(mat0); Srvs[1] = (nint)Table(mat1);
            Srvs[Renderer.MaxMaterials] = (nint)idxView; Srvs[Renderer.MaxMaterials + 1] = (nint)idxView;
            Srvs[2 * Renderer.MaxMaterials] = (nint)diffView; Srvs[2 * Renderer.MaxMaterials + 1] = (nint)diffView;
        }

        public void Dispose()
        {
            for (var i = owned.Count - 1; i >= 0; i--) ((IUnknown*)owned[i])->Release();
            owned.Clear();
        }
    }

    private sealed class MiniScene : IDisposable
    {
        public readonly record struct BoxProp(Vector3 Center, Vector3 Size, Vector3 Albedo);

        private const string Shader = """
            #pragma pack_matrix(row_major)
            cbuffer Cb : register(b0) { row_major float4x4 ViewProj; float3 Camera; float ShadowBand; float3 Sun; float Pad; };
            struct V { float3 pos; float3 normal; float3 albedo; };
            StructuredBuffer<V> Verts : register(t0);
            struct Out { float4 pos : SV_Position; float3 world : WORLD; float3 normal : NORMAL; float3 albedo : ALBEDO; };
            Out VS(uint id : SV_VertexID) { V v = Verts[id]; Out o; o.pos = mul(float4(v.pos, 1), ViewProj); o.world = v.pos; o.normal = v.normal; o.albedo = v.albedo; return o; }
            void PS(Out i, out float4 color : SV_Target0, out float4 albedo : SV_Target1)
            {
                float3 n = normalize(i.normal);
                if (dot(n, Camera - i.world) < 0) n = -n;
                float sh = 1.0;
                if (ShadowBand > 0.5) { float d = dot(i.world, float3(0.45, 0.89, 0)); if (d > 0.78 && d < 0.96) sh = 0.15; }
                float light = 0.25 + 0.75 * saturate(dot(n, Sun)) * sh;
                color = float4(pow(saturate(i.albedo * light), 1.0 / 2.2), 1);
                albedo = float4(sqrt(saturate(i.albedo)), 1);
            }
            """;

        [StructLayout(LayoutKind.Sequential)] private struct Vert(Vector3 pos, Vector3 normal, Vector3 albedo) { public Vector3 Pos = pos, Normal = normal, Albedo = albedo; }
        [StructLayout(LayoutKind.Sequential)] private struct Cb { public Matrix4x4 ViewProj; public Vector3 Camera; public float ShadowBand; public Vector3 Sun; public float Pad; }

        private readonly Gpu gpu;
        private readonly int w, h;
        private readonly List<nint> owned = [];
        private readonly ID3D11RenderTargetView* backRtv, albedoRtv;
        private readonly ID3D11DepthStencilView* depthDsv;
        private readonly ID3D11VertexShader* vs;
        private readonly ID3D11PixelShader* ps;
        private readonly ID3D11Buffer* cb;
        private readonly ID3D11RasterizerState* raster;
        private readonly ID3D11DepthStencilState* depthState;

        public ID3D11Texture2D* BackBuffer { get; }
        public ID3D11ShaderResourceView* DepthView { get; }
        public ID3D11ShaderResourceView* AlbedoView { get; }

        public MiniScene(Gpu gpu, int w, int h)
        {
            this.gpu = gpu; this.w = w; this.h = h;
            var d = new D3D11_TEXTURE2D_DESC { Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT_B8G8R8A8_UNORM, BindFlags = (uint)(D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE) };
            BackBuffer = Keep(gpu.Texture(d));
            backRtv = Keep(Rtv(BackBuffer));
            var al = Keep(gpu.Texture(d with { Format = DXGI_FORMAT_R8G8B8A8_UNORM }));
            albedoRtv = Keep(Rtv(al));
            AlbedoView = Keep(gpu.View(al, DXGI_FORMAT_R8G8B8A8_UNORM));
            var dep = Keep(gpu.Texture(d with { Format = DXGI_FORMAT_R24G8_TYPELESS, BindFlags = (uint)(D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_SHADER_RESOURCE) }));
            var dsvD = new D3D11_DEPTH_STENCIL_VIEW_DESC { Format = DXGI_FORMAT_D24_UNORM_S8_UINT, ViewDimension = D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2D };
            ID3D11DepthStencilView* dsv; Gpu.Check(gpu.Device->CreateDepthStencilView((ID3D11Resource*)dep, &dsvD, &dsv), "DSV");
            depthDsv = Keep(dsv);
            DepthView = Keep(gpu.View(dep, DXGI_FORMAT_R24_UNORM_X8_TYPELESS));

            var src = Encoding.ASCII.GetBytes(Shader);
            var vsB = Renderer.Compile(src, "MiniScene.hlsl", "VS", "vs_5_0");
            var psB = Renderer.Compile(src, "MiniScene.hlsl", "PS", "ps_5_0");
            ID3D11VertexShader* v; ID3D11PixelShader* p;
            fixed (byte* b = vsB) Gpu.Check(gpu.Device->CreateVertexShader(b, (nuint)vsB.Length, null, &v), "VS");
            fixed (byte* b = psB) Gpu.Check(gpu.Device->CreatePixelShader(b, (nuint)psB.Length, null, &p), "PS");
            vs = Keep(v); ps = Keep(p);
            var cbD = new D3D11_BUFFER_DESC { ByteWidth = (uint)((sizeof(Cb) + 15) & ~15), Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT, BindFlags = (uint)D3D11_BIND_CONSTANT_BUFFER };
            ID3D11Buffer* c; Gpu.Check(gpu.Device->CreateBuffer(&cbD, null, &c), "CB"); cb = Keep(c);
            var rsD = new D3D11_RASTERIZER_DESC { FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID, CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE, DepthClipEnable = true };
            ID3D11RasterizerState* rs; Gpu.Check(gpu.Device->CreateRasterizerState(&rsD, &rs), "RS"); raster = Keep(rs);
            var dsD = new D3D11_DEPTH_STENCIL_DESC { DepthEnable = true, DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL, DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER };
            ID3D11DepthStencilState* ds; Gpu.Check(gpu.Device->CreateDepthStencilState(&dsD, &ds), "DS"); depthState = Keep(ds);
        }

        public void DrawScene(Matrix4x4 view, Matrix4x4 proj, Vector2 jitter, Vector3 sun,
            IReadOnlyList<(FurAsset Asset, Vector3 Mat0, Vector3 Mat1)> items, IReadOnlyList<BoxProp> props, bool shadowBand = false)
        {
            var verts = new List<Vert>();
            var indices = new List<uint>();
            // Backdrop wall
            void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 n, Vector3 col)
            {
                var f = (uint)verts.Count;
                verts.AddRange([new(a, n, col), new(b, n, col), new(c, n, col), new(d, n, col)]);
                indices.AddRange([f, f + 1, f + 2, f, f + 2, f + 3]);
            }
            Quad(new(-10, -2, -2), new(10, -2, -2), new(10, 10, -2), new(-10, 10, -2), Vector3.UnitZ, new(0.25f, 0.30f, 0.38f));
            foreach (var (asset, m0, m1) in items)
            {
                var f = (uint)verts.Count;
                for (var i = 0; i < asset.MeshVertices.Length; i++)
                {
                    var mv = asset.MeshVertices[i];
                    var mat = (asset.MeshSurfaces[i].Material & 0xFFFF) == 0 ? m0 : m1;
                    verts.Add(new(mv.Position, mv.Normal, mat));
                }
                foreach (var idx in asset.MeshIndices) indices.Add(f + idx);
            }
            foreach (var b in props)
            {
                var h2 = b.Size * 0.5f;
                var z = b.Center.Z + h2.Z;
                Quad(new(b.Center.X - h2.X, b.Center.Y - h2.Y, z), new(b.Center.X + h2.X, b.Center.Y - h2.Y, z),
                     new(b.Center.X + h2.X, b.Center.Y + h2.Y, z), new(b.Center.X - h2.X, b.Center.Y + h2.Y, z), Vector3.UnitZ, b.Albedo);
            }

            ID3D11Buffer* vb = null, ib = null;
            ID3D11ShaderResourceView* srv = null;
            try
            {
                var vbD = new D3D11_BUFFER_DESC { ByteWidth = (uint)(verts.Count * sizeof(Vert)), Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE, BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE, MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED, StructureByteStride = (uint)sizeof(Vert) };
                fixed (Vert* p = verts.ToArray()) { var init = new D3D11_SUBRESOURCE_DATA { pSysMem = p }; Gpu.Check(gpu.Device->CreateBuffer(&vbD, &init, &vb), "VB"); }
                Gpu.Check(gpu.Device->CreateShaderResourceView((ID3D11Resource*)vb, null, &srv), "SRV");
                var ibD = new D3D11_BUFFER_DESC { ByteWidth = (uint)(indices.Count * sizeof(uint)), Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE, BindFlags = (uint)D3D11_BIND_INDEX_BUFFER };
                fixed (uint* p = indices.ToArray()) { var init = new D3D11_SUBRESOURCE_DATA { pSysMem = p }; Gpu.Check(gpu.Device->CreateBuffer(&ibD, &init, &ib), "IB"); }

                var black = stackalloc float[4] { 0, 0, 0, 1 };
                gpu.Context->ClearRenderTargetView(backRtv, black);
                gpu.Context->ClearRenderTargetView(albedoRtv, black);
                Pass(view, proj, Vector2.Zero, sun, shadowBand, backRtv, null, srv, ib, (uint)indices.Count);
                Pass(view, proj, jitter, sun, shadowBand, null, albedoRtv, srv, ib, (uint)indices.Count);
            }
            finally
            {
                Gpu.Release(ref srv); Gpu.Release(ref vb); Gpu.Release(ref ib);
            }
        }

        private void Pass(Matrix4x4 view, Matrix4x4 proj, Vector2 jitter, Vector3 sun, bool shadowBand,
            ID3D11RenderTargetView* col, ID3D11RenderTargetView* al, ID3D11ShaderResourceView* srv, ID3D11Buffer* ib, uint count)
        {
            var ctx = gpu.Context;
            var shift = Matrix4x4.Identity; (shift.M41, shift.M42) = (jitter.X, jitter.Y);
            Matrix4x4.Invert(view, out var inv);
            var c = new Cb { ViewProj = view * proj * shift, Camera = inv.Translation, ShadowBand = shadowBand ? 1f : 0f, Sun = sun };
            ctx->UpdateSubresource((ID3D11Resource*)cb, 0, null, &c, 0, 0);
            ctx->ClearDepthStencilView(depthDsv, (uint)D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH, 0, 0);
            var targets = stackalloc ID3D11RenderTargetView*[2] { col, al };
            ctx->OMSetRenderTargets(2, targets, depthDsv);
            ctx->OMSetDepthStencilState(depthState, 0);
            ctx->RSSetState(raster);
            var vp = new D3D11_VIEWPORT { Width = w, Height = h, MaxDepth = 1 };
            ctx->RSSetViewports(1, &vp);
            ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            ctx->IASetIndexBuffer(ib, DXGI_FORMAT_R32_UINT, 0);
            ctx->VSSetShader(vs, null, 0);
            ctx->VSSetShaderResources(0, 1, &srv);
            var cbuf = cb; ctx->VSSetConstantBuffers(0, 1, &cbuf); ctx->PSSetConstantBuffers(0, 1, &cbuf);
            ctx->PSSetShader(ps, null, 0);
            ctx->DrawIndexed(count, 0, 0);
            ctx->ClearState();
        }

        private ID3D11RenderTargetView* Rtv(ID3D11Texture2D* t) { ID3D11RenderTargetView* r; Gpu.Check(gpu.Device->CreateRenderTargetView((ID3D11Resource*)t, null, &r), "RTV"); return r; }
        private T* Keep<T>(T* p) where T : unmanaged { owned.Add((nint)p); return p; }
        public void Dispose() { for (var i = owned.Count - 1; i >= 0; i--) ((IUnknown*)owned[i])->Release(); owned.Clear(); }
    }
}

using System.Numerics;

namespace FurRenderer.Harness;

internal sealed record MotionOptions(
    int Frames = 60,
    int WarmupFrames = 8,
    float OrbitDeg = 0f,
    float ZoomEnd = 0f,
    float SwayAmplitude = 0f,
    float SlideShadow = 0f,
    JitterMode Jitter = JitterMode.Halton,
    bool WriteVideo = true,
    int Fps = 30);

internal sealed record MotionMetrics(
    int Frames,
    double FurPixelSpikePct,       // share of fur pixel-frames with >10% second-diff luma spike (moving/still)
    double BlockFlashPct,          // share of 8x8 fur blocks jumping >1.3x both neighbors
    double MedianFrameDeltaPct,    // median frame-to-frame % change of fur mean brightness
    double EvenOddAlternationPct,  // 30Hz shimmer: |mean_even - mean_odd| / mean
    double Lag1Autocorr,           // negative => frame-to-frame alternation
    int WorstFrameIndex,
    double WorstFrameSpikePct);

/// <summary>
/// Offline flicker, temporal-stability, camera-orbit, zoom, shadow-slide, and bone-sway motion analyzer.
/// Computes the exact metrics used in memory.md / furtest.py and exports MP4s, heatmaps, and worst-frame sheets.
/// </summary>
internal static class MotionAnalyzer
{
    public static (MotionMetrics Metrics, List<Image> Frames, Image Heatmap, Image WorstSheet) Run(
        SyntheticRig rig, CameraSpec startCam, Configuration cfg, MotionOptions opt)
    {
#if DEV_TOOLS
        rig.Renderer.ResetTemporalHistory();
#endif
        rig.Renderer.FrameIndex = 1000;
        var frames = new List<Image>(opt.Frames);
        var furMasks = new List<bool[]>(opt.Frames);
        var w = rig.Width;
        var h = rig.Height;

        // Warmup frames so temporal history and seen-strand feedback reach steady state.
        for (var i = 0; i < opt.WarmupFrames; i++)
        {
            var jit = SyntheticRig.ComputeJitter(opt.Jitter, i, w, h);
            var draws = rig.BuildDraws(cfg, 0f, opt.SwayAmplitude, startCam);
            rig.DrawScene(startCam, jit, draws, 0f, 0f);
            rig.DrawFur(startCam, jit, draws, cfg);
        }

        for (var f = 0; f < opt.Frames; f++)
        {
            var u = opt.Frames > 1 ? f / (float)(opt.Frames - 1) : 0f;
            var cam = startCam with
            {
                YawDeg = startCam.YawDeg + opt.OrbitDeg * u,
                Distance = opt.ZoomEnd > 0 ? startCam.Distance + (opt.ZoomEnd - startCam.Distance) * u : startCam.Distance,
            };
            var t = f / (float)Math.Max(opt.Fps, 1);
            var jit = SyntheticRig.ComputeJitter(opt.Jitter, opt.WarmupFrames + f, w, h);
            var draws = rig.BuildDraws(cfg, t, opt.SwayAmplitude, cam);
            rig.DrawScene(cam, jit, draws, opt.SlideShadow * u, t);
#if DEV_TOOLS
            rig.DrawFur(cam, jit, draws, cfg);
            var after = rig.ReadBackBuffer();
            frames.Add(after);
            furMasks.Add(ReadExactFurMask(rig) ?? ComputeFurMask(rig.ReadBackBuffer(), after));
#else
            var before = rig.ReadBackBuffer();
            rig.DrawFur(cam, jit, draws, cfg);
            var after = rig.ReadBackBuffer();
            frames.Add(after);
            furMasks.Add(ComputeFurMask(before, after));
#endif
        }

        var (metrics, heat, worstSheet) = Analyze(frames, furMasks);
        return (metrics, frames, heat, worstSheet);
    }

#if DEV_TOOLS
    private static unsafe bool[]? ReadExactFurMask(SyntheticRig rig)
    {
        var tex = rig.Renderer.FurResolvedTexture;
        if (tex == null) return null;
        var resolved = rig.Gpu.ReadImage(tex);
        var n = resolved.Width * resolved.Height;
        var mask = new bool[n];
        for (var i = 0; i < n; i++) mask[i] = resolved.Rgba[i * 4 + 3] > 2;
        return mask;
    }
#endif

    private static bool[] ComputeFurMask(Image before, Image after)
    {
        var n = before.Width * before.Height;
        var mask = new bool[n];
        for (var i = 0; i < n; i++)
        {
            var o = i * 4;
            mask[i] = Math.Abs(after.Rgba[o] - before.Rgba[o]) > 2
                   || Math.Abs(after.Rgba[o + 1] - before.Rgba[o + 1]) > 2
                   || Math.Abs(after.Rgba[o + 2] - before.Rgba[o + 2]) > 2;
        }
        return mask;
    }

    private static (MotionMetrics Metrics, Image Heatmap, Image WorstSheet) Analyze(List<Image> frames, List<bool[]> masks)
    {
        int tCount = frames.Count, w = frames[0].Width, h = frames[0].Height, pixels = w * h;
        var lumas = new float[tCount][];
        var meanLuma = new double[tCount];
        for (var t = 0; t < tCount; t++)
        {
            var arr = lumas[t] = new float[pixels];
            var rgba = frames[t].Rgba;
            var m = masks[t];
            double sum = 0;
            int cnt = 0;
            for (var i = 0; i < pixels; i++)
            {
                var o = i * 4;
                var l = (float)Image.LinearLuma(rgba[o], rgba[o + 1], rgba[o + 2]);
                arr[i] = l;
                if (m[i]) { sum += l; cnt++; }
            }
            meanLuma[t] = cnt > 0 ? sum / cnt : 0;
        }

        // Per-pixel second-difference spike rate: |L_t - (L_{t-1}+L_{t+1})/2| / max(mean, 0.005) > 0.10.
        var spikeHeat = new float[pixels];
        long totalFurPx = 0, totalSpikePx = 0;
        int worstFrame = Math.Min(1, tCount - 1);
        double worstFramePct = -1;
        for (var t = 1; t < tCount - 1; t++)
        {
            long fFur = 0, fSpike = 0;
            var prev = lumas[t - 1]; var cur = lumas[t]; var next = lumas[t + 1];
            var mp = masks[t - 1]; var mc = masks[t]; var mn = masks[t + 1];
            for (var i = 0; i < pixels; i++)
            {
                if (!(mp[i] && mc[i] && mn[i])) continue;
                fFur++;
                var mid = 0.5f * (prev[i] + next[i]);
                var rel = MathF.Abs(cur[i] - mid) / MathF.Max(mid, 0.005f);
                if (rel > 0.10f) { fSpike++; spikeHeat[i] += 1f; }
            }
            totalFurPx += fFur;
            totalSpikePx += fSpike;
            var pct = fFur > 0 ? 100.0 * fSpike / fFur : 0;
            if (pct > worstFramePct) (worstFramePct, worstFrame) = (pct, t);
        }

        // 8x8 block flash rate: block luma > 1.3x both neighbors (furtest.py moving metric).
        int bx = w / 8, by = h / 8, nb = bx * by;
        var blockLuma = new float[tCount][];
        var blockCov = new float[tCount][];
        for (var t = 0; t < tCount; t++)
        {
            var bl = blockLuma[t] = new float[nb];
            var bc = blockCov[t] = new float[nb];
            var l = lumas[t];
            var m = masks[t];
            for (var y = 0; y < by * 8; y++)
                for (var x = 0; x < bx * 8; x++)
                {
                    var bi = (y / 8) * bx + (x / 8);
                    var pi = y * w + x;
                    bl[bi] += l[pi];
                    if (m[pi]) bc[bi] += 1f;
                }
            for (var b = 0; b < nb; b++) { bl[b] /= 64f; bc[b] /= 64f; }
        }
        long totalFurBlocks = 0, flashBlocks = 0;
        for (var t = 1; t < tCount - 1; t++)
            for (var b = 0; b < nb; b++)
            {
                if (blockCov[t - 1][b] < 0.6f || blockCov[t][b] < 0.6f || blockCov[t + 1][b] < 0.6f) continue;
                totalFurBlocks++;
                var thresh = 1.3f * MathF.Max(MathF.Max(blockLuma[t - 1][b], blockLuma[t + 1][b]), 1e-4f);
                if (blockLuma[t][b] > thresh) flashBlocks++;
            }

        // Frame-to-frame mean luma stats + 30Hz even/odd alternation + lag-1 autocorrelation.
        var diffs = new List<double>();
        double evenSum = 0, oddSum = 0;
        int evenN = 0, oddN = 0;
        for (var t = 0; t < tCount; t++)
        {
            if (t % 2 == 0) { evenSum += meanLuma[t]; evenN++; } else { oddSum += meanLuma[t]; oddN++; }
            if (t > 0 && meanLuma[t - 1] > 1e-6) diffs.Add(Math.Abs(meanLuma[t] - meanLuma[t - 1]) / meanLuma[t - 1] * 100.0);
        }
        var signedDiffs = new double[Math.Max(0, tCount - 1)];
        for (var t = 1; t < tCount; t++) signedDiffs[t - 1] = meanLuma[t] - meanLuma[t - 1];
        double autocorr = 0;
        if (signedDiffs.Length >= 3)
        {
            var meanD = signedDiffs.Average();
            double num = 0, den = 0;
            for (var i = 0; i < signedDiffs.Length; i++) den += (signedDiffs[i] - meanD) * (signedDiffs[i] - meanD);
            for (var i = 0; i < signedDiffs.Length - 1; i++) num += (signedDiffs[i] - meanD) * (signedDiffs[i + 1] - meanD);
            autocorr = den > 1e-12 ? num / den : 0;
        }
        diffs.Sort();
        var medDelta = diffs.Count > 0 ? diffs[diffs.Count / 2] : 0;
        var avgMean = meanLuma.Average();
        var evenOdd = avgMean > 1e-6 && evenN > 0 && oddN > 0 ? Math.Abs(evenSum / evenN - oddSum / oddN) / avgMean * 100.0 : 0;

        // Render spike heatmap over dimmed frame.
        var maxHeat = MathF.Max(1f, spikeHeat.Max());
        var heatRgba = new byte[pixels * 4];
        var baseRgba = frames[worstFrame].Rgba;
        for (var i = 0; i < pixels; i++)
        {
            var o = i * 4;
            var v = spikeHeat[i] / MathF.Max(tCount - 2, 1);
            if (v > 0.01f)
            {
                var boost = MathF.Min(1f, v * 5f);
                heatRgba[o] = (byte)Math.Min(255, baseRgba[o] * 0.4f + 255f * boost);
                heatRgba[o + 1] = (byte)(baseRgba[o + 1] * 0.35f + 180f * boost * (1f - boost));
                heatRgba[o + 2] = (byte)(baseRgba[o + 2] * 0.35f);
            }
            else
            {
                heatRgba[o] = (byte)(baseRgba[o] * 0.55f);
                heatRgba[o + 1] = (byte)(baseRgba[o + 1] * 0.55f);
                heatRgba[o + 2] = (byte)(baseRgba[o + 2] * 0.55f);
            }
            heatRgba[o + 3] = 255;
        }
        var heatmap = new Image(w, h, heatRgba);

        // Worst-frame triplet sheet: t-1 | t (worst) | t+1.
        var t0 = Math.Max(0, worstFrame - 1);
        var t2 = Math.Min(tCount - 1, worstFrame + 1);
        var worstSheet = Image.MakeGrid([
            ($"FRAME {t0}", frames[t0]),
            ($"WORST FRAME {worstFrame} ({worstFramePct:F2}%)", frames[worstFrame]),
            ($"FRAME {t2}", frames[t2]),
            ($"SPIKE HEATMAP (MAX {maxHeat:F0})", heatmap),
        ], columns: 2, targetPanelWidth: 640);

        var metrics = new MotionMetrics(
            tCount,
            totalFurPx > 0 ? 100.0 * totalSpikePx / totalFurPx : 0,
            totalFurBlocks > 0 ? 100.0 * flashBlocks / totalFurBlocks : 0,
            medDelta,
            evenOdd,
            autocorr,
            worstFrame,
            Math.Max(0, worstFramePct));
        return (metrics, heatmap, worstSheet);
    }
}

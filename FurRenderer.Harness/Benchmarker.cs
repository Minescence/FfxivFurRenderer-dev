using System.Diagnostics;
using System.Globalization;
using System.Text;
using Newtonsoft.Json.Linq;

namespace FurRenderer.Harness;

internal sealed record PassStat(string Name, double Median, double P10, double P90);

internal sealed record BenchResult(
    string Label,
    int Frames,
    double TotalMedianMs,
    double TotalP10Ms,
    double TotalP90Ms,
    List<PassStat> Passes,
    double VsMillions,
    double PsMillions,
    double CsMillions,
    double PrimsMillions,
    double DrawnPct);

internal sealed record AbabResult(
    BenchResult A,
    BenchResult B,
    List<double> RoundMediansA,
    List<double> RoundMediansB,
    double DeltaMs,
    double DeltaPct,
    double SpreadA,
    double SpreadB,
    bool Significant);

/// <summary>
/// Headless pipelined GPU profiler with per-pass timestamps, shader invocation counts, and ABAB alternating significance testing.
/// </summary>
internal static unsafe class Benchmarker
{
    public static List<string> CheckGpuContention(Gpu? gpu = null)
    {
        var warnings = new List<string>();
        string[] known = ["Wow", "WowClassic", "ffxiv_dx11", "blender"];
        foreach (var name in known)
            if (Process.GetProcessesByName(name).Length > 0) warnings.Add($"{name} is running");
        if (gpu != null)
        {
            var (used, budget, dedicated) = gpu.QueryVram();
            var free = budget > used ? budget - used : 0UL;
            // Windows shrinks DXGI budget when other apps/games hold VRAM.
            if (dedicated > 0 && (budget < dedicated * 3 / 4 || free < 1536UL * 1024 * 1024))
                warnings.Add($"tight VRAM headroom (budget {budget / (1024.0 * 1024 * 1024):F2} GB of {dedicated / (1024.0 * 1024 * 1024):F2} GB dedicated; another GPU app/game is likely running)");
        }
        return warnings;
    }

    public static BenchResult Measure(Gpu gpu, string label, int warmup, int frames, Func<Renderer> createRenderer, Action<Renderer, int> drawFrame)
    {
        using var renderer = createRenderer();
#if DEV_TOOLS
        var profiles = new List<Renderer.FrameProfile>(frames);
        renderer.CollectDetailedPerf = true;
        for (var i = 0; i < warmup; i++) drawFrame(renderer, i);
        renderer.DrainProfiles(gpu.Context);
        renderer.OnProfile = profiles.Add;
        for (var i = 0; i < frames; i++) drawFrame(renderer, warmup + i);
        renderer.DrainProfiles(gpu.Context);
        renderer.OnProfile = null;
        return Summarize(label, profiles);
#else
        for (var i = 0; i < warmup + frames; i++) drawFrame(renderer, i);
        gpu.Context->Flush();
        return new BenchResult(label, 0, 0, 0, 0, [], 0, 0, 0, 0, 0);
#endif
    }

    public static AbabResult MeasureAbab(Gpu gpu, string labelA, string labelB, int rounds, int warmup, int framesPerRound,
        Func<Renderer> createA, Action<Renderer, int> drawA,
        Func<Renderer> createB, Action<Renderer, int> drawB)
    {
        rounds = Math.Max(2, rounds);
        var medA = new List<double>(rounds);
        var medB = new List<double>(rounds);

#if DEV_TOOLS
        var allA = new List<Renderer.FrameProfile>(rounds * framesPerRound);
        var allB = new List<Renderer.FrameProfile>(rounds * framesPerRound);
        for (var r = 0; r < rounds; r++)
        {
            // Dispose each round's Renderer before constructing the other so A and B never double-allocate 1440p MSAA targets in VRAM.
            using (var renA = createA())
            {
                renA.CollectDetailedPerf = true;
                var sampleA = RunRound(gpu, renA, warmup, framesPerRound, drawA, r * 10_000);
                allA.AddRange(sampleA);
                if (sampleA.Count > 0) medA.Add(Quantile(sampleA.Select(p => p.TotalMs).ToList(), 0.5));
            }
            using (var renB = createB())
            {
                renB.CollectDetailedPerf = true;
                var sampleB = RunRound(gpu, renB, warmup, framesPerRound, drawB, r * 10_000);
                allB.AddRange(sampleB);
                if (sampleB.Count > 0) medB.Add(Quantile(sampleB.Select(p => p.TotalMs).ToList(), 0.5));
            }
        }
        var sumA = Summarize(labelA, allA);
        var sumB = Summarize(labelB, allB);
#else
        for (var r = 0; r < rounds; r++)
        {
            using (var renA = createA()) for (var i = 0; i < warmup + framesPerRound; i++) drawA(renA, r * 10_000 + i);
            using (var renB = createB()) for (var i = 0; i < warmup + framesPerRound; i++) drawB(renB, r * 10_000 + i);
            gpu.Context->Flush();
        }
        var sumA = new BenchResult(labelA, 0, 0, 0, 0, [], 0, 0, 0, 0, 0);
        var sumB = new BenchResult(labelB, 0, 0, 0, 0, [], 0, 0, 0, 0, 0);
#endif
        var spreadA = medA.Count > 1 ? medA.Max() - medA.Min() : 0;
        var spreadB = medB.Count > 1 ? medB.Max() - medB.Min() : 0;
        var noiseFloor = Math.Max(spreadA, spreadB);
        var delta = sumB.TotalMedianMs - sumA.TotalMedianMs;
        var pct = sumA.TotalMedianMs > 1e-6 ? delta / sumA.TotalMedianMs * 100.0 : 0;
        var sig = Math.Abs(delta) > Math.Max(3.0 * noiseFloor, 0.05);
        return new AbabResult(sumA, sumB, medA, medB, delta, pct, spreadA, spreadB, sig);
    }

#if DEV_TOOLS
    private static List<Renderer.FrameProfile> RunRound(Gpu gpu, Renderer renderer, int warmup, int frames, Action<Renderer, int> drawFrame, int baseIdx)
    {
        var list = new List<Renderer.FrameProfile>(frames);
        renderer.ResetTemporalHistory();
        renderer.OnProfile = null;
        for (var i = 0; i < warmup; i++) drawFrame(renderer, baseIdx + i);
        renderer.DrainProfiles(gpu.Context);
        renderer.OnProfile = list.Add;
        for (var i = 0; i < frames; i++) drawFrame(renderer, baseIdx + warmup + i);
        renderer.DrainProfiles(gpu.Context);
        renderer.OnProfile = null;
        return list;
    }

    private static BenchResult Summarize(string label, List<Renderer.FrameProfile> profiles)
    {
        if (profiles.Count == 0)
            return new BenchResult(label, 0, 0, 0, 0, [], 0, 0, 0, 0, 0);

        var totals = profiles.Select(p => p.TotalMs).ToList();
        string[] passOrder = ["clear", "luma", "surfaceLight", "overlaid", "hiZ", "cs", "undercoat", "strands", "seen", "resolve", "temporal", "composite", "depth"];
        var allPassNames = passOrder.Where(n => profiles.Any(p => p.Passes.ContainsKey(n)))
            .Concat(profiles.SelectMany(p => p.Passes.Keys).Distinct().Except(passOrder)).ToList();
        var passStats = new List<PassStat>(allPassNames.Count);
        foreach (var name in allPassNames)
        {
            var vals = profiles.Select(p => p.Passes.GetValueOrDefault(name, 0)).ToList();
            passStats.Add(new PassStat(name, Quantile(vals, 0.5), Quantile(vals, 0.1), Quantile(vals, 0.9)));
        }

        return new BenchResult(
            label,
            profiles.Count,
            Quantile(totals, 0.5),
            Quantile(totals, 0.1),
            Quantile(totals, 0.9),
            passStats,
            Quantile(profiles.Select(p => p.VsInvocations / 1e6).ToList(), 0.5),
            Quantile(profiles.Select(p => p.PsInvocations / 1e6).ToList(), 0.5),
            Quantile(profiles.Select(p => p.CsInvocations / 1e6).ToList(), 0.5),
            Quantile(profiles.Select(p => p.Primitives / 1e6).ToList(), 0.5),
            Quantile(profiles.Select(p => p.DrawnShare * 100.0).ToList(), 0.5));
    }

    private static double Quantile(List<double> values, double q)
    {
        values.Sort();
        var idx = (int)Math.Clamp(Math.Round(q * (values.Count - 1)), 0, values.Count - 1);
        return values[idx];
    }
#endif

    public static string FormatMarkdown(BenchResult r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"### GPU Profile: {r.Label} ({r.Frames} frames)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Total GPU**: **{r.TotalMedianMs:F3} ms** median (`p10 {r.TotalP10Ms:F3} ms`, `p90 {r.TotalP90Ms:F3} ms`)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Pipeline**: VS `{r.VsMillions:F2}M`, PS `{r.PsMillions:F2}M`, CS `{r.CsMillions:F2}M`, Prims `{r.PrimsMillions:F2}M`, Strands drawn `{r.DrawnPct:F1}%`");
        sb.AppendLine();
        sb.AppendLine("| Pass | Median (ms) | p10 (ms) | p90 (ms) | Share |");
        sb.AppendLine("|---|---:|---:|---:|---:|");
        foreach (var p in r.Passes)
        {
            var share = r.TotalMedianMs > 1e-6 ? p.Median / r.TotalMedianMs * 100.0 : 0;
            sb.AppendLine(CultureInfo.InvariantCulture, $"| `{p.Name}` | {p.Median:F3} | {p.P10:F3} | {p.P90:F3} | {share:F1}% |");
        }
        return sb.ToString();
    }

    public static string FormatAbabMarkdown(AbabResult ab)
    {
        var sb = new StringBuilder();
        var verdict = ab.Significant ? (ab.DeltaMs < 0 ? "FASTER (significant)" : "SLOWER (significant)") : "NOISE (within 3x round spread)";
        sb.AppendLine(CultureInfo.InvariantCulture, $"### ABAB GPU Comparison: `{ab.A.Label}` vs `{ab.B.Label}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **A (`{ab.A.Label}`)**: `{ab.A.TotalMedianMs:F3} ms` (rounds: {string.Join(", ", ab.RoundMediansA.Select(x => x.ToString("F3", CultureInfo.InvariantCulture)))}; spread `{ab.SpreadA:F3} ms`)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **B (`{ab.B.Label}`)**: `{ab.B.TotalMedianMs:F3} ms` (rounds: {string.Join(", ", ab.RoundMediansB.Select(x => x.ToString("F3", CultureInfo.InvariantCulture)))}; spread `{ab.SpreadB:F3} ms`)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Delta (B - A)**: **`{ab.DeltaMs:+0.000;-0.000;0.000} ms` ({ab.DeltaPct:+0.0;-0.0;0.0}%)** -> **{verdict}**");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Invocations**: VS `{ab.A.VsMillions:F2}M -> {ab.B.VsMillions:F2}M`, PS `{ab.A.PsMillions:F2}M -> {ab.B.PsMillions:F2}M`, Drawn `{ab.A.DrawnPct:F1}% -> {ab.B.DrawnPct:F1}%`");
        sb.AppendLine();
        sb.AppendLine("| Pass | A (ms) | B (ms) | Delta (ms) |");
        sb.AppendLine("|---|---:|---:|---:|");
        var bMap = ab.B.Passes.ToDictionary(p => p.Name, p => p.Median);
        foreach (var pa in ab.A.Passes)
        {
            var bm = bMap.GetValueOrDefault(pa.Name, 0);
            sb.AppendLine(CultureInfo.InvariantCulture, $"| `{pa.Name}` | {pa.Median:F3} | {bm:F3} | {bm - pa.Median:+0.000;-0.000;0.000} |");
        }
        return sb.ToString();
    }
}

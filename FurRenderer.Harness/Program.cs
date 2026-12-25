using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FurRenderer.Harness;

/// <summary>
/// Headless CLI workbench for testing, profiling, inspecting, and iterating on FurRenderer offline without FFXIV.
/// </summary>
internal static unsafe class Program
{
    private static readonly string? ReplayRoot = Environment.GetEnvironmentVariable("FUR_REPLAY_DIR") is { Length: > 0 } env
        ? env : ProceduralAssets.FindUp(Path.Combine("data", "fur-replay"));
    private static readonly string? RepoRoot = ProceduralAssets.FindUp(Path.Combine("FurRenderer", "FurRenderer.csproj")) is { } p
        ? Path.GetDirectoryName(Path.GetDirectoryName(p)!) : null;

    public static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }
        var cmd = args[0].ToLowerInvariant();
        var opts = ParseArgs(args[1..]);
        try
        {
            ValidateFlags(opts);
            return cmd switch
            {
                "list" => CmdList(),
                "render" => CmdRender(opts),
                "ab" => CmdAb(opts),
                "sweep" => CmdSweep(opts),
                "diff" => CmdDiff(opts),
                "motion" => CmdMotion(opts),
                "bench" => CmdBench(opts),
                "inspect" => CmdInspect(opts),
                "matrix" => CmdMatrix(opts),
                _ => Unknown(cmd),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            if (opts.Has("verbose")) Console.Error.WriteLine(ex.StackTrace);
            return 1;
        }
    }

    private static int Unknown(string cmd)
    {
        Console.Error.WriteLine($"Unknown command '{cmd}'. Run with --help for usage.");
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            FurRenderer.Harness — Headless D3D11 test & look-dev workbench (no FFXIV required)

            Commands:
              list       List scenarios, presets, discovered real captures, local coat .mdl, and GPU info
              render     Render one or multiple camera views on a scenario, .mdl, or real capture
              ab         Compare Variant A vs Variant B (shaders, git commits, presets, or --set overrides) + optional MP4
              sweep      Sweep one Configuration parameter across values into a labeled contact sheet + diff table
              diff       Compare two PNG files directly (metrics + labeled diff sheet, optional --before mask)
              motion     Run multi-frame jitter / orbit / zoom / shadow-slide / bone-sway flicker tests + MP4 + heatmap
              bench      Per-pass GPU profiler (single or ABAB alternating rounds with noise-floor significance)
              inspect    Dump all 14 intermediate D3D11 pipeline stages + quantitative inspect.json telemetry
              matrix     Full offline evaluation suite (scenarios + captures + motion + 1440p perf, single or A/B)

            Common options:
              --scenario <name>       Built-in scenario (default: coat-grown). See 'list' for all scenarios.
              --capture <name|path>   Real ReplayCapture folder (e.g. rain15-diag, rain15-wet, synthetic-bindpose, or path)
              --all-scenarios         Run 'ab' across every built-in synthetic scenario
              --all-captures          Run 'ab' across every discovered real/synthetic capture
              --mdl <path>            Custom FFXIV V6 .mdl file (--fur-mats 0x3 --attrs 0xFFFFFFFF --skin skin.bin)
              --asset <path>          Custom baked .furasset file
              --dye <name>            undyed | red-white | red-white-noisy | ruby-red | black | white | reference
              --res <WxH>             Resolution for synthetic scenes (default: 1280x720; bench/matrix perf uses 2560x1440)
              --yaw / --pitch / --dist / --target-y / --fov   Override camera orbit
              --views <list>          Comma-separated views for render/ab: default,front,back,left,right,3q,close,far12m,high
              --preset <name|file>    Apply preset JSON (shared base in A/B modes; e.g. hikari, smooth-0, smooth-100)
              --set Key=Val           Override any Configuration property (repeatable; shared base in A/B modes; Vector3 as X,Y,Z)
              --shader <path>         Load custom Fur.hlsl file instead of the built-in shader
              --git-shader <rev>      Load FurRenderer/Shaders/Fur.hlsl directly from a git commit/branch (e.g. HEAD~1)
              --frames <N>            Settle frames (render/ab/inspect/sweep: default 4; motion: 48; bench: 80)
              --jitter <mode>         none | fixed | halton (default: fixed for stills, halton for motion)
              --crop-fur              Crop render/inspect/sweep sheets tightly to the fur bounding box
              --out <dir>             Output directory (default: data/fur-replay/harness/<timestamp>_<cmd>)

            A/B, Sweep, Diff & Benchmark options:
              --shader-a / --shader-b   Shader file for variant A / B
              --git-a / --git-b         Git revision's Fur.hlsl for variant A / B
              --preset-a / --preset-b   Preset name/file layered over shared --preset for variant A / B
              --set-a K=V / --set-b K=V Config override layered over shared --set for variant A / B (repeatable)
              --label-a / --label-b     Human labels for sheets & reports
              --tolerance <N>           Per-channel RGB diff tolerance (0..255, default: 0)
              --zero-diff               Exit with code 1 in 'ab'/'diff' if ANY fur pixel changes beyond tolerance
              --max-changed-pct <P>     Exit with code 1 in 'ab' if changed fur share exceeds P% (e.g. 0.5)
              --param <Key>             Configuration property name for 'sweep' (e.g. SceneSmoothing)
              --values <v1,v2,...>      Comma-separated sweep values for 'sweep' (e.g. 0,0.25,0.5,1)
              --a <png> / --b <png>     Input PNG paths for 'diff' (optional --before <png> scene mask)
              --rounds <N>              ABAB rounds for 'bench' (default: 4)
              --warmup <N>              Warmup frames per round (default: 15)
              --diff-gain <N>           Difference multiplier on A/B sheets (default: 4)
              --video                   Also render a side-by-side MP4 video (with --orbit / --sway / --zoom / --jitter)
              --video-frames <N>        Frame count for 'ab --video' (default: 60)
              --no-captures             Skip real captures in 'matrix'
              --verbose                 Print stack traces on error

            Motion options (motion, ab --video):
              --orbit <deg>             Camera yaw sweep across sequence (e.g. 60)
              --zoom <dist>             End camera distance for zoom sweep (e.g. 12)
              --sway <rad>              Animated skeleton sway amplitude (e.g. 0.14)
              --slide-shadow <amt>      Slide shadow band across coat surface (e.g. 0.4)
              --fps <N>                 Video frame rate (default: 30)
              --no-video                Skip ffmpeg MP4 export
              --with-unlit              Also measure SceneLighting=0 baseline for comparison
            """);
    }

    private static int CmdList()
    {
        using var gpu = new Gpu();
        Console.WriteLine($"GPU:          {gpu.Adapter}");
        Console.WriteLine($"Repo root:    {RepoRoot ?? "(not found)"}");
        Console.WriteLine($"Replay root:  {ReplayRoot ?? "(not found)"}");
        var localMdl = ProceduralAssets.FindLocalCoatMdl();
        Console.WriteLine($"Local coat:   {(localMdl is { } m ? $"{m.Path} (furMats=0x{m.FurMaterials:X})" : "(none — will use procedural coat)")}");
        Console.WriteLine($"Baked coat:   {ProceduralAssets.FindBakedCoatAsset() ?? "(none)"}");
        var (used, budget, dedicated) = gpu.QueryVram();
        Console.WriteLine($"VRAM budget:  {budget / (1024.0 * 1024 * 1024):F2} GB available of {dedicated / (1024.0 * 1024 * 1024):F2} GB dedicated (process using {used / (1024.0 * 1024):F0} MB)");
        var busy = Benchmarker.CheckGpuContention(gpu);
        Console.WriteLine($"GPU status:   {(busy.Count > 0 ? "WARNING: " + string.Join("; ", busy) : "clean")}");
        Console.WriteLine();
        Console.WriteLine("Scenarios:");
        foreach (var s in SyntheticRig.Scenarios.Values)
            Console.WriteLine($"  {s.Name,-20} {s.Description}");
        Console.WriteLine();
        Console.WriteLine("Dyes: " + string.Join(", ", ProceduralAssets.Dyes.Keys));
        var presets = ProceduralAssets.DiscoverPresets(ReplayRoot);
        var builtIn = FurPresets.All.Select(p => p.Id);
        Console.WriteLine("Presets: " + string.Join(", ", builtIn.Concat(presets.Keys).Distinct(StringComparer.OrdinalIgnoreCase)));
        var captures = ProceduralAssets.DiscoverCaptures(ReplayRoot);
        Console.WriteLine("Captures:");
        foreach (var (name, path) in captures) Console.WriteLine($"  {name,-22} {path}");
        return 0;
    }

    private static int CmdRender(CliArgs opts)
    {
        using var gpu = new Gpu();
        var outDir = ResolveOutDir(opts, "render");
        var shaders = CompileShaderArg(opts, "shader", "git-shader");
        var frames = opts.Int("frames", 4);

        if (opts.Get("capture") is { } capArg)
        {
            using var replay = new ReplayRunner(gpu, ResolveCapture(capArg));
            var overrides = BuildOverrides(opts, "preset", "set");
            var finalImg = replay.Render(shaders, overrides, frames);
            var beforePath = Path.Combine(outDir, $"{replay.Name}_before.png");
            var finalPath = Path.Combine(outDir, $"{replay.Name}_rendered.png");
            replay.Before.SavePng(beforePath);
            finalImg.SavePng(finalPath);
            var vsGame = Image.Compare(replay.After, finalImg, replay.Before, tolerance: 2);
            var sheet = Image.MakeAbSheet(replay.Before, replay.After, finalImg, "IN-GAME CAPTURE", "OFFLINE RENDER");
            sheet.SavePng(Path.Combine(outDir, $"{replay.Name}_vs_game.png"));
            Console.WriteLine($"Rendered capture '{replay.Name}' ({replay.Width}x{replay.Height}, {replay.ItemCount} items, {replay.TotalStrands:N0} strands)");
            Console.WriteLine($"vs captured frame: {vsGame}");
            Console.WriteLine($"Output: {outDir}");
            return 0;
        }

        var (w, h) = ParseRes(opts.Get("res"), 1280, 720);
        var scenario = GetScenario(opts.Get("scenario") ?? "coat-grown");
        var cfg = ApplyConfig(new Configuration(), BuildOverrides(opts, "preset", "set"));
        var jitter = ParseJitter(opts.Get("jitter"), JitterMode.Fixed);
        var sway = opts.Float("sway", scenario.SwayAmplitude);

        var cropFur = opts.Has("crop-fur");
        using var rig = CreateRig(gpu, shaders, scenario, w, h, opts);
        var views = ResolveViews(opts, scenario.DefaultCamera);
        var panels = new List<(string Label, Image Img)>();
        foreach (var (vName, cam) in views)
        {
#if DEV_TOOLS
            rig.Renderer.ResetTemporalHistory();
#endif
            var (before, after) = rig.RenderFrame(cam, cfg, frames, jitter, sway);
            var outImg = cropFur ? CropToFur(before, after) : after;
            outImg.SavePng(Path.Combine(outDir, $"{scenario.Name}_{vName}.png"));
            if (views.Count == 1) before.SavePng(Path.Combine(outDir, $"{scenario.Name}_{vName}_before.png"));
            panels.Add(($"{vName} ({cam.YawDeg:F0}D/{cam.Distance:F1}M)", outImg));
        }
        var sheetPath = Path.Combine(outDir, $"{scenario.Name}_sheet.png");
        Image.MakeGrid(panels, columns: Math.Min(3, panels.Count), targetPanelWidth: 640).SavePng(sheetPath);
        Console.WriteLine($"Rendered {views.Count} view(s) of '{scenario.Name}' ({w}x{h}, {rig.Items.Sum(i => (long)i.Asset.StrandCount):N0} strands, dye={rig.Dye.Name})");
        Console.WriteLine($"Sheet:  {sheetPath}");
        return 0;
    }

    private static int CmdAb(CliArgs opts)
    {
        using var gpu = new Gpu();
        var outDir = ResolveOutDir(opts, "ab");
        var shadersA = CompileShaderArg(opts, "shader-a", "git-a", "shader", "git-shader");
        var shadersB = CompileShaderArg(opts, "shader-b", "git-b", "shader", "git-shader");
        var overA = BuildLayeredOverrides(opts, "preset", "set", "preset-a", "set-a");
        var overB = BuildLayeredOverrides(opts, "preset", "set", "preset-b", "set-b");
        var labelA = opts.Get("label-a") ?? DescribeVariant("A", opts, "shader-a", "git-a", "preset-a", "set-a");
        var labelB = opts.Get("label-b") ?? DescribeVariant("B", opts, "shader-b", "git-b", "preset-b", "set-b");
        var frames = opts.Int("frames", 4);
        var gain = opts.Int("diff-gain", 4);
        var tol = opts.Int("tolerance", 0);

        var rows = new List<(string View, DiffMetrics Diff, string Sheet)>();

        var capArg = opts.Get("capture");
        if (capArg != null || opts.Has("all-captures"))
        {
            var targets = opts.Has("all-captures")
                ? ProceduralAssets.DiscoverCaptures(ReplayRoot).Values.ToList()
                : [ResolveCapture(capArg!)];
            if (targets.Count == 0) throw new DirectoryNotFoundException("No captures discovered for --all-captures.");
            foreach (var capDir in targets)
            {
                using var replay = new ReplayRunner(gpu, capDir);
                var imgA = replay.Render(shadersA, overA, frames);
                var imgB = replay.Render(shadersB, overB, frames);
                var diff = Image.Compare(imgA, imgB, replay.Before, tol);
                var sheetFile = $"ab_{replay.Name}.png";
                Image.MakeAbSheet(replay.Before, imgA, imgB, labelA, labelB, gain).SavePng(Path.Combine(outDir, sheetFile));
                rows.Add((replay.Name, diff, sheetFile));
            }
        }
        else
        {
            var (w, h) = ParseRes(opts.Get("res"), 1280, 720);
            var scenarioNames = opts.Has("all-scenarios")
                ? SyntheticRig.Scenarios.Keys.ToList()
                : [(opts.Get("scenario") ?? "coat-grown")];
            var jitter = ParseJitter(opts.Get("jitter"), JitterMode.Fixed);
            var sway = opts.Float("sway", 0f);
            foreach (var sName in scenarioNames)
            {
                var scenario = GetScenario(sName);
                var cfgA = ApplyConfig(new Configuration(), overA);
                var cfgB = ApplyConfig(new Configuration(), overB);
                using var rigA = CreateRig(gpu, shadersA, scenario, w, h, opts);
                using var rigB = CreateRig(gpu, shadersB, scenario, w, h, opts);
                var views = ResolveViews(opts, scenario.DefaultCamera);
                foreach (var (vName, cam) in views)
                {
#if DEV_TOOLS
                    rigA.Renderer.ResetTemporalHistory();
                    rigB.Renderer.ResetTemporalHistory();
#endif
                    var (before, imgA) = rigA.RenderFrame(cam, cfgA, frames, jitter, sway);
                    var (_, imgB) = rigB.RenderFrame(cam, cfgB, frames, jitter, sway);
                    var diff = Image.Compare(imgA, imgB, before, tol);
                    var key = scenarioNames.Count > 1 ? $"{sName}_{vName}" : vName;
                    var sheetFile = $"ab_{key}.png";
                    Image.MakeAbSheet(before, imgA, imgB, labelA, labelB, gain).SavePng(Path.Combine(outDir, sheetFile));
                    rows.Add((key, diff, sheetFile));
                }

                if (opts.Has("video") && scenarioNames.Count == 1)
                {
                    var mOpt = new MotionOptions(
                        Frames: opts.Int("video-frames", 60),
                        WarmupFrames: opts.Int("warmup", 8),
                        OrbitDeg: opts.Float("orbit", 45f),
                        ZoomEnd: opts.Float("zoom", 0f),
                        SwayAmplitude: opts.Float("sway", 0.08f),
                        SlideShadow: opts.Float("slide-shadow", 0f),
                        Jitter: ParseJitter(opts.Get("jitter"), JitterMode.Halton),
                        Fps: opts.Int("fps", 30));
                    var (mA, framesA, _, _) = MotionAnalyzer.Run(rigA, views[0].Camera, cfgA, mOpt);
                    var (mB, framesB, _, _) = MotionAnalyzer.Run(rigB, views[0].Camera, cfgB, mOpt);
                    var combined = new List<Image>(framesA.Count);
                    for (var i = 0; i < framesA.Count; i++)
                        combined.Add(Image.MakeGrid([(labelA, framesA[i]), (labelB, framesB[i])], columns: 2, targetPanelWidth: 640));
                    var mp4 = Path.Combine(outDir, $"ab_{sName}.mp4");
                    if (Image.EncodeMp4(combined, mOpt.Fps, mp4, out var err))
                        Console.WriteLine($"Video: {mp4} (flicker spike A={mA.FurPixelSpikePct:F3}% vs B={mB.FurPixelSpikePct:F3}%)");
                    else
                        Console.WriteLine($"Video skipped ({err})");
                }
            }
        }

        var report = new StringBuilder();
        report.AppendLine($"# FurRenderer Headless A/B Report");
        report.AppendLine();
        report.AppendLine($"- **Variant A**: `{labelA}`");
        report.AppendLine($"- **Variant B**: `{labelB}`");
        report.AppendLine($"- **GPU**: `{gpu.Adapter}`");
        report.AppendLine();
        report.AppendLine("| View | Changed (tol) | Mean (/255) | Max | PSNR (dB) | Luma B/A | Worst 16x16 | Sheet |");
        report.AppendLine("|---|---:|---:|---:|---:|---:|---:|---|");
        foreach (var (view, d, sheet) in rows.OrderByDescending(r => r.Diff.Share).ThenByDescending(r => r.Diff.Mean))
        {
            var psnr = double.IsInfinity(d.Psnr) ? "inf" : d.Psnr.ToString("F2", CultureInfo.InvariantCulture);
            report.AppendLine(CultureInfo.InvariantCulture,
                $"| {view} | {d.Changed:N0}/{d.FurPixels:N0} ({d.Share:P3}) | {d.Mean:F3} | {d.Max} | {psnr} | {d.LumaRatio:F4} | {d.WorstTileMean:F2} @({d.WorstTileX},{d.WorstTileY}) | [{sheet}](<{sheet}>) |");
            Console.WriteLine($"  {view,-24} {d}");
        }
        var reportPath = Path.Combine(outDir, "report.md");
        File.WriteAllText(reportPath, report.ToString());
        File.WriteAllText(Path.Combine(outDir, "summary.json"), JsonConvert.SerializeObject(new { labelA, labelB, gpu = gpu.Adapter, rows }, Formatting.Indented));
        Console.WriteLine($"Report: {reportPath}");

        if (opts.Has("zero-diff") && rows.Any(r => r.Diff.Changed > 0))
        {
            Console.Error.WriteLine($"FAIL (--zero-diff): {rows.Count(r => r.Diff.Changed > 0)} view(s) changed beyond tolerance {tol}.");
            return 1;
        }
        if (opts.Get("max-changed-pct") is { } maxPctRaw)
        {
            var maxPct = double.Parse(maxPctRaw, CultureInfo.InvariantCulture);
            var worst = rows.Max(r => r.Diff.Share * 100.0);
            if (worst > maxPct)
            {
                Console.Error.WriteLine($"FAIL (--max-changed-pct {maxPct:F3}%): worst view changed {worst:F3}%.");
                return 1;
            }
        }
        return 0;
    }

    private static int CmdSweep(CliArgs opts)
    {
        var param = opts.Get("param") ?? throw new ArgumentException("sweep requires --param <ConfigurationProperty>");
        var valuesRaw = opts.Get("values") ?? throw new ArgumentException("sweep requires --values <v1,v2,...>");
        var values = valuesRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (values.Length < 2) throw new ArgumentException("--values needs at least 2 comma-separated values.");

        using var gpu = new Gpu();
        var outDir = ResolveOutDir(opts, "sweep");
        var shaders = CompileShaderArg(opts, "shader", "git-shader");
        var baseOver = BuildOverrides(opts, "preset", "set");
        var frames = opts.Int("frames", 4);
        var cropFur = opts.Has("crop-fur");
        var panels = new List<(string Label, Image Img)>();
        var md = new StringBuilder();
        md.AppendLine($"# FurRenderer Parameter Sweep: `{param}`");
        md.AppendLine();
        md.AppendLine("| Value | vs first (changed) | Mean (/255) | Max | Luma ratio |");
        md.AppendLine("|---|---:|---:|---:|---:|");

        Image? sceneBefore = null;
        Image? firstImg = null;
        if (opts.Get("capture") is { } capArg)
        {
            using var replay = new ReplayRunner(gpu, ResolveCapture(capArg));
            sceneBefore = replay.Before;
            foreach (var v in values)
            {
                var ov = MergeOverrides(baseOver, new JObject { [param] = ParseConfigValue(v) });
                var img = replay.Render(shaders, ov, frames);
                firstImg ??= img;
                var d = Image.Compare(firstImg, img, sceneBefore);
                md.AppendLine(CultureInfo.InvariantCulture, $"| `{v}` | {d.Changed:N0}/{d.FurPixels:N0} ({d.Share:P2}) | {d.Mean:F2} | {d.Max} | {d.LumaRatio:F4} |");
                Console.WriteLine($"  {param}={v,-12} {d}");
                var shown = cropFur ? CropToFur(sceneBefore, img) : img;
                shown.SavePng(Path.Combine(outDir, $"sweep_{Sanitize(v)}.png"));
                panels.Add(($"{param}={v}", shown));
            }
        }
        else
        {
            var (w, h) = ParseRes(opts.Get("res"), 1280, 720);
            var scenario = GetScenario(opts.Get("scenario") ?? "coat-grown");
            var cam = ApplyCameraOverrides(opts, scenario.DefaultCamera);
            var jitter = ParseJitter(opts.Get("jitter"), JitterMode.Fixed);
            var sway = opts.Float("sway", scenario.SwayAmplitude);
            using var rig = CreateRig(gpu, shaders, scenario, w, h, opts);
            foreach (var v in values)
            {
#if DEV_TOOLS
                rig.Renderer.ResetTemporalHistory();
#endif
                var ov = MergeOverrides(baseOver, new JObject { [param] = ParseConfigValue(v) });
                var cfg = ApplyConfig(new Configuration(), ov);
                var (before, img) = rig.RenderFrame(cam, cfg, frames, jitter, sway);
                sceneBefore ??= before;
                firstImg ??= img;
                var d = Image.Compare(firstImg, img, before);
                md.AppendLine(CultureInfo.InvariantCulture, $"| `{v}` | {d.Changed:N0}/{d.FurPixels:N0} ({d.Share:P2}) | {d.Mean:F2} | {d.Max} | {d.LumaRatio:F4} |");
                Console.WriteLine($"  {param}={v,-12} {d}");
                var shown = cropFur ? CropToFur(before, img) : img;
                shown.SavePng(Path.Combine(outDir, $"sweep_{Sanitize(v)}.png"));
                panels.Add(($"{param}={v}", shown));
            }
        }

        var sheetPath = Path.Combine(outDir, "sweep_sheet.png");
        Image.MakeGrid(panels, columns: Math.Min(4, panels.Count), targetPanelWidth: 520).SavePng(sheetPath);
        md.AppendLine();
        md.AppendLine("Contact sheet: [sweep_sheet.png](<sweep_sheet.png>)");
        var mdPath = Path.Combine(outDir, "sweep.md");
        File.WriteAllText(mdPath, md.ToString());
        Console.WriteLine($"Sweep sheet: {sheetPath}");
        return 0;
    }

    private static int CmdDiff(CliArgs opts)
    {
        var pathA = opts.Get("a") ?? throw new ArgumentException("diff requires --a <path.png>");
        var pathB = opts.Get("b") ?? throw new ArgumentException("diff requires --b <path.png>");
        var outDir = ResolveOutDir(opts, "diff");
        var tol = opts.Int("tolerance", 0);
        var gain = opts.Int("diff-gain", 4);
        var labelA = opts.Get("label-a") ?? Path.GetFileNameWithoutExtension(pathA);
        var labelB = opts.Get("label-b") ?? Path.GetFileNameWithoutExtension(pathB);

        var imgA = Image.LoadPng(pathA);
        var imgB = Image.LoadPng(pathB);
        if (imgA.Width != imgB.Width || imgA.Height != imgB.Height)
            imgB = imgB.Resize(imgA.Width, imgA.Height);
        Image? before = opts.Get("before") is { } bp ? Image.LoadPng(bp) : null;
        var diff = before != null ? Image.Compare(imgA, imgB, before, tol) : Image.CompareAll(imgA, imgB, tol);
        var sheet = Image.MakeAbSheet(before ?? imgA, imgA, imgB, labelA, labelB, gain, cropToFur: before != null);
        var sheetPath = Path.Combine(outDir, "diff_sheet.png");
        sheet.SavePng(sheetPath);
        Console.WriteLine($"Diff ({labelA} vs {labelB}): {diff}");
        Console.WriteLine($"Sheet: {sheetPath}");
        File.WriteAllText(Path.Combine(outDir, "diff.json"), JsonConvert.SerializeObject(new { pathA, pathB, labelA, labelB, diff }, Formatting.Indented));
        return opts.Has("zero-diff") && diff.Changed > 0 ? 1 : 0;
    }

    private static int CmdMotion(CliArgs opts)
    {
        using var gpu = new Gpu();
        var outDir = ResolveOutDir(opts, "motion");
        var shaders = CompileShaderArg(opts, "shader", "git-shader");
        var (w, h) = ParseRes(opts.Get("res"), 1280, 720);
        var scenario = GetScenario(opts.Get("scenario") ?? "distance-trims");
        var cfg = ApplyConfig(new Configuration(), BuildOverrides(opts, "preset", "set"));
        var cam = ApplyCameraOverrides(opts, scenario.DefaultCamera);
        var mOpt = new MotionOptions(
            Frames: opts.Int("frames", 48),
            WarmupFrames: opts.Int("warmup", 8),
            OrbitDeg: opts.Float("orbit", 0f),
            ZoomEnd: opts.Float("zoom", 0f),
            SwayAmplitude: opts.Float("sway", 0f),
            SlideShadow: opts.Float("slide-shadow", 0f),
            Jitter: ParseJitter(opts.Get("jitter"), JitterMode.Halton),
            WriteVideo: !opts.Has("no-video"),
            Fps: opts.Int("fps", 30));

        using var rig = CreateRig(gpu, shaders, scenario, w, h, opts);
        var (metrics, frames, heat, worstSheet) = MotionAnalyzer.Run(rig, cam, cfg, mOpt);
        heat.SavePng(Path.Combine(outDir, "flicker_heatmap.png"));
        worstSheet.SavePng(Path.Combine(outDir, "worst_frames.png"));
        string? mp4 = null;
        if (mOpt.WriteVideo)
        {
            var path = Path.Combine(outDir, "motion.mp4");
            if (Image.EncodeMp4(frames, mOpt.Fps, path, out var err)) mp4 = path;
            else Console.WriteLine($"MP4 skipped: {err}");
        }

        Console.WriteLine($"Motion '{scenario.Name}' ({w}x{h}, {metrics.Frames} frames, jitter={mOpt.Jitter}, orbit={mOpt.OrbitDeg}deg, sway={mOpt.SwayAmplitude}, slide={mOpt.SlideShadow}):");
        Console.WriteLine($"  Fur pixel spikes (>10%):   {metrics.FurPixelSpikePct:F3}%  (worst frame {metrics.WorstFrameIndex}: {metrics.WorstFrameSpikePct:F3}%)");
        Console.WriteLine($"  8x8 block flashes (>1.3x): {metrics.BlockFlashPct:F3}%");
        Console.WriteLine($"  Median frame delta:        {metrics.MedianFrameDeltaPct:F3}%  | 30Hz even/odd: {metrics.EvenOddAlternationPct:F3}%  | lag-1 autocorr: {metrics.Lag1Autocorr:F3}");

        MotionMetrics? unlitMetrics = null;
        if (opts.Has("with-unlit"))
        {
            var unlitCfg = ApplyConfig(cfg, new JObject { ["SceneLighting"] = 0f });
            var (um, _, _, _) = MotionAnalyzer.Run(rig, cam, unlitCfg, mOpt);
            unlitMetrics = um;
            Console.WriteLine($"  Baseline (SceneLighting=0): spikes {um.FurPixelSpikePct:F3}%, block flashes {um.BlockFlashPct:F3}%, 30Hz {um.EvenOddAlternationPct:F3}%");
        }

        File.WriteAllText(Path.Combine(outDir, "motion.json"), JsonConvert.SerializeObject(new { scenario = scenario.Name, resolution = $"{w}x{h}", options = mOpt, metrics, unlitMetrics, mp4 }, Formatting.Indented));
        Console.WriteLine($"Output: {outDir}" + (mp4 != null ? $" (video: {Path.GetFileName(mp4)})" : ""));
        return 0;
    }

    private static int CmdBench(CliArgs opts)
    {
        using var gpu = new Gpu();
        var outDir = ResolveOutDir(opts, "bench");
        var busy = Benchmarker.CheckGpuContention(gpu);
        if (busy.Count > 0)
            Console.WriteLine($"WARNING: {string.Join("; ", busy)} — timings may be noisy!");

        var warmup = opts.Int("warmup", 15);
        var frames = opts.Int("frames", 80);
        var hasB = opts.Has("shader-b") || opts.Has("git-b") || opts.Has("preset-b") || opts.GetAll("set-b").Count > 0;
        var shadersA = CompileShaderArg(opts, hasB ? "shader-a" : "shader", hasB ? "git-a" : "git-shader", "shader", "git-shader");
        var overA = hasB ? BuildLayeredOverrides(opts, "preset", "set", "preset-a", "set-a") : BuildOverrides(opts, "preset", "set");
        var labelA = opts.Get("label-a") ?? (hasB ? DescribeVariant("A", opts, "shader-a", "git-a", "preset-a", "set-a") : "current");

        var md = new StringBuilder();
        md.AppendLine("# FurRenderer Headless GPU Benchmark");
        md.AppendLine($"- **GPU**: `{gpu.Adapter}`");
        if (busy.Count > 0) md.AppendLine($"- **Warning**: GPU shared with `{string.Join(", ", busy)}`");

        if (opts.Get("capture") is { } capArg)
        {
            using var replay = new ReplayRunner(gpu, ResolveCapture(capArg));
            md.AppendLine($"- **Target**: capture `{replay.Name}` ({replay.Width}x{replay.Height}, {replay.ItemCount} items, {replay.TotalStrands:N0} strands)");
            md.AppendLine();
            var cfgA = replay.MergeConfig(overA);
            var (drawsA, drawsB) = ((List<FurDraw>?)null, (List<FurDraw>?)null);
            Renderer MakeA()
            {
                if (drawsA != null) { foreach (var d in drawsA) d.Buffers.Dispose(); drawsA = null; }
                var r = new Renderer(gpu.Device, shadersA) { IgnoreHistoryTimeout = true };
                drawsA = replay.CreateDraws(r, cfgA);
                return r;
            }
            try
            {
                if (!hasB)
                {
                    var res = Benchmarker.Measure(gpu, labelA, warmup, frames, MakeA, (r, _) => replay.DrawOneFrame(r, drawsA!, cfgA));
                    var text = Benchmarker.FormatMarkdown(res);
                    md.AppendLine(text);
                    Console.WriteLine(text);
                    File.WriteAllText(Path.Combine(outDir, "bench.json"), JsonConvert.SerializeObject(res, Formatting.Indented));
                }
                else
                {
                    var shadersB = CompileShaderArg(opts, "shader-b", "git-b", "shader", "git-shader");
                    var overB = BuildLayeredOverrides(opts, "preset", "set", "preset-b", "set-b");
                    var labelB = opts.Get("label-b") ?? DescribeVariant("B", opts, "shader-b", "git-b", "preset-b", "set-b");
                    var cfgB = replay.MergeConfig(overB);
                    Renderer MakeB()
                    {
                        if (drawsB != null) { foreach (var d in drawsB) d.Buffers.Dispose(); drawsB = null; }
                        var r = new Renderer(gpu.Device, shadersB) { IgnoreHistoryTimeout = true };
                        drawsB = replay.CreateDraws(r, cfgB);
                        return r;
                    }
                    try
                    {
                        var ab = Benchmarker.MeasureAbab(gpu, labelA, labelB, opts.Int("rounds", 4), warmup, frames,
                            MakeA, (r, _) => replay.DrawOneFrame(r, drawsA!, cfgA),
                            MakeB, (r, _) => replay.DrawOneFrame(r, drawsB!, cfgB));
                        var text = Benchmarker.FormatAbabMarkdown(ab);
                        md.AppendLine(text);
                        Console.WriteLine(text);
                        File.WriteAllText(Path.Combine(outDir, "bench.json"), JsonConvert.SerializeObject(ab, Formatting.Indented));
                    }
                    finally { if (drawsB != null) foreach (var d in drawsB) d.Buffers.Dispose(); }
                }
            }
            finally { if (drawsA != null) foreach (var d in drawsA) d.Buffers.Dispose(); }
        }
        else
        {
            var (w, h) = ParseRes(opts.Get("res"), 2560, 1440);
            var scenario = GetScenario(opts.Get("scenario") ?? "coat-grown");
            var cam = ApplyCameraOverrides(opts, scenario.DefaultCamera);
            var cfgA = ApplyConfig(new Configuration(), overA);
            var jitter = ParseJitter(opts.Get("jitter"), JitterMode.Fixed);
            using var rig = CreateRig(gpu, shadersA, scenario, w, h, opts);
            var drawsA = rig.BuildDraws(cfgA, 0f, 0f, cam);
            var jit0 = SyntheticRig.ComputeJitter(jitter, 0, w, h);
            rig.DrawScene(cam, jit0, drawsA);
            // Save a clean copy of the scene back buffer & depth so every benchmark frame times ONLY FurRenderer.Draw!
            var bbCopy = CloneTexture(gpu, rig.BackBuffer);
            var depthCopy = CloneTexture(gpu, rig.DepthTexture);
            var view = cam.ViewMatrix();
            var proj = cam.ProjMatrix(w, h);
            md.AppendLine($"- **Target**: scenario `{scenario.Name}` ({w}x{h}, {rig.Items.Sum(i => (long)i.Asset.StrandCount):N0} strands, dist={cam.Distance:F1}m)");
            md.AppendLine();
            try
            {
                void DrawOnlyFur(Renderer r, List<FurDraw> draws, Configuration c)
                {
                    gpu.Context->CopyResource((TerraFX.Interop.DirectX.ID3D11Resource*)rig.BackBuffer, (TerraFX.Interop.DirectX.ID3D11Resource*)bbCopy);
                    gpu.Context->CopyResource((TerraFX.Interop.DirectX.ID3D11Resource*)rig.DepthTexture, (TerraFX.Interop.DirectX.ID3D11Resource*)depthCopy);
                    r.Draw(gpu.Context, rig.BackBuffer, rig.DepthView, rig.AlbedoView, new Vector2(w, h), draws, view, proj, jit0, scenario.SunDirection, c.ChildCount, c);
                }

                Renderer MakeIsolated(IReadOnlyDictionary<string, byte[]> sh, List<FurDraw> draws)
                {
#if DEV_TOOLS
                    Renderer.ResetItemHistory(draws);
#endif
                    return new Renderer(gpu.Device, sh) { IgnoreHistoryTimeout = true };
                }

                if (!hasB)
                {
                    var res = Benchmarker.Measure(gpu, labelA, warmup, frames,
                        () => MakeIsolated(shadersA, drawsA),
                        (r, _) => DrawOnlyFur(r, drawsA, cfgA));
                    var text = Benchmarker.FormatMarkdown(res);
                    md.AppendLine(text);
                    Console.WriteLine(text);
                    File.WriteAllText(Path.Combine(outDir, "bench.json"), JsonConvert.SerializeObject(res, Formatting.Indented));
                }
                else
                {
                    var shadersB = CompileShaderArg(opts, "shader-b", "git-b", "shader", "git-shader");
                    var overB = BuildLayeredOverrides(opts, "preset", "set", "preset-b", "set-b");
                    var labelB = opts.Get("label-b") ?? DescribeVariant("B", opts, "shader-b", "git-b", "preset-b", "set-b");
                    var cfgB = ApplyConfig(new Configuration(), overB);
                    var drawsB = rig.BuildDraws(cfgB, 0f, 0f, cam);
                    var ab = Benchmarker.MeasureAbab(gpu, labelA, labelB, opts.Int("rounds", 4), warmup, frames,
                        () => MakeIsolated(shadersA, drawsA),
                        (r, _) => DrawOnlyFur(r, drawsA, cfgA),
                        () => MakeIsolated(shadersB, drawsB),
                        (r, _) => DrawOnlyFur(r, drawsB, cfgB));
                    var text = Benchmarker.FormatAbabMarkdown(ab);
                    md.AppendLine(text);
                    Console.WriteLine(text);
                    File.WriteAllText(Path.Combine(outDir, "bench.json"), JsonConvert.SerializeObject(ab, Formatting.Indented));
                }
            }
            finally
            {
                Gpu.Release(ref bbCopy);
                Gpu.Release(ref depthCopy);
            }
        }

        var mdPath = Path.Combine(outDir, "bench.md");
        File.WriteAllText(mdPath, md.ToString());
        Console.WriteLine($"Saved: {mdPath}");
        return 0;
    }

    private static int CmdInspect(CliArgs opts)
    {
        using var gpu = new Gpu();
        using var diag = new Diagnostics(gpu);
        var outDir = ResolveOutDir(opts, "inspect");
        var shaders = CompileShaderArg(opts, "shader", "git-shader");
        var frames = opts.Int("frames", 4);
        var cropFur = opts.Has("crop-fur");

        if (opts.Get("capture") is { } capArg)
        {
            using var replay = new ReplayRunner(gpu, ResolveCapture(capArg));
            var overrides = BuildOverrides(opts, "preset", "set");
#if DEV_TOOLS
            Renderer.FrameProfile? profile = null;
#endif
            List<(string Name, string File, Image Img)>? panels = null;
            StageTelemetry? tel = null;
            var finalImg = replay.Render(shaders, overrides, frames, afterDraw: r =>
            {
#if DEV_TOOLS
                profile = r.ReadLastProfile(gpu.Context);
#endif
                (panels, tel) = diag.DumpAll(outDir, r, replay.Before, gpu.ReadImage(replay.BackBuffer), replay.DepthView, replay.AlbedoView, cropFur);
            }, collectPerf: true);
            Console.WriteLine($"Inspected capture '{replay.Name}' ({replay.Width}x{replay.Height}): dumped {panels?.Count ?? 0} stages -> {Path.Combine(outDir, "00_overview_sheet.png")}");
            PrintTelemetry(tel);
#if DEV_TOOLS
            if (profile != null)
            {
                Console.WriteLine($"Last draw: {profile.TotalMs:F3} ms, VS {profile.VsInvocations / 1e6:F2}M, PS {profile.PsInvocations / 1e6:F2}M, drawn {profile.DrawnShare:P1}");
                Console.WriteLine($"Passes:    {string.Join(", ", profile.Passes.Select(kv => $"{kv.Key}={kv.Value:F2}ms"))}");
            }
#endif
            return 0;
        }

        var (w, h) = ParseRes(opts.Get("res"), 1280, 720);
        var scenario = GetScenario(opts.Get("scenario") ?? "tail-occluder");
        var cfg = ApplyConfig(new Configuration(), BuildOverrides(opts, "preset", "set"));
        var cam = ApplyCameraOverrides(opts, scenario.DefaultCamera);
        var jitter = ParseJitter(opts.Get("jitter"), JitterMode.Fixed);
        var sway = opts.Float("sway", 0.08f);
        using var rig = CreateRig(gpu, shaders, scenario, w, h, opts);
#if DEV_TOOLS
        rig.Renderer.CollectDetailedPerf = true;
#endif
        var (before, finalImg2) = rig.RenderFrame(cam, cfg, frames, jitter, sway);
        var (dumped, tel2) = diag.DumpAll(outDir, rig.Renderer, before, finalImg2, rig.DepthView, rig.AlbedoView, cropFur);
        Console.WriteLine($"Inspected scenario '{scenario.Name}' ({w}x{h}): dumped {dumped.Count} stages -> {Path.Combine(outDir, "00_overview_sheet.png")}");
        PrintTelemetry(tel2);
#if DEV_TOOLS
        if (rig.Renderer.ReadLastProfile(gpu.Context) is { } p)
            Console.WriteLine($"GPU: {p.TotalMs:F3} ms (passes: {string.Join(", ", p.Passes.Select(kv => $"{kv.Key}={kv.Value:F2}ms"))})");
#endif
        return 0;
    }

    private static int CmdMatrix(CliArgs opts)
    {
        using var gpu = new Gpu();
        var outDir = ResolveOutDir(opts, "matrix");
        var hasB = opts.Has("shader-b") || opts.Has("git-b") || opts.Has("preset-b") || opts.GetAll("set-b").Count > 0;
        var shadersA = CompileShaderArg(opts, hasB ? "shader-a" : "shader", hasB ? "git-a" : "git-shader", "shader", "git-shader");
        var overA = hasB ? BuildLayeredOverrides(opts, "preset", "set", "preset-a", "set-a") : BuildOverrides(opts, "preset", "set");
        var labelA = opts.Get("label-a") ?? (hasB ? DescribeVariant("A", opts, "shader-a", "git-a", "preset-a", "set-a") : "baseline");
        var shadersB = hasB ? CompileShaderArg(opts, "shader-b", "git-b", "shader", "git-shader") : null;
        var overB = hasB ? BuildLayeredOverrides(opts, "preset", "set", "preset-b", "set-b") : null;
        var labelB = hasB ? (opts.Get("label-b") ?? DescribeVariant("B", opts, "shader-b", "git-b", "preset-b", "set-b")) : null;

        var (w, h) = ParseRes(opts.Get("res"), 1280, 720);
        string[] matrixScenarios = ["coat-grown", "tail-occluder", "legs-behind-trims", "retainer-pillar", "distance-trims", "night-rain", "multi-item"];
        var md = new StringBuilder();
        md.AppendLine("# FurRenderer Offline Evaluation Matrix");
        md.AppendLine();
        md.AppendLine($"- **GPU**: `{gpu.Adapter}`");
        md.AppendLine($"- **Mode**: {(hasB ? $"A/B (`{labelA}` vs `{labelB}`)" : $"Baseline (`{labelA}`)")}");
        md.AppendLine($"- **Look resolution**: `{w}x{h}`");
        md.AppendLine();

        // 1) Synthetic scenario gallery (and A/B diffs if Variant B is given).
        md.AppendLine("## 1. Synthetic Scenarios");
        var gallery = new List<(string Label, Image Img)>();
        if (hasB) md.AppendLine("| Scenario | Changed | Mean (/255) | Max | PSNR | Luma B/A | Sheet |\n|---|---:|---:|---:|---:|---:|---|");
        else md.AppendLine("| Scenario | Strands | Dye | Image |\n|---|---:|---|---|");

        foreach (var sName in matrixScenarios)
        {
            var sc = GetScenario(sName);
            var cfgA = ApplyConfig(new Configuration(), overA);
            using var rigA = CreateRig(gpu, shadersA, sc, w, h, opts);
            var (before, imgA) = rigA.RenderFrame(sc.DefaultCamera, cfgA, settleFrames: 4, JitterMode.Fixed);
            if (!hasB)
            {
                var file = $"scene_{sName}.png";
                imgA.SavePng(Path.Combine(outDir, file));
                gallery.Add((sName, imgA));
                md.AppendLine(CultureInfo.InvariantCulture, $"| `{sName}` | {rigA.Items.Sum(i => (long)i.Asset.StrandCount):N0} | `{rigA.Dye.Name}` | [{file}](<{file}>) |");
            }
            else
            {
                var cfgB = ApplyConfig(new Configuration(), overB);
                using var rigB = CreateRig(gpu, shadersB!, sc, w, h, opts);
                var (_, imgB) = rigB.RenderFrame(sc.DefaultCamera, cfgB, settleFrames: 4, JitterMode.Fixed);
                var diff = Image.Compare(imgA, imgB, before);
                var file = $"ab_{sName}.png";
                Image.MakeAbSheet(before, imgA, imgB, labelA, labelB!).SavePng(Path.Combine(outDir, file));
                gallery.Add(($"{sName} ({diff.Share:P2})", imgB));
                var psnr = double.IsInfinity(diff.Psnr) ? "inf" : diff.Psnr.ToString("F2", CultureInfo.InvariantCulture);
                md.AppendLine(CultureInfo.InvariantCulture, $"| `{sName}` | {diff.Changed:N0}/{diff.FurPixels:N0} ({diff.Share:P3}) | {diff.Mean:F3} | {diff.Max} | {psnr} | {diff.LumaRatio:F4} | [{file}](<{file}>) |");
            }
        }
        Image.MakeGrid(gallery, columns: 3, targetPanelWidth: 520).SavePng(Path.Combine(outDir, "01_scenarios_grid.png"));
        md.AppendLine();
        md.AppendLine("Contact sheet: [01_scenarios_grid.png](<01_scenarios_grid.png>)");
        md.AppendLine();

        // 2) Real captures discovered on disk (if any, e.g. rain15-diag).
        var captures = ProceduralAssets.DiscoverCaptures(ReplayRoot);
        if (captures.Count > 0 && !opts.Has("no-captures"))
        {
            md.AppendLine("## 2. Real & Replay Captures");
            md.AppendLine("| Capture | Resolution | Items | Strands | Comparison | Sheet |");
            md.AppendLine("|---|---|---:|---:|---|---|");
            foreach (var (cName, cDir) in captures)
            {
                using var replay = new ReplayRunner(gpu, cDir);
                var imgA = replay.Render(shadersA, overA, frames: 3);
                if (!hasB)
                {
                    var d = Image.Compare(replay.After, imgA, replay.Before, tolerance: 2);
                    var file = $"capture_{cName}.png";
                    Image.MakeAbSheet(replay.Before, replay.After, imgA, "CAPTURED", labelA).SavePng(Path.Combine(outDir, file));
                    md.AppendLine(CultureInfo.InvariantCulture, $"| `{cName}` | {replay.Width}x{replay.Height} | {replay.ItemCount} | {replay.TotalStrands:N0} | vs game: {d.Share:P3}, mean {d.Mean:F2} | [{file}](<{file}>) |");
                }
                else
                {
                    var imgB = replay.Render(shadersB!, overB, frames: 3);
                    var d = Image.Compare(imgA, imgB, replay.Before, tolerance: 0);
                    var file = $"ab_capture_{cName}.png";
                    Image.MakeAbSheet(replay.Before, imgA, imgB, labelA, labelB!).SavePng(Path.Combine(outDir, file));
                    md.AppendLine(CultureInfo.InvariantCulture, $"| `{cName}` | {replay.Width}x{replay.Height} | {replay.ItemCount} | {replay.TotalStrands:N0} | A vs B: {d.Share:P3}, mean {d.Mean:F2}, max {d.Max} | [{file}](<{file}>) |");
                }
            }
            md.AppendLine();
        }

        // 3) Motion & TAA Jitter Stability (close-up orbit+sway + 12m distance jitter).
        md.AppendLine("## 3. Motion & TAA Jitter Stability");
        md.AppendLine("| Test | Pixel Spikes (>10%) | 8x8 Block Flashes | 30Hz Alt | Lag-1 Autocorr | Sheet |");
        md.AppendLine("|---|---:|---:|---:|---:|---|");
        var motionSuites = new (string Name, string Scenario, MotionOptions Opt)[]
        {
            ("orbit-sway-3m", "coat-grown", new(Frames: 36, WarmupFrames: 6, OrbitDeg: 35f, SwayAmplitude: 0.08f, Jitter: JitterMode.Halton, WriteVideo: !opts.Has("no-video"))),
            ("distance-jitter-12m", "distance-trims", new(Frames: 32, WarmupFrames: 6, OrbitDeg: 0f, SwayAmplitude: 0f, Jitter: JitterMode.Halton, WriteVideo: false)),
        };
        foreach (var (mName, sName, mOpt) in motionSuites)
        {
            var sc = GetScenario(sName);
            using var rig = CreateRig(gpu, hasB ? shadersB! : shadersA, sc, w, h, opts);
            var cfg = ApplyConfig(new Configuration(), hasB ? overB : overA);
            var (m, mFrames, _, worst) = MotionAnalyzer.Run(rig, sc.DefaultCamera, cfg, mOpt);
            var sheet = $"motion_{mName}.png";
            worst.SavePng(Path.Combine(outDir, sheet));
            if (mOpt.WriteVideo) Image.EncodeMp4(mFrames, mOpt.Fps, Path.Combine(outDir, $"motion_{mName}.mp4"), out _);
            md.AppendLine(CultureInfo.InvariantCulture, $"| `{mName}` | {m.FurPixelSpikePct:F3}% | {m.BlockFlashPct:F3}% | {m.EvenOddAlternationPct:F3}% | {m.Lag1Autocorr:F3} | [{sheet}](<{sheet}>) |");
        }
        md.AppendLine();

        // 4) 1440p GPU Performance Breakdown.
        md.AppendLine("## 4. GPU Performance (2560x1440, coat-grown)");
        var perfSc = GetScenario("coat-grown");
        var perfCfgA = ApplyConfig(new Configuration(), overA);
        using (var perfRig = CreateRig(gpu, shadersA, perfSc, 2560, 1440, opts))
        {
            var drawsA = perfRig.BuildDraws(perfCfgA, 0f, 0f, perfSc.DefaultCamera);
            var jit0 = SyntheticRig.ComputeJitter(JitterMode.Fixed, 0, 2560, 1440);
            perfRig.DrawScene(perfSc.DefaultCamera, jit0, drawsA);
            var bbCopy = CloneTexture(gpu, perfRig.BackBuffer);
            var dCopy = CloneTexture(gpu, perfRig.DepthTexture);
            var view = perfSc.DefaultCamera.ViewMatrix();
            var proj = perfSc.DefaultCamera.ProjMatrix(2560, 1440);
            try
            {
                void DrawOnly(Renderer r, List<FurDraw> d, Configuration c)
                {
                    gpu.Context->CopyResource((TerraFX.Interop.DirectX.ID3D11Resource*)perfRig.BackBuffer, (TerraFX.Interop.DirectX.ID3D11Resource*)bbCopy);
                    gpu.Context->CopyResource((TerraFX.Interop.DirectX.ID3D11Resource*)perfRig.DepthTexture, (TerraFX.Interop.DirectX.ID3D11Resource*)dCopy);
                    r.Draw(gpu.Context, perfRig.BackBuffer, perfRig.DepthView, perfRig.AlbedoView, new Vector2(2560, 1440), d, view, proj, jit0, perfSc.SunDirection, c.ChildCount, c);
                }
                Renderer MakeIso(IReadOnlyDictionary<string, byte[]> sh, List<FurDraw> d)
                {
#if DEV_TOOLS
                    Renderer.ResetItemHistory(d);
#endif
                    return new Renderer(gpu.Device, sh) { IgnoreHistoryTimeout = true };
                }
                if (!hasB)
                {
                    var bench = Benchmarker.Measure(gpu, labelA, warmup: 10, frames: 40,
                        () => MakeIso(shadersA, drawsA),
                        (r, _) => DrawOnly(r, drawsA, perfCfgA));
                    md.AppendLine(Benchmarker.FormatMarkdown(bench));
                }
                else
                {
                    var perfCfgB = ApplyConfig(new Configuration(), overB);
                    var drawsB = perfRig.BuildDraws(perfCfgB, 0f, 0f, perfSc.DefaultCamera);
                    var ab = Benchmarker.MeasureAbab(gpu, labelA, labelB!, rounds: 4, warmup: 10, framesPerRound: 30,
                        () => MakeIso(shadersA, drawsA), (r, _) => DrawOnly(r, drawsA, perfCfgA),
                        () => MakeIso(shadersB!, drawsB), (r, _) => DrawOnly(r, drawsB, perfCfgB));
                    md.AppendLine(Benchmarker.FormatAbabMarkdown(ab));
                }
            }
            finally { Gpu.Release(ref bbCopy); Gpu.Release(ref dCopy); }
        }

        var reportPath = Path.Combine(outDir, "report.md");
        File.WriteAllText(reportPath, md.ToString());
        Console.WriteLine($"Matrix complete! Report: {reportPath}");
        return 0;
    }

    private static SyntheticRig CreateRig(Gpu gpu, IReadOnlyDictionary<string, byte[]> shaders, ScenarioPreset scenario, int w, int h, CliArgs opts)
    {
        var dye = opts.Get("dye") is { } d ? ProceduralAssets.GetDye(d) : (DyePalette?)null;
        var mdl = opts.Get("mdl");
        var furMats = opts.Uint("fur-mats", 0b11u);
        var attrs = opts.Uint("attrs", uint.MaxValue);
        var asset = opts.Get("asset");
        var skin = opts.Get("skin");
        return new SyntheticRig(gpu, shaders, scenario, w, h, dye, mdl, furMats, attrs, asset, skin);
    }

    private static TerraFX.Interop.DirectX.ID3D11Texture2D* CloneTexture(Gpu gpu, TerraFX.Interop.DirectX.ID3D11Texture2D* src)
    {
        TerraFX.Interop.DirectX.D3D11_TEXTURE2D_DESC d;
        src->GetDesc(&d);
        d.BindFlags = 0;
        var copy = gpu.Texture(d);
        gpu.Context->CopyResource((TerraFX.Interop.DirectX.ID3D11Resource*)copy, (TerraFX.Interop.DirectX.ID3D11Resource*)src);
        return copy;
    }

    private static Dictionary<string, byte[]> CompileShaderArg(CliArgs opts, string fileKey, string gitKey, string? fallbackFileKey = null, string? fallbackGitKey = null)
    {
        var path = opts.Get(fileKey) ?? (fallbackFileKey != null ? opts.Get(fallbackFileKey) : null);
        if (path != null)
            return Renderer.CompileShaders(File.ReadAllBytes(path), Path.GetFileName(path));
        var rev = opts.Get(gitKey) ?? (fallbackGitKey != null ? opts.Get(fallbackGitKey) : null);
        if (rev != null)
        {
            if (RepoRoot == null) throw new InvalidOperationException("Cannot use --git-shader: FfxivFurRenderer repo not found.");
            var psi = new ProcessStartInfo("git", $"-C \"{RepoRoot}\" show {rev}:FurRenderer/Shaders/Fur.hlsl")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            };
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git.");
            using var ms = new MemoryStream();
            proc.StandardOutput.BaseStream.CopyTo(ms);
            var err = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            if (proc.ExitCode != 0) throw new InvalidOperationException($"git show {rev}:FurRenderer/Shaders/Fur.hlsl failed: {err.Trim()}");
            return Renderer.CompileShaders(ms.ToArray(), $"Fur@{rev}.hlsl");
        }
        var builtIn = Path.Combine(AppContext.BaseDirectory, "Fur.hlsl");
        if (!File.Exists(builtIn) && RepoRoot != null) builtIn = Path.Combine(RepoRoot, "FurRenderer", "Shaders", "Fur.hlsl");
        return Renderer.CompileShaders(File.ReadAllBytes(builtIn), "Fur.hlsl");
    }

    private static JObject? BuildLayeredOverrides(CliArgs opts, string sharedPreset, string sharedSet, string sidePreset, string sideSet)
        => MergeOverrides(BuildOverrides(opts, sharedPreset, sharedSet), BuildOverrides(opts, sidePreset, sideSet));

    private static JObject? MergeOverrides(JObject? baseObj, JObject? overlay)
    {
        if (baseObj == null) return overlay != null ? (JObject)overlay.DeepClone() : null;
        var merged = (JObject)baseObj.DeepClone();
        if (overlay != null) merged.Merge(overlay, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
        return merged;
    }

    private static Image CropToFur(Image before, Image after)
    {
        var (x0, y0, w, h) = Image.FurBounds(before, after);
        return after.Crop(x0, y0, w, h);
    }

    private static string Sanitize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s) sb.Append(char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_');
        return sb.ToString();
    }

    private static void PrintTelemetry(StageTelemetry? tel)
    {
        if (tel == null) return;
        Console.WriteLine(
            $"Telemetry: fur {tel.FurCoveragePct:F2}% px (mean alpha {tel.FurMeanAlpha:F2}), SurfaceLight valid {tel.SurfaceLightValidPct:F2}% (mean {tel.SurfaceLightMeanLuma:F3}, p95 {tel.SurfaceLightP95Luma:F3}), Overlaid {tel.OverlaidActivePct:F2}% (mean depth {tel.OverlaidMeanDepthM:F2}m), motion {tel.MotionActivePixels:N0} px (p95 {tel.MotionP95Px:F2} px), visible strands {tel.UniqueVisibleStrands:N0}");
    }

    private static string DescribeVariant(string fallback, CliArgs opts, string shaderKey, string gitKey, string presetKey, string setKey)
    {
        var parts = new List<string>();
        if (opts.Get(gitKey) is { } g) parts.Add($"git:{g}");
        if (opts.Get(shaderKey) is { } s) parts.Add(Path.GetFileName(s));
        if (opts.Get(presetKey) is { } p) parts.Add(Path.GetFileNameWithoutExtension(p));
        foreach (var kv in opts.GetAll(setKey)) parts.Add(kv);
        return parts.Count > 0 ? string.Join(" ", parts) : fallback;
    }

    private static JObject? BuildOverrides(CliArgs opts, string presetKey, string setKey)
    {
        JObject? obj = null;
        if (opts.Get(presetKey) is { } presetArg)
        {
            var presets = ProceduralAssets.DiscoverPresets(ReplayRoot);
            if (File.Exists(presetArg))
                obj = JObject.Parse(File.ReadAllText(presetArg));
            else if (presets.TryGetValue(presetArg, out var p))
                obj = JObject.Parse(File.ReadAllText(p));
            else if (FurPresets.Find(presetArg) is { } builtIn)
            {
                var baseCfg = new Configuration();
                var modified = new Configuration();
                builtIn.ApplyTo(modified);
                var baseObj = JObject.FromObject(baseCfg);
                var modObj = JObject.FromObject(modified);
                obj = new JObject();
                foreach (var prop in modObj.Properties())
                    if (!JToken.DeepEquals(prop.Value, baseObj[prop.Name]) || prop.Name is nameof(Configuration.Style) or nameof(Configuration.WallPileScale))
                        obj[prop.Name] = prop.Value.DeepClone();
            }
            else
                throw new FileNotFoundException($"Preset '{presetArg}' not found.");
        }
        foreach (var item in opts.GetAll(setKey))
        {
            var eq = item.IndexOf('=');
            if (eq <= 0) throw new FormatException($"--{setKey} expects Key=Value, got '{item}'");
            var key = item[..eq].Trim();
            var raw = item[(eq + 1)..].Trim();
            obj ??= new JObject();
            obj[key] = ParseConfigValue(raw);
        }
        return obj;
    }

    private static JToken ParseConfigValue(string raw)
    {
        if (bool.TryParse(raw, out var b)) return b;
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return i;
        if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)) return f;
        var vec = raw.Split(',');
        if (vec.Length == 3 && float.TryParse(vec[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
            && float.TryParse(vec[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
            && float.TryParse(vec[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z))
            return new JObject { ["X"] = x, ["Y"] = y, ["Z"] = z };
        return raw;
    }

    private static Configuration ApplyConfig(Configuration baseCfg, JObject? overrides)
    {
        var obj = JObject.FromObject(baseCfg);
        if (overrides != null) obj.Merge(overrides, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
        return obj.ToObject<Configuration>()!;
    }

    private static ScenarioPreset GetScenario(string name)
        => SyntheticRig.Scenarios.TryGetValue(name, out var s)
            ? s : throw new ArgumentException($"Unknown scenario '{name}'. Available: {string.Join(", ", SyntheticRig.Scenarios.Keys)}");

    private static string ResolveCapture(string arg)
    {
        if (Directory.Exists(arg) && File.Exists(Path.Combine(arg, "replay.json"))) return Path.GetFullPath(arg);
        var found = ProceduralAssets.DiscoverCaptures(ReplayRoot);
        if (found.TryGetValue(arg, out var path)) return path;
        throw new DirectoryNotFoundException($"Capture '{arg}' not found. Available: {string.Join(", ", found.Keys)}");
    }

    private static List<(string Name, CameraSpec Camera)> ResolveViews(CliArgs opts, CameraSpec def)
    {
        var custom = ApplyCameraOverrides(opts, def);
        if (opts.Get("views") is not { } vArg) return [("default", custom)];
        var list = new List<(string, CameraSpec)>();
        foreach (var raw in vArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cam = raw.ToLowerInvariant() switch
            {
                "default" => custom,
                "front" => custom with { YawDeg = 0f, PitchDeg = -8f, Distance = 2.3f },
                "back" => custom with { YawDeg = 180f, PitchDeg = -8f, Distance = 2.3f },
                "left" => custom with { YawDeg = -90f, PitchDeg = -8f, Distance = 2.3f },
                "right" => custom with { YawDeg = 90f, PitchDeg = -8f, Distance = 2.3f },
                "3q" => custom with { YawDeg = 28f, PitchDeg = -10f, Distance = 2.3f },
                "close" => custom with { YawDeg = 14f, PitchDeg = -6f, Distance = 1.15f },
                "far12m" => custom with { YawDeg = 18f, PitchDeg = -10f, Distance = 12.0f },
                "high" => custom with { YawDeg = 18f, PitchDeg = -45f, Distance = 2.5f },
                _ => throw new ArgumentException($"Unknown view '{raw}'. Available: default,front,back,left,right,3q,close,far12m,high"),
            };
            list.Add((raw, cam));
        }
        return list;
    }

    private static CameraSpec ApplyCameraOverrides(CliArgs opts, CameraSpec c) => c with
    {
        YawDeg = opts.Float("yaw", c.YawDeg),
        PitchDeg = opts.Float("pitch", c.PitchDeg),
        Distance = opts.Float("dist", c.Distance),
        TargetY = opts.Float("target-y", c.TargetY),
        FovDeg = opts.Float("fov", c.FovDeg),
    };

    private static (int W, int H) ParseRes(string? arg, int defW, int defH)
    {
        if (string.IsNullOrEmpty(arg)) return (defW, defH);
        var parts = arg.Split('x', 'X');
        if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h) && w >= 64 && h >= 64)
            return (w, h);
        throw new FormatException($"Invalid --res '{arg}', expected WxH (e.g. 2560x1440)");
    }

    private static JitterMode ParseJitter(string? arg, JitterMode def) => (arg ?? "").ToLowerInvariant() switch
    {
        "" => def,
        "none" => JitterMode.None,
        "fixed" => JitterMode.Fixed,
        "halton" => JitterMode.Halton,
        _ => throw new ArgumentException($"Unknown --jitter '{arg}', expected none|fixed|halton"),
    };

    private static string ResolveOutDir(CliArgs opts, string cmd)
    {
        var dir = opts.Get("out");
        if (string.IsNullOrEmpty(dir))
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var baseDir = ReplayRoot != null ? Path.Combine(ReplayRoot, "harness") : Path.Combine(RepoRoot ?? Directory.GetCurrentDirectory(), "work", "harness");
            dir = Path.Combine(baseDir, $"{stamp}_{cmd}");
        }
        Directory.CreateDirectory(dir);
        return Path.GetFullPath(dir);
    }

    private sealed class CliArgs
    {
        private readonly Dictionary<string, List<string>> values = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> flags = new(StringComparer.OrdinalIgnoreCase);

        public IEnumerable<string> AllKeys => values.Keys.Concat(flags).Distinct(StringComparer.OrdinalIgnoreCase);
        public void Add(string key, string val)
        {
            if (!values.TryGetValue(key, out var list)) values[key] = list = [];
            list.Add(val);
        }
        public void AddFlag(string key) => flags.Add(key);
        public bool Has(string key) => flags.Contains(key) || values.ContainsKey(key);
        public string? Get(string key) => values.TryGetValue(key, out var l) && l.Count > 0 ? l[^1] : null;
        public IReadOnlyList<string> GetAll(string key) => values.TryGetValue(key, out var l) ? l : [];
        public int Int(string key, int def) => Get(key) is { } s ? int.Parse(s, CultureInfo.InvariantCulture) : def;
        public float Float(string key, float def) => Get(key) is { } s ? float.Parse(s, CultureInfo.InvariantCulture) : def;
        public uint Uint(string key, uint def)
        {
            if (Get(key) is not { } s) return def;
            return s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? uint.Parse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                : uint.Parse(s, CultureInfo.InvariantCulture);
        }
    }

    private static readonly HashSet<string> KnownFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "scenario", "capture", "all-scenarios", "all-captures", "mdl", "fur-mats", "attrs", "asset", "skin", "dye",
        "res", "yaw", "pitch", "dist", "target-y", "fov", "views", "preset", "set", "shader", "git-shader",
        "frames", "jitter", "crop-fur", "out", "shader-a", "shader-b", "git-a", "git-b", "preset-a", "preset-b",
        "set-a", "set-b", "label-a", "label-b", "tolerance", "zero-diff", "max-changed-pct", "param", "values",
        "a", "b", "before", "rounds", "warmup", "diff-gain", "video", "video-frames", "orbit", "zoom", "sway",
        "slide-shadow", "fps", "no-video", "no-captures", "with-unlit", "verbose",
    };

    private static void ValidateFlags(CliArgs opts)
    {
        foreach (var key in opts.AllKeys)
            if (!KnownFlags.Contains(key))
                throw new ArgumentException($"Unknown option '--{key}'. Run with --help to list valid options.");
    }

    private static CliArgs ParseArgs(string[] args)
    {
        var parsed = new CliArgs();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--")) throw new ArgumentException($"Unexpected argument '{a}'. All options use --name value.");
            var key = a[2..];
            var eq = key.IndexOf('=');
            if (eq > 0) { parsed.Add(key[..eq], key[(eq + 1)..]); continue; }
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) parsed.Add(key, args[++i]);
            else parsed.AddFlag(key);
        }
        return parsed;
    }
}

using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FurRenderer.Tests;

/// <summary>
/// Where the replay tests keep their files: FUR_REPLAY_DIR, else the first data/fur-replay in a folder above the tests (the
/// workspace's, outside this public repo: captures show the player's character). It holds captures/&lt;name&gt;/ (ReplayCapture's
/// folders), presets/&lt;name&gt;.json (settings drawn over each capture's), approved/ (the accepted images) and runs/ (reports).
/// </summary>
internal static class ReplayData
{
    public static string? Root { get; } = Environment.GetEnvironmentVariable("FUR_REPLAY_DIR") is { Length: > 0 } d ? d : FindUp(Path.Combine("data", "fur-replay"));
    public static string? CapturesDir => Root == null ? null : Path.Combine(Root, "captures");
    /// <summary>The plugin's baked .furasset files (git-ignored: a clean clone has none).</summary>
    public static string? AssetsDir { get; } = FindUp(Path.Combine("FurRenderer", "Assets"));
    /// <summary>FUR_REPLAY_APPROVE=1: the approved-image tests save what they draw as approved instead of comparing.</summary>
    public static bool Approving => Environment.GetEnvironmentVariable("FUR_REPLAY_APPROVE") == "1";
    /// <summary>A colour channel off by more than this (of 255) counts as a changed pixel.</summary>
    public const int InGameTolerance = 2;
    /// <summary>SyntheticCapture's folder (made by the tests in dev builds).</summary>
    public const string Synthetic = "synthetic-bindpose";

    /// <summary>Capture folder names, with SyntheticCapture's (made by the tests) where it can be made.</summary>
    public static IReadOnlyList<string> Captures { get; } = FindCaptures();

    private static List<string> FindCaptures()
    {
        var names = CapturesDir is { } dir && Directory.Exists(dir)
            ? Directory.GetDirectories(dir).Where(d => File.Exists(Path.Combine(d, "replay.json"))).Select(Path.GetFileName).OfType<string>().ToList()
            : [];
        names.Remove(Synthetic);
#if DEV_TOOLS
        if (Root != null && SyntheticScene.Available) names.Add(Synthetic);
#endif
        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    /// <summary>"as-captured" (the capture's own settings), then each preset file.</summary>
    public static IReadOnlyDictionary<string, JObject?> Presets { get; } = FindPresets();

    private static Dictionary<string, JObject?> FindPresets()
    {
        var presets = new Dictionary<string, JObject?> { ["as-captured"] = null };
        if (Root != null && Directory.Exists(Path.Combine(Root, "presets")))
            foreach (var file in Directory.GetFiles(Path.Combine(Root, "presets"), "*.json").Order(StringComparer.OrdinalIgnoreCase))
                presets[Path.GetFileNameWithoutExtension(file)] = JObject.Parse(File.ReadAllText(file));
        return presets;
    }

    public static string ApprovedPath(string capture, string preset) => Path.Combine(Root!, "approved", capture, preset + ".png");
    private static string ApprovedIndex => Path.Combine(Root!, "approved", "approved.json");

    /// <summary>The GPU and driver an approved image was drawn with (approved.json), or null.</summary>
    public static string? ApprovedOn(string capture, string preset)
        => File.Exists(ApprovedIndex) ? (string?)JObject.Parse(File.ReadAllText(ApprovedIndex))[$"{capture}/{preset}"]?["gpu"] : null;

    public static void Approve(string capture, string preset, Image image, string gpu)
    {
        image.SavePng(ApprovedPath(capture, preset));
        lock (Results)
        {
            var index = File.Exists(ApprovedIndex) ? JObject.Parse(File.ReadAllText(ApprovedIndex)) : new JObject();
            index[$"{capture}/{preset}"] = new JObject { ["gpu"] = gpu, ["approved"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) };
            File.WriteAllText(ApprovedIndex, index.ToString(Formatting.Indented));
        }
    }

    // This test run's report: runs/<start time>/report.md, worst first, and a sheet per comparison with changes.
    private static readonly List<(string Name, Difference D, string? Sheet)> Results = [];
    private static readonly Lazy<string> RunDir = new(() => Path.Combine(Root!, "runs", DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)));

    /// <summary>Saves an image into this run's folder (for one with nothing to compare against yet).</summary>
    public static string Save(string capture, string preset, Image image)
    {
        var path = Path.Combine(RunDir.Value, $"{capture} - {preset} (new).png");
        image.SavePng(path);
        return path;
    }

    /// <summary>Compares <paramref name="actual"/> with <paramref name="expected"/> over the fur and adds it to the run's report.</summary>
    public static (Difference D, string? Sheet) Report(string capture, string against, Image scene, Image expected, Image actual, int tolerance = 0)
    {
        var d = Image.Compare(expected, actual, scene, tolerance);
        string? sheet = null;
        if (d.Changed > 0)
        {
            sheet = Path.Combine(RunDir.Value, $"{capture} - {against}.png");
            Image.Sheet(scene, expected, actual).SavePng(sheet);
        }
        lock (Results)
        {
            Results.Add(($"{capture} - {against}", d, sheet));
            Directory.CreateDirectory(RunDir.Value);
            var lines = new List<string>
            {
                "# Fur replay report", "",
                $"Sheets show expected | this build | difference x 4, cropped to the fur. Approved RGB must match exactly. Only game comparisons allow {InGameTolerance}/255 per channel.", "",
                "| Comparison | Changed | Mean | Max | Sheet |", "|---|---|---|---|---|",
            };
            lines.AddRange(Results.OrderByDescending(r => r.D.Share).ThenByDescending(r => r.D.Mean).Select(r =>
                $"| {r.Name} | {r.D.Changed:N0} of {r.D.Fur:N0} ({r.D.Share:P3}) | {r.D.Mean:F3} | {r.D.Max} | {(r.Sheet != null ? $"[sheet](<{Path.GetFileName(r.Sheet)}>)" : r.D.Max == 0 ? "identical" : "within tolerance")} |"));
            File.WriteAllLines(Path.Combine(RunDir.Value, "report.md"), lines);
        }
        return (d, sheet);
    }

    public static string? FindUp(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, relative))) return Path.Combine(dir.FullName, relative);
        return null;
    }
}

/// <summary>A theory over the captured frames, skipped while there are none.</summary>
public sealed class CapturesTheoryAttribute : TheoryAttribute
{
    public CapturesTheoryAttribute()
    {
        if (ReplayData.Captures.Count == 0)
            Skip = $"No captured frames in {ReplayData.CapturesDir ?? "data/fur-replay/captures (no data/fur-replay above the tests, nor FUR_REPLAY_DIR)"}: see FurRenderer.Tests/README.md";
    }
}

using Xunit;
using Xunit.Abstractions;

namespace FurRenderer.Tests;

/// <summary>
/// Frames captured in game (ReplayCapture), drawn again with this build. See README.md for capturing and approving. A
/// replay draws the same inputs as the game did, so a change it shows is a change in the renderer's output on that scene.
/// </summary>
[Collection("GPU")]
public sealed class ReplayTests(GpuFixture fixture, ITestOutputHelper output)
{
    // shortcut: uncalibrated until a real capture passes; set from what Replay_matches_the_frame_drawn_in_game reports on the
    // first frozen GPose capture (the synthetic one matches exactly).
    private const double InGameShare = 0.001;

    public static TheoryData<string> Captures => new(ReplayData.Captures);

    public static TheoryData<string, string> CapturesAndPresets
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var capture in ReplayData.Captures)
                foreach (var preset in ReplayData.Presets.Keys) data.Add(capture, preset);
            return data;
        }
    }

    [CapturesTheory, MemberData(nameof(Captures))]
    public void Replay_is_repeatable(string capture)
    {
        var replay = fixture.Load(capture);
        var d = Image.Compare(replay.Render(), replay.Render(), replay.Before, 0);
        output.WriteLine(d.ToString());
        Assert.True(d.Changed == 0, $"Two replays of {capture} differ: {d}");
    }

    /// <summary>The replay is complete: it draws what the game drew, from a capture in frozen GPose at TemporalSmoothing 0
    /// (README.md; the synthetic capture too).</summary>
    [CapturesTheory, MemberData(nameof(Captures))]
    public void Replay_matches_the_frame_drawn_in_game(string capture)
    {
        var replay = fixture.Load(capture);
        var (d, sheet) = ReplayData.Report(capture, "in game", replay.Before, replay.After, replay.Render(), ReplayData.InGameTolerance);
        output.WriteLine(d.ToString());
        var smoothing = (float?)replay.Manifest["config"]?["TemporalSmoothing"] ?? 0;
        Assert.True(d.Share <= InGameShare, $"The replay of {capture} isn't the frame drawn in game ({replay.Manifest["plugin"]}): {d}. Sheet (game | replay | difference): {sheet}. " +
            (smoothing > 0 ?$"Captured at TemporalSmoothing {smoothing}: the game's frame held fur from earlier frames at other camera jitters, which the capture lacks; capture again at 0 (README.md). " : "") +
            "Captured while moving? Otherwise the capture misses an input, or this build draws differently from the captured one.");
    }

    [CapturesTheory, MemberData(nameof(CapturesAndPresets))]
    public void Replay_matches_the_approved_image(string capture, string preset)
    {
        var replay = fixture.Load(capture);
        var image = replay.Render(ReplayData.Presets[preset]);
        if (ReplayData.Approving)
        {
            ReplayData.Approve(capture, preset, image, fixture.Gpu.Adapter);
            output.WriteLine($"approved: {ReplayData.ApprovedPath(capture, preset)}");
            return;
        }
        var approved = ReplayData.ApprovedPath(capture, preset);
        if (!File.Exists(approved))
            Assert.Fail($"No approved image of {capture} with {preset}. Check {ReplayData.Save(capture, preset, image)}, then approve it (README.md).");
        var (d, sheet) = ReplayData.Report(capture, preset, replay.Before, Image.LoadPng(approved), image);
        output.WriteLine(d.ToString());
        var on = ReplayData.ApprovedOn(capture, preset);
        Assert.True(d.Changed == 0, $"{capture} with {preset} changed from the approved image: {d}. Sheet (approved | now | difference): {sheet}. " +
            (on != null && on != fixture.Gpu.Adapter ? $"Approved on {on}, drawn on {fixture.Gpu.Adapter}: a driver change alone can do this. " : "") +
            "If the change is intended, approve it (README.md).");
    }
}

#if DEV_TOOLS
using System.Numerics;

namespace FurRenderer.Tests;

/// <summary>
/// SyntheticScene captured by the plugin's ReplayCapture as in game. A few frames are drawn first, as in game, so the capture
/// holds the renderer's running state (seen-strand flags); the jitter stays the same through them.
/// Its "in game" image is that draw, so replaying it checks the capture and the replay against each other; its approved
/// images check the fur's look, SceneLit's light off the coat included. Neither needs the game.
/// </summary>
internal static class SyntheticCapture
{
    public const string Name = ReplayData.Synthetic;

    public static unsafe void Write(Gpu gpu, string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); // made by the tests: no capture of the game's
        using var scene = new SyntheticScene(gpu);
        var view = SyntheticScene.Near;
        var jitter = new Vector2(0.3f / SyntheticScene.Width, -0.2f / SyntheticScene.Height);
        // As README.md asks of a real capture. Also: saving the capture can take over 0.5 s, after which Renderer drops its
        // history, so at the default 0.9 the captured frame kept or lost it by the disk's speed (flaky, 2026-12-01).
        var cfg = new Configuration { TemporalSmoothing = 0 };
        for (var frame = 0; frame < 4; frame++)
        {
            scene.DrawScene(view, jitter);
            var capture = frame == 3 ? ReplayCapture.Before(dir, gpu.Context, scene.BackBuffer, scene.DepthView, scene.AlbedoView, SyntheticScene.Size, scene.Draws,
                [new Plugin.ItemSource(SyntheticScene.Asset, null, 0, 0, null)], view, SyntheticScene.Proj, jitter, cfg.ChildCount, scene.Renderer.FrameIndex, cfg) : null;
            scene.DrawFur(view, jitter, cfg);
            capture?.After(gpu.Context, scene.BackBuffer, SyntheticScene.Sun, scene.Renderer.KeyLight, _ => throw new InvalidOperationException("no grown items here"));
        }
    }
}
#endif

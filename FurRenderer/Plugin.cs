using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Hooking;
using Dalamud.Interface.ImGuiNotification;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using System.Text;
using TerraFX.Interop.DirectX;

namespace FurRenderer;

public sealed unsafe class Plugin : IDalamudPlugin
{
    private const string CommandName = "/fur";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commandManager;
    private readonly IPluginLog log;
    private readonly Configuration config;
    private readonly GameInterop interop;
    private readonly INotificationManager notifications;
#if DEV_TOOLS
    private readonly DebugCapture? debugCapture; // dev installs only
#endif
    private volatile Renderer? renderer;
    private string? rendererError;
    // Shader bytecode, compiled on a worker thread at load so the render thread doesn't freeze for it (about 1 s).
    private readonly Task<Dictionary<string, byte[]>> shaderCode = Task.Run(() => Renderer.CompileShaders(ReadShader("Shaders.Fur.hlsl"), "Fur.hlsl"));
    private readonly IDataManager dataManager;
    private readonly IGameConfig gameConfig;
    private long exportedAt = -1; // Environment.TickCount64 of the last "Export all settings", for its confirmation
    private readonly bool[] found = new bool[Renderer.MaxBones];
    private readonly Dictionary<string, bool> bakedAssets = []; // asset file name -> exists; releases ship none, so not checked per frame
    private volatile FrameSnapshot? snapshot;
    private readonly Dictionary<string, FurItem> items = []; // by model, enabled submeshes and wearer race; main thread
    private readonly List<FurItem> retiring = [];
    private readonly ConcurrentQueue<FurItem> retiredItems = new();
    private readonly List<nint> replacedTextures = [];
    private readonly ConcurrentQueue<nint> releasedTextures = new(); // material textures the render thread releases, like retiredItems
    private bool reloadItems;
    private (bool, int) grownCap; // the strand cap the items grew with: a change (settings, reset, debug channel) regrows them
    private readonly HashSet<string> capWarned = new(); // items the strand-cap toast named, until the cap changes
    private int frame;
    private float lodFocal; // render thread: the projection's vertical focal length outside GPose

    // Unused for both: 300 frames alone is 2 s at 144 fps (a long load regrew the coat), and time alone retires everything
    // after a hitch, as the check runs before AddDraw refreshes the items.
    private const int RetireAfterFrames = 300, RetireAfterMs = 15_000;
    private const uint SamplerIndex = 0x565F8FD8, SamplerDiffuse = 0x115306BE; // CRC32 of the shader names g_SamplerIndex, g_SamplerDiffuse

    /// <summary>Where an item's strands come from: a baked asset by file name, or a model grown with these parameters; and
    /// whether "Recolour undyed items" applies to it (FurItem.Recolor, filled in for a replay capture).</summary>
    internal readonly record struct ItemSource(string? Asset, string? ModelPath, uint FurMaterials, uint EnabledAttributes, int? StrandCap, bool Recolor = true);

    /// <summary>A fur-bearing model: growing, or ready to draw.</summary>
    private sealed class FurItem
    {
        public required string Name;
        public required ItemSource Source; // for replay captures (ReplayCapture)
        public Task<FurAsset?>? Growth;
        public Matrix4x4[]? Deform; // race deformer per bone; set by the growth task
        public string[] BoneNames = [];
        public readonly BoneLookup Lookup = new();
        public int LastUsed; // frame
        public long LastUsedMs = Environment.TickCount64;
        public int Strands = -1; // once grown (main thread); -1 while growing
        public bool Recolor = true; // 'Recolour undyed items' applies: the player's own items, not others' (they look as the game colours them)
        // The fur materials' live colour tables, index and diffuse maps (SRVs, laid out as FurDraw.Textures), AddRef'd so a
        // replaced one's address can't be reused while it is held: a pointer change is always a new texture. Main thread; the
        // render thread releases them.
        public readonly nint[] Textures = new nint[Renderer.MaterialTextures];
        public readonly nint[] LoggedTextures = new nint[Renderer.MaterialTextures]; // render thread
        public volatile FurAsset? Upload; // held for the render thread, then dropped: the strands stay on the GPU only
        // Buffers the growth task made (Renderer.CreateBuffers is free-threaded); Retired once the render thread released the item.
        public Renderer.FurBuffers? Prepared;
        public Renderer.FurBuffers? Buffers; // render thread
    }

    private static readonly Renderer.FurBuffers Retired = new();

    private readonly record struct ItemDraw(FurItem Item, Matrix4x4[] Skin, nint[] Textures, Vector3? Position);

    /// <summary>Main-thread state for one frame, consumed by the render thread.</summary>
    private sealed class FrameSnapshot
    {
        public string? Skip;
        public bool Gpose;
        public readonly List<ItemDraw> Items = [];
        public int Growing, Bones, MissingBones;
        public Matrix4x4 View, Proj, ProjJittered;
        public Vector2 Jitter;
    }
    private bool windowOpen;
    private string status = "idle";
    private readonly Dictionary<string, string> lastDiag = new();
    private readonly Lock diagLock = new(); // the SetTarget hook runs on the game's render thread

    // Pre-UI injection: the game's render thread executes SetTarget commands; the UI starts with a bind of the swap-chain
    // back buffer, so drawing right after that bind puts the fur under the UI (approach from Gaolbreak's capturer).
    private delegate void DoSetTargetDelegate(ImmediateContext* self, RenderCommandSetTarget* command);
    private readonly Hook<DoSetTargetDelegate>? setTargetHook;
    // Hook.Original throws once the hook is disposed, which took the game down on a reload with the render thread in the detour.
    private readonly DoSetTargetDelegate? originalSetTarget;
    private volatile bool disposing;
    // The owner drops its count on unload. Once drained, even a retired growth task cannot re-enter.
    private readonly CountdownEvent gpuUsers = new(1);
    private int backBufferBinds;
    private int furDraws;
    private readonly System.Diagnostics.Stopwatch cadenceWatch = new();
    private int presentsWindow, furDrawsWindow, emptyPresentsWindow, triggersWindow, depthBindsWindow, uiBindsWindow;
#if DEV_TOOLS
    private string lastFrameInfo = ""; // the debug channel's per-frame line
    private nint lastFurTarget;
    private bool traceRequested;
    private List<string>? trace;
#endif

    public Plugin(IDalamudPluginInterface pluginInterface, ICommandManager commandManager, IGameInteropProvider hooks, IPluginLog log, IDataManager dataManager, IGameConfig gameConfig, INotificationManager notifications
#if DEV_TOOLS
        , IObjectTable objectTable
#endif
        )
    {
        this.pluginInterface = pluginInterface;
        this.commandManager = commandManager;
        this.log = log;
        this.dataManager = dataManager;
        this.gameConfig = gameConfig;
        this.notifications = notifications;
        config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        // Each step resets what changed meaning or tuning in that version, leaving out what a later step resets again.
        if (config.Version < 2) { config.BackBufferBind = -1; config.Version = 2; } // v1 defaults drew over the UI
        if (config.Version < 4) { config.Density = Defaults.Density; config.Version = 4; } // look matched to the reference render (full density)
        if (config.Version < 5) // look-dev pass against the reference render (absorption, sheen, children)
        {
            (config.HueJitter, config.SurfaceLighting, config.Exposure) = (Defaults.HueJitter, Defaults.SurfaceLighting, Defaults.Exposure);
            config.Version = 5;
        }
        if (config.Version < 7) // colour fit to the reference renders, with the undercoat under the fur
        {
            (config.BaseColor, config.RootDarken, config.Absorption, config.UndercoatDarken) = (Defaults.BaseColor, Defaults.RootDarken, Defaults.Absorption, Defaults.UndercoatDarken);
            config.Version = 7;
        }
        // Without the game's lighting the fur had no shadows; gain 4 clipped sunlit fur to white.
        if (config.Version < 8) { config.SceneLighting = 1f; config.SceneGain = 1.5f; config.Version = 8; }
        if (config.Version < 9) { config.Specular = 0.05f; config.Version = 9; } // white sheen frosted the tips and greyed dark colours
        if (config.Version < 10) // strand defaults are now the user's in-game tuning against the reference
        {
            (config.ChildCount, config.ChildSpread, config.LengthScale, config.WidthScale, config.MinPixelWidth, config.Gravity) =
                (Defaults.ChildCount, Defaults.ChildSpread, Defaults.LengthScale, Defaults.WidthScale, Defaults.MinPixelWidth, Defaults.Gravity);
            config.Version = 10;
        }
        // 6 (the reference fit) turned every camera-facing stretch of fur into deep crimson bands and spots.
        if (config.Version < 11) { config.FacingDepth = 2f; config.Version = 11; }
        if (config.Version < 13)
        {
            config.SceneSmoothing = Defaults.SceneSmoothing; // Smooth shadows now off by default
            // GPose now uses the normal pair. With "Only in GPose" on, the GPose pair was the only one that ever applied.
            if (config.OnlyInGpose)
                (config.Density, config.ChildCount) = (config.GposeDensity ?? config.Density, config.GposeChildCount ?? config.ChildCount);
            config.Version = 13;
        }
        // The fur no longer takes the map's per-texel noise as strand colour; Strand variation stands in for it at the old default.
        if (config.Version < 14)
        {
            if (config.HueJitter == 0.2f)
                config.HueJitter = Defaults.HueJitter;
            config.Version = 14;
        }
        if (config.BackBufferBind > 0) config.BackBufferBind = -1; // the Nth-bind draw points are gone: auto
#if !DEV_TOOLS
        config.DebugSolid = false; // its checkbox is dev-only: one saved on by 0.5.5 would leave the fur magenta
#endif
        grownCap = (config.StrandCapEnabled, config.StrandCap);
        interop = new GameInterop(log);
#if DEV_TOOLS
        debugCapture = pluginInterface.IsDev ? new DebugCapture(pluginInterface, gameConfig, objectTable, hooks, config, interop.SetCamera, () => traceRequested = true) : null;
#endif
        try
        {
            setTargetHook = hooks.HookFromAddress<DoSetTargetDelegate>(ImmediateContext.Addresses.DoSetTargetCommand.Value, SetTargetDetour);
            originalSetTarget = setTargetHook.Original;
            setTargetHook.Enable();
            Diag("hook", "DoSetTargetCommand hooked");
        }
        catch (Exception ex)
        {
            setTargetHook?.Dispose();
            setTargetHook = null;
            detourFailed = true;
            log.Error(ex, "DoSetTargetCommand hook failed; falling back to drawing at Present");
            Diag("hook", "failed: " + ex.Message);
        }
        commandManager.AddHandler(CommandName, new CommandInfo((_, _) => windowOpen = !windowOpen) { HelpMessage = "Toggle the Fur Renderer settings." });
        // Fur is part of the scene, not UI: keep drawing when the user hides the UI, in cutscenes and in GPose.
        pluginInterface.UiBuilder.DisableUserUiHide = true;
        pluginInterface.UiBuilder.DisableCutsceneUiHide = true;
        pluginInterface.UiBuilder.DisableGposeUiHide = true;
        pluginInterface.UiBuilder.Draw += OnDraw;
        pluginInterface.UiBuilder.OpenConfigUi += () => windowOpen = true;
        pluginInterface.UiBuilder.OpenMainUi += () => windowOpen = true;

        GenerateFurPaths();
    }

    private string AssetDirectory => Path.Combine(pluginInterface.AssemblyLocation.DirectoryName!, "Assets");

    // detourFailed: the SetTarget detour threw (after a patch, a moved signature it reads): logged once, then fur draws at Present.
    private volatile bool detourFailed;
    private bool DrawAtPresent => config.BackBufferBind == 0 || setTargetHook == null || detourFailed;
    private bool sawDepthBind;
    private bool sawLighting;
    private bool drewHdrThisFrame;
    private Texture* currentRt0;
    private int sceneTaaFrames;

    // Present runs after all of the frame's render commands: close out the per-frame bind counter and trace here.
    private void OnDraw()
    {
        if (disposing || !gpuUsers.TryAddCount()) return;
        try { DrawFrame(); }
        finally { gpuUsers.Signal(); }
    }

    private void DrawFrame()
    {
        // The render thread counts its draws while this runs: read and reset at once, or a draw in between went uncounted
        // (logged as presents without fur).
        var drawn = Interlocked.Exchange(ref furDraws, 0);
        var binds = Interlocked.Exchange(ref backBufferBinds, 0);
#if DEV_TOOLS
        lastFrameInfo = $"frame: binds {binds}, fur draws {drawn}, last fur target 0x{lastFurTarget:X}; {renderer?.PerfInfo}";
#endif
        presentsWindow++; furDrawsWindow += drawn; if (drawn == 0) emptyPresentsWindow++;
        if (presentsWindow == 1) cadenceWatch.Restart();
        if (presentsWindow == 300)
        {
            var triggers = Interlocked.Exchange(ref triggersWindow, 0);
            var depthBinds = Interlocked.Exchange(ref depthBindsWindow, 0);
            var uiBinds = Interlocked.Exchange(ref uiBindsWindow, 0);
            // Only when frames went out without fur (that showed up as flashing).
            if (emptyPresentsWindow > 0 && config.Enabled)
                log.Info("[cadence] {Fps:F1} presents/s; last 300 presents: {Draws} fur draws ({Triggers} triggers), {Empty} presents with none; back-buffer binds: {Depth} with depth, {Ui} without; status {Status}",
                    299 / cadenceWatch.Elapsed.TotalSeconds, furDrawsWindow, triggers, emptyPresentsWindow, depthBinds, uiBinds, status);
            presentsWindow = furDrawsWindow = emptyPresentsWindow = 0;
        }
#if DEV_TOOLS
        lock (diagLock)
        {
            if (trace != null)
            {
                log.Info("[trace] SetTarget commands in one frame: {Trace}", string.Join(" | ", trace));
                trace = null;
            }
            if (traceRequested) { traceRequested = false; trace = new List<string>(); }
        }
#endif

        if (DrawAtPresent) SafeRenderFur(null, isHdrScene: false);
        // Poses and camera for the frame the render thread draws next, taken after the game's Tick. Reading them live on the
        // render thread raced the animation update (one-frame T-poses). Taking them at Framework.Update raced the render thread
        // itself, which starts on the previous Tick's frame as Present returns: about one frame in nine drew with the camera
        // of the frame before, and with the camera moving towards the coat (ground collision) the whole fur failed the depth test.
        var snap = new FrameSnapshot { Gpose = FFXIVClientStructs.FFXIV.Client.Game.GameMain.IsInGPose() };
        frame++;
        if (grownCap != (config.StrandCapEnabled, config.StrandCap)) { grownCap = (config.StrandCapEnabled, config.StrandCap); reloadItems = true; capWarned.Clear(); }
        foreach (var (key, item) in items)
        {
            if (!reloadItems && (frame - item.LastUsed < RetireAfterFrames || Environment.TickCount64 - item.LastUsedMs < RetireAfterMs)) continue;
            items.Remove(key);
            retiring.Add(item);
        }
        if (reloadItems) bakedAssets.Clear();
        reloadItems = false;
        if (retiring.Count > 0) ForgetDiag(retiring);
        // Dalamud stops calling a draw handler that throws, which would freeze the fur on its last pose.
        try { Fill(snap); }
        catch (Exception ex)
        {
            snap.Items.Clear();
            snap.Skip = "fur update failed: " + ex.Message;
            Diag("fill", ex.ToString());
        }
        snapshot = snap;
        // Only now: the render thread frees these before it reads the snapshot, so it can't still be drawing them.
        foreach (var item in retiring) retiredItems.Enqueue(item);
        retiring.Clear();
        foreach (var texture in replacedTextures) releasedTextures.Enqueue(texture);
        replacedTextures.Clear();
#if DEV_TOOLS
        // As with Fill: a throw here would end the draw handler.
        try
        {
            var debugResult = debugCapture?.Tick(
                () => interop.TryGetDevice(out _, out var c) && interop.TryGetBackBuffer(out var b) ? ((nint)c, (nint)b) : null,
                b => ((ID3D11Texture2D*)b)->Release(),
                () => lastFrameInfo);
            if (debugResult != null) log.Info("[debug-request] {Result}", debugResult);
        }
        catch (Exception ex)
        {
            log.Error(ex, "Debug channel failed");
        }
#endif
        // Without the numbers that change all the time: strands drawn, and the render size with dynamic resolution.
        Diag("status", System.Text.RegularExpressions.Regex.Replace(status, @"(?<=^drawing) [\d.,]+|(?<=; depth) \d+x\d+$", ""));
        if (windowOpen) DrawWindow();
    }

    private void SetTargetDetour(ImmediateContext* self, RenderCommandSetTarget* command)
    {
        if (!gpuUsers.TryAddCount())
        {
            originalSetTarget?.Invoke(self, command);
            return;
        }
        try
        {
            if (disposing || detourFailed) originalSetTarget?.Invoke(self, command);
            else DrawAroundSetTarget(self, command);
        }
        finally
        {
            gpuUsers.Signal();
        }
    }

    // Stage 7's furblur.shpk Pass 1 (0xC7FFFFFF) runs unconditionally on RTM+0x068 right before Stage 8 (0xC8000000):
    // it copies RTM+0x068 -> RTM+0x258 and runs a directional blur sampling t4 = RTM+0x258 and t5 = GBuffer[4].
    // Stage 5's subsurfaceblur targets RTM+0x058 (not hdrScene) and binds SubsurfaceKernel in t5; Stage 6's bg_composite
    // overwrites t4 with LightSpecular and binds GBuffer[4] at t9. Checking that RTM+0x258 and GBuffer[4] are both currently
    // bound in PS SRVs 0..7 uniquely identifies the end of furblur Pass 1 without fragile pass-count assumptions.
    private bool FurBlurPass1JustFinished(RenderTargetManager* rtm, Texture* hdrScene)
    {
        if (!GameInterop.TryGetFurBlurCopyTarget(rtm, hdrScene, out var furBlurCopy))
            return false;
        var gb4 = rtm->GBuffers[4].Value;
        if (gb4 == null || gb4->D3D11ShaderResourceView == null)
            return false;
        if (!interop.TryGetDevice(out _, out var ctx))
            return false;
        var copySrv = (ID3D11ShaderResourceView*)furBlurCopy->D3D11ShaderResourceView;
        var gb4Srv = (ID3D11ShaderResourceView*)gb4->D3D11ShaderResourceView;
        var srvs = stackalloc ID3D11ShaderResourceView*[8];
        for (var i = 0; i < 8; i++) srvs[i] = null;
        ctx->PSGetShaderResources(0, 8, srvs);
        bool hasCopy = false, hasGb4 = false;
        for (var i = 0; i < 8; i++)
        {
            var s = srvs[i];
            if (s == null) continue;
            if (s == copySrv) hasCopy = true;
            if (s == gb4Srv) hasGb4 = true;
            s->Release();
        }
        return hasCopy && hasGb4;
    }

    private void DrawAroundSetTarget(ImmediateContext* self, RenderCommandSetTarget* command)
    {
        try
        {
            // Not only in RenderFur: with no draw this frame (a draw point past the frame's binds) retired items piled up.
            if (!DrawAtPresent) ReleaseRetired();
            var rtm = RenderTargetManager.Instance();
            var rt = command->RenderTargets[0].Value;
            if (rtm != null)
            {
                var isSceneDepth = command->DepthBuffer != null && (command->DepthBuffer == rtm->DepthStencil || command->DepthBuffer == rtm->SwapChainDepthStencil);
                if (rt != null && rt == rtm->GBuffers[0].Value && isSceneDepth)
                {
                    // Start of a new frame's opaque GBuffer pass: reset per-frame pass markers.
                    sawLighting = false;
                    drewHdrThisFrame = false;
                    sawDepthBind = false;
                }
                else
                {
                    if (rt != null)
                    {
                        var lightDiffuse = *(Texture**)((byte*)rtm + 0x058);
                        var semiLightDiffuse = *(Texture**)((byte*)rtm + 0x0D0);
                        if (rt == lightDiffuse || rt == rtm->SemitransparentGBuffers[0].Value || rt == semiLightDiffuse)
                            sawLighting = true;
                    }

                    if (config.DrawBeforeEffects && !DrawAtPresent && sawLighting && !drewHdrThisFrame
                        && GameInterop.TryGetHdrSceneTarget(rtm, out var hdrScene)
                        && currentRt0 == hdrScene
                        && FurBlurPass1JustFinished(rtm, hdrScene))
                    {
                        // Stage 7's furblur Pass 1 (0xC7FFFFFF) just finished blurring native fur in RTM+0x068; inject our
                        // fur now so the game's fur blur never smears our strands, while still drawing before Stage 8+
                        // transparents, refraction copy (0xC9040000), spell VFX, underwater verticalfog (0xCA400000),
                        // bloom, tone-mapping, DLAA/DLSS/TSCMAA, and nameplates.
                        drewHdrThisFrame = true;
                        Interlocked.Increment(ref triggersWindow);
#if DEV_TOOLS
                        if (trace != null)
                            lock (diagLock)
                                trace?.Add("  <= fur injected (HDR post-furblur)");
#endif
                        SafeRenderFur((ID3D11Texture2D*)hdrScene->D3D11Texture2D, isHdrScene: true);
                    }
                }
            }
            // Some frames are drawn into ToneAdjustSource and only copied to the back buffer at the very end (trace 2026-11-04);
            // missing those left roughly every fourth frame without fur (flashing).
            var isBackBuffer = rtm != null && rt != null && (rt == rtm->SwapChainBackBuffer || rt == rtm->ToneAdjustSource);
            // Auto LDR fallback (and pre-UI capture point when HDR drew earlier): right before the first UI bind following scene depth.
            if (isBackBuffer && !DrawAtPresent) // any non-zero BackBufferBind: auto
            {
                if (command->DepthBuffer != null) { sawDepthBind = true; Interlocked.Increment(ref depthBindsWindow); }
                else Interlocked.Increment(ref uiBindsWindow);
                if (command->DepthBuffer == null && sawDepthBind)
                {
                    sawDepthBind = false;
                    if (!drewHdrThisFrame)
                    {
                        Interlocked.Increment(ref triggersWindow);
                        SafeRenderFur((ID3D11Texture2D*)rt->D3D11Texture2D, isHdrScene: false);
                    }
#if DEV_TOOLS
                    else if (debugCapture != null && interop.TryGetDevice(out _, out var capCtx))
                    {
                        ID3D11Texture2D* depthTex = rtm->DepthStencil != null ? (ID3D11Texture2D*)rtm->DepthStencil->D3D11Texture2D : null;
                        debugCapture.OnFurDrawn(capCtx, (ID3D11Texture2D*)rt->D3D11Texture2D, depthTex);
                    }
#endif
                }
            }
        }
        catch (Exception ex)
        {
            DetourFailed(ex);
        }

        originalSetTarget?.Invoke(self, command);
        currentRt0 = command->RenderTargets[0].Value;
        try
        {
            var rtm = RenderTargetManager.Instance();
            var rt = command->RenderTargets[0].Value;
            var isBackBuffer = rtm != null && rt != null && rt == rtm->SwapChainBackBuffer;
            var bindNumber = isBackBuffer ? Interlocked.Increment(ref backBufferBinds) : 0;
#if DEV_TOOLS
            if (trace != null)
            {
                lock (diagLock)
                {
                    if (trace != null)
                    {
                        var extras = "";
                        for (var k = 1; k < 4; k++)
                            if (command->RenderTargets[k].Value != null)
                                extras += $" rt{k} {Describe(command->RenderTargets[k].Value, rtm)}";
                        trace.Add($"{trace.Count}: rt0 {Describe(rt, rtm)}{extras} depth {Describe(command->DepthBuffer, rtm)}{(isBackBuffer ? $"  <= back buffer bind {bindNumber}" : "")}");
                    }
                }
            }
#endif
        }
        catch (Exception ex)
        {
            DetourFailed(ex);
        }
    }

    // A throw here repeats on every SetTarget command, many per frame: two errors with stack traces each, and no fur.
    private void DetourFailed(Exception ex)
    {
        if (detourFailed) return;
        detourFailed = true;
        log.Error(ex, "SetTarget detour failed; drawing the fur at Present from now on (over the UI)");
        Diag("hook", "detour failed: " + ex.Message);
    }

#if DEV_TOOLS
    private static string Describe(Texture* t, RenderTargetManager* rtm)
    {
        if (t == null) return "null";
        var fmt = "";
        if (t->D3D11Texture2D != null)
        {
            D3D11_TEXTURE2D_DESC desc;
            ((ID3D11Texture2D*)t->D3D11Texture2D)->GetDesc(&desc);
            fmt = $",{desc.Format.ToString().Replace("DXGI_FORMAT_", "")}";
        }
        var size = $"({t->ActualWidth}x{t->ActualHeight}{fmt})";
        if (rtm == null) return $"0x{(nint)t:X}{size}";
        if (t == rtm->SwapChainBackBuffer) return $"BackBuffer{size}";
        if (t == rtm->SwapChainDepthStencil) return $"SwapChainDepth{size}";
        if (t == rtm->ToneAdjustSource) return $"ToneAdjustSource{size}";
        if (t == rtm->DepthStencil) return $"DepthStencil{size}";
        if (t == rtm->ViewPosition) return $"ViewPosition{size}";
        if (t == rtm->Velocity) return $"Velocity{size}";
        if (t == rtm->DepthOfFieldSource0) return $"DofSource0{size}";
        if (t == rtm->DepthOfFieldSource1) return $"DofSource1{size}";
        if (t == rtm->DepthHistory0) return $"DepthHistory0{size}";
        if (t == rtm->DepthHistory1) return $"DepthHistory1{size}";
        for (var i = 0; i < 5; i++) if (t == rtm->GBuffers[i].Value) return $"GBuffer[{i}]{size}";
        for (var i = 0; i < 5; i++) if (t == rtm->SemitransparentGBuffers[i].Value) return $"SemiGBuffer[{i}]{size}";
        // Fallback: scan RenderTargetManager Texture* slots to report exact byte offset.
        var basePtr = (byte*)rtm;
        for (var off = 0x20; off <= 0x698; off += 8)
            if (*(Texture**)(basePtr + off) == t)
                return $"RTM+0x{off:X3}{size}";
        return $"0x{(nint)t:X}{size}";
    }
#endif

    // boundTarget: the D3D texture behind the game's bound kernel target (hook mode), or null to use the swap chain's.
    private void SafeRenderFur(ID3D11Texture2D* boundTarget, bool isHdrScene)
    {
        try
        {
            RenderFur(boundTarget, isHdrScene);
        }
        catch (Exception ex)
        {
            // Never let a render failure repeat every frame: disable and report.
            config.Enabled = false;
            status = "disabled after error: " + ex.Message;
            log.Error(ex, "Fur rendering failed; disabled.");
        }
    }

    private static byte[] ReadShader(string name)
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(name)
            ?? throw new FileNotFoundException("embedded shader missing", name);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    // Logs to dalamud.log only when a value changes, so per-frame state stays readable.
    private void Diag(string key, string message)
    {
        lock (diagLock)
        {
            if (lastDiag.TryGetValue(key, out var previous) && previous == message) return;
            lastDiag[key] = message;
        }
        log.Info("[{Key}] {Message}", key, message);
    }

    // The export lists live items only: synced players' hash-named items made it grow all session. Not a name a live item still has.
    private void ForgetDiag(List<FurItem> gone)
    {
        var live = items.Values.Select(i => i.Name).ToHashSet();
        lock (diagLock)
            foreach (var name in gone.Select(i => i.Name).Where(n => !live.Contains(n)).Distinct())
            {
                lastDiag.Remove("item " + name);
                lastDiag.Remove("bones " + name);
                // The space after the name: x.mdl#1 is a prefix of x.mdl#12.
                foreach (var key in lastDiag.Keys.Where(k => k.StartsWith($"colour {name} ", StringComparison.Ordinal)).ToList())
                    lastDiag.Remove(key);
            }
    }

    private void Fill(FrameSnapshot snap)
    {
        if (!config.Enabled) { snap.Skip = "disabled"; return; }
        if (config.OnlyInGpose && !snap.Gpose) { snap.Skip = "waiting for GPose"; return; }
        var character = interop.GetTargetCharacterBase();
        if (character == 0) { snap.Skip = "no target character"; return; }
        if (!interop.TryGetCamera(out snap.View, out snap.Proj, out snap.ProjJittered, out snap.Jitter)) { snap.Skip = "camera unavailable"; return; }
        Diag("camera", $"StandardZ-derived reverseZ {interop.LastCameraReverseZ}; proj row3 {snap.Proj.M31:G4} {snap.Proj.M32:G4} {snap.Proj.M33:G4} {snap.Proj.M34:G4}; row4 {snap.Proj.M41:G4} {snap.Proj.M42:G4} {snap.Proj.M43:G4} {snap.Proj.M44:G4}");
        AddCharacter(snap, character, interop.GetTargetObjectIndex(), "");
        // Others' items by object index, not draw object: a sync plugin applying someone's mods redraws them.
        if (config.OtherPlayers)
            foreach (var (other, index) in interop.GetOtherHumans())
                AddCharacter(snap, other, index, $"#{index}");
        foreach (var prop in interop.GetProps())
            AddFurModels(snap, prop, -1, 0); // props have their own skeletons: no race deformer
        if (snap.Items.Count == 0 && snap.Growing == 0) snap.Skip = "no fur items";
    }

    // owner: "" for the target, whose items are kept by race so its GPose copy reuses them; else the suffix of the character's own items.
    private void AddCharacter(FrameSnapshot snap, nint character, int objectIndex, string owner)
    {
        var race = interop.GetRaceSexId(character);
        var slot = interop.GetCoatSlot(character);
        var includeAllWorn = owner == "" && furAllWorn;
        // Without Hikari's textures the coat's model ids are the unmodded item, as on players no sync plugin applies the mod to.
        if (slot != CoatSlot.None && interop.FindFurModels(character, coatSlots: true) is [var worn, ..])
        {
            var male = interop.IsMale(character);
            var name = $"coat_{(slot == CoatSlot.Ring ? "ril" : "glv")}_{(male ? "m" : "f")}.furasset";
            var key = $"{name}@c{race:D4}";
            // Baked assets hold the mod's mesh, so releases can't ship them: there the coat grows from the worn model like any other item.
            // So do others' coats: theirs is the mod as their sync plugin applies it, maybe two-tone, and baked strands take one colour.
            if (!bakedAssets.TryGetValue(name, out var baked)) bakedAssets[name] = baked = File.Exists(Path.Combine(AssetDirectory, name));
            if (owner == "" && (items.TryGetValue(key, out var coat) || baked))
            {
                coat ??= items[key] = StartItem(character, objectIndex, (ushort)(male ? 101 : 201), race, name, new ItemSource(name, null, 0, 0, null),
                    () => FurAsset.Load(Path.Combine(AssetDirectory, name)));
                // Baked strands are all coloured by the worn coat's first fur material.
                AddDraw(snap, character, coat, worn.Slot, worn.FurMaterials);
            }
            else AddFurModels(snap, character, objectIndex, race, owner, coatSlots: true, includeAllWorn: includeAllWorn);
        }
        else if (includeAllWorn && slot != CoatSlot.None)
        {
            AddFurModels(snap, character, objectIndex, race, owner, coatSlots: true, includeAllWorn: true);
        }
        AddFurModels(snap, character, objectIndex, race, owner, coatSlots: false, includeAllWorn: includeAllWorn);
    }

    private void AddFurModels(FrameSnapshot snap, nint character, int objectIndex, ushort race, string owner = "", bool coatSlots = false, bool includeAllWorn = false)
    {
        foreach (var fur in interop.FindFurModels(character, coatSlots, includeAllWorn))
        {
            // Props by actor: two with the same minion have their own bones and colour tables.
            var key = $"{fur.Path}|{fur.FurMaterials:X}|{fur.EnabledAttributes:X}@{(race != 0 ? race : character):X}{owner}";
            if (!items.TryGetValue(key, out var item))
            {
                int? strandCap = config.StrandCapEnabled ? config.StrandCap : null;
                if (owner != "" && !OthersFit(Math.Clamp(strandCap ?? FurGrower.MaxStrands, FurGrower.MinStrandCap, FurGrower.MaxStrands))) continue;
                var modelRace = race != 0 ? ModelRace(fur.Path, objectIndex, race) : race;
                items[key] = item = StartItem(character, objectIndex, modelRace, race, Path.GetFileName(fur.Path) + owner,
                    new ItemSource(null, fur.Path, fur.FurMaterials, fur.EnabledAttributes, strandCap),
                    () => FurGrower.Grow(ReadModel(fur.Path), fur.FurMaterials, fur.EnabledAttributes, strandCap));
                item.Recolor = owner == "";
            }
            // One model in two slots (the coat mod maps both rings to one file) is one item of this character (see the key): a
            // second draw swapped its textures every frame and drew it twice.
            else if (item.LastUsed == frame) continue;
            AddDraw(snap, character, item, fur.Slot, fur.FurMaterials);
        }
    }

    // Others' fur in all: with only the per-item cap, every visible character's every matching item could grow up to it (about
    // 0.9 GB of video memory each at 4,000,000 strands). A new item starts while the others' strands are under the budget, growing
    // ones counted at the cap until their size is known, so the last one may pass it by an item. Also reserving the cap for the
    // new item held others to ~5 coats at the default cap and one with the cap off (k4s.59.22).
    // shortcut: first come by object index, not nearest first; sort GetOtherHumans by distance if that matters.
    private const long OthersStrandBudget = 8_000_000; // about 1.8 GB (~224 bytes a strand), nine coats of ~860,000

    private bool OthersFit(int reserve)
    {
        var others = items.Values.Where(i => !i.Recolor).ToList();
        if (others.Sum(i => (long)(i.Strands >= 0 ? i.Strands : reserve)) < OthersStrandBudget) return true;
        // While some still grow this is a wait of under a second, not the budget.
        if (others.All(i => i.Strands >= 0)) Diag("budget", $"other players' fur reached {OthersStrandBudget:N0} strands in all; more grows as others leave");
        return false;
    }

    // The race a model was made for, from the name of the game path it was loaded for. Under Penumbra a model is a mod's file, and
    // sync plugins (Lightless, Mare) name theirs by hash, so Penumbra's resource tree (EQDP-resolved) gives that path. Without an
    // answer the file's own name is the guess.
    private ushort ModelRace(string path, int objectIndex, ushort race)
    {
        var name = Path.GetFileName(path);
        if (Path.IsPathRooted(path) && objectIndex is >= 0 and <= ushort.MaxValue)
        {
            try
            {
                var trees = pluginInterface.GetIpcSubscriber<ushort[], Dictionary<string, HashSet<string>>?[]>("Penumbra.GetGameObjectResourcePaths.V5")
                    .InvokeFunc([(ushort)objectIndex]);
                var normal = path.Replace('\\', '/');
                if (trees is [{ } files]
                    && files.FirstOrDefault(f => string.Equals(f.Key.Replace('\\', '/'), normal, StringComparison.OrdinalIgnoreCase)).Value?.FirstOrDefault() is { } gamePath)
                    name = Path.GetFileName(gamePath);
            }
            catch (Dalamud.Plugin.Ipc.Exceptions.IpcError) { } // Penumbra not loaded
        }
        var named = System.Text.RegularExpressions.Regex.Match(name, @"^c([0-9]{4})");
        return named.Success ? ushort.Parse(named.Groups[1].Value) : race;
    }

    private byte[] ReadModel(string path)
        => Path.IsPathRooted(path) ? File.ReadAllBytes(path)
            : dataManager.GetFile(path)?.Data ?? throw new FileNotFoundException("model not in the game data", path);

    // Growth runs off the game's threads (under a second); its deformer inputs are game state, so they are read here.
    private FurItem StartItem(nint character, int objectIndex, ushort modelRace, ushort race, string name, ItemSource source, Func<FurAsset?> build)
    {
        var parents = modelRace != race ? interop.GetBoneParents(character) : null;
        byte[]? pbd = null;
        var pbdSource = "";
        if (parents != null) (pbd, pbdSource) = ReadPbd(objectIndex);
        var item = new FurItem { Name = name, Source = source, LastUsed = frame };
        item.Growth = Task.Run(() =>
        {
            try
            {
                var asset = build();
                if (asset == null)
                {
                    Diag("item " + name, "skipped: no fur surface");
                    return null;
                }
                if (asset.BoneNames.Length > Renderer.MaxBones) throw new InvalidDataException($"{asset.BoneNames.Length} bones; max {Renderer.MaxBones}");
                var chain = pbd == null ? null : RaceDeformer.Chain(pbd, modelRace, race);
                if (chain is { Count: > 0 } && parents != null) item.Deform = RaceDeformer.PerBone(asset.BoneNames, chain, parents);
                var thinned = asset.DensityScale < 1f ? $" (strand cap: {asset.DensityScale:P1} of the item's full density)" : "";
                Diag("item " + name, $"{asset.StrandCount:N0} strands{thinned}, {asset.BoneNames.Length} bones; race c{modelRace:D4} -> c{race:D4}: " +
                    (parents == null ? "none needed" : pbd == null ? "human.pbd unavailable" : chain == null ? "no deformer chain" : $"{chain.Count} deformer step(s)") + $" {pbdSource}");
                // Off the render thread: making a coat's buffers held it up to 18 ms. Last: a throw above would keep them for nothing.
                if (!disposing && gpuUsers.TryAddCount())
                {
                    try
                    {
                        if (renderer is { FreeThreaded: true } r)
                        {
                            var made = r.CreateBuffers(asset);
                            if (Interlocked.CompareExchange(ref item.Prepared, made, null) != null) made.Dispose();
                        }
                    }
                    finally { gpuUsers.Signal(); }
                }
                return asset;
            }
            catch (Exception ex)
            {
                Diag("item " + name, "failed: " + ex.Message);
                log.Warning(ex, "Failed to prepare fur for {Name}", name);
                return null;
            }
        });
        return item;
    }

    // Nothing while the item is growing or has nothing to draw. furMaterials: the item's fur materials in the slot's model.
    private void AddDraw(FrameSnapshot snap, nint character, FurItem item, int slot, uint furMaterials)
    {
        (item.LastUsed, item.LastUsedMs) = (frame, Environment.TickCount64);
        if (item.Growth is { } growth)
        {
            if (!growth.IsCompleted) { snap.Growing++; return; }
            item.Growth = null;
            item.Strands = growth.Result?.StrandCount ?? 0;
            if (growth.Result is { } asset)
            {
                (item.BoneNames, item.Upload) = (asset.BoneNames, Volatile.Read(ref item.Prepared) == null ? asset : null);
                // Here, not in the growth task: once per grown item, on the UI thread.
                // Own items only (Recolor), once each: others' items and every regrow would repeat it with nothing to do.
                if (asset.DensityScale < 1f && item.Recolor && capWarned.Add(item.Name))
                    notifications.AddNotification(new Notification
                    {
                        Title = "Fur Renderer", Type = NotificationType.Warning, Minimized = false, InitialDuration = TimeSpan.FromSeconds(15),
                        Content = $"{item.Name} is too large for the strand cap: its fur is thinned to {asset.StrandCount:N0} strands, {asset.DensityScale:P1} of its full density. The cap is under Performance in /fur.",
                    });
            }
        }
        var bones = item.BoneNames.Length;
        if (bones == 0) return;
        var skin = new Matrix4x4[bones];
        if (!interop.TryGetSkinMatrices(character, item.Lookup, item.BoneNames, skin, found.AsSpan(0, bones))) return;
        if (item.Deform is { } d)
            for (var i = 0; i < bones; i++) skin[i] = d[i] * skin[i];
        var missing = 0;
        for (var i = 0; i < bones; i++) if (!found[i]) missing++;
        if (missing > 0) Diag("bones " + item.Name, $"missing {missing}/{bones}");
        snap.Bones += bones;
        snap.MissingBones += missing;
        // The k-th textures belong to the k-th set bit of furMaterials: the rank FurGrower gives each strand.
        var material = -1;
        for (var k = 0; k < Renderer.MaxMaterials; k++)
        {
            do material++; while (material < 32 && (furMaterials >> material & 1) == 0);
            for (var kind = 0; kind < 3; kind++)
            {
                var texture = material >= 32 ? 0 : kind switch
                {
                    0 => (nint)interop.GetColorTable(character, slot, material),
                    1 => (nint)interop.GetMaterialTexture(character, slot, material, SamplerIndex),
                    _ => (nint)interop.GetMaterialTexture(character, slot, material, SamplerDiffuse),
                };
                var at = kind * Renderer.MaxMaterials + k;
                if (texture == item.Textures[at]) continue;
                if (texture != 0) ((ID3D11ShaderResourceView*)texture)->AddRef();
                if (item.Textures[at] != 0) replacedTextures.Add(item.Textures[at]);
                item.Textures[at] = texture;
            }
        }
        snap.Items.Add(new ItemDraw(item, skin, (nint[])item.Textures.Clone(), interop.GetRootPosition(character)));
    }

    private static void ReleaseTextures(FurItem item)
    {
        for (var k = 0; k < item.Textures.Length; k++)
        {
            if (item.Textures[k] != 0) ((ID3D11ShaderResourceView*)item.Textures[k])->Release();
            item.Textures[k] = 0;
        }
    }

    // Render thread, or Dispose once it has stopped: what the main thread handed over for release.
    private void ReleaseRetired()
    {
        while (retiredItems.TryDequeue(out var retired))
        {
            retired.Buffers?.Dispose();
            if (Interlocked.Exchange(ref retired.Prepared, Retired) is { } prepared && prepared != Retired) prepared.Dispose();
            ReleaseTextures(retired);
        }
        while (releasedTextures.TryDequeue(out var texture)) ((ID3D11ShaderResourceView*)texture)->Release();
    }

    private void RenderFur(ID3D11Texture2D* boundTarget, bool isHdrScene)
    {
        ReleaseRetired(); // before reading the snapshot: see OnDraw
        if (!config.Enabled) { status = "disabled"; return; }
        var gpose = FFXIVClientStructs.FFXIV.Client.Game.GameMain.IsInGPose();
        if (config.OnlyInGpose && !gpose) { status = "waiting for GPose"; return; }
        if (!interop.TryGetDevice(out var device, out var context)) { status = "no D3D11 device"; return; }
        Diag("device", interop.DeviceInfo);
        if (renderer == null && rendererError == null)
        {
            if (!shaderCode.IsCompleted) { status = "compiling shaders"; return; }
            try { renderer = new Renderer(device, shaderCode.GetAwaiter().GetResult()); Diag("renderer", "initialised"); Diag("gpu", GameInterop.AdapterName(device)); }
            catch (Exception ex) { rendererError = ex.Message; log.Error(ex, "Renderer init failed"); }
        }
        if (renderer == null) { status = "renderer init failed: " + rendererError; return; }

        // Bones and camera come from the main thread (see OnDraw): this runs on the render thread.
        var snap = snapshot;
        if (snap == null) { status = "waiting for first frame"; return; }
        if (snap.Skip != null) { status = snap.Skip; return; }
        var draws = new List<FurDraw>(snap.Items.Count);
#if DEV_TOOLS
        var drawSources = new List<ItemSource>(snap.Items.Count); // per draw, for a replay capture
#endif
        int strands = 0, drawnStrands = 0;
        var density = Math.Clamp(config.Density, 0f, 1f);
        Matrix4x4.Invert(snap.View, out var invView);
        // Distances as at the normal field of view: GPose zoom (a narrower one) makes items bigger on screen.
        if (!snap.Gpose) lodFocal = snap.Proj.M22;
        var zoom = snap.Gpose && lodFocal > 0 ? snap.Proj.M22 / lodFocal : 1f;
        var uploaded = false;
        foreach (var (item, skin, textures, position) in snap.Items)
        {
            for (var k = 0; k < textures.Length; k++)
            {
                if (textures[k] == item.LoggedTextures[k]) continue;
                item.LoggedTextures[k] = textures[k];
                var (kind, rank) = Math.DivRem(k, Renderer.MaxMaterials);
                var key = $"colour {item.Name} {rank} {kind}";
                if (kind == 0 && textures[k] != 0)
                    renderer.ReadTableDiffuse(context, (ID3D11ShaderResourceView*)textures[k], diffuse => Diag(key, $"table row 0 {diffuse?.ToString() ?? "unreadable"}"));
                else
                    Diag(key, textures[k] == 0 ? kind == 0 ? "no table: fur colour" : $"no {(kind == 1 ? "index" : "diffuse")} map"
                        : $"{(kind == 1 ? "index" : "diffuse")} map {Renderer.Describe((ID3D11ShaderResourceView*)textures[k])}");
            }
            if (item.Buffers == null && Volatile.Read(ref item.Prepared) is { } prepared && prepared != Retired) (item.Buffers, item.Prepared) = (prepared, Retired);
            // One a frame: items grown before the renderer existed waited here together, up to 18 ms each.
            if (!uploaded && item.Upload is { } asset)
            {
                uploaded = true;
                item.Upload = null;
                try { item.Buffers = renderer.CreateBuffers(asset); }
                catch (InvalidOperationException ex) { Diag("item " + item.Name, "failed: " + ex.Message); }
            }
            if (item.Buffers is not { } buffers) continue;
            var itemDensity = density;
            if (config.DistanceLod && position is { } p)
            {
                var distance = Vector3.Distance(invView.Translation, p) / zoom;
                var lodDistance = Math.Max(0f, config.LodDistance);
                if (distance > lodDistance) itemDensity *= Math.Max(config.LodMinDensity, MathF.Pow(lodDistance / distance, config.LodBias));
            }
            draws.Add(new FurDraw(buffers, skin, textures, itemDensity, config.RecolorUndyed && item.Recolor));
#if DEV_TOOLS
            drawSources.Add(item.Source with { Recolor = item.Recolor });
#endif
            strands += buffers.StrandCount;
            drawnStrands += (int)(buffers.StrandCount * itemDensity);
        }
        if (draws.Count == 0) { status = snap.Growing > 0 ? "growing fur" : "waiting for fur"; return; }
        // In the HDR scene buffer (pre-upscale/pre-TAA), opaque geometry and DepthStencil carry ProjectionMatrix2's jitter.
        // Using the same jittered projection aligns fur 1:1 with DepthStencil (zero relative jitter) and feeds DLAA/DLSS/FSR.
        // When the game's temporal AA/upscaler is active (non-zero projection jitter), bypass our own PSTemporal pass:
        // otherwise ViewProj vs LastViewProj turns frame-to-frame Halton jitter into motion every frame, blurring static fur
        // through a recursive Catmull-Rom feedback loop before DLAA/DLSS/TSCMAA runs a second temporal pass on top.
        if (snap.Jitter != Vector2.Zero) sceneTaaFrames = 30;
        else if (sceneTaaFrames > 0) sceneTaaFrames--;
        var skipTemporal = isHdrScene && sceneTaaFrames > 0;
        var (view, proj) = (snap.View, isHdrScene ? snap.ProjJittered : snap.Proj);
        var jitter = isHdrScene ? Vector2.Zero : snap.Jitter;
        if (!interop.TryGetBackBuffer(out var backBuffer)) { status = "no back buffer"; return; }
        if (boundTarget != null)
        {
            Diag("target", isHdrScene
                ? $"HDR scene target 0x{(nint)boundTarget:X} (post-furblur, pre-VFX; temporal {(skipTemporal ? "game TAA" : "own")})"
                : boundTarget == backBuffer
                    ? "bound kernel back buffer == swap chain buffer 0"
                    : $"bound kernel back buffer 0x{(nint)boundTarget:X} != swap chain buffer 0 0x{(nint)backBuffer:X}; drawing into the bound one");
            backBuffer->Release();
            backBuffer = boundTarget;
            backBuffer->AddRef();
        }
        try
        {
            // Its size also when depth isn't used: the HDR scene buffer is rendered at it.
            interop.TryGetSceneDepth(out var depth, out var dw, out var dh);
            if (!config.UseSceneDepth) depth = null;
            Diag("depth", config.UseSceneDepth ? interop.DepthInfo : "disabled in settings");
            var albedo = depth != null ? interop.GetSceneAlbedo() : null; // read at the depth's pixels: without depth, texel (0, 0) for every pixel
            Diag("albedo", albedo != null ? "GBuffer 2" : depth == null ? "not used without scene depth" : "no GBuffer 2: scene light also taken from surfaces over the items");
            var gameLight = GameInterop.KeyLightDirection();
#if DEV_TOOLS
            // A replay capture (debug key "replay") saves this frame's renderer inputs before the draw and the result after it.
            ReplayCapture? replay = null;
            if (debugCapture?.TakeReplay() is { } replayDir)
            {
                try { replay = ReplayCapture.Before(replayDir, context, backBuffer, depth, albedo, new Vector2(dw, dh), draws, drawSources, view, proj, jitter, config.ChildCount, renderer.FrameIndex, config); }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or IOException or UnauthorizedAccessException) { debugCapture.ReplayDone("replay failed: " + ex.Message); }
            }
#endif
            renderer.Draw(context, backBuffer, depth, albedo, new Vector2(dw, dh), draws, view, proj, jitter, gameLight, config.ChildCount, config, skipTemporal);
            Interlocked.Increment(ref furDraws);
#if DEV_TOOLS
            if (replay != null)
            {
                string result;
                try { result = replay.After(context, backBuffer, gameLight, renderer.KeyLight, ReadModel); }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or IOException or UnauthorizedAccessException) { result = "replay failed: " + ex.Message; }
                debugCapture!.ReplayDone(result);
            }
            lastFurTarget = (nint)backBuffer;
            if (debugCapture != null && !isHdrScene)
            {
                ID3D11Resource* depthTexture = null;
                if (depth != null) depth->GetResource(&depthTexture);
                debugCapture.OnFurDrawn(context, backBuffer, (ID3D11Texture2D*)depthTexture);
                if (depthTexture != null) depthTexture->Release();
            }
#endif
            Diag("draw", renderer.LastDrawInfo);
            status = $"drawing {drawnStrands:N0}/{strands:N0} strands in {draws.Count} item(s){(snap.Growing > 0 ? $", {snap.Growing} growing" : "")}; bones missing {snap.MissingBones}/{snap.Bones}; depth {(depth != null ? $"{dw}x{dh}" : "off")}";
        }
        finally
        {
            backBuffer->Release();
        }
    }

    // Body mods (Rue, etc.) replace human.pbd through Penumbra per collection, and the game only swaps it in while building
    // the deformer, so ask Penumbra which file this character resolves it to.
    private (byte[]? Data, string Source) ReadPbd(int objectIndex)
    {
        const string gamePath = "chara/xls/boneDeformer/human.pbd";
        var resolved = gamePath;
        if (objectIndex >= 0)
        {
            try { resolved = pluginInterface.GetIpcSubscriber<string, int, string>("Penumbra.ResolveGameObjectPath").InvokeFunc(gamePath, objectIndex); }
            catch (Dalamud.Plugin.Ipc.Exceptions.IpcError) { } // Penumbra not loaded: the game uses the vanilla file
        }
        try
        {
            return Path.IsPathRooted(resolved) ? (File.ReadAllBytes(resolved), resolved) : (dataManager.GetFile(resolved)?.Data, resolved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            log.Warning(ex, "Failed to read {Path}", resolved);
            return (dataManager.GetFile(gamePath)?.Data, gamePath + " (fallback)");
        }
    }
    private void GenerateFurPaths()
    {
        config.FurTexturePaths ??= [];
        interop.SetFurTexPaths(config.FurTexturePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Encoding.UTF8.GetBytes(p.Trim().Replace('\\', '/')))
            .ToArray());
    }

    private bool furAllWorn; // session-only toggle: temporarily turns all worn gear/accessories into fur without modifying FurTexturePaths
    private string newPath = "";
    private string popupPresetName = "";
    private string popupPresetNote = "";
    private string newPresetName = "";
    private string newPresetNote = "";
    private string renamingFrom = "";
    private string renameBuffer = "";
    private bool openRenamePopup;
    private static readonly string[] StyleNames = ["Classic", "Wall Fur"];
    private static readonly string[] MsaaNames = ["Off (1x)", "2x MSAA", "4x MSAA", "8x MSAA"];
    private static readonly int[] MsaaValues = [1, 2, 4, 8];

    private void DrawWindow()
    {
        ImGui.SetNextWindowSize(new Vector2(480, 580), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Fur Renderer", ref windowOpen)) { ImGui.End(); return; }
        var changed = false;
        var pathsChanged = false;
        var d = Defaults;
        var isWall = config.Style == FurStyle.WallFur;

        // Header: live status, GPU cost, master toggle, and preset dropdown + quick save.
        ImGui.TextWrapped(status);
        ImGui.BeginDisabled(); // greyed; TextUnformatted because these hold '%'
        if (renderer is { PerfInfo: { Length: > 0 } perf }) ImGui.TextUnformatted(perf);
        ImGui.TextUnformatted("Ctrl+click a slider to type a value, right-click to reset, hover for help.");
        ImGui.EndDisabled();
        ImGui.Separator();

        var entries = FurPresets.BuildEntries(config);
        var activeEntry = FurPresets.ActiveEntry(config);
        var visibleEntries = entries.Where(e => !e.Hidden).ToList();
        var style = ImGui.GetStyle();

        changed |= Check("Enabled", () => config.Enabled, v => config.Enabled = v, d.Enabled, "Turn the fur on or off.");
        ImGui.SameLine(0, 16);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Preset");
        ImGui.SameLine();
        var saveBtnLabel = "+ Save";
        var saveBtnWidth = ImGui.CalcTextSize(saveBtnLabel).X + style.FramePadding.X * 2f;
        var comboWidth = MathF.Max(120f, ImGui.GetContentRegionAvail().X - saveBtnWidth - style.ItemSpacing.X);
        ImGui.SetNextItemWidth(comboWidth);
        if (ImGui.BeginCombo("##presetCombo", activeEntry?.Name ?? "Custom"))
        {
            if (visibleEntries.Count == 0)
            {
                ImGui.BeginDisabled();
                ImGui.TextUnformatted("All presets hidden — manage in Presets tab");
                ImGui.EndDisabled();
            }
            else
            {
                foreach (var entry in visibleEntries)
                {
                    var isActive = activeEntry.HasValue && string.Equals(activeEntry.Value.Key, entry.Key, StringComparison.OrdinalIgnoreCase);
                    var label = entry.IsBuiltIn ? $"{entry.Name}  (default)##dd_{entry.Key}" : $"{entry.Name}##dd_{entry.Key}";
                    if (ImGui.Selectable(label, isActive))
                    {
                        FurPresets.Apply(config, entry);
                        changed = true;
                    }
                    if (isActive) ImGui.SetItemDefaultFocus();
                    if (ImGui.IsItemHovered()) Tooltip(entry.Description);
                }
            }
            ImGui.EndCombo();
        }
        if (ImGui.IsItemHovered())
            Tooltip(activeEntry.HasValue
                ? activeEntry.Value.Description + "\n\nHide or reorder presets in the Presets tab."
                : "Current settings differ from saved presets. Click '+ Save' or use the Presets tab to save, hide, or reorder presets.");

        ImGui.SameLine();
        if (ImGui.Button($"{saveBtnLabel}##quickSave"))
        {
            popupPresetName = activeEntry is { IsBuiltIn: false } ae ? ae.Name : "";
            popupPresetNote = activeEntry is { IsBuiltIn: false, User: { } u } ? u.Description : "";
            ImGui.OpenPopup("SavePresetPopup");
        }
        if (ImGui.IsItemHovered()) Tooltip("Save your current look settings as a custom preset.");

        if (ImGui.BeginPopup("SavePresetPopup"))
        {
            ImGui.TextUnformatted("Save current settings as preset");
            ImGui.Separator();
            if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
            ImGui.SetNextItemWidth(240f);
            var enterSave = ImGui.InputText("Name##popupPresetName", ref popupPresetName, 64, ImGuiInputTextFlags.EnterReturnsTrue);
            ImGui.SetNextItemWidth(240f);
            ImGui.InputText("Note##popupPresetNote", ref popupPresetNote, 160);
            var trimmedPopup = popupPresetName.Trim();
            var overwriting = trimmedPopup.Length > 0 && FurPresets.FindUserPreset(config, trimmedPopup) != null;
            if (overwriting)
            {
                ImGui.BeginDisabled();
                ImGui.TextUnformatted($"Overwrites existing preset \"{trimmedPopup}\".");
                ImGui.EndDisabled();
            }
            var clickedSave = DisabledIf(trimmedPopup.Length == 0, () => ImGui.Button(overwriting ? "Overwrite" : "Save"));
            if ((clickedSave || enterSave) && trimmedPopup.Length > 0)
            {
                FurPresets.SaveUserPreset(config, trimmedPopup, popupPresetNote);
                changed = true;
                ImGui.CloseCurrentPopup();
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
        }

        ImGui.Spacing();

        if (ImGui.BeginTabBar("FurSettingsTabs"))
        {
            if (ImGui.BeginTabItem("Look"))
            {
                changed |= Combo("Render style", () => (int)config.Style, v => config.Style = (FurStyle)v, (int)d.Style, StyleNames,
                    "Classic: original Kajiya-Kay + AgX strand fur.\nWall Fur: multi-scale groomed pile with razor-fine rank-tapered needles and direct sRGB highlight roll-off.");
                isWall = config.Style == FurStyle.WallFur;

                Section("Shape");
                if (isWall)
                {
                    changed |= Slider("Pile length", () => config.WallPileScale, v => config.WallPileScale = v, d.WallPileScale, 0.05f, 1.0f,
                        "Length of the groomed wall pile. 10% = short velvet (~2.5-3.3 cm), 25% = plush pile (~6-8 cm), 100% = full scale.", 0, "%", 100f);
                    changed |= Slider("Thickness", () => config.WidthScale, v => config.WidthScale = v, 1.0f, 0.2f, 3.0f,
                        "Scales the needle width. 1.00x is the default needle thickness; higher makes fuller strands, lower makes finer needles.", 2, "x");
                    changed |= Slider("Droop", () => config.Gravity, v => config.Gravity = v, d.Gravity, 0f, 1.5f,
                        "Extra downward drape on top of Wall Fur's built-in natural groom droop. 0 = verbatim Wall Fur.");
                    changed |= Slider("Scatter", () => config.ChildSpread, v => config.ChildSpread = v, d.ChildSpread, 0f, 0.01f,
                        "How far the extra strands ('Strands per root') spread around their root. Higher: even coverage. Lower: tighter tufts.", 1, " mm", 1000f);
                }
                else
                {
                    changed |= Slider("Length", () => config.LengthScale, v => config.LengthScale = v, d.LengthScale, 0.2f, 3f,
                        "Higher: longer, shaggier fur. Lower: short, velvety fur. 1x = 2.5 to 5 cm.", 2, "x");
                    changed |= Slider("Thickness", () => config.WidthScale, v => config.WidthScale = v, d.WidthScale, 0.2f, 5f,
                        "Higher: thicker strands, fuller and more solid fur. Lower: finer, wispier strands.", 2, "x");
                    changed |= Slider("Least thickness on screen", () => config.MinPixelWidth, v => config.MinPixelWidth = v, d.MinPixelWidth, 0.25f, 3f,
                        "Strands thinner than this on screen are drawn this thick but fainter, so far fur doesn't shimmer. Higher: calmer but softer from afar. Lower: crisper but more shimmer.", 2, " px");
                    changed |= Slider("Opacity", () => config.Opacity, v => config.Opacity = v, d.Opacity, 0f, 1f,
                        "Higher: solid fur you can't see through. Lower: see-through, airy fur.", 0, "%", 100f);
                    changed |= Slider("Tip taper", () => config.FadeStart, v => config.FadeStart = v, d.FadeStart, 0f, 0.95f,
                        "Where along the strand it starts to narrow towards its tip. Higher: blunt, full-width strands. Lower: soft, pointed tips.", 0, "%", 100f);
                    changed |= Slider("Droop", () => config.Gravity, v => config.Gravity = v, d.Gravity, 0f, 1.5f,
                        "How much strands hang down. Higher: heavy, flowing fur. 0: strands stand straight out from the surface.");
                    changed |= Slider("Scatter", () => config.ChildSpread, v => config.ChildSpread = v, d.ChildSpread, 0f, 0.01f,
                        "How far the extra strands ('Strands per root') spread around their root. Higher: even, fluffy coverage. Lower: strands clump into tufts.", 1, " mm", 1000f);
                }
                changed |= DisabledIf(!config.UseSceneDepth, () =>
                    Check("Hair lies on the fur", () => config.HideBuriedStrands, v => config.HideBuriedStrands = v, d.HideBuriedStrands,
                        "Hair or a tail resting on the coat lies on top of the fur. Off: it sinks into the fur and shows through as dark streaks. Requires 'Hide fur behind objects'."));

                Section("Colour");
                changed |= Check("Recolour undyed items", () => config.RecolorUndyed, v => config.RecolorUndyed = v, d.RecolorUndyed,
                    "Your undyed fur items take the fur colour below, so a whole outfit matches. Off: they keep the game's colour. Dyed items and other players' items always keep their own colours.");
                changed |= DisabledIf(!config.RecolorUndyed, () =>
                    Color("Fur colour", () => config.BaseColor, v => config.BaseColor = v, d.BaseColor,
                        "The colour of your undyed fur items while 'Recolour undyed items' is on."));
                if (!isWall)
                {
                    changed |= Slider("Root brightness", () => config.RootDarken, v => config.RootDarken = v, d.RootDarken, 0f, 1f,
                        "How much light reaches deep into the fur. Higher: evenly bright fur. Lower: dark roots, more depth and contrast.", 0, "%", 100f);
                    changed |= Slider("Depth colour", () => config.Absorption, v => config.Absorption = v, d.Absorption, 0f, 6f,
                        "Deep fur gets darker and richer in colour, like real fur. Higher: stronger, more saturated shadows near the roots. 0 = off.");
                    changed |= Check("Partings", () => config.FacingDepthEnabled, v => config.FacingDepthEnabled = v, d.FacingDepthEnabled,
                        "Extra depth colour where you look straight down into the fur (partings, swirls), as in the reference renders. Off: fur facing you keeps the colour of the rest, without a dark line that follows the camera.");
                    changed |= DisabledIf(!config.FacingDepthEnabled, () =>
                        Slider("Partings strength", () => config.FacingDepth, v => config.FacingDepth = v, d.FacingDepth, 0f, 10f,
                            "How dark the partings get while 'Partings' is on. Higher: darker, more visible partings. About 4x matches the reference renders.", 1, "x"));
                    changed |= Slider("Undercoat", () => config.UndercoatDarken, v => config.UndercoatDarken = v, d.UndercoatDarken, 0f, 1f,
                        "Brightness of the surface under the fur, which shows through gaps. Higher: brighter gaps. Lower: darker gaps, more depth. Barely visible when the fur is dense.", 2, "x fur colour");
                    changed |= Slider("Strand variation", () => config.HueJitter, v => config.HueJitter = v, d.HueJitter, 0f, 0.5f,
                        "Random brightness per strand. Higher: more natural, varied fur. Lower: one even colour.", 0, "%", 100f);
                }
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("Lighting"))
            {
                Section("Scene lighting");
                changed |= Slider("Game lighting", () => config.SceneLighting, v => config.SceneLighting = v, d.SceneLighting, 0f, 1f,
                    "How much the fur follows the game's lighting (sun, lamps, shadows). Higher: fits into the scene. Lower: lit evenly by the plugin's own light, the same everywhere.", 0, "%", 100f);
                changed |= DisabledIf(config.SceneLighting <= 0f, () =>
                    Slider("Game lighting strength", () => config.SceneGain, v => config.SceneGain = v, d.SceneGain, 0.5f, 10f,
                        "Brightness of the fur under the game's lighting. Higher: brighter. Lower: darker.", 2, "x"));
                changed |= DisabledIf(config.SceneLighting <= 0f || !config.UseSceneDepth, () =>
                    Slider("Smooth shadows", () => config.SceneSmoothing, v => config.SceneSmoothing = v, d.SceneSmoothing, 0f, 1f,
                        "Evens out the game's shadows over the length of the fur. Higher: soft shading without dark blotches. Lower: follows every small shadow the game puts on the coat underneath.", 0, "%", 100f));

                Section("Shading & tone");
                changed |= Slider("Key light", () => config.LightIntensity, v => config.LightIntensity = v, d.LightIntensity, 0f, 3f,
                    "Strength of the light on each strand, from the game's sun by day and moon at night. Higher: brighter highlights and sheen.", 2, "x");
                if (isWall)
                {
                    changed |= Slider("Scene gamma", () => config.OutputGamma, v => config.OutputGamma = v, d.OutputGamma, 1f, 3f,
                        "How the game's picture is decoded for its scene lighting and re-encoded into Wall Fur's display space. Leave at 2.20 unless the fur looks washed out or too dark.");
                    ImGui.BeginDisabled();
                    ImGui.TextWrapped("Wall Fur uses built-in multi-scale velvet crevices, silk sheen, and highlight roll-off.");
                    ImGui.EndDisabled();
                }
                else
                {
                    changed |= Slider("Sheen", () => config.Specular, v => config.Specular = v, d.Specular, 0f, 1f,
                        "The soft shine on the fur. Higher: glossier. Lower: matte.", 0, "%", 100f);
                    changed |= Slider("Soft lighting", () => config.SurfaceLighting, v => config.SurfaceLighting = v, d.SurfaceLighting, 0f, 1f,
                        "Higher: soft, plush lighting. Lower: every strand lit on its own, more defined and stringy, like hair.", 0, "%", 100f);
                    changed |= Color("Ambient light", () => config.AmbientColor, v => config.AmbientColor = v, d.AmbientColor,
                        "The plugin's own fill light, which keeps shadowed fur from going black.");
                    changed |= Slider("Exposure", () => config.Exposure, v => config.Exposure = v, d.Exposure, 0.1f, 8f,
                        "Overall brightness of the fur. Higher: brighter. Lower: darker.", 2, "x");
                    changed |= Slider("Film look", () => config.AgxToneMap, v => config.AgxToneMap = v, d.AgxToneMap, 0f, 1f,
                        "Higher: softer, filmic brights that don't blow out to white (as in the reference renders). Lower: plainer, punchier colours.", 0, "%", 100f);
                    changed |= Slider("Gamma", () => config.OutputGamma, v => config.OutputGamma = v, d.OutputGamma, 1f, 3f,
                        "How the game's picture is read for its lighting, and the fur's midtone curve while 'Film look' is below 100%. Higher: darker fur. Leave at default unless the fur looks washed out or too dark.");
                }
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("Performance"))
            {
                Section("Density & quality");
                const string density = " Higher: thicker, fuller fur, costs more. Lower: sparser fur, faster.";
                changed |= Check("Only in GPose", () => config.OnlyInGpose, v => config.OnlyInGpose = v, d.OnlyInGpose,
                    "Show fur only in GPose. Saves all of its cost during normal play.");
                changed |= Check("Other players", () => config.OtherPlayers, v => config.OtherPlayers = v, d.OtherPlayers,
                    "Also grow fur on other characters around you and on GPose actors. They only wear a fur mod on your screen when a sync plugin (Lightless, Mare, Snowcloak) applies their mods. Each coat costs about as much as your own (GPU time and ~230 MB of video memory); their fur stops at 8,000,000 strands in all (about nine coats) and more grows as others leave.");
                changed |= Slider("Density", () => config.Density, v => config.Density = v, d.Density, 0f, 1f,
                    "How many of the coat's strands are drawn, in normal play and GPose." + density, 0, "%", 100f);
                changed |= SliderInt("Strands per root", () => config.ChildCount, v => config.ChildCount = v, d.ChildCount, 1, 16,
                    "Each grown strand is drawn this many times, the extra ones placed around it. Higher: denser fur, costs about that many times more. 1 = no extras.");
                ImGui.BeginDisabled();
                ImGui.TextUnformatted($"Up close: {BaseStrandsPerCm2 * config.Density * config.ChildCount:F0} strands per cm².");
                ImGui.EndDisabled();
                changed |= Combo("Anti-aliasing",
                    () => Array.IndexOf(MsaaValues, config.EffectiveMsaaSamples()) is >= 0 and var idx ? idx : 2,
                    v => config.SetMsaaSamples(MsaaValues[Math.Clamp(v, 0, MsaaValues.Length - 1)]),
                    2, MsaaNames,
                    "Multisampling in the fur layer. Higher smooths fine strand tips and Classic stochastic transparency at higher GPU/VRAM cost. Off (1x) or 2x/4x is much faster in Wall Fur mode.");
                changed |= Slider("Temporal smoothing", () => config.TemporalSmoothing, v => config.TemporalSmoothing = v, d.TemporalSmoothing, 0f, 0.9f,
                    "Blends each frame with the previous ones so thin strands and tips don't flicker. Higher: calmer but softer, can smear in fast motion. Lower: sharper but more shimmer. 0 = off. Automatically bypassed when drawing before effects with game temporal AA (DLAA/DLSS/TSCMAA) active, which resolves the fur instead.", 0, "%", 100f);

                Section("Distance LOD");
                changed |= Check("Fewer strands far away", () => config.DistanceLod, v => config.DistanceLod = v, d.DistanceLod,
                    "Draw fewer but wider strands on far-away characters. Looks about the same from a distance and saves a lot of GPU time with many coats around.");
                changed |= DisabledIf(!config.DistanceLod, () =>
                {
                    var c = false;
                    c |= Slider("Full detail within", () => config.LodDistance, v => config.LodDistance = v, d.LodDistance, 0.5f, 20f,
                        "Characters closer than this always get every strand. Higher: full detail further out, costs more. Lower: saves sooner.", 1, " m");
                    c |= Slider("Thin-out speed", () => config.LodBias, v => config.LodBias = v, d.LodBias, 0.25f, 3f,
                        "How quickly strands thin out beyond that distance. Higher: faster, but far fur gets clumpy. Lower: keeps more strands, costs more. 1 keeps the look about the same.");
                    c |= Slider("Least density far away", () => config.LodMinDensity, v => config.LodMinDensity = v, d.LodMinDensity, 0.05f, 1f,
                        "Never thin out below this share of the density, however far away. Higher: far fur stays fuller. Lower: cheaper crowds.", 0, "%", 100f);
                    return c;
                });

                Section("Memory & culling");
                changed |= Check("Strand cap", () => config.StrandCapEnabled, v => config.StrandCapEnabled = v, d.StrandCapEnabled,
                    "Limit how many strands one item grows. A larger item (a big or oddly scaled mod model) gets fewer, wider strands and a warning. Off: items grow in full, up to 16,000,000 strands, which can take gigabytes of memory. Changing it regrows the fur.");
                changed |= DisabledIf(!config.StrandCapEnabled, () =>
                    InputInt("Most strands per item", () => config.StrandCap, v => config.StrandCap = v, d.StrandCap, FurGrower.MinStrandCap, FurGrower.MaxStrands,
                        "The strand cap. Higher: large items keep more of their density, costs more memory and GPU time. Lower: cheaper. Press Enter to apply; the fur then regrows."));
                changed |= Check("Skip hidden strands", () => config.CullHiddenStrands, v => config.CullHiddenStrands = v, d.CullHiddenStrands,
                    "Don't draw strands you can't see (off screen, behind walls or behind other fur). Looks the same and roughly halves the cost; only turn off to troubleshoot.");
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("Presets"))
            {
                Section("Save current settings");
                ImGui.SetNextItemWidth(160f);
                var tabEnter = ImGui.InputTextWithHint("##tabPresetName", "Preset name...", ref newPresetName, 64, ImGuiInputTextFlags.EnterReturnsTrue);
                ImGui.SameLine();
                ImGui.SetNextItemWidth(155f);
                ImGui.InputTextWithHint("##tabPresetNote", "Optional note...", ref newPresetNote, 160);
                ImGui.SameLine();
                var trimmedTab = newPresetName.Trim();
                var tabOverwrites = trimmedTab.Length > 0 && FurPresets.FindUserPreset(config, trimmedTab) != null;
                var tabClicked = DisabledIf(trimmedTab.Length == 0, () => ImGui.Button(tabOverwrites ? "Overwrite##tabSave" : "Save##tabSave"));
                if ((tabClicked || tabEnter) && trimmedTab.Length > 0)
                {
                    FurPresets.SaveUserPreset(config, trimmedTab, newPresetNote);
                    newPresetName = "";
                    newPresetNote = "";
                    changed = true;
                }

                Section("All presets");
                ImGui.BeginDisabled();
                ImGui.TextWrapped("Order controls the preset dropdown above. Hide presets to keep them out of the dropdown, or move defaults out of the way.");
                ImGui.EndDisabled();
                ImGui.Spacing();

                var listEntries = FurPresets.BuildEntries(config);
                var currentActive = FurPresets.ActiveEntry(config);
                if (ImGui.BeginTable("FurPresetsTable", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.BordersInnerH))
                {
                    ImGui.TableSetupColumn("Preset", ImGuiTableColumnFlags.WidthStretch);
                    ImGui.TableSetupColumn("Order", ImGuiTableColumnFlags.WidthFixed);
                    ImGui.TableSetupColumn("List", ImGuiTableColumnFlags.WidthFixed);
                    ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed);
                    ImGui.TableHeadersRow();

                    for (var idx = 0; idx < listEntries.Count; idx++)
                    {
                        var entry = listEntries[idx];
                        ImGui.TableNextRow();
                        ImGui.PushID(entry.Key);

                        ImGui.TableSetColumnIndex(0);
                        var isActive = currentActive.HasValue && string.Equals(currentActive.Value.Key, entry.Key, StringComparison.OrdinalIgnoreCase);
                        ImGui.PushStyleVar(ImGuiStyleVar.ButtonTextAlign, new Vector2(0f, 0.5f));
                        if (isActive) ImGui.PushStyleColor(ImGuiCol.Button, style.Colors[(int)ImGuiCol.ButtonActive]);
                        if (entry.Hidden) ImGui.PushStyleColor(ImGuiCol.Text, style.Colors[(int)ImGuiCol.TextDisabled]);
                        var rowLabel = entry.Hidden ? $"{entry.Name} (hidden)" : entry.Name;
                        if (ImGui.Button(rowLabel + "##apply", new Vector2(-1f, 0f)))
                        {
                            FurPresets.Apply(config, entry);
                            changed = true;
                        }
                        if (entry.Hidden) ImGui.PopStyleColor();
                        if (isActive) ImGui.PopStyleColor();
                        ImGui.PopStyleVar();
                        if (ImGui.IsItemHovered()) Tooltip(entry.Description);

                        ImGui.TableSetColumnIndex(1);
                        if (DisabledIf(idx == 0, () => ImGui.SmallButton("^##up")))
                            changed |= FurPresets.Move(config, entry.Key, -1);
                        if (ImGui.IsItemHovered()) Tooltip("Move higher in the preset dropdown.");
                        ImGui.SameLine(0, 2);
                        if (DisabledIf(idx == listEntries.Count - 1, () => ImGui.SmallButton("v##dn")))
                            changed |= FurPresets.Move(config, entry.Key, +1);
                        if (ImGui.IsItemHovered()) Tooltip("Move lower in the preset dropdown.");

                        ImGui.TableSetColumnIndex(2);
                        if (ImGui.SmallButton(entry.Hidden ? "Show##vis" : "Hide##vis"))
                        {
                            FurPresets.SetHidden(config, entry.Key, !entry.Hidden);
                            changed = true;
                        }
                        if (ImGui.IsItemHovered())
                            Tooltip(entry.Hidden ? "Hidden from the preset dropdown above. Click to show it." : "Shown in the preset dropdown above. Click to hide it.");

                        ImGui.TableSetColumnIndex(3);
                        if (!entry.IsBuiltIn)
                        {
                            if (ImGui.SmallButton("Update##upd"))
                                changed |= FurPresets.UpdateUserPreset(config, entry.Name);
                            if (ImGui.IsItemHovered()) Tooltip("Overwrite this preset with your current settings.");
                            ImGui.SameLine(0, 3);
                            if (ImGui.SmallButton("Rename##ren"))
                            {
                                renamingFrom = entry.Name;
                                renameBuffer = entry.Name;
                                openRenamePopup = true;
                            }
                            ImGui.SameLine(0, 3);
                            if (ImGui.SmallButton("Del##del"))
                                changed |= FurPresets.DeleteUserPreset(config, entry.Name);
                            if (ImGui.IsItemHovered()) Tooltip("Delete this custom preset.");
                        }
                        else
                        {
                            ImGui.BeginDisabled();
                            ImGui.TextUnformatted("Default");
                            ImGui.EndDisabled();
                        }

                        ImGui.PopID();
                    }
                    ImGui.EndTable();
                }

                if (openRenamePopup)
                {
                    ImGui.OpenPopup("RenamePresetPopup");
                    openRenamePopup = false;
                }
                if (ImGui.BeginPopup("RenamePresetPopup"))
                {
                    ImGui.TextUnformatted($"Rename \"{renamingFrom}\"");
                    if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
                    ImGui.SetNextItemWidth(220f);
                    var enterRen = ImGui.InputText("##renameInput", ref renameBuffer, 64, ImGuiInputTextFlags.EnterReturnsTrue);
                    var trimmedRen = renameBuffer.Trim();
                    var renConflict = trimmedRen.Length > 0
                        && !string.Equals(trimmedRen, renamingFrom, StringComparison.OrdinalIgnoreCase)
                        && FurPresets.FindUserPreset(config, trimmedRen) != null;
                    if (renConflict)
                    {
                        ImGui.BeginDisabled();
                        ImGui.TextUnformatted("A preset with that name already exists.");
                        ImGui.EndDisabled();
                    }
                    var canRename = trimmedRen.Length > 0 && !renConflict;
                    var clickRen = DisabledIf(!canRename, () => ImGui.Button("Rename##confirmRen"));
                    if ((clickRen || enterRen) && canRename)
                    {
                        changed |= FurPresets.RenameUserPreset(config, renamingFrom, trimmedRen);
                        ImGui.CloseCurrentPopup();
                    }
                    ImGui.SameLine();
                    if (ImGui.Button("Cancel##cancelRen")) ImGui.CloseCurrentPopup();
                    ImGui.EndPopup();
                }

                ImGui.Spacing();
                var needSameLine = false;
                if (FurPresets.AnyBuiltInVisible(config))
                {
                    if (ImGui.Button("Hide defaults"))
                    {
                        FurPresets.SetAllBuiltInsHidden(config, true);
                        changed = true;
                    }
                    if (ImGui.IsItemHovered()) Tooltip("Hide Wall Fur 10%, Wall Fur 25%, and Classic from the preset dropdown above (they stay available here).");
                    needSameLine = true;
                }
                if (FurPresets.AnyBuiltInHidden(config))
                {
                    if (needSameLine) ImGui.SameLine();
                    if (ImGui.Button("Show all defaults"))
                    {
                        FurPresets.SetAllBuiltInsHidden(config, false);
                        changed = true;
                    }
                    needSameLine = true;
                }
                if (config.UserPresets.Count > 0)
                {
                    if (needSameLine) ImGui.SameLine();
                    if (ImGui.Button("Move defaults to bottom"))
                    {
                        FurPresets.MoveDefaultsToEnd(config);
                        changed = true;
                    }
                    if (ImGui.IsItemHovered()) Tooltip("Put all your custom presets first and move the default presets to the end.");
                    needSameLine = true;
                }
                if (config.PresetOrder.Count > 0)
                {
                    if (needSameLine) ImGui.SameLine();
                    if (ImGui.Button("Reset order"))
                    {
                        FurPresets.ResetOrder(config);
                        changed = true;
                    }
                }
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("Detection"))
            {
                Section("Temporary outfit override");
                var wasAllWorn = furAllWorn;
                if (wasAllWorn) ImGui.PushStyleColor(ImGuiCol.Button, style.Colors[(int)ImGuiCol.ButtonActive]);
                var transformLabel = wasAllWorn ? "Transform everything you wear into fur: ON##furAllWorn" : "Transform everything you wear into fur##furAllWorn";
                if (ImGui.Button(transformLabel, new Vector2(-1f, 0f)))
                    furAllWorn = !furAllWorn;
                if (wasAllWorn) ImGui.PopStyleColor();
                if (ImGui.IsItemHovered())
                    Tooltip("Temporarily grows fur on all clothing, armor, accessories, and facewear you are wearing (skips skin, face, hair, and tail). Nothing is saved to your path list — click again to turn off.");
                ImGui.BeginDisabled();
                ImGui.TextWrapped(furAllWorn
                    ? "Active temporarily for your current outfit — click the button again to turn off. Does not add anything to your saved paths below."
                    : "Temporarily turns everything you are wearing into fur while toggled on, without permanently adding paths.");
                ImGui.EndDisabled();

                Section("Saved texture & material paths");
                ImGui.TextWrapped("Items using any game texture (.tex) or material (.mtrl) path listed below automatically grow fur.");
                ImGui.BeginDisabled();
                ImGui.TextWrapped("Tip: To easily grab texture or material paths for items you want to transform, open Penumbra -> On-Screen, select your character, expand the item, and click a texture or material game path to copy it, then paste it below.");
                ImGui.EndDisabled();
                if (config.FurTexturePaths.Count == 0 && !furAllWorn)
                {
                    ImGui.Spacing();
                    ImGui.TextWrapped("No paths configured yet — paste a texture or material path below, or use the temporary button above.");
                }
                ImGui.Spacing();
                for (int i = 0; i < config.FurTexturePaths.Count; i++)
                {
                    var edited = InputText("##Path_" + i, () => config.FurTexturePaths[i], v => config.FurTexturePaths[i] = v);
                    pathsChanged |= edited;
                    changed |= edited;
                    ImGui.SameLine();
                    if (ImGui.Button($"Remove##RemovePath_{i}"))
                    {
                        config.FurTexturePaths.RemoveAt(i);
                        pathsChanged = true;
                        changed = true;
                        i--;
                    }
                }
                var addEnter = ImGui.InputTextWithHint("##New Path", "Paste game path (e.g. chara/...)", ref newPath, 512, ImGuiInputTextFlags.EnterReturnsTrue);
                ImGui.SameLine();
                var addClicked = ImGui.Button("Add Path");
                if ((addClicked || addEnter) && !string.IsNullOrWhiteSpace(newPath))
                {
                    var trimmed = newPath.Trim();
                    if (!config.FurTexturePaths.Contains(trimmed))
                    {
                        config.FurTexturePaths.Add(trimmed);
                        pathsChanged = true;
                        changed = true;
                    }
                    newPath = "";
                }
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("Advanced"))
            {
                ImGui.TextWrapped("Leave these at their defaults unless something looks wrong.");
                Section("Compatibility & depth");
                changed |= Check("Hide fur behind objects", () => config.UseSceneDepth, v => config.UseSceneDepth = v, d.UseSceneDepth,
                    "Fur is hidden behind walls, other characters and your own body. Off: fur draws over everything.");
                changed |= DisabledIf(!config.UseSceneDepth, () =>
                    Slider("Root depth tolerance", () => config.DepthBiasMeters, v => config.DepthBiasMeters = v, d.DepthBiasMeters, 0f, 0.1f,
                        "Raise if fur roots flicker or vanish against the item's own surface. Too high: fur shows through things in front of it.", 1, " cm", 100f));
                changed |= DisabledIf(config.BackBufferBind == 0, () =>
                    Check("Draw inside scene (under VFX & nameplates)", () => config.DrawBeforeEffects, v => config.DrawBeforeEffects = v, d.DrawBeforeEffects,
                        "Draws fur into the game's HDR scene buffer before transparent surfaces, spell VFX, water/refraction, bloom, tone-mapping, and nameplates so fur blends naturally into the environment."));
                changed |= Check("Draw over the UI", () => config.BackBufferBind == 0, v => config.BackBufferBind = v ? 0 : -1, d.BackBufferBind == 0,
                    "Draw the fur last, over the game's UI, instead of under it. Turn on only if fur flickers or is missing with other overlay or ReShade plugins.");
                if (!isWall)
                {
                    changed |= Check("Changing dither", () => config.TemporalDither, v => config.TemporalDither = v, d.TemporalDither,
                        "Change the strands' see-through pattern every frame. With 'Temporal smoothing' this averages out to softer fur; without it, it sparkles.");
                }
#if DEV_TOOLS
                changed |= Check("Show strands in magenta", () => config.DebugSolid, v => config.DebugSolid = v, d.DebugSolid,
                    "Draws every strand solid magenta to see where fur is placed.");
#endif

                Section("Actions & diagnostics");
                if (ImGui.Button("Regrow fur")) reloadItems = true;
                ImGui.SameLine();
#if DEV_TOOLS
                if (ImGui.Button("Log one frame")) traceRequested = true;
                ImGui.SameLine();
#endif
                if (ImGui.Button("Reset all settings")) { CopyDefaults(); furAllWorn = false; changed = true; }

                ImGui.Spacing();
                if (ImGui.Button("Export all settings"))
                {
                    KeyValuePair<string, string>[] seen;
                    lock (diagLock) seen = lastDiag.OrderBy(p => p.Key, StringComparer.Ordinal).ToArray();
#if DEV_TOOLS
                    var settings = debugCapture?.ForSaving(config) ?? config; // without the debug channel's overrides
#else
                    var settings = config;
#endif
                    try
                    {
                        ImGui.SetClipboardText(DiagnosticReport.Build(settings, Defaults, status, renderer?.PerfInfo, seen, pluginInterface, dataManager, gameConfig));
                        exportedAt = Environment.TickCount64;
                    }
                    catch (Exception ex)
                    {
                        log.Warning(ex, "Failed to export diagnostic report");
                    }
                }
                if (ImGui.IsItemHovered())
                    Tooltip("Copies your settings and what the plugin sees (time of day, weather, zone, the game's graphics options, GPU,\nother plugins) to the clipboard. Paste it when you report a problem.");
                if (exportedAt >= 0 && Environment.TickCount64 - exportedAt < 4000)
                {
                    ImGui.SameLine();
                    ImGui.TextUnformatted("Copied to the clipboard.");
                }
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }

        if (changed)
        {
            if (pathsChanged) GenerateFurPaths();
            // A save that throws (the file held by antivirus or a backup) ended this draw handler before End: Dalamud then shows
            // its error window instead, and the render thread kept drawing the last snapshot (fur frozen in its old pose).
            try
            {
#if DEV_TOOLS
                pluginInterface.SavePluginConfig(debugCapture?.ForSaving(config) ?? config); // without the debug channel's overrides
#else
                pluginInterface.SavePluginConfig(config);
#endif
            }
            catch (Exception ex) // like Fill: Dalamud's save also goes through SQLite and a safe-replace helper, each with its own exceptions
            {
                Diag("settings", "not saved (they apply until the plugin unloads): " + ex.Message); // once per message, not per slider step
            }
        }
        ImGui.End();
    }

    private static void Section(string title)
    {
        ImGui.Spacing();
        ImGui.BeginDisabled();
        ImGui.TextUnformatted(title);
        ImGui.EndDisabled();
        ImGui.Separator();
    }

    private static bool DisabledIf(bool disabled, Func<bool> draw)
    {
        if (disabled) ImGui.BeginDisabled();
        var result = draw();
        if (disabled) ImGui.EndDisabled();
        return result;
    }

    private static bool Combo(string label, Func<int> get, Action<int> set, int initial, string[] items, string help)
    {
        var v = get();
        var changed = ImGui.Combo(label, ref v, items, items.Length);
        if (changed) set(v);
        return HelpAndReset(label, help, items[Math.Clamp(initial, 0, items.Length - 1)], () => set(initial)) | changed;
    }

    private static void Tooltip(string help)
    {
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 24);
        ImGui.TextUnformatted(help);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    private static readonly HashSet<string> PreservedOnReset =
    [
        nameof(Configuration.FurTexturePaths),
        nameof(Configuration.UserPresets),
        nameof(Configuration.HiddenPresets),
        nameof(Configuration.PresetOrder),
    ];

    private void CopyDefaults()
    {
        foreach (var p in typeof(Configuration).GetProperties())
        {
            if (p.CanWrite && !PreservedOnReset.Contains(p.Name))
                p.SetValue(config, p.GetValue(Defaults));
        }
    }

    private static readonly Configuration Defaults = new();
    private const float BaseStrandsPerCm2 = FurGrower.StrandsPerM2 / 10_000f;

    private static bool Check(string label, Func<bool> get, Action<bool> set, bool initial, string help)
    {
        var v = get();
        var changed = ImGui.Checkbox(label, ref v);
        if (changed) set(v);
        return HelpAndReset(label, help, initial ? "on" : "off", () => set(initial)) | changed;
    }

    private static bool InputText(string label, Func<string> get, Action<string> set)
    {
        var v = get();
        var changed = ImGui.InputText(label, ref v);
        if (changed) set(v);
        return changed;
    }

    /// <summary>Shown as value x <paramref name="scale"/> with <paramref name="decimals"/> and <paramref name="unit"/>; stored unscaled.</summary>
    private static bool Slider(string label, Func<float> get, Action<float> set, float initial, float min, float max, string help,
        int decimals = 2, string unit = "", float scale = 1f)
    {
        var v = get() * scale;
        // AlwaysClamp: Ctrl+click typing would otherwise save values outside the range.
        var changed = ImGui.SliderFloat(label, ref v, min * scale, max * scale, $"%.{decimals}f{unit.Replace("%", "%%")}", ImGuiSliderFlags.AlwaysClamp);
        if (changed) set(v / scale);
        return HelpAndReset(label, help, (initial * scale).ToString($"F{decimals}", CultureInfo.InvariantCulture) + unit, () => set(initial)) | changed;
    }

    private static bool SliderInt(string label, Func<int> get, Action<int> set, int initial, int min, int max, string help)
    {
        var v = get();
        var changed = ImGui.SliderInt(label, ref v, min, max, "%d", ImGuiSliderFlags.AlwaysClamp);
        if (changed) set(v);
        return HelpAndReset(label, help, initial.ToString(), () => set(initial)) | changed;
    }

    private static bool InputInt(string label, Func<int> get, Action<int> set, int initial, int min, int max, string help)
    {
        var v = get();
        // EnterReturnsTrue: each keystroke would otherwise be clamped and applied while typing.
        var changed = ImGui.InputInt(label, ref v, flags: ImGuiInputTextFlags.EnterReturnsTrue);
        if (changed) set(Math.Clamp(v, min, max));
        return HelpAndReset(label, help, initial.ToString("N0"), () => set(initial)) | changed;
    }

    private static bool Color(string label, Func<Vector3> get, Action<Vector3> set, Vector3 initial, string help)
    {
        var v = get();
        // NoOptions: the colour editor's own right-click menu would take the place of the reset one.
        var changed = ImGui.ColorEdit3(label, ref v, ImGuiColorEditFlags.Float | ImGuiColorEditFlags.NoOptions);
        if (changed) set(v);
        return HelpAndReset(label, help, string.Create(CultureInfo.InvariantCulture, $"{initial.X:F3}, {initial.Y:F3}, {initial.Z:F3}"), () => set(initial)) | changed;
    }

    // For the control just drawn: its explanation on hover and a right-click menu that resets it. True when reset.
    private static bool HelpAndReset(string label, string help, string initial, Action reset)
    {
        if (ImGui.IsItemHovered()) Tooltip(help);
        // An explicit id: a colour editor leaves no item id of its own for the popup.
        if (!ImGui.BeginPopupContextItem(label + "##reset", ImGuiPopupFlags.MouseButtonRight)) return false;
        var clicked = ImGui.MenuItem($"Reset to default ({initial})");
        if (clicked) reset();
        ImGui.EndPopup();
        return clicked;
    }

    public void Dispose()
    {
        disposing = true;
        pluginInterface.UiBuilder.Draw -= OnDraw;
        setTargetHook?.Disable();
        commandManager.RemoveHandler(CommandName);
#if DEV_TOOLS
        debugCapture?.StopControls();
#endif
        gpuUsers.Signal();
        if (gpuUsers.Wait(10000))
        {
            ReleaseResources();
            return;
        }
        log.Warning("GPU work still active after 10 seconds. Deferring fur cleanup until it finishes.");
        _ = Task.Run(() =>
        {
            gpuUsers.Wait();
            ReleaseResources();
        });
    }

    private void ReleaseResources()
    {
        System.Diagnostics.Debug.Assert(gpuUsers.IsSet);
#if DEV_TOOLS
        debugCapture?.ReleasePending();
#endif
        setTargetHook?.Dispose();
        foreach (var item in items.Values.Concat(retiring)) retiredItems.Enqueue(item);
        foreach (var texture in replacedTextures) releasedTextures.Enqueue(texture);
        ReleaseRetired();
        renderer?.Dispose();
        interop.Dispose();
    }
}

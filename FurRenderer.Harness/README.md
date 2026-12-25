# FurRenderer.Harness

Headless D3D11 CLI workbench for developing, testing, profiling, and inspecting `FurRenderer` offline without launching FFXIV.

It exercises the real `FurRenderer` D3D11 pipeline directly (grown runtime `.mdl` models via `FurGrower`, baked `.furasset` files, or saved `ReplayCapture` frames) on a deferred synthetic game rig (reverse-Z depth, jittered GBuffer2 albedo, unjittered post-TAA color, 8-bone skinning, `DistanceLod` matching `Plugin.cs`, occluders, and animated sway/camera sweeps).

## Build

```powershell
dotnet build -c Release FurRenderer.Harness/FurRenderer.Harness.csproj
```

Binary output: `FurRenderer.Harness/bin/Release/net10.0-windows/FurRenderer.Harness.exe`.

Outputs default to `<workspace>/data/fur-replay/harness/<timestamp>_<cmd>` (outside the repo, falling back to git-ignored `work/`). Never commit captures, `.mdl` files, `.furasset` files, or rendered outputs containing character captures to the repo.

Local grown `.mdl` auto-discovery checks (in order): `FUR_COAT_MDL` (optional `FUR_COAT_MATS` hex mask), discovered `replay.json` captures under `FUR_REPLAY_DIR` / `data/fur-replay`, `FUR_PENUMBRA_DIR`, and finally the built-in procedural puff coat (so clean clones work with zero external files).

## Commands

### `list` — Inspect environment, GPU VRAM budget, scenarios, presets, and captures

```powershell
FurRenderer.Harness list
```

Reports the D3D11 adapter, DXGI VRAM headroom (and warns if another GPU-heavy process is running), discovered local captures/presets, and all 9 built-in synthetic scenarios (`coat-grown`, `coat-baked`, `procedural-coat`, `tail-occluder`, `legs-behind-trims`, `retainer-pillar`, `distance-trims`, `night-rain`, `multi-item`).

### `render` — Multi-view stills on synthetic scenes, custom `.mdl`, or real captures

```powershell
# Multi-angle sheet on the grown release path (tightly cropped to the fur with --crop-fur)
FurRenderer.Harness render --scenario coat-grown --views front,3q,back,close,far12m --crop-fur

# Custom V6 .mdl file with specific fur material bitmask and dye palette
FurRenderer.Harness render --mdl path\to\model.mdl --fur-mats 0x3 --dye red-white --views front,back

# Re-render a saved ReplayCapture with a custom shader or config override
FurRenderer.Harness render --capture synthetic-bindpose --set SceneSmoothing=1
```

### `ab` — Side-by-side A/B diff (shaders, git commits, presets, settings) + optional MP4 & zero-diff gate

```powershell
# Bisect a shader regression directly between two git revisions on a saved capture (shared --preset applies to both sides)
FurRenderer.Harness ab --capture <capture> --preset smooth-0 --git-a <old-rev> --git-b HEAD --label-a Old --label-b Now

# Zero-diff gate across EVERY discovered capture or EVERY synthetic scenario (exits 1 if any fur pixel changes)
FurRenderer.Harness ab --all-captures --git-a HEAD --shader-b FurRenderer/Shaders/Fur.hlsl --zero-diff
FurRenderer.Harness ab --all-scenarios --git-a HEAD --shader-b FurRenderer/Shaders/Fur.hlsl --zero-diff

# Compare two settings with an orbit+sway side-by-side H.264 video (requires ffmpeg on PATH)
FurRenderer.Harness ab --scenario coat-grown --set-a SceneSmoothing=0 --set-b SceneSmoothing=1 --video --orbit 45 --sway 0.08
```

Writes `report.md`, `summary.json`, and 3-panel labeled contact sheets (`A | B | DIFF xN`, cropped to the fur). Shared `--preset` / `--set` / `--shader` / `--git-shader` apply to both variants; `-a` and `-b` flags layer on top per variant.

### `sweep` — Sweep one `Configuration` parameter across values

```powershell
FurRenderer.Harness sweep --scenario coat-grown --param SceneSmoothing --values 0,0.25,0.5,0.75,1 --crop-fur
FurRenderer.Harness sweep --capture <capture> --param Exposure --values 1.0,1.3,1.6,2.0
```

Writes `sweep_sheet.png`, per-value PNGs, and `sweep.md` with per-step diffs against the first value.

### `diff` — Compare two PNG files directly

```powershell
FurRenderer.Harness diff --a ref.png --b candidate.png --diff-gain 4
FurRenderer.Harness diff --a old.png --b new.png --before scene_before.png --zero-diff
```

Computes changed share, mean/max channel error, PSNR, luma ratio, and worst 16x16 tile, writing `diff_sheet.png` and `diff.json`.

### `motion` — Multi-frame TAA jitter, orbit, zoom, sway, and shadow-slide flicker analysis

```powershell
# Distance TAA-jitter stability check + unlit baseline control
FurRenderer.Harness motion --scenario distance-trims --frames 48 --jitter halton --with-unlit

# Orbit + bone sway + sliding shadow band with MP4 video and flicker heatmap
FurRenderer.Harness motion --scenario coat-grown --frames 60 --orbit 45 --sway 0.08 --slide-shadow 0.4
```

Uses the exact `FurResolved` alpha channel as the fur mask (under dev builds), measuring fur-pixel spike rate (>10% second-diff luma jump), 8x8 block flash rate (>1.3x), 30 Hz even/odd alternation, and lag-1 autocorrelation. Writes `flicker_heatmap.png`, `worst_frames.png`, `motion.json`, and `motion.mp4`.

### `bench` — Per-pass GPU timestamp & pipeline-statistics profiler (single or ABAB)

```powershell
# Single pass-by-pass GPU breakdown at 1440p
FurRenderer.Harness bench --scenario coat-grown --res 2560x1440 --frames 80

# Interleaved ABAB comparison with round-spread noise floor, isolated per-round state, and significance verdict
FurRenderer.Harness bench --scenario coat-grown --res 2560x1440 --rounds 4 --warmup 15 --frames 60 `
  --git-a HEAD --shader-b FurRenderer/Shaders/Fur.hlsl --label-a Baseline --label-b Candidate
```

Also works on saved captures (`--capture <name>`). Detailed per-pass timings (`clear`, `luma`, `surfaceLight`, `overlaid`, `hiZ`, `cs`, `undercoat`, `strands`, `seen`, `resolve`, `temporal`, `composite`, `depth`) and VS/PS invocation counts require a dev build (`DEV_TOOLS`, enabled by default when `DevTools.flag` is present).

### `inspect` — Dump all 14 intermediate D3D11 pipeline stages + `inspect.json` telemetry

```powershell
FurRenderer.Harness inspect --scenario tail-occluder --crop-fur
FurRenderer.Harness inspect --capture <capture>
```

Exports 14 diagnostic images, `00_overview_sheet.png`, and `inspect.json` (exact `FurCoveragePct`, `SurfaceLightValidPct` / mean / p95 luma, `OverlaidActivePct` / mean depth, active `Motion` pixels / p95 px, and `UniqueVisibleStrands`) across every capture format.

### `matrix` — Full offline evaluation report (baseline or before/after A/B)

```powershell
# Baseline evaluation across all synthetic scenarios, discovered captures, motion stability, and 1440p GPU perf
FurRenderer.Harness matrix

# Complete before/after evaluation of a shader edit
FurRenderer.Harness matrix --git-a HEAD --shader-b FurRenderer/Shaders/Fur.hlsl --label-a HEAD --label-b Edit
```

## Key flags

| Flag | Purpose |
|---|---|
| `--scenario <name>` / `--all-scenarios` | Synthetic scene preset (default `coat-grown`) or all 9 scenarios in `ab` |
| `--capture <name\|path>` / `--all-captures` | ReplayCapture folder name (under `FUR_REPLAY_DIR` / `data/fur-replay`), path, or all discovered captures |
| `--mdl <path>` | Custom V6 `.mdl` (`--fur-mats <hex>`, `--attrs <hex>`, `--skin <file>`) |
| `--asset <path>` | Custom baked `.furasset` |
| `--dye <name>` | `undyed`, `red-white`, `red-white-noisy`, `ruby-red`, `black`, `white`, `reference` |
| `--res <WxH>` | Synthetic render resolution (`1280x720` default; `2560x1440` for `bench` / `matrix` perf) |
| `--preset <name\|file>` / `--set K=V` | Apply preset JSON or override any `Configuration` field (shared base in A/B; repeatable; `Vector3` as `X,Y,Z`) |
| `--shader <file>` / `--git-shader <rev>` | Compile an external or git-revision `Fur.hlsl` without modifying the working tree |
| `--shader-a`/`-b`, `--git-a`/`-b`, `--preset-a`/`-b`, `--set-a`/`-b` | Per-variant overrides for `ab`, `bench`, and `matrix` |
| `--tolerance <N>` / `--zero-diff` / `--max-changed-pct <P>` | Diff tolerance and non-zero exit gates for automated regression / perf checks |
| `--param <Key>` / `--values <v1,v2,...>` | Parameter sweep options for `sweep` |
| `--a <png>` / `--b <png>` / `--before <png>` | Image comparison inputs for `diff` |
| `--crop-fur` | Tightly crop `render` / `sweep` / `inspect` outputs around the fur |
| `--jitter none\|fixed\|halton` | Scene depth/GBuffer2 sub-pixel camera jitter mode |
| `--out <dir>` | Explicit output directory |

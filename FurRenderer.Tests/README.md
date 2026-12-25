# FurRenderer.Tests

`dotnet test -c Release FurRenderer.Tests.csproj` (it builds the plugin too). One class: `--filter "FullyQualifiedName~SceneLitTests"`.

| Tests | What they catch | Needs |
|---|---|---|
| `FrameConstantsLayoutTests`, `ShaderBindingTests` | C# and Fur.hlsl disagreeing on the cbuffer, registers, saved slots, buffer strides | nothing |
| `FurGrowerTests` | Runtime `.mdl` growth regressions (4/8-influence skinning, Half4 vanilla models, material/attribute filters, `strandCap` thinning, UV seam welding without double-sided cancellation, border overhang lean, zero-weight bone fallback) | nothing |
| `PluginCoreTests` | `RaceDeformer` chain walks & cycle guards, `DiagnosticReport` path/username redaction (including JSON-escaped backslashes), `Configuration` legacy-field cleanup, `FurAsset` magic/format validation | nothing |
| `SceneLitTests` | shadows turning grey (a shadow wider than the light's reach must read as dark as it is), and the striped shadows (the light by a shadow's edge must hold as the coat slides over SurfaceLight's texel grid) | a D3D11 GPU |
| `HeadlessRenderTests` | End-to-end grown-path D3D11 rendering without FFXIV or external assets (determinism, config toggles, multi-item `RecolorUndyed` isolation, `Overlaid` depth discrimination against distant lining leaks, Halton TAA-jitter temporal smoothing, and dev per-pass GPU profiler / intermediate render targets) | a D3D11 GPU |
| `ReplayTests` | any change in what the renderer draws on real scenes, at the captured settings and each preset | captured frames (below); the synthetic one needs the baked coat and `DevTools.flag` |

For interactive offline look-dev, shader/git A/B diffs, multi-frame motion/jitter MP4 capture, intermediate pipeline inspection, and ABAB per-pass GPU benchmarking without launching the game, see [FurRenderer.Harness/README.md](../FurRenderer.Harness/README.md).

## Replay tests

A replay capture saves one frame's renderer inputs in game: back buffer, scene depth, GBuffer 2, every material texture,
the skin palettes, camera, key light, settings, and the frame drawn. `ReplayTests` draws those inputs again with the
current build:

- `Replay_is_repeatable`: two replays are identical (else nothing below means anything).
- `Replay_matches_the_frame_drawn_in_game`: the replay draws what the game drew, so the capture holds every input. It holds
  only for a capture taken at TemporalSmoothing 0 (step 2 below): otherwise the game's frame is mostly the last frames' fur,
  drawn at other camera jitters (TAA/DLSS move the camera a fraction of a pixel every frame, frozen or not), which a capture
  doesn't hold. A capture at other settings still serves the approved-image test, which compares replays with each other.
- `Replay_matches_the_approved_image` requires an exact RGB match for every capture and preset. Only comparisons with
  the captured game frame allow a difference of 2/255 per channel.

### Where the files live

`FUR_REPLAY_DIR`, else the first `data/fur-replay` above the test binaries (the workspace's), **outside this repo: captures
show the player's character. Never commit them.**

```
data/fur-replay/
  captures/<name>/      one capture (replay.json, *.bin)
  presets/<name>.json   settings drawn over each capture's (Configuration property names), e.g. { "SceneSmoothing": 1 }
  approved/<capture>/<preset>.png, approved/approved.json (GPU and driver each was approved on)
  runs/<time>/report.md every comparison of a test run, worst first, with a sheet (expected | now | difference x 4) per change
```

The preset "as-captured" is the capture's own settings. A preset's `Density` scales the captured items' density; its LOD
settings (`DistanceLod`, `LodDistance`, `LodBias`) aren't replayed, as the items' distance isn't captured.

### Capturing (dev build with `DevTools.flag`)

1. In game: GPose, then freeze (`{"freeze": true}` on the debug channel).
2. Request `{"set": {"TemporalSmoothing": 0}, "frames": 10, "replay": "<workspace>\\data\\fur-replay\\captures\\<name>"}`
   (`"set"` and `"frames"` work as for `"capture"`). `debug-result.txt` answers `replay: N item(s), X MB saved in ...`.
   With the dev tools: `python -I source/tools/furtest.py req "{...}"`. Set TemporalSmoothing back afterwards (`"set"`
   overrides stay until set back; the saved config keeps the user's value).
3. Unfreeze (`{"freeze": false}`) and leave GPose.
4. Run `ReplayTests`. The in-game match must pass; the approved-image test fails with "No approved image" and a path to
   what it drew: look at it, then approve.

### Approving

After an intended change, or for a new capture or preset, once the report's sheets show only what you meant:

```powershell
$env:FUR_REPLAY_APPROVE = '1'; dotnet test -c Release FurRenderer.Tests.csproj --filter "FullyQualifiedName~Replay_matches_the_approved_image"; Remove-Item Env:FUR_REPLAY_APPROVE
```

Add `&DisplayName~<capture>` to the filter to approve one capture. Approved images hold for one GPU and driver; after a
driver update, check the report and approve again.

### The synthetic capture

`synthetic-bindpose` is made by the tests each run (with `DevTools.flag` and the baked `FurRenderer/Assets/coat_ril_m.furasset`),
captured with the plugin's own `ReplayCapture` and then replayed. Its game frame (`SyntheticScene.cs`) is drawn as the game
draws one: the coat's surface on a floor before a wall, a pillar in front of its right side, a low sun from the side (each
roll lit on one side, shaded on the other) with a hard-edged shadow band across the coat; depth and GBuffer 2 with a camera jitter, the colour as TAA or the upscaler leaves it (the fur draws
after them). So SceneLit takes the coat's light, the shadow band and the pillar from it as from the game's frame, and
the presets differ (smooth-0 and smooth-100 on 10% of the frame). It's captured at TemporalSmoothing 0, as a real
capture is: at 0.9 the captured frame kept or dropped the renderer's history by how long saving took (over 0.5 s drops it). Its in-game match checks capture and replay against each
other; its approved images guard the look, without the game. Checked by mutation (2026-12-01): matching SurfaceLight's
depth without MeshDepthAt's slope and jitter changes every preset's image.

The approved synthetic images are of the test scene, not a look the user chose: approve them again whenever
`SyntheticScene.cs` changes, after checking that only the scene changed.

## Before pushing or releasing

`python -I source/tools/furcheck.py` (from the repo, `source/` is git-ignored: the dev tree has it) runs every test, lists
the failures with the replay report, and on a full pass with nothing skipped stamps the code it tested
(`data/fur-replay/passed.json`: the git blob of each file under `FurRenderer/` and `FurRenderer.Tests/`, Markdown left out). The workspace
hook `.claude/hooks/fur_test_gate.py` blocks an agent's `git push` of this repo and `gh release create|upload` of a fur
release unless HEAD holds exactly the stamped files: test, commit, then push. The user's own terminal isn't affected.
Hook cases: `python -I .claude/hooks/test_fur_test_gate.py <empty folder>`.

### What to capture

The scenes past regressions showed up in: trims at 10-16 m in dim light, a tail lying on the coat, legs behind the front
trims, a retainer in front of the coat, night, a red/white two-tone dye, plus a plain daylight front view.

using System.Numerics;
using Dalamud.Configuration;

namespace FurRenderer;

public enum FurStyle
{
    Classic = 0,
    WallFur = 1,
}

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 14;

    public bool Enabled { get; set; } = true;
    public FurStyle Style { get; set; } = FurStyle.Classic;
    /// <summary>Wall Fur pile length scale (0.10 = ~3 cm short velvet, 0.25 = ~7 cm plush, 1.00 = full scale).</summary>
    public float WallPileScale { get; set; } = 0.25f;
    public bool OnlyInGpose { get; set; }
    /// <summary>Also draw fur on the other visible characters (players around you, actors posed in GPose).</summary>
    public bool OtherPlayers { get; set; }

    /// <summary>Fraction of the packed strands drawn (normal play and GPose).</summary>
    public float Density { get; set; } = 1.0f;
    /// <summary>Strands drawn per baked strand (the assets hold a tenth of the reference density) and how far children spread (m).</summary>
    public int ChildCount { get; set; } = 3;
    /// <summary>Removed in v13 (GPose uses Density and ChildCount): read from older configs for that migration step, never saved.</summary>
    public float? GposeDensity { get; set; }
    public int? GposeChildCount { get; set; }
    public bool ShouldSerializeGposeDensity() => false;
    public bool ShouldSerializeGposeChildCount() => false;
    public float ChildSpread { get; set; } = 0.01f;
    /// <summary>Most strands grown per item: a larger one (4 million is 26 m2 of fur, 432 MB in its largest buffer) grows thinned to it, with a warning. Off: FurGrower.MaxStrands.</summary>
    public bool StrandCapEnabled { get; set; } = true;
    public int StrandCap { get; set; } = 4_000_000;
    /// <summary>
    /// Fewer strands on items far from the camera: full density within LodDistance (m from the item's feet, at the normal field
    /// of view), then (LodDistance / distance)^LodBias of it, down to LodMinDensity. Strands are drawn at least MinPixelWidth
    /// wide, so each covers a share of the item's screen area that grows with distance; bias 1 keeps the share, and the look,
    /// as at LodDistance. Bias 2 (1 / distance^2, the item's area) left 4x fewer strands, which CoverageScale widened into
    /// coarse tufts.
    /// </summary>
    public bool DistanceLod { get; set; } = true;
    public float LodDistance { get; set; } = 4f;
    public float LodBias { get; set; } = 1f;
    public float LodMinDensity { get; set; } = 0.25f;

    /// <summary>Strand look tuned in game against the reference renders (long, straight, no droop).</summary>
    public float LengthScale { get; set; } = 1.5f;
    public float WidthScale { get; set; } = 1.065f;
    public float MinPixelWidth { get; set; } = 0.595f;
    public float Opacity { get; set; } = 1.0f;
    public float FadeStart { get; set; } = 0.25f;
    /// <summary>Share of the last frames' fur kept in each frame, following its motion (Renderer's temporal pass); 0 = off.</summary>
    public float TemporalSmoothing { get; set; } = 0.9f;
    /// <summary>Legacy toggle for 8x MSAA (used when MsaaSamples is null); kept in sync with MsaaSamples for backwards compatibility.</summary>
    public bool Msaa8 { get; set; }
    /// <summary>Fur layer anti-aliasing sample count (1 = off, 2, 4, 8). Null falls back to Msaa8 ? 8 : 4 for older saved configs.</summary>
    public int? MsaaSamples { get; set; }
    public int EffectiveMsaaSamples() => MsaaSamples is 1 or 2 or 4 or 8 ? MsaaSamples.Value : (Msaa8 ? 8 : 4);
    public void SetMsaaSamples(int samples)
    {
        samples = samples switch { <= 1 => 1, <= 2 => 2, <= 4 => 4, _ => 8 };
        MsaaSamples = samples;
        Msaa8 = samples >= 8;
    }
    public float Gravity { get; set; } = 0f;

    // Reference material (Fur (Principled Hair BSDF)): tip colour linear (0.641, 0.205, 0.328) multiplied by the intercept, so
    // roots go black.
    public Vector3 BaseColor { get; set; } = new(0.641f, 0.205f, 0.328f);
    /// <summary>Items in Hikari's undyed colour take BaseColor, so an outfit matches the coat; off, they keep the game's colour.</summary>
    public bool RecolorUndyed { get; set; } = true;
    public float RootDarken { get; set; } = 0f;
    /// <summary>Coat surface under the fur = BaseColor x this (reference emitter Material.004: colour multiplied by 0.3).</summary>
    public float UndercoatDarken { get; set; } = 0.3f;
    // 0.4: since the fur stopped taking the diffuse map's per-texel noise (v14), this matches the strand contrast that noise gave at 0.2 (measured).
    public float HueJitter { get; set; } = 0.4f;
    public Vector3 AmbientColor { get; set; } = new(0.45f, 0.42f, 0.45f);
    /// <summary>Towards the strands' key light, only where the game's sun or moon can't be read (GameInterop.KeyLightDirection). Not in the UI.</summary>
    public Vector3 LightDirection { get; set; } = new(-0.4f, 0.8f, 0.45f);
    public float LightIntensity { get; set; } = 0.9f;
    /// <summary>White sheen, about hair's Fresnel reflectance. The lobe is so broad it covers every strand: 0.3 turned black fur grey with white tips.</summary>
    public float Specular { get; set; } = 0.05f;
    public float SurfaceLighting { get; set; } = 0.3f;
    /// <summary>
    /// Colour absorption through the fur depth (darker, more saturated roots) and how much more when looking down into it.
    /// Fitted through AgX to the reference renders: lit fur seen side-on is near the base colour plus sheen, fur pointing at
    /// the camera is deep crimson. That fit gave FacingDepth 6, which in game made bands and spots wherever the coat faces the
    /// camera; 2 keeps a hint of it. Even 2 showed as a dark line along trims facing the camera that follows it as it moves
    /// (Hikari, 0.6.3), so it is off unless FacingDepthEnabled.
    /// </summary>
    public float Absorption { get; set; } = 0.4f;
    public bool FacingDepthEnabled { get; set; }
    public float FacingDepth { get; set; } = 2f;
    /// <summary>0 = synthetic lighting only; 1 = brightness taken from the game's lit item around each strand root.</summary>
    public float SceneLighting { get; set; } = 1f;
    /// <summary>1 / the lit coat's brightness in full sun (about 0.66 linear here), so sunlit fur keeps its colour and shadows darken it.</summary>
    public float SceneGain { get; set; } = 1.5f;
    public float OutputGamma { get; set; } = 2.2f;
    /// <summary>Linear exposure before tone mapping; 0..1 blend from plain gamma output to the reference render's AgX view transform.</summary>
    public float Exposure { get; set; } = 1.6f;
    public float AgxToneMap { get; set; } = 1f;

    public bool UseSceneDepth { get; set; } = true;
    /// <summary>
    /// Skip strands outside the view, hidden behind the scene (the character's own body included) or behind other fur (none of
    /// their pixels showed last frame) before drawing.
    /// </summary>
    public bool CullHiddenStrands { get; set; } = true;
    /// <summary>Leave out strands rooted under something resting on the item within the fur's reach (hair, a tail), which then lies on the fur.</summary>
    public bool HideBuriedStrands { get; set; } = true;
    /// <summary>How far the game's light on the fur is averaged over about a strand's length on screen (0 = light from the few
    /// pixels around each root, 1 = only the average): the game's shading of the mesh finer than the fur shows as blotches.
    /// At any value, strands whose root something hides (a hand under a cuff) take the light around their root.</summary>
    public float SceneSmoothing { get; set; } = 0f; // off: the user preferred 0 to 0.5 by eye (2026-11-27), averaging flattened the rolls' shading
    /// <summary>
    /// Where to draw in the game's render commands: -1 = auto (just before the first back-buffer bind without depth that follows
    /// the scene-depth binds: after the scene is composited, before nameplates/UI), 0 = at Present (over the UI).
    /// </summary>
    public int BackBufferBind { get; set; } = -1;
    /// <summary>
    /// Draw inside the game's HDR scene buffer right after opaque deferred lighting (before transparent meshes, spell VFX,
    /// water refraction, bloom, tone-mapping, and nameplates) so fur integrates with the environment. Falls back to the
    /// back-buffer pass when unavailable or when Draw over the UI is enabled.
    /// </summary>
    public bool DrawBeforeEffects { get; set; } = true;
    public float DepthBiasMeters { get; set; } = 0.01f;
    public bool TemporalDither { get; set; }
    /// <summary>Draw strands opaque magenta, ignoring opacity, to check placement.</summary>
    public bool DebugSolid { get; set; }

    public List<string> FurTexturePaths { get; set; } = [];

    /// <summary>User-created look presets saved with this configuration.</summary>
    public List<SavedPreset> UserPresets { get; set; } = [];
    /// <summary>Preset keys hidden from the preset dropdown (built-in IDs like "wall-10" or "user:&lt;name&gt;").</summary>
    public List<string> HiddenPresets { get; set; } = [];
    /// <summary>Custom display order of preset keys (built-in IDs and "user:&lt;name&gt;"). Empty = default order.</summary>
    public List<string> PresetOrder { get; set; } = [];
}

[Serializable]
public sealed class SavedPreset
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public FurStyle Style { get; set; } = FurStyle.Classic;
    public float WallPileScale { get; set; } = 0.25f;
    public float Density { get; set; } = 1.0f;
    public int ChildCount { get; set; } = 3;
    public float ChildSpread { get; set; } = 0.01f;
    public float LengthScale { get; set; } = 1.5f;
    public float WidthScale { get; set; } = 1.065f;
    public float MinPixelWidth { get; set; } = 0.595f;
    public float Opacity { get; set; } = 1.0f;
    public float FadeStart { get; set; } = 0.25f;
    public float TemporalSmoothing { get; set; } = 0.9f;
    public float Gravity { get; set; } = 0f;
    public Vector3 BaseColor { get; set; } = new(0.641f, 0.205f, 0.328f);
    public bool RecolorUndyed { get; set; } = true;
    public float RootDarken { get; set; } = 0f;
    public float UndercoatDarken { get; set; } = 0.3f;
    public float HueJitter { get; set; } = 0.4f;
    public Vector3 AmbientColor { get; set; } = new(0.45f, 0.42f, 0.45f);
    public float LightIntensity { get; set; } = 0.9f;
    public float Specular { get; set; } = 0.05f;
    public float SurfaceLighting { get; set; } = 0.3f;
    public float Absorption { get; set; } = 0.4f;
    public bool FacingDepthEnabled { get; set; }
    public float FacingDepth { get; set; } = 2f;
    public float SceneLighting { get; set; } = 1f;
    public float SceneGain { get; set; } = 1.5f;
    public float SceneSmoothing { get; set; } = 0f;
    public float OutputGamma { get; set; } = 2.2f;
    public float Exposure { get; set; } = 1.6f;
    public float AgxToneMap { get; set; } = 1f;
    public bool HideBuriedStrands { get; set; } = true;
    public bool TemporalDither { get; set; }
    public int? MsaaSamples { get; set; }
}

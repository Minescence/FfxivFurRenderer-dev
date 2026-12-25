using System.Numerics;

namespace FurRenderer;

/// <summary>
/// Built-in look presets selectable in /fur and FurRenderer.Harness. Applying a preset sets look, style, and density
/// parameters while preserving system/safety toggles (Enabled, OnlyInGpose, OtherPlayers, FurTexturePaths, StrandCap,
/// DistanceLod, Msaa8, CullHiddenStrands, UseSceneDepth, DepthBiasMeters, BackBufferBind).
/// </summary>
internal sealed class FurPreset
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required Action<Configuration> ApplyTo { get; init; }
    public required Func<Configuration, bool> Matches { get; init; }
}

internal static class FurPresets
{
    private static readonly Configuration ClassicDefaults = new();

    public static readonly FurPreset Wall10 = new()
    {
        Id = "wall-10",
        Name = "Wall Fur 10%",
        Description = "Short velvety groomed wall pile (~2.5-3.3 cm). Razor-fine needles, rich dye crevices, and ~35% faster GPU time.",
        ApplyTo = c => ApplyWall(c, 0.10f),
        Matches = c => MatchesWall(c, 0.10f),
    };

    public static readonly FurPreset Wall25 = new()
    {
        Id = "wall-25",
        Name = "Wall Fur 25%",
        Description = "Plush groomed wall pile (~6-8 cm). Full groomed locks, multi-scale swirl shading, and razor-fine needle tips.",
        ApplyTo = c => ApplyWall(c, 0.25f),
        Matches = c => MatchesWall(c, 0.25f),
    };

    public static readonly FurPreset Classic = new()
    {
        Id = "classic",
        Name = "Classic",
        Description = "Original FFXIV strand fur tuned against the Blender Cycles reference renders (Kajiya-Kay + AgX).",
        ApplyTo = ApplyClassic,
        Matches = MatchesClassic,
    };

    public static readonly FurPreset[] All = [Wall10, Wall25, Classic];

    public static FurPreset? Find(string idOrName)
        => All.FirstOrDefault(p => string.Equals(p.Id, idOrName, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(p.Name, idOrName, StringComparison.OrdinalIgnoreCase));

    public static FurPreset? ActivePreset(Configuration c)
        => All.FirstOrDefault(p => p.Matches(c));

    private static void ApplyWall(Configuration c, float pileScale)
    {
        c.Style = FurStyle.WallFur;
        c.WallPileScale = pileScale;
        c.Density = 1.0f;
        c.ChildCount = 3;
        c.ChildSpread = 0.01f;
        c.WidthScale = 1.0f;
        c.Gravity = 0f;
        c.TemporalSmoothing = 0.9f;
        c.LightIntensity = 0.9f;
        c.SceneLighting = 1.0f;
        c.SceneGain = 1.5f;
        c.SceneSmoothing = 0f;
        c.OutputGamma = 2.2f;
        c.HideBuriedStrands = true;
    }

    private static bool MatchesWall(Configuration c, float pileScale)
        => c.Style == FurStyle.WallFur
        && Near(c.WallPileScale, pileScale)
        && Near(c.Density, 1.0f)
        && c.ChildCount == 3
        && Near(c.ChildSpread, 0.01f)
        && Near(c.WidthScale, 1.0f)
        && Near(c.Gravity, 0f)
        && Near(c.TemporalSmoothing, 0.9f)
        && Near(c.LightIntensity, 0.9f)
        && Near(c.SceneLighting, 1.0f)
        && Near(c.SceneGain, 1.5f)
        && Near(c.SceneSmoothing, 0f)
        && Near(c.OutputGamma, 2.2f)
        && c.HideBuriedStrands;

    private static void ApplyClassic(Configuration c)
    {
        var d = ClassicDefaults;
        c.Style = FurStyle.Classic;
        c.Density = d.Density;
        c.ChildCount = d.ChildCount;
        c.ChildSpread = d.ChildSpread;
        c.LengthScale = d.LengthScale;
        c.WidthScale = d.WidthScale;
        c.MinPixelWidth = d.MinPixelWidth;
        c.Opacity = d.Opacity;
        c.FadeStart = d.FadeStart;
        c.TemporalSmoothing = d.TemporalSmoothing;
        c.Gravity = d.Gravity;
        c.BaseColor = d.BaseColor;
        c.RecolorUndyed = d.RecolorUndyed;
        c.RootDarken = d.RootDarken;
        c.UndercoatDarken = d.UndercoatDarken;
        c.HueJitter = d.HueJitter;
        c.AmbientColor = d.AmbientColor;
        c.LightIntensity = d.LightIntensity;
        c.Specular = d.Specular;
        c.SurfaceLighting = d.SurfaceLighting;
        c.Absorption = d.Absorption;
        c.FacingDepthEnabled = d.FacingDepthEnabled;
        c.FacingDepth = d.FacingDepth;
        c.SceneLighting = d.SceneLighting;
        c.SceneGain = d.SceneGain;
        c.SceneSmoothing = d.SceneSmoothing;
        c.OutputGamma = d.OutputGamma;
        c.Exposure = d.Exposure;
        c.AgxToneMap = d.AgxToneMap;
        c.HideBuriedStrands = d.HideBuriedStrands;
        c.TemporalDither = d.TemporalDither;
    }

    private static bool MatchesClassic(Configuration c)
    {
        var d = ClassicDefaults;
        return c.Style == FurStyle.Classic
            && Near(c.Density, d.Density)
            && c.ChildCount == d.ChildCount
            && Near(c.ChildSpread, d.ChildSpread)
            && Near(c.LengthScale, d.LengthScale)
            && Near(c.WidthScale, d.WidthScale)
            && Near(c.MinPixelWidth, d.MinPixelWidth)
            && Near(c.Opacity, d.Opacity)
            && Near(c.FadeStart, d.FadeStart)
            && Near(c.TemporalSmoothing, d.TemporalSmoothing)
            && Near(c.Gravity, d.Gravity)
            && Near(c.BaseColor, d.BaseColor)
            && c.RecolorUndyed == d.RecolorUndyed
            && Near(c.RootDarken, d.RootDarken)
            && Near(c.UndercoatDarken, d.UndercoatDarken)
            && Near(c.HueJitter, d.HueJitter)
            && Near(c.AmbientColor, d.AmbientColor)
            && Near(c.LightIntensity, d.LightIntensity)
            && Near(c.Specular, d.Specular)
            && Near(c.SurfaceLighting, d.SurfaceLighting)
            && Near(c.Absorption, d.Absorption)
            && c.FacingDepthEnabled == d.FacingDepthEnabled
            && (!c.FacingDepthEnabled || Near(c.FacingDepth, d.FacingDepth))
            && Near(c.SceneLighting, d.SceneLighting)
            && Near(c.SceneGain, d.SceneGain)
            && Near(c.SceneSmoothing, d.SceneSmoothing)
            && Near(c.OutputGamma, d.OutputGamma)
            && Near(c.Exposure, d.Exposure)
            && Near(c.AgxToneMap, d.AgxToneMap)
            && c.HideBuriedStrands == d.HideBuriedStrands
            && c.TemporalDither == d.TemporalDither;
    }

    private static bool Near(float a, float b) => MathF.Abs(a - b) < 1e-4f;
    private static bool Near(Vector3 a, Vector3 b) => Vector3.DistanceSquared(a, b) < 1e-6f;
}

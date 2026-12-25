using System.Globalization;
using System.Numerics;

namespace FurRenderer;

/// <summary>
/// Built-in look presets selectable in /fur and FurRenderer.Harness. Applying a preset sets look, style, and density
/// parameters while preserving system/safety toggles (Enabled, OnlyInGpose, OtherPlayers, FurTexturePaths, StrandCap,
/// DistanceLod, CullHiddenStrands, UseSceneDepth, DepthBiasMeters, BackBufferBind). Wall Fur presets also set lower MSAA
/// (2x on 10%, 4x on 25%) since Wall Fur's non-dithered needles stay clean at lower sample counts with lower GPU cost.
/// </summary>
internal sealed class FurPreset
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required Action<Configuration> ApplyTo { get; init; }
    public required Func<Configuration, bool> Matches { get; init; }
}

/// <summary>Unified preset row combining built-in defaults and user-saved presets in display order.</summary>
internal readonly record struct PresetEntry(
    string Key,
    string Name,
    string Description,
    bool IsBuiltIn,
    bool Hidden,
    FurPreset? BuiltIn,
    SavedPreset? User);

internal static class FurPresets
{
    private const string UserPrefix = "user:";
    private static readonly Configuration ClassicDefaults = new();

    public static readonly FurPreset Wall10 = new()
    {
        Id = "wall-10",
        Name = "Wall Fur 10%",
        Description = "Short velvety groomed wall pile (~2.5-3.3 cm) at 2x MSAA. Razor-fine needles, rich dye crevices, and fast GPU time.",
        ApplyTo = c => ApplyWall(c, 0.10f, msaaSamples: 2),
        Matches = c => MatchesWall(c, 0.10f, msaaSamples: 2),
    };

    public static readonly FurPreset Wall25 = new()
    {
        Id = "wall-25",
        Name = "Wall Fur 25%",
        Description = "Plush groomed wall pile (~6-8 cm) at 4x MSAA. Full groomed locks, multi-scale swirl shading, and razor-fine needle tips.",
        ApplyTo = c => ApplyWall(c, 0.25f, msaaSamples: 4),
        Matches = c => MatchesWall(c, 0.25f, msaaSamples: 4),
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

    public static string UserKey(string name) => UserPrefix + name.Trim();

    public static void EnsureLists(Configuration c)
    {
        c.UserPresets ??= [];
        c.HiddenPresets ??= [];
        c.PresetOrder ??= [];
    }

    public static SavedPreset? FindUserPreset(Configuration c, string name)
    {
        EnsureLists(c);
        var trimmed = name.Trim();
        if (trimmed.Length == 0) return null;
        return c.UserPresets.FirstOrDefault(p => string.Equals(p.Name.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Returns all built-in and user presets in the user's configured display order, with Hidden status resolved.
    /// Any preset not listed in PresetOrder appears after ordered entries in default order.
    /// </summary>
    public static List<PresetEntry> BuildEntries(Configuration c)
    {
        EnsureLists(c);
        var hidden = new HashSet<string>(c.HiddenPresets, StringComparer.OrdinalIgnoreCase);
        var byKey = new Dictionary<string, PresetEntry>(StringComparer.OrdinalIgnoreCase);
        var defaultOrder = new List<string>();

        foreach (var b in All)
        {
            var entry = new PresetEntry(b.Id, b.Name, b.Description, IsBuiltIn: true, hidden.Contains(b.Id), b, null);
            byKey[b.Id] = entry;
            defaultOrder.Add(b.Id);
        }

        foreach (var u in c.UserPresets)
        {
            var name = u?.Name?.Trim() ?? "";
            if (name.Length == 0) continue;
            var key = UserKey(name);
            if (byKey.ContainsKey(key)) continue;
            var desc = Describe(u!);
            byKey[key] = new PresetEntry(key, name, desc, IsBuiltIn: false, hidden.Contains(key), null, u);
            defaultOrder.Add(key);
        }

        var result = new List<PresetEntry>(byKey.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawKey in c.PresetOrder)
        {
            if (string.IsNullOrWhiteSpace(rawKey)) continue;
            if (byKey.TryGetValue(rawKey, out var entry) && seen.Add(entry.Key))
                result.Add(entry);
        }
        foreach (var key in defaultOrder)
        {
            if (seen.Add(key))
                result.Add(byKey[key]);
        }
        return result;
    }

    /// <summary>Matches the current configuration against visible presets first (in display order), then hidden presets.</summary>
    public static PresetEntry? ActiveEntry(Configuration c)
    {
        var entries = BuildEntries(c);
        foreach (var e in entries)
            if (!e.Hidden && Matches(c, e)) return e;
        foreach (var e in entries)
            if (e.Hidden && Matches(c, e)) return e;
        return null;
    }

    public static void Apply(Configuration c, PresetEntry entry)
    {
        if (entry.BuiltIn != null) entry.BuiltIn.ApplyTo(c);
        else if (entry.User != null) ApplySaved(c, entry.User);
    }

    public static bool Matches(Configuration c, PresetEntry entry)
        => entry.BuiltIn != null ? entry.BuiltIn.Matches(c)
         : entry.User != null && MatchesSaved(c, entry.User);

    /// <summary>Saves current look settings as a new user preset, or overwrites an existing user preset of the same name.</summary>
    public static SavedPreset? SaveUserPreset(Configuration c, string name, string? description = null)
    {
        EnsureLists(c);
        var trimmed = name.Trim();
        if (trimmed.Length == 0) return null;

        var existing = FindUserPreset(c, trimmed);
        if (existing != null)
        {
            CopyLookFrom(existing, c);
            if (description != null) existing.Description = description.Trim();
            return existing;
        }

        var created = new SavedPreset
        {
            Name = trimmed,
            Description = description?.Trim() ?? "",
        };
        CopyLookFrom(created, c);
        c.UserPresets.Add(created);
        if (c.PresetOrder.Count > 0)
        {
            var key = UserKey(trimmed);
            if (!c.PresetOrder.Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)))
                c.PresetOrder.Add(key);
        }
        return created;
    }

    public static bool UpdateUserPreset(Configuration c, string name)
    {
        var existing = FindUserPreset(c, name);
        if (existing == null) return false;
        CopyLookFrom(existing, c);
        return true;
    }

    public static bool RenameUserPreset(Configuration c, string oldName, string newName)
    {
        EnsureLists(c);
        var existing = FindUserPreset(c, oldName);
        var trimmedNew = newName.Trim();
        if (existing == null || trimmedNew.Length == 0) return false;

        var collision = FindUserPreset(c, trimmedNew);
        if (collision != null && !ReferenceEquals(collision, existing)) return false;

        var oldKey = UserKey(existing.Name);
        var newKey = UserKey(trimmedNew);
        existing.Name = trimmedNew;
        ReplaceKey(c.PresetOrder, oldKey, newKey);
        ReplaceKey(c.HiddenPresets, oldKey, newKey);
        return true;
    }

    public static bool DeleteUserPreset(Configuration c, string name)
    {
        EnsureLists(c);
        var existing = FindUserPreset(c, name);
        if (existing == null) return false;
        var key = UserKey(existing.Name);
        c.UserPresets.Remove(existing);
        c.PresetOrder.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        c.HiddenPresets.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        return true;
    }

    public static void SetHidden(Configuration c, string key, bool hidden)
    {
        EnsureLists(c);
        c.HiddenPresets.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        if (hidden) c.HiddenPresets.Add(key);
    }

    public static bool AnyBuiltInVisible(Configuration c)
    {
        EnsureLists(c);
        return All.Any(b => !c.HiddenPresets.Any(k => string.Equals(k, b.Id, StringComparison.OrdinalIgnoreCase)));
    }

    public static bool AnyBuiltInHidden(Configuration c)
    {
        EnsureLists(c);
        return All.Any(b => c.HiddenPresets.Any(k => string.Equals(k, b.Id, StringComparison.OrdinalIgnoreCase)));
    }

    public static void SetAllBuiltInsHidden(Configuration c, bool hidden)
    {
        EnsureLists(c);
        foreach (var b in All)
            SetHidden(c, b.Id, hidden);
    }

    /// <summary>Moves a preset by delta (-1 up, +1 down) in the unified preset list.</summary>
    public static bool Move(Configuration c, string key, int delta)
    {
        if (delta == 0) return false;
        var entries = BuildEntries(c);
        var idx = entries.FindIndex(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
        var target = idx + delta;
        if (idx < 0 || target < 0 || target >= entries.Count) return false;
        (entries[idx], entries[target]) = (entries[target], entries[idx]);
        c.PresetOrder = entries.Select(e => e.Key).ToList();
        return true;
    }

    /// <summary>Places all user presets first (keeping their relative order) and moves all default presets to the end.</summary>
    public static void MoveDefaultsToEnd(Configuration c)
    {
        var entries = BuildEntries(c);
        c.PresetOrder = entries.Where(e => !e.IsBuiltIn).Concat(entries.Where(e => e.IsBuiltIn)).Select(e => e.Key).ToList();
    }

    public static void ResetOrder(Configuration c)
    {
        EnsureLists(c);
        c.PresetOrder.Clear();
    }

    public static string Describe(SavedPreset p)
    {
        var summary = p.Style == FurStyle.WallFur
            ? string.Create(CultureInfo.InvariantCulture,
                $"Wall Fur {p.WallPileScale * 100f:F0}% | width {p.WidthScale:F2}x | droop {p.Gravity:F2} | key {p.LightIntensity:F2}x")
            : string.Create(CultureInfo.InvariantCulture,
                $"Classic | len {p.LengthScale:F2}x | width {p.WidthScale:F2}x | density {p.Density * 100f:F0}%");
        return string.IsNullOrWhiteSpace(p.Description) ? summary : $"{p.Description.Trim()}\n({summary})";
    }

    private static void ReplaceKey(List<string> keys, string oldKey, string newKey)
    {
        for (var i = 0; i < keys.Count; i++)
            if (string.Equals(keys[i], oldKey, StringComparison.OrdinalIgnoreCase))
                keys[i] = newKey;
    }

    private static void CopyLookFrom(SavedPreset p, Configuration c)
    {
        p.Style = c.Style;
        p.WallPileScale = c.WallPileScale;
        p.Density = c.Density;
        p.ChildCount = c.ChildCount;
        p.ChildSpread = c.ChildSpread;
        p.LengthScale = c.LengthScale;
        p.WidthScale = c.WidthScale;
        p.MinPixelWidth = c.MinPixelWidth;
        p.Opacity = c.Opacity;
        p.FadeStart = c.FadeStart;
        p.TemporalSmoothing = c.TemporalSmoothing;
        p.Gravity = c.Gravity;
        p.BaseColor = c.BaseColor;
        p.RecolorUndyed = c.RecolorUndyed;
        p.RootDarken = c.RootDarken;
        p.UndercoatDarken = c.UndercoatDarken;
        p.HueJitter = c.HueJitter;
        p.AmbientColor = c.AmbientColor;
        p.LightIntensity = c.LightIntensity;
        p.Specular = c.Specular;
        p.SurfaceLighting = c.SurfaceLighting;
        p.Absorption = c.Absorption;
        p.FacingDepthEnabled = c.FacingDepthEnabled;
        p.FacingDepth = c.FacingDepth;
        p.SceneLighting = c.SceneLighting;
        p.SceneGain = c.SceneGain;
        p.SceneSmoothing = c.SceneSmoothing;
        p.OutputGamma = c.OutputGamma;
        p.Exposure = c.Exposure;
        p.AgxToneMap = c.AgxToneMap;
        p.HideBuriedStrands = c.HideBuriedStrands;
        p.TemporalDither = c.TemporalDither;
        p.MsaaSamples = c.EffectiveMsaaSamples();
    }

    private static void ApplySaved(Configuration c, SavedPreset p)
    {
        c.Style = p.Style;
        c.Density = p.Density;
        c.ChildCount = p.ChildCount;
        c.ChildSpread = p.ChildSpread;
        c.WidthScale = p.WidthScale;
        c.Gravity = p.Gravity;
        c.TemporalSmoothing = p.TemporalSmoothing;
        c.LightIntensity = p.LightIntensity;
        c.SceneLighting = p.SceneLighting;
        c.SceneGain = p.SceneGain;
        c.SceneSmoothing = p.SceneSmoothing;
        c.OutputGamma = p.OutputGamma;
        c.HideBuriedStrands = p.HideBuriedStrands;
        c.RecolorUndyed = p.RecolorUndyed;
        c.BaseColor = p.BaseColor;
        if (p.MsaaSamples.HasValue) c.SetMsaaSamples(p.MsaaSamples.Value);

        if (p.Style == FurStyle.WallFur)
        {
            c.WallPileScale = p.WallPileScale;
        }
        else
        {
            c.LengthScale = p.LengthScale;
            c.MinPixelWidth = p.MinPixelWidth;
            c.Opacity = p.Opacity;
            c.FadeStart = p.FadeStart;
            c.RootDarken = p.RootDarken;
            c.UndercoatDarken = p.UndercoatDarken;
            c.HueJitter = p.HueJitter;
            c.AmbientColor = p.AmbientColor;
            c.Specular = p.Specular;
            c.SurfaceLighting = p.SurfaceLighting;
            c.Absorption = p.Absorption;
            c.FacingDepthEnabled = p.FacingDepthEnabled;
            c.FacingDepth = p.FacingDepth;
            c.Exposure = p.Exposure;
            c.AgxToneMap = p.AgxToneMap;
            c.TemporalDither = p.TemporalDither;
        }
    }

    private static bool MatchesSaved(Configuration c, SavedPreset p)
    {
        if (c.Style != p.Style
            || !Near(c.Density, p.Density)
            || c.ChildCount != p.ChildCount
            || !Near(c.ChildSpread, p.ChildSpread)
            || !Near(c.WidthScale, p.WidthScale)
            || !Near(c.Gravity, p.Gravity)
            || !Near(c.TemporalSmoothing, p.TemporalSmoothing)
            || !Near(c.LightIntensity, p.LightIntensity)
            || !Near(c.SceneLighting, p.SceneLighting)
            || !Near(c.SceneGain, p.SceneGain)
            || !Near(c.SceneSmoothing, p.SceneSmoothing)
            || !Near(c.OutputGamma, p.OutputGamma)
            || c.HideBuriedStrands != p.HideBuriedStrands
            || c.RecolorUndyed != p.RecolorUndyed
            || (p.RecolorUndyed && !Near(c.BaseColor, p.BaseColor))
            || (p.MsaaSamples.HasValue && c.EffectiveMsaaSamples() != p.MsaaSamples.Value))
            return false;

        if (p.Style == FurStyle.WallFur)
            return Near(c.WallPileScale, p.WallPileScale);

        return Near(c.LengthScale, p.LengthScale)
            && Near(c.MinPixelWidth, p.MinPixelWidth)
            && Near(c.Opacity, p.Opacity)
            && Near(c.FadeStart, p.FadeStart)
            && Near(c.RootDarken, p.RootDarken)
            && Near(c.UndercoatDarken, p.UndercoatDarken)
            && Near(c.HueJitter, p.HueJitter)
            && Near(c.AmbientColor, p.AmbientColor)
            && Near(c.Specular, p.Specular)
            && Near(c.SurfaceLighting, p.SurfaceLighting)
            && Near(c.Absorption, p.Absorption)
            && c.FacingDepthEnabled == p.FacingDepthEnabled
            && (!c.FacingDepthEnabled || Near(c.FacingDepth, p.FacingDepth))
            && Near(c.Exposure, p.Exposure)
            && Near(c.AgxToneMap, p.AgxToneMap)
            && c.TemporalDither == p.TemporalDither;
    }

    private static void ApplyWall(Configuration c, float pileScale, int msaaSamples)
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
        c.SetMsaaSamples(msaaSamples);
    }

    private static bool MatchesWall(Configuration c, float pileScale, int msaaSamples)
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
        && c.HideBuriedStrands
        && c.EffectiveMsaaSamples() == msaaSamples;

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

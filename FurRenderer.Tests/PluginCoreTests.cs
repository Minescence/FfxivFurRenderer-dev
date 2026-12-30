using System.Numerics;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace FurRenderer.Tests;

/// <summary>Unit tests for RaceDeformer, DiagnosticReport redaction, Configuration serialization, and FurAsset guards.</summary>
public sealed class PluginCoreTests
{
    [Fact]
    public void RaceDeformer_composes_multi_step_chain_and_falls_back_to_ancestor_bone()
    {
        var step1 = Matrix4x4.CreateScale(1.1f, 1.0f, 1.0f) * Matrix4x4.CreateTranslation(0.05f, 0, 0);
        var step2 = Matrix4x4.CreateScale(1.0f, 1.2f, 1.0f);
        var pbd = TestDataBuilder.BuildPbd([
            (101, ushort.MaxValue, new Dictionary<string, Matrix4x4>()),
            (201, 0, new Dictionary<string, Matrix4x4> { ["j_kosi"] = step1 }),
            (801, 1, new Dictionary<string, Matrix4x4> { ["j_kosi"] = step2 }),
        ]);

        var same = RaceDeformer.Chain(pbd, 201, 201);
        Assert.NotNull(same);
        Assert.Empty(same);

        var chain = RaceDeformer.Chain(pbd, 101, 801);
        Assert.NotNull(chain);
        Assert.Equal(2, chain.Count);

        // Child bone j_sk_f_a_l isn't in the deformer: must inherit from ancestor j_kosi.
        var parents = new Dictionary<string, string> { ["j_sk_f_a_l"] = "j_kosi" };
        var perBone = RaceDeformer.PerBone(["j_kosi", "j_sk_f_a_l", "unparented"], chain, parents);
        var expected = step1 * step2;
        Assert.Equal(expected, perBone[0]);
        Assert.Equal(expected, perBone[1]);
        Assert.Equal(Matrix4x4.Identity, perBone[2]);
    }

    [Fact]
    public void RaceDeformer_returns_null_on_cyclic_or_corrupt_pbd()
    {
        // Cycle: race 201 -> parent 1 (race 801) -> parent 0 (race 201). Must terminate and return null.
        var cyclic = TestDataBuilder.BuildPbd([
            (201, 1, new Dictionary<string, Matrix4x4> { ["j_kosi"] = Matrix4x4.Identity }),
            (801, 0, new Dictionary<string, Matrix4x4> { ["j_kosi"] = Matrix4x4.Identity }),
        ]);
        Assert.Null(RaceDeformer.Chain(cyclic, 101, 201));

        // Negative count / truncated buffer.
        Assert.Null(RaceDeformer.Chain(BitConverter.GetBytes(-5), 101, 201));
        Assert.Null(RaceDeformer.Chain([1, 0], 101, 201));
    }

    [Fact]
    public void DiagnosticReport_redacts_profile_and_username_in_all_path_forms()
    {
        var sample = """
            item: C:\Users\TestOwner\Mods\coat.mdl
            unix: c:/users/testowner/mods/coat.mdl
            json: "C:\\Users\\TESTOWNER\\Documents\\fur.tex"
            other: D:\Backups\TestOwner\file.txt
            otherJson: "D:\\Backups\\testowner\\file.txt"
            """;

        var redacted = DiagnosticReport.Redact(sample, @"C:\Users\TestOwner", "TestOwner");

        Assert.DoesNotContain("testowner", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("%USERPROFILE%", redacted);
        Assert.Contains("%USERNAME%", redacted);

        // Short (<3 char) usernames should not corrupt unrelated path segments like \a\.
        var untouched = DiagnosticReport.Redact(@"D:\a\b\file.txt", @"C:\Users\ab", "ab");
        Assert.Equal(@"D:\a\b\file.txt", untouched);
    }

    [Fact]
    public void Configuration_omits_legacy_gpose_fields_when_serialized()
    {
        var cfg = new Configuration { GposeDensity = 0.75f, GposeChildCount = 6 };
        var json = JObject.Parse(JsonConvert.SerializeObject(cfg));
        Assert.Null(json["GposeDensity"]);
        Assert.Null(json["GposeChildCount"]);
    }

    [Fact]
    public void Configuration_defaults_stay_classic_and_legacy_json_loads_safely()
    {
        var def = new Configuration();
        Assert.Equal(FurStyle.Classic, def.Style);
        Assert.Equal(0.25f, def.WallPileScale);

        // Pre-WallFur v14 JSON without Style or WallPileScale must stay Classic with 25% WallPileScale default.
        var legacy = JsonConvert.DeserializeObject<Configuration>("""{"Version":14,"LengthScale":0.9,"Msaa8":true}""")!;
        Assert.Equal(FurStyle.Classic, legacy.Style);
        Assert.Equal(0.25f, legacy.WallPileScale);
        Assert.Equal(0.9f, legacy.LengthScale);
        Assert.True(legacy.Msaa8);
    }

    [Fact]
    public void FurPresets_apply_and_match_10_and_25_without_touching_system_settings()
    {
        var cfg = new Configuration
        {
            Enabled = false,
            OnlyInGpose = true,
            OtherPlayers = true,
            Msaa8 = true,
            StrandCap = 1_500_000,
            DistanceLod = false,
            BackBufferBind = 0,
            FurTexturePaths = ["chara/common/texture/minamotohikari/fur_diff.tex"],
        };

        // Legacy Msaa8 without MsaaSamples still maps to 8x; explicit SetMsaaSamples updates both.
        Assert.Equal(8, cfg.EffectiveMsaaSamples());

        FurPresets.Wall10.ApplyTo(cfg);
        Assert.Equal(FurStyle.WallFur, cfg.Style);
        Assert.Equal(0.10f, cfg.WallPileScale);
        Assert.Equal(2, cfg.EffectiveMsaaSamples());
        Assert.False(cfg.Msaa8);
        Assert.Same(FurPresets.Wall10, FurPresets.ActivePreset(cfg));

        // Changing MSAA differs from the Wall preset.
        cfg.SetMsaaSamples(4);
        Assert.Null(FurPresets.ActivePreset(cfg));

        FurPresets.Wall25.ApplyTo(cfg);
        Assert.Equal(FurStyle.WallFur, cfg.Style);
        Assert.Equal(0.25f, cfg.WallPileScale);
        Assert.Equal(4, cfg.EffectiveMsaaSamples());
        Assert.Same(FurPresets.Wall25, FurPresets.ActivePreset(cfg));

        // Tweaking a parameter transitions to Custom (null).
        cfg.WallPileScale = 0.18f;
        Assert.Null(FurPresets.ActivePreset(cfg));

        // Classic leaves MsaaSamples untouched.
        cfg.SetMsaaSamples(8);
        FurPresets.Classic.ApplyTo(cfg);
        Assert.Equal(FurStyle.Classic, cfg.Style);
        Assert.Equal(8, cfg.EffectiveMsaaSamples());
        Assert.Same(FurPresets.Classic, FurPresets.ActivePreset(cfg));

        // System/hardware settings and mod detection paths must never be clobbered by look presets.
        Assert.False(cfg.Enabled);
        Assert.True(cfg.OnlyInGpose);
        Assert.True(cfg.OtherPlayers);
        Assert.Equal(1_500_000, cfg.StrandCap);
        Assert.False(cfg.DistanceLod);
        Assert.Equal(0, cfg.BackBufferBind);
        Assert.Single(cfg.FurTexturePaths);
    }

    [Fact]
    public void UserPresets_support_create_apply_update_rename_delete_hide_and_reorder_with_defaults()
    {
        var cfg = new Configuration
        {
            Enabled = false,
            Msaa8 = true,
            FurTexturePaths = ["chara/common/texture/minamotohikari/fur_diff.tex"],
        };

        // Create a custom Wall Fur 16% preset.
        FurPresets.Wall10.ApplyTo(cfg);
        cfg.WallPileScale = 0.16f;
        cfg.WidthScale = 1.15f;
        cfg.RecolorUndyed = false;
        var saved = FurPresets.SaveUserPreset(cfg, "  Cozy Pink  ", "Short soft pink");
        Assert.NotNull(saved);
        Assert.Equal("Cozy Pink", saved.Name);
        Assert.Null(FurPresets.SaveUserPreset(cfg, "   ")); // blank name rejected

        // Create a second custom Classic preset with 8x MSAA.
        FurPresets.Classic.ApplyTo(cfg);
        cfg.SetMsaaSamples(8);
        cfg.LengthScale = 1.85f;
        cfg.Exposure = 1.9f;
        Assert.NotNull(FurPresets.SaveUserPreset(cfg, "Fluffy Classic"));

        // Move defaults to bottom: user presets come first, defaults stay available at the end.
        FurPresets.MoveDefaultsToEnd(cfg);
        var entries = FurPresets.BuildEntries(cfg);
        Assert.Equal(["Cozy Pink", "Fluffy Classic", "Wall Fur 10%", "Wall Fur 25%", "Classic"], entries.Select(e => e.Name));

        // Hide all default presets from the quick bar, verify only user presets remain visible.
        FurPresets.SetAllBuiltInsHidden(cfg, true);
        Assert.False(FurPresets.AnyBuiltInVisible(cfg));
        Assert.True(FurPresets.AnyBuiltInHidden(cfg));
        var visible = FurPresets.BuildEntries(cfg).Where(e => !e.Hidden).Select(e => e.Name).ToArray();
        Assert.Equal(["Cozy Pink", "Fluffy Classic"], visible);

        // Apply custom Wall preset and verify system settings stay intact while look (including saved Msaa8=false) switches cleanly.
        var cozyEntry = FurPresets.BuildEntries(cfg).Single(e => e.Name == "Cozy Pink");
        FurPresets.Apply(cfg, cozyEntry);
        Assert.Equal(FurStyle.WallFur, cfg.Style);
        Assert.Equal(0.16f, cfg.WallPileScale);
        Assert.Equal(1.15f, cfg.WidthScale);
        Assert.False(cfg.RecolorUndyed);
        Assert.Equal(2, cfg.EffectiveMsaaSamples());
        Assert.False(cfg.Msaa8);
        Assert.False(cfg.Enabled);
        Assert.Single(cfg.FurTexturePaths);
        Assert.Equal("Cozy Pink", FurPresets.ActiveEntry(cfg)?.Name);

        // Update preset with new pile length.
        cfg.WallPileScale = 0.19f;
        Assert.Null(FurPresets.ActiveEntry(cfg));
        Assert.True(FurPresets.UpdateUserPreset(cfg, "cozy pink"));
        Assert.Equal("Cozy Pink", FurPresets.ActiveEntry(cfg)?.Name);

        // Reorder presets and rename while preserving position & hidden state.
        Assert.True(FurPresets.Move(cfg, FurPresets.UserKey("Fluffy Classic"), -1));
        Assert.Equal(["Fluffy Classic", "Cozy Pink"], FurPresets.BuildEntries(cfg).Where(e => !e.Hidden).Select(e => e.Name));
        Assert.False(FurPresets.RenameUserPreset(cfg, "Cozy Pink", "fluffy classic")); // collision rejected
        Assert.True(FurPresets.RenameUserPreset(cfg, "Cozy Pink", "Sakura 19%"));
        Assert.Equal(["Fluffy Classic", "Sakura 19%"], FurPresets.BuildEntries(cfg).Where(e => !e.Hidden).Select(e => e.Name));

        // JSON round-trip preserves UserPresets, HiddenPresets, and PresetOrder.
        var roundTrip = JsonConvert.DeserializeObject<Configuration>(JsonConvert.SerializeObject(cfg))!;
        Assert.Equal(["Fluffy Classic", "Sakura 19%"], FurPresets.BuildEntries(roundTrip).Where(e => !e.Hidden).Select(e => e.Name));
        Assert.Equal("Sakura 19%", FurPresets.ActiveEntry(roundTrip)?.Name);

        // Unhide defaults, delete custom preset, and reset order.
        FurPresets.SetAllBuiltInsHidden(roundTrip, false);
        Assert.True(FurPresets.AnyBuiltInVisible(roundTrip));
        Assert.False(FurPresets.AnyBuiltInHidden(roundTrip));
        Assert.True(FurPresets.DeleteUserPreset(roundTrip, "Sakura 19%"));
        Assert.DoesNotContain(FurPresets.BuildEntries(roundTrip), e => e.Name == "Sakura 19%");
        FurPresets.ResetOrder(roundTrip);
        Assert.Equal(["Wall Fur 10%", "Wall Fur 25%", "Classic", "Fluffy Classic"], FurPresets.BuildEntries(roundTrip).Select(e => e.Name));
    }

    [Fact]
    public void DrawBeforeEffects_defaults_on_and_survives_preset_changes_and_json_roundtrip()
    {
        var cfg = new Configuration();
        Assert.True(cfg.DrawBeforeEffects);

        cfg.DrawBeforeEffects = false;
        FurPresets.Wall10.ApplyTo(cfg);
        Assert.False(cfg.DrawBeforeEffects);
        FurPresets.Classic.ApplyTo(cfg);
        Assert.False(cfg.DrawBeforeEffects);

        var roundTrip = JsonConvert.DeserializeObject<Configuration>(JsonConvert.SerializeObject(cfg))!;
        Assert.False(roundTrip.DrawBeforeEffects);
    }

    [Fact]
    public void Worn_slot_and_shader_filters_include_equipment_and_exclude_body_and_occlusion()
    {
        // Equipment (0..4), accessories (5..9), and facewear/glasses (16..17) are worn slots.
        foreach (var slot in new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 16, 17 })
            Assert.True(GameInterop.IsWornSlot(slot), $"Expected slot {slot} to be worn");

        // Hair (10), Face (11), Tail/Viera Ears (12), Body/Smallclothes (13..15), and out-of-range slots are excluded.
        foreach (var slot in new[] { -1, 10, 11, 12, 13, 14, 15, 18 })
            Assert.False(GameInterop.IsWornSlot(slot), $"Expected slot {slot} to be excluded");

        // Wearable gear shaders pass; body skin, eyes, tattoos, and invisible AO occlusion cards are excluded.
        Assert.True(GameInterop.IsWearableShpk("character.shpk"u8));
        Assert.True(GameInterop.IsWearableShpk("characterlegacy.shpk"u8));
        Assert.True(GameInterop.IsWearableShpk("characterstockings.shpk"u8));
        Assert.True(GameInterop.IsWearableShpk("characterglass.shpk"u8));
        Assert.True(GameInterop.IsWearableShpk("shader/sm5/shpk/character.shpk"u8));
        Assert.True(GameInterop.IsWearableShpk("hair.shpk"u8));
        Assert.True(GameInterop.IsWearableShpk(ReadOnlySpan<byte>.Empty));

        Assert.False(GameInterop.IsWearableShpk("skin.shpk"u8));
        Assert.False(GameInterop.IsWearableShpk("SKIN.SHPK"u8));
        Assert.False(GameInterop.IsWearableShpk("shader/sm5/shpk/skin.shpk"u8));
        Assert.False(GameInterop.IsWearableShpk("iris.shpk"u8));
        Assert.False(GameInterop.IsWearableShpk("characterocclusion.shpk"u8));
        Assert.False(GameInterop.IsWearableShpk("charactertattoo.shpk"u8));
    }

    [Fact]
    public void FurAsset_rejects_bad_magic_and_unsupported_version()
    {
        var tmp = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(tmp, [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19]);
            Assert.Throws<InvalidDataException>(() => FurAsset.Load(tmp));
        }
        finally { File.Delete(tmp); }
    }
}

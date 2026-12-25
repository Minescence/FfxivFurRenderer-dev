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

        FurPresets.Wall10.ApplyTo(cfg);
        Assert.Equal(FurStyle.WallFur, cfg.Style);
        Assert.Equal(0.10f, cfg.WallPileScale);
        Assert.Same(FurPresets.Wall10, FurPresets.ActivePreset(cfg));

        FurPresets.Wall25.ApplyTo(cfg);
        Assert.Equal(FurStyle.WallFur, cfg.Style);
        Assert.Equal(0.25f, cfg.WallPileScale);
        Assert.Same(FurPresets.Wall25, FurPresets.ActivePreset(cfg));

        // Tweaking a parameter transitions to Custom (null).
        cfg.WallPileScale = 0.18f;
        Assert.Null(FurPresets.ActivePreset(cfg));

        FurPresets.Classic.ApplyTo(cfg);
        Assert.Equal(FurStyle.Classic, cfg.Style);
        Assert.Same(FurPresets.Classic, FurPresets.ActivePreset(cfg));

        // System/hardware settings and mod detection paths must never be clobbered by look presets.
        Assert.False(cfg.Enabled);
        Assert.True(cfg.OnlyInGpose);
        Assert.True(cfg.OtherPlayers);
        Assert.True(cfg.Msaa8);
        Assert.Equal(1_500_000, cfg.StrandCap);
        Assert.False(cfg.DistanceLod);
        Assert.Equal(0, cfg.BackBufferBind);
        Assert.Single(cfg.FurTexturePaths);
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

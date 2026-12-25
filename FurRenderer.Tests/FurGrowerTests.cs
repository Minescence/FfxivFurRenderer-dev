using System.Numerics;
using Xunit;

namespace FurRenderer.Tests;

/// <summary>Clean-clone-safe unit tests for FurGrower (V6 .mdl parsing, strand growth, skinning, welding, border lean, strand cap).</summary>
public sealed class FurGrowerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Grows_4_and_8_influence_v6_models_deterministically(bool eightInfluences)
    {
        var mesh = TestDataBuilder.BuildQuadPatch(material: 0, center: new Vector3(0, 1, 0), width: 0.4f, height: 0.5f, segs: 4, eightInfluences: eightInfluences);
        var mdl = TestDataBuilder.BuildV6Mdl(["j_kosi", "j_sebo_a"], [mesh]);

        var a = FurGrower.Grow(mdl, furMaterials: 1u, enabledAttributes: uint.MaxValue, strandCap: 4_000_000);
        var b = FurGrower.Grow(mdl, furMaterials: 1u, enabledAttributes: uint.MaxValue, strandCap: 4_000_000);

        Assert.NotNull(a);
        Assert.NotNull(b);
        var expected = (int)Math.Round(0.4 * 0.5 * FurGrower.StrandsPerM2);
        Assert.InRange(a.StrandCount, expected - 2, expected + 2);
        Assert.Equal(1f, a.DensityScale, 4);
        Assert.Equal(a.StrandCount, b.StrandCount);
        Assert.Equal(a.Points.Length, a.StrandCount * FurAsset.PointsPerStrand);
        // Deterministic seed: two runs match bit-for-bit.
        Assert.Equal(a.Points, b.Points);
        Assert.Equal(a.Skins, b.Skins);
        // Radius tapers root -> 0 at tip, positions finite, skin weights sum to 1.
        for (var i = 0; i < a.StrandCount; i++)
        {
            var r0 = a.Points[i * 4];
            var r3 = a.Points[i * 4 + 3];
            Assert.True(float.IsFinite(r0.X) && float.IsFinite(r3.Z));
            Assert.True(r0.Radius > 0f);
            Assert.Equal(0f, r3.Radius);
            var s = a.Skins[i];
            var sum = s.W0.X + s.W0.Y + s.W0.Z + s.W0.W + s.W1.X + s.W1.Y + s.W1.Z + s.W1.W;
            Assert.InRange(sum, 0.999f, 1.001f);
        }
    }

    [Fact]
    public void Supports_Half4_positions_and_normals_like_vanilla_models()
    {
        var mesh = TestDataBuilder.BuildQuadPatch(material: 0, center: new Vector3(0, 1, 0), width: 0.25f, height: 0.25f, segs: 2, halfFormat: true);
        var mdl = TestDataBuilder.BuildV6Mdl(["j_kosi"], [mesh]);

        var asset = FurGrower.Grow(mdl, furMaterials: 1u, enabledAttributes: uint.MaxValue, strandCap: 4_000_000);

        Assert.NotNull(asset);
        Assert.True(asset.StrandCount > 8000);
        Assert.All(asset.MeshVertices, v => Assert.InRange(v.Normal.Z, 0.99f, 1.01f));
    }

    [Fact]
    public void Filters_by_furMaterials_and_enabledAttributes()
    {
        var m0 = TestDataBuilder.BuildQuadPatch(material: 0, center: new Vector3(-0.3f, 1, 0), width: 0.2f, height: 0.2f, segs: 1,
            submeshes: [new TestDataBuilder.SubmeshSpec(0, 6, Attributes: 0b01u)]);
        var m1 = TestDataBuilder.BuildQuadPatch(material: 1, center: new Vector3(0.3f, 1, 0), width: 0.2f, height: 0.2f, segs: 1,
            submeshes: [new TestDataBuilder.SubmeshSpec(0, 6, Attributes: 0b10u)]);
        var mdl = TestDataBuilder.BuildV6Mdl(["j_kosi"], [m0, m1]);

        var onlyMat1 = FurGrower.Grow(mdl, furMaterials: 0b10u, enabledAttributes: 0b11u, strandCap: 4_000_000);
        Assert.NotNull(onlyMat1);
        Assert.All(onlyMat1.MeshVertices, v => Assert.True(v.Position.X > 0f));

        var disabledAttr = FurGrower.Grow(mdl, furMaterials: 0b10u, enabledAttributes: 0b01u, strandCap: 4_000_000);
        Assert.Null(disabledAttr);
    }

    [Fact]
    public void StrandCap_thins_proportionally_and_sets_DensityScale()
    {
        // 2 m x 1 m = 2 m2 => ~305,050 strands wanted; cap at 120,000.
        var mesh = TestDataBuilder.BuildQuadPatch(material: 0, center: Vector3.UnitY, width: 2.0f, height: 1.0f, segs: 2);
        var mdl = TestDataBuilder.BuildV6Mdl(["j_kosi"], [mesh]);

        var asset = FurGrower.Grow(mdl, furMaterials: 1u, enabledAttributes: uint.MaxValue, strandCap: 120_000);

        Assert.NotNull(asset);
        Assert.Equal(120_000, asset.StrandCount);
        Assert.InRange(asset.DensityScale, 0.38f, 0.41f);
    }

    [Fact]
    public void SmoothNormals_welds_UV_seams_without_canceling_double_sided_faces()
    {
        // Two co-located vertices with agreeing slightly tilted normals (UV seam) + two opposing back-face vertices (double-sided pants).
        var verts = new List<TestDataBuilder.Vert>
        {
            // Front face (seam split at x=0)
            TestDataBuilder.Vert.Simple(new(-0.1f, 0, 0), Vector3.Normalize(new(-0.2f, 0, 1)), new(0, 0)),
            TestDataBuilder.Vert.Simple(new(0.1f, 0, 0), Vector3.Normalize(new(0.2f, 0, 1)), new(1, 0)),
            TestDataBuilder.Vert.Simple(new(0f, 0.2f, 0), Vector3.Normalize(new(0f, 0.2f, 1)), new(0.5f, 1)),
            // Opposing back face at the exact same positions
            TestDataBuilder.Vert.Simple(new(-0.1f, 0, 0), -Vector3.UnitZ, new(0, 0)),
            TestDataBuilder.Vert.Simple(new(0.1f, 0, 0), -Vector3.UnitZ, new(1, 0)),
            TestDataBuilder.Vert.Simple(new(0f, 0.2f, 0), -Vector3.UnitZ, new(0.5f, 1)),
        };
        var mdl = TestDataBuilder.BuildV6Mdl(["j_kosi"], [new TestDataBuilder.MeshSpec(0, verts, [0, 1, 2, 3, 5, 4])]);

        var asset = FurGrower.Grow(mdl, furMaterials: 1u, enabledAttributes: uint.MaxValue, strandCap: 4_000_000);

        Assert.NotNull(asset);
        // Front vertices keep +Z normal, back vertices keep -Z normal (neither cancels to zero).
        Assert.True(asset.MeshVertices.Any(v => v.Normal.Z > 0.9f));
        Assert.True(asset.MeshVertices.Any(v => v.Normal.Z < -0.9f));
    }

    [Fact]
    public void Border_strands_lean_across_open_edges()
    {
        var mesh = TestDataBuilder.BuildQuadPatch(material: 0, center: Vector3.UnitY, width: 0.30f, height: 0.30f, segs: 4);
        var mdl = TestDataBuilder.BuildV6Mdl(["j_kosi"], [mesh]);

        var asset = FurGrower.Grow(mdl, furMaterials: 1u, enabledAttributes: uint.MaxValue, strandCap: 4_000_000);

        Assert.NotNull(asset);
        // Interior strands stay mostly along +Z; border strands near |x|=0.15 lean significantly sideways.
        double interiorZ = 0, borderZ = 0;
        int interiorN = 0, borderN = 0;
        for (var i = 0; i < asset.StrandCount; i++)
        {
            var root = new Vector3(asset.Points[i * 4].X, asset.Points[i * 4].Y, asset.Points[i * 4].Z);
            var tip = new Vector3(asset.Points[i * 4 + 3].X, asset.Points[i * 4 + 3].Y, asset.Points[i * 4 + 3].Z);
            var dir = Vector3.Normalize(tip - root);
            if (MathF.Abs(root.X) < 0.06f && MathF.Abs(root.Y - 1f) < 0.06f) { interiorZ += dir.Z; interiorN++; }
            else if (MathF.Abs(root.X) > 0.142f) { borderZ += dir.Z; borderN++; }
        }
        Assert.True(interiorN > 100 && borderN > 100);
        Assert.True(interiorZ / interiorN > 0.95, $"Expected interior strands mostly normal (+Z), got {interiorZ / interiorN:F3}");
        Assert.True(borderZ / borderN < 0.65, $"Expected border strands leaning over edge, got {borderZ / borderN:F3}");
    }

    [Fact]
    public void Zero_weight_vertices_fall_back_to_bone_zero_with_weight_one()
    {
        var zero = new byte[8];
        var verts = new List<TestDataBuilder.Vert>
        {
            new(new(0, 0, 0), Vector3.UnitZ, Vector2.Zero, zero, zero),
            new(new(0.2f, 0, 0), Vector3.UnitZ, Vector2.UnitX, zero, zero),
            new(new(0, 0.2f, 0), Vector3.UnitZ, Vector2.UnitY, zero, zero),
        };
        var mdl = TestDataBuilder.BuildV6Mdl(["j_kosi"], [new TestDataBuilder.MeshSpec(0, verts, [0, 1, 2])]);

        var asset = FurGrower.Grow(mdl, furMaterials: 1u, enabledAttributes: uint.MaxValue, strandCap: 4_000_000);

        Assert.NotNull(asset);
        Assert.All(asset.MeshSkins, s => Assert.Equal(1f, s.W0.X, 4));
        Assert.All(asset.Skins, s => Assert.Equal(1f, s.W0.X, 4));
    }

    [Fact]
    public void Rejects_unsupported_model_version()
    {
        var mesh = TestDataBuilder.BuildQuadPatch(material: 0, center: Vector3.UnitY, width: 0.2f, height: 0.2f, segs: 1);
        var bad = TestDataBuilder.BuildV6Mdl(["j_kosi"], [mesh], version: 0x01000005u);
        Assert.Throws<InvalidDataException>(() => FurGrower.Grow(bad, 1u, uint.MaxValue, 4_000_000));
    }
}

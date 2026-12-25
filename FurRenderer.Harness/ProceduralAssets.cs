using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json.Linq;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace FurRenderer.Harness;

internal readonly record struct DyePalette(string Name, Vector3 Material0, Vector3 Material1, bool NoisyDiffuse = false);

/// <summary>
/// Builds valid FFXIV V6 .mdl files in memory (so grown-path tests and the CLI work in a clean clone with zero mod files),
/// discovers local Penumbra models / baked assets / replay captures, and builds realistic GPU material texture sets.
/// </summary>
internal static unsafe class ProceduralAssets
{
    public static readonly Vector3 UndyedPink = new(0.984f, 0.615f, 0.603f);
    public static readonly Vector3 RubyRed = new(0.32f, 0.025f, 0.03f);
    public static readonly Vector3 SoftWhite = new(0.86f, 0.85f, 0.84f);
    public static readonly Vector3 PureBlack = new(0.03f, 0.03f, 0.035f);
    public static readonly Vector3 ReferencePink = new(0.641f, 0.205f, 0.328f);

    public static readonly Dictionary<string, DyePalette> Dyes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["undyed"] = new("undyed", UndyedPink, UndyedPink),
        ["red-white"] = new("red-white", RubyRed, SoftWhite),
        ["red-white-noisy"] = new("red-white-noisy", RubyRed, SoftWhite, NoisyDiffuse: true),
        ["ruby-red"] = new("ruby-red", RubyRed, RubyRed),
        ["black"] = new("black", PureBlack, PureBlack),
        ["white"] = new("white", SoftWhite, SoftWhite),
        ["reference"] = new("reference", ReferencePink, ReferencePink),
    };

    public static DyePalette GetDye(string name)
        => Dyes.TryGetValue(name, out var d) ? d : throw new ArgumentException($"Unknown dye '{name}'. Available: {string.Join(", ", Dyes.Keys)}");

    /// <summary>
    /// Builds a clean-clone-safe V6 .mdl representing a sculpted multi-roll fluffy coat:
    /// - Material 0: puffed cloak torso + open bottom hem + rolled collar + puffed sleeves
    /// - Material 1: two vertical front lapel trims (enabling two-tone red/white dye &amp; distance-trim testing!)
    /// - 8-bone articulated skeleton (torso + collar + left/right sleeves + front/back hem) for realistic sway animation.
    /// </summary>
    public static byte[] BuildProceduralCoatMdl()
    {
        string[] boneNames = ["j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_ude_a_l", "j_ude_a_r", "j_sk_f_a_l", "j_sk_f_a_r"];
        var bodyVerts = new List<MdlVert>();
        var bodyTris = new List<ushort>();
        var trimVerts = new List<MdlVert>();
        var trimTris = new List<ushort>();

        // 1) Main cloak body (open front slit for lapels, open bottom hem for overhang border lean, puffy horizontal rolls).
        AddCloakBody(bodyVerts, bodyTris);
        // 2) Sculpted rolled collar around the neckline (tests whorl/parting/shadow underside).
        AddTorusRoll(bodyVerts, bodyTris, center: new Vector3(0, 1.33f, 0.01f), majorR: 0.16f, minorR: 0.068f, segU: 40, segV: 18, boneA: 3, boneB: 2);
        // 3) Puffed sleeves / cuffs (left and right).
        AddSleeveRoll(bodyVerts, bodyTris, side: -1f, boneShoulder: 4, boneTorso: 2);
        AddSleeveRoll(bodyVerts, bodyTris, side: +1f, boneShoulder: 5, boneTorso: 2);
        // 4) Two vertical front trims (Material 1!) flanking the open front slit, sitting in front of the legs.
        AddFrontTrim(trimVerts, trimTris, side: -1f, boneHem: 6);
        AddFrontTrim(trimVerts, trimTris, side: +1f, boneHem: 7);

        return WriteV6Mdl(boneNames, [
            new MdlMeshSpec(Material: 0, Vertices: bodyVerts, Indices: bodyTris),
            new MdlMeshSpec(Material: 1, Vertices: trimVerts, Indices: trimTris),
        ]);
    }

    private static void AddCloakBody(List<MdlVert> verts, List<ushort> tris)
    {
        const int segU = 48, segV = 30;
        var baseIdx = (ushort)verts.Count;
        // Angle wraps around back/sides, leaving an open front slit (+/- 16 degrees around +Z).
        const float slitHalf = 0.28f;
        for (var iv = 0; iv <= segV; iv++)
        {
            var v = iv / (float)segV; // 0 = hem (y=0.38), 1 = shoulders (y=1.32)
            var y = 0.38f + v * 0.94f;
            var flare = 0.34f - 0.13f * MathF.Pow(v, 0.85f);
            // Horizontal quilted puff rolls (5 distinct soft ridges).
            var puff = 0.032f * MathF.Sin(v * 5f * MathF.PI * 2f) * (0.4f + 0.6f * MathF.Sin(v * MathF.PI));
            var r = flare + puff;
            var drdv = -0.13f * 0.85f * MathF.Pow(MathF.Max(v, 1e-3f), -0.15f)
                       + 0.032f * 5f * MathF.PI * 2f * MathF.Cos(v * 5f * MathF.PI * 2f) * (0.4f + 0.6f * MathF.Sin(v * MathF.PI));
            for (var iu = 0; iu <= segU; iu++)
            {
                var u = iu / (float)segU;
                var theta = slitHalf + u * (2f * MathF.PI - 2f * slitHalf); // 0 = +Z front
                var sx = MathF.Sin(theta);
                var cz = MathF.Cos(theta);
                // Slightly wider side-to-side than front-to-back like a real coat.
                var x = sx * r * 1.12f;
                var z = cz * r * 0.92f;
                var tangentU = Vector3.Normalize(new Vector3(cz * 1.12f, 0, -sx * 0.92f));
                var tangentV = Vector3.Normalize(new Vector3(sx * drdv * 1.12f, 0.94f, cz * drdv * 0.92f));
                var n = Vector3.Normalize(Vector3.Cross(tangentV, tangentU));
                if (Vector3.Dot(n, new Vector3(sx, 0, cz)) < 0) n = -n;

                // Smooth bone weights across torso & hem bones.
                byte b0, b1;
                float w0;
                if (v < 0.38f)
                {
                    b0 = sx < 0 ? (byte)6 : (byte)7;
                    b1 = 0;
                    w0 = 1f - v / 0.38f;
                }
                else if (v < 0.72f)
                {
                    b0 = 1; b1 = 2;
                    w0 = 1f - (v - 0.38f) / 0.34f;
                }
                else
                {
                    b0 = 2; b1 = 3;
                    w0 = 1f - (v - 0.72f) / 0.28f;
                }
                verts.Add(MdlVert.TwoBone(new Vector3(x, y, z), n, new Vector2(u * 2f, v * 2f), b0, w0, b1, 1f - w0));
            }
        }
        var stride = segU + 1;
        for (var iv = 0; iv < segV; iv++)
            for (var iu = 0; iu < segU; iu++)
            {
                var a = (ushort)(baseIdx + iv * stride + iu);
                var b = (ushort)(a + 1);
                var c = (ushort)(a + stride);
                var d = (ushort)(c + 1);
                tris.AddRange([a, b, d, a, d, c]);
            }
    }

    private static void AddTorusRoll(List<MdlVert> verts, List<ushort> tris, Vector3 center, float majorR, float minorR, int segU, int segV, byte boneA, byte boneB)
    {
        var baseIdx = (ushort)verts.Count;
        for (var iv = 0; iv <= segV; iv++)
        {
            var phi = iv / (float)segV * 2f * MathF.PI;
            var cp = MathF.Cos(phi);
            var sp = MathF.Sin(phi);
            for (var iu = 0; iu <= segU; iu++)
            {
                var theta = iu / (float)segU * 2f * MathF.PI;
                var ct = MathF.Cos(theta);
                var st = MathF.Sin(theta);
                var rad = majorR + minorR * cp;
                var pos = center + new Vector3(st * rad * 1.15f, sp * minorR, ct * rad * 0.95f);
                var n = Vector3.Normalize(new Vector3(st * cp, sp, ct * cp));
                verts.Add(MdlVert.TwoBone(pos, n, new Vector2(iu / (float)segU * 2f, iv / (float)segV), boneA, 0.75f, boneB, 0.25f));
            }
        }
        var stride = segU + 1;
        for (var iv = 0; iv < segV; iv++)
            for (var iu = 0; iu < segU; iu++)
            {
                var a = (ushort)(baseIdx + iv * stride + iu);
                var b = (ushort)(a + 1);
                var c = (ushort)(a + stride);
                var d = (ushort)(c + 1);
                tris.AddRange([a, c, d, a, d, b]);
            }
    }

    private static void AddSleeveRoll(List<MdlVert> verts, List<ushort> tris, float side, byte boneShoulder, byte boneTorso)
    {
        const int segU = 22, segV = 16;
        var baseIdx = (ushort)verts.Count;
        var p0 = new Vector3(side * 0.22f, 1.24f, -0.02f);
        var p1 = new Vector3(side * 0.42f, 0.84f, 0.08f);
        var axis = Vector3.Normalize(p1 - p0);
        var right = Vector3.Normalize(Vector3.Cross(axis, Vector3.UnitZ));
        var fwd = Vector3.Cross(right, axis);
        for (var iv = 0; iv <= segV; iv++)
        {
            var v = iv / (float)segV;
            var c = Vector3.Lerp(p0, p1, v);
            var r = 0.095f + 0.03f * MathF.Sin(v * MathF.PI) + 0.015f * MathF.Sin(v * 3f * MathF.PI * 2f);
            for (var iu = 0; iu <= segU; iu++)
            {
                var a = iu / (float)segU * 2f * MathF.PI;
                var radial = right * MathF.Cos(a) + fwd * MathF.Sin(a);
                var pos = c + radial * r;
                var w = Math.Clamp(v * 1.2f, 0f, 1f);
                verts.Add(MdlVert.TwoBone(pos, Vector3.Normalize(radial), new Vector2(iu / (float)segU, v), boneShoulder, w, boneTorso, 1f - w));
            }
        }
        var stride = segU + 1;
        for (var iv = 0; iv < segV; iv++)
            for (var iu = 0; iu < segU; iu++)
            {
                var a = (ushort)(baseIdx + iv * stride + iu);
                var b = (ushort)(a + 1);
                var c = (ushort)(a + stride);
                var d = (ushort)(c + 1);
                tris.AddRange([a, b, d, a, d, c]);
            }
    }

    private static void AddFrontTrim(List<MdlVert> verts, List<ushort> tris, float side, byte boneHem)
    {
        const int segU = 20, segV = 26;
        var baseIdx = (ushort)verts.Count;
        for (var iv = 0; iv <= segV; iv++)
        {
            var v = iv / (float)segV; // 0 = hem, 1 = collar
            var y = 0.39f + v * 0.92f;
            var flare = 0.34f - 0.13f * MathF.Pow(v, 0.85f);
            var center = new Vector3(side * (0.075f + 0.04f * (1f - v)), y, flare * 0.95f + 0.03f);
            var r = 0.056f + 0.008f * MathF.Sin(v * 4f * MathF.PI * 2f);
            byte b0 = v < 0.45f ? boneHem : v < 0.78f ? (byte)1 : (byte)2;
            byte b1 = v < 0.45f ? (byte)0 : (byte)3;
            var w0 = v < 0.45f ? 1f - v / 0.45f : 0.7f;
            for (var iu = 0; iu <= segU; iu++)
            {
                var a = iu / (float)segU * 2f * MathF.PI;
                var n = Vector3.Normalize(new Vector3(MathF.Cos(a), 0, MathF.Sin(a)));
                var pos = center + n * r;
                verts.Add(MdlVert.TwoBone(pos, n, new Vector2(iu / (float)segU, v * 2f), b0, w0, b1, 1f - w0));
            }
        }
        var stride = segU + 1;
        for (var iv = 0; iv < segV; iv++)
            for (var iu = 0; iu < segU; iu++)
            {
                var a = (ushort)(baseIdx + iv * stride + iu);
                var b = (ushort)(a + 1);
                var c = (ushort)(a + stride);
                var d = (ushort)(c + 1);
                tris.AddRange([a, b, d, a, d, c]);
            }
    }

    internal readonly record struct MdlVert(Vector3 Pos, Vector3 Normal, Vector2 Uv, byte B0, byte B1, byte B2, byte B3, byte W0, byte W1, byte W2, byte W3)
    {
        public static MdlVert TwoBone(Vector3 p, Vector3 n, Vector2 uv, byte b0, float w0, byte b1, float w1)
        {
            var bw0 = (byte)Math.Clamp((int)MathF.Round(w0 * 255f), 0, 255);
            var bw1 = (byte)(255 - bw0);
            return new MdlVert(p, n, uv, b0, b1, 0, 0, bw0, bw1, 0, 0);
        }
    }

    internal readonly record struct MdlMeshSpec(int Material, List<MdlVert> Vertices, List<ushort> Indices);

    /// <summary>Serializes a valid FFXIV V6 .mdl file readable by <see cref="FurGrower.Grow"/>.</summary>
    internal static byte[] WriteV6Mdl(string[] boneNames, MdlMeshSpec[] meshes)
    {
        // Build string table (material names + bone names).
        var strMs = new MemoryStream();
        var boneOffsets = new int[boneNames.Length];
        for (var i = 0; i < boneNames.Length; i++)
        {
            boneOffsets[i] = (int)strMs.Length;
            strMs.Write(Encoding.UTF8.GetBytes(boneNames[i]));
            strMs.WriteByte(0);
        }
        while (strMs.Length % 4 != 0) strMs.WriteByte(0);
        var strings = strMs.ToArray();

        // Build vertex and index streams (Single3 pos + Single3 normal + Single2 uv + UByte4 weights + UByte4 indices = 40 B/vert).
        const byte stride = 40;
        var vertMs = new MemoryStream();
        var idxMs = new MemoryStream();
        var meshVertOffsets = new uint[meshes.Length];
        var meshIdxStarts = new int[meshes.Length];
        using (var vw = new BinaryWriter(vertMs, Encoding.UTF8, leaveOpen: true))
        using (var iw = new BinaryWriter(idxMs, Encoding.UTF8, leaveOpen: true))
        {
            for (var m = 0; m < meshes.Length; m++)
            {
                meshVertOffsets[m] = (uint)vertMs.Length;
                foreach (var v in meshes[m].Vertices)
                {
                    vw.Write(v.Pos.X); vw.Write(v.Pos.Y); vw.Write(v.Pos.Z);
                    vw.Write(v.Normal.X); vw.Write(v.Normal.Y); vw.Write(v.Normal.Z);
                    vw.Write(v.Uv.X); vw.Write(v.Uv.Y);
                    vw.Write(v.W0); vw.Write(v.W1); vw.Write(v.W2); vw.Write(v.W3);
                    vw.Write(v.B0); vw.Write(v.B1); vw.Write(v.B2); vw.Write(v.B3);
                }
                meshIdxStarts[m] = (int)(idxMs.Length / 2);
                foreach (var idx in meshes[m].Indices) iw.Write(idx);
            }
        }
        var vertBytes = vertMs.ToArray();
        var idxBytes = idxMs.ToArray();

        // Build body after the 68-byte header + declarations.
        var bodyMs = new MemoryStream();
        using (var bw = new BinaryWriter(bodyMs, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(0u); // string count / pad
            bw.Write(strings.Length);
            bw.Write(strings);
            bw.Write(0u); // unknown
            var matCount = (ushort)(meshes.Max(m => m.Material) + 1);
            bw.Write((ushort)meshes.Length); // meshCount
            bw.Write((ushort)0);             // attributeCount
            bw.Write((ushort)0);             // submeshCount
            bw.Write(matCount);              // materialCount
            bw.Write((ushort)boneNames.Length); // boneCount
            bw.Write((ushort)1);             // boneTableCount
            bw.Write(new byte[8]);           // skip 6 + 2
            bw.Write((ushort)0);             // elementIdCount
            bw.Write((byte)0);               // terrainShadowMeshCount
            bw.Write((byte)0);               // flags2
            bw.Write(new byte[10]);          // skip 8 + 2
            bw.Write((ushort)0);             // terrainShadowSubmeshCount
            bw.Write(new byte[16]);          // skip 4 + 2 + 10
            // LOD 0 header: firstMesh, lodMeshCount, then 56 + 2*60 bytes for remaining LODs.
            bw.Write((ushort)0);
            bw.Write((ushort)meshes.Length);
            bw.Write(new byte[56 + 2 * 60]);
            // Meshes (36 bytes each).
            for (var m = 0; m < meshes.Length; m++)
            {
                bw.Write((ushort)meshes[m].Vertices.Count);
                bw.Write((ushort)0);
                bw.Write(meshes[m].Indices.Count);
                bw.Write((ushort)meshes[m].Material);
                bw.Write((ushort)0); // subStart
                bw.Write((ushort)0); // subCount
                bw.Write((ushort)0); // boneTable
                bw.Write(meshIdxStarts[m]);
                bw.Write(meshVertOffsets[m]); bw.Write(0u); bw.Write(0u);
                bw.Write(stride); bw.Write((byte)0); bw.Write((byte)0);
                bw.Write((byte)0);
            }
            // Material name offsets (unused by FurGrower).
            for (var i = 0; i < matCount; i++) bw.Write(0);
            // Bone name offsets.
            foreach (var off in boneOffsets) bw.Write(off);
            // Bone table 0: header (u16 offsetInU32 = 1, u16 count) + u16[count].
            bw.Write((ushort)1);
            bw.Write((ushort)boneNames.Length);
            for (ushort b = 0; b < boneNames.Length; b++) bw.Write(b);
            while (bodyMs.Length % 4 != 0) bw.Write((byte)0);
        }
        var body = bodyMs.ToArray();

        // Full file: 68-byte header + declarations (meshes.Length * 17 * 8) + body + vertex buffer + index buffer.
        var declBytes = meshes.Length * 17 * 8;
        var vertexStart = (uint)(68 + declBytes + body.Length);
        var indexStart = vertexStart + (uint)vertBytes.Length;

        var fileMs = new MemoryStream();
        using (var fw = new BinaryWriter(fileMs, Encoding.UTF8, leaveOpen: true))
        {
            fw.Write(0x01000006u);         // version
            fw.Write(new byte[8]);         // skip 8
            fw.Write((ushort)meshes.Length); // declarationCount
            fw.Write((ushort)0);           // skip 2
            fw.Write(vertexStart);
            fw.Write(new byte[8]);         // skip 8
            fw.Write(indexStart);
            fw.Write(new byte[8 + 24 + 4]); // skip 36
            for (var m = 0; m < meshes.Length; m++)
            {
                void Elem(byte stream, byte off, byte type, byte usage) { fw.Write(stream); fw.Write(off); fw.Write(type); fw.Write(usage); fw.Write((byte)0); fw.Write(new byte[3]); }
                Elem(0, 0, 2, 0);   // Position: Single3
                Elem(0, 12, 2, 3);  // Normal: Single3
                Elem(0, 24, 1, 4);  // UV0: Single2
                Elem(0, 32, 8, 1);  // BlendWeights: NByte4 (4 influences)
                Elem(0, 36, 5, 2);  // BlendIndices: UByte4 (4 influences)
                Elem(255, 0, 0, 0); // terminator
                for (var e = 6; e < 17; e++) fw.Write(new byte[8]);
            }
            fw.Write(body);
            fw.Write(vertBytes);
            fw.Write(idxBytes);
        }
        return fileMs.ToArray();
    }

    /// <summary>Creates GPU material SRVs (ColorTable, IndexMap, DiffuseMap) for 2 materials using the given dye palette.</summary>
    public static (nint[] Textures, List<nint> OwnedCom) CreateMaterialTextures(Gpu gpu, DyePalette dye)
    {
        var owned = new List<nint>();
        T* Keep<T>(T* p) where T : unmanaged { owned.Add((nint)p); return p; }

        ID3D11ShaderResourceView* MakeTable(Vector3 row0)
        {
            var table = new Half[8 * 32 * 4];
            for (var i = 0; i < table.Length; i++) table[i] = (Half)(i % 4 == 3 ? 1f : 0.5f);
            (table[0], table[1], table[2], table[3]) = ((Half)row0.X, (Half)row0.Y, (Half)row0.Z, (Half)1f);
            var bytes = new byte[table.Length * 2];
            Buffer.BlockCopy(table.Select(BitConverter.HalfToUInt16Bits).ToArray(), 0, bytes, 0, bytes.Length);
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = 8, Height = 32, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT_R16G16B16A16_FLOAT,
                BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE,
            };
            fixed (byte* p = bytes)
            {
                var tex = Keep(gpu.Texture(desc, [new D3D11_SUBRESOURCE_DATA { pSysMem = p, SysMemPitch = 8 * 8 }]));
                return Keep(gpu.View(tex, desc.Format));
            }
        }

        // Index map selecting row 0 across the entire surface (BGRA: R=0 -> pair 0, G=255 -> blend=1-1=0 -> 100% row 0).
        var indexBytes = new byte[64 * 64 * 4];
        for (var i = 0; i < indexBytes.Length; i += 4) (indexBytes[i], indexBytes[i + 1], indexBytes[i + 2], indexBytes[i + 3]) = (0, 255, 0, 255);
        ID3D11ShaderResourceView* indexView;
        fixed (byte* p = indexBytes)
        {
            var tex = Keep(gpu.Texture(new D3D11_TEXTURE2D_DESC
            {
                Width = 64, Height = 64, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE,
            }, [new D3D11_SUBRESOURCE_DATA { pSysMem = p, SysMemPitch = 64 * 4 }]));
            indexView = Keep(gpu.View(tex, DXGI_FORMAT_B8G8R8A8_UNORM));
        }

        // Diffuse map (512x512 with full mip chain). Noisy variant stresses per-texel diffuse noise filtering.
        const int size = 512;
        var diffTex = Keep(gpu.Texture(new D3D11_TEXTURE2D_DESC
        {
            Width = size, Height = size, MipLevels = 0, ArraySize = 1, Format = DXGI_FORMAT_R8G8B8A8_UNORM,
            BindFlags = (uint)(D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET),
            MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_GENERATE_MIPS,
        }));
        var diffView = Keep(gpu.View(diffTex, DXGI_FORMAT_R8G8B8A8_UNORM));
        var diffPixels = new byte[size * size * 4];
        var rng = new Random(1337);
        for (var i = 0; i < diffPixels.Length; i += 4)
        {
            var v = dye.NoisyDiffuse ? (byte)rng.Next(150, 255) : (byte)255;
            (diffPixels[i], diffPixels[i + 1], diffPixels[i + 2], diffPixels[i + 3]) = (v, v, v, 255);
        }
        fixed (byte* p = diffPixels) gpu.Context->UpdateSubresource((ID3D11Resource*)diffTex, 0, null, p, size * 4, 0);
        gpu.Context->GenerateMips(diffView);

        var t0 = MakeTable(dye.Material0);
        var t1 = MakeTable(dye.Material1);
        var textures = new nint[Renderer.MaterialTextures];
        // Material 0
        textures[0] = (nint)t0;
        textures[Renderer.MaxMaterials] = (nint)indexView;
        textures[2 * Renderer.MaxMaterials] = (nint)diffView;
        // Material 1
        textures[1] = (nint)t1;
        textures[Renderer.MaxMaterials + 1] = (nint)indexView;
        textures[2 * Renderer.MaxMaterials + 1] = (nint)diffView;
        return (textures, owned);
    }

    public static string? FindUp(string relative)
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
                if (Directory.Exists(Path.Combine(dir.FullName, relative)) || File.Exists(Path.Combine(dir.FullName, relative)))
                    return Path.Combine(dir.FullName, relative);
        return null;
    }

    /// <summary>Finds a local coat .mdl (via FUR_COAT_MDL, discovered replay captures, or FUR_PENUMBRA_DIR) for grown-path offline runs, or null in a clean clone.</summary>
    public static (string Path, uint FurMaterials, uint EnabledAttributes)? FindLocalCoatMdl()
    {
        if (Environment.GetEnvironmentVariable("FUR_COAT_MDL") is { Length: > 0 } envMdl && File.Exists(envMdl))
        {
            var mats = 0b11u;
            if (Environment.GetEnvironmentVariable("FUR_COAT_MATS") is { Length: > 0 } raw)
                uint.TryParse(raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? raw[2..] : raw,
                    raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? NumberStyles.HexNumber : NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out mats);
            return (envMdl, mats, uint.MaxValue);
        }

        var replayRoot = Environment.GetEnvironmentVariable("FUR_REPLAY_DIR") is { Length: > 0 } r ? r : FindUp(Path.Combine("data", "fur-replay"));
        (string Path, uint FurMats, uint Attrs)? fallbackCapture = null;
        foreach (var (_, capDir) in DiscoverCaptures(replayRoot))
        {
            try
            {
                var doc = JObject.Parse(File.ReadAllText(Path.Combine(capDir, "replay.json")));
                if (doc["draws"] is not JArray items) continue;
                foreach (var item in items.OfType<JObject>())
                {
                    if (!string.IsNullOrEmpty(item.Value<string>("asset"))) continue;
                    var furMats = item.Value<uint?>("furMaterials") ?? 0u;
                    if (furMats == 0) continue;
                    var attrs = item.Value<uint?>("enabledAttributes") ?? uint.MaxValue;
                    var modelFile = item.Value<string>("modelFile");
                    var modelPath = item.Value<string>("model");
                    var candidate = !string.IsNullOrEmpty(modelFile) && File.Exists(Path.Combine(capDir, modelFile))
                        ? Path.Combine(capDir, modelFile)
                        : (!string.IsNullOrEmpty(modelPath) && File.Exists(modelPath) ? modelPath : null);
                    if (candidate == null) continue;
                    if (BitOperations.PopCount(furMats) >= 2 || (modelPath?.EndsWith("_ril.mdl", StringComparison.OrdinalIgnoreCase) ?? false))
                        return (candidate, furMats, attrs);
                    fallbackCapture ??= (candidate, furMats, attrs);
                }
            }
            catch { }
        }
        if (fallbackCapture != null) return fallbackCapture;

        if (Environment.GetEnvironmentVariable("FUR_PENUMBRA_DIR") is { Length: > 0 } penDir && Directory.Exists(penDir))
        {
            try
            {
                var hit = Directory.EnumerateFiles(penDir, "c0201a0122_ril.mdl", SearchOption.AllDirectories)
                    .OrderByDescending(p => p.Contains("fur plugin", StringComparison.OrdinalIgnoreCase))
                    .FirstOrDefault();
                if (hit != null) return (hit, 0b11u, uint.MaxValue);
            }
            catch { }
        }
        return null;
    }

    public static string? FindBakedCoatAsset()
    {
        if (FindUp(Path.Combine("FurRenderer", "Assets", "coat_ril_m.furasset")) is { } p) return p;
        return null;
    }

    /// <summary>Discovers all replay.json folders under data/fur-replay (both captures/* and top-level diagnostic captures like rain15-*).</summary>
    public static Dictionary<string, string> DiscoverCaptures(string? replayRoot)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (replayRoot == null || !Directory.Exists(replayRoot)) return found;
        var capturesDir = Path.Combine(replayRoot, "captures");
        if (Directory.Exists(capturesDir))
            foreach (var dir in Directory.GetDirectories(capturesDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                if (File.Exists(Path.Combine(dir, "replay.json"))) found[Path.GetFileName(dir)] = dir;
        foreach (var dir in Directory.GetDirectories(replayRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            if (File.Exists(Path.Combine(dir, "replay.json"))) found.TryAdd(Path.GetFileName(dir), dir);
        return found;
    }

    public static Dictionary<string, string> DiscoverPresets(string? replayRoot)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (replayRoot == null) return found;
        var presetsDir = Path.Combine(replayRoot, "presets");
        if (!Directory.Exists(presetsDir)) return found;
        foreach (var file in Directory.GetFiles(presetsDir, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            found[Path.GetFileNameWithoutExtension(file)] = file;
        return found;
    }
}

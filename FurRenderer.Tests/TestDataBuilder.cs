using System.Numerics;
using System.Text;

namespace FurRenderer.Tests;

/// <summary>
/// Builds minimal valid FFXIV V6 .mdl files, human.pbd deformer files, and .furasset binaries in memory so every automated
/// test runs deterministically in a clean clone with zero external game or mod files.
/// </summary>
internal static class TestDataBuilder
{
    internal readonly record struct Vert(Vector3 Pos, Vector3 Normal, Vector2 Uv, byte[] Bones, byte[] Weights)
    {
        public static Vert Simple(Vector3 pos, Vector3 normal, Vector2 uv, byte b0 = 0, byte w0 = 255, byte b1 = 0, byte w1 = 0)
            => new(pos, normal, uv, [b0, b1, 0, 0, 0, 0, 0, 0], [w0, w1, 0, 0, 0, 0, 0, 0]);
    }

    internal readonly record struct SubmeshSpec(int Offset, int Count, uint Attributes);

    internal readonly record struct MeshSpec(
        int Material,
        List<Vert> Vertices,
        List<ushort> Indices,
        List<SubmeshSpec>? Submeshes = null,
        bool EightInfluences = false,
        bool HalfPositionsAndNormals = false,
        bool IncludeUv = true);

    /// <summary>Serializes a valid FFXIV V6 .mdl readable by <see cref="FurGrower.Grow"/>.</summary>
    public static byte[] BuildV6Mdl(string[] boneNames, MeshSpec[] meshes, uint version = 0x01000006u)
    {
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

        var vertMs = new MemoryStream();
        var idxMs = new MemoryStream();
        var meshVertOffsets = new uint[meshes.Length];
        var meshStrides = new byte[meshes.Length];
        var meshIdxStarts = new int[meshes.Length];
        var submeshes = new List<SubmeshSpec>();
        var meshSubStart = new ushort[meshes.Length];
        var meshSubCount = new ushort[meshes.Length];

        using (var vw = new BinaryWriter(vertMs, Encoding.UTF8, leaveOpen: true))
        using (var iw = new BinaryWriter(idxMs, Encoding.UTF8, leaveOpen: true))
        {
            for (var m = 0; m < meshes.Length; m++)
            {
                var spec = meshes[m];
                meshVertOffsets[m] = (uint)vertMs.Length;
                var startLen = vertMs.Length;
                foreach (var v in spec.Vertices)
                {
                    if (spec.HalfPositionsAndNormals)
                    {
                        vw.Write(BitConverter.HalfToUInt16Bits((Half)v.Pos.X));
                        vw.Write(BitConverter.HalfToUInt16Bits((Half)v.Pos.Y));
                        vw.Write(BitConverter.HalfToUInt16Bits((Half)v.Pos.Z));
                        vw.Write(BitConverter.HalfToUInt16Bits((Half)1f));
                        vw.Write(BitConverter.HalfToUInt16Bits((Half)v.Normal.X));
                        vw.Write(BitConverter.HalfToUInt16Bits((Half)v.Normal.Y));
                        vw.Write(BitConverter.HalfToUInt16Bits((Half)v.Normal.Z));
                        vw.Write(BitConverter.HalfToUInt16Bits((Half)0f));
                    }
                    else
                    {
                        vw.Write(v.Pos.X); vw.Write(v.Pos.Y); vw.Write(v.Pos.Z);
                        vw.Write(v.Normal.X); vw.Write(v.Normal.Y); vw.Write(v.Normal.Z);
                    }
                    if (spec.IncludeUv)
                    {
                        vw.Write(v.Uv.X); vw.Write(v.Uv.Y);
                    }
                    var inf = spec.EightInfluences ? 8 : 4;
                    for (var k = 0; k < inf; k++) vw.Write(k < v.Weights.Length ? v.Weights[k] : (byte)0);
                    for (var k = 0; k < inf; k++) vw.Write(k < v.Bones.Length ? v.Bones[k] : (byte)0);
                }
                meshStrides[m] = (byte)(spec.Vertices.Count > 0 ? (vertMs.Length - startLen) / spec.Vertices.Count : 0);
                meshIdxStarts[m] = (int)(idxMs.Length / 2);
                foreach (var idx in spec.Indices) iw.Write(idx);
                meshSubStart[m] = (ushort)submeshes.Count;
                if (spec.Submeshes is { Count: > 0 } subs)
                {
                    meshSubCount[m] = (ushort)subs.Count;
                    foreach (var s in subs) submeshes.Add(s with { Offset = meshIdxStarts[m] + s.Offset });
                }
            }
        }
        var vertBytes = vertMs.ToArray();
        var idxBytes = idxMs.ToArray();

        var bodyMs = new MemoryStream();
        using (var bw = new BinaryWriter(bodyMs, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(0u);
            bw.Write(strings.Length);
            bw.Write(strings);
            bw.Write(0u);
            var matCount = (ushort)(meshes.Max(m => m.Material) + 1);
            bw.Write((ushort)meshes.Length);
            bw.Write((ushort)0); // attributeCount
            bw.Write((ushort)submeshes.Count);
            bw.Write(matCount);
            bw.Write((ushort)boneNames.Length);
            bw.Write((ushort)1); // boneTableCount
            bw.Write(new byte[8]);
            bw.Write((ushort)0); // elementIdCount
            bw.Write((byte)0);   // terrainShadowMeshCount
            bw.Write((byte)0);   // flags2
            bw.Write(new byte[10]);
            bw.Write((ushort)0); // terrainShadowSubmeshCount
            bw.Write(new byte[16]);
            bw.Write((ushort)0);
            bw.Write((ushort)meshes.Length);
            bw.Write(new byte[56 + 2 * 60]);
            for (var m = 0; m < meshes.Length; m++)
            {
                bw.Write((ushort)meshes[m].Vertices.Count);
                bw.Write((ushort)0);
                bw.Write(meshes[m].Indices.Count);
                bw.Write((ushort)meshes[m].Material);
                bw.Write(meshSubStart[m]);
                bw.Write(meshSubCount[m]);
                bw.Write((ushort)0); // boneTable
                bw.Write(meshIdxStarts[m]);
                bw.Write(meshVertOffsets[m]); bw.Write(0u); bw.Write(0u);
                bw.Write(meshStrides[m]); bw.Write((byte)0); bw.Write((byte)0);
                bw.Write((byte)0);
            }
            foreach (var sub in submeshes)
            {
                bw.Write(sub.Offset);
                bw.Write(sub.Count);
                bw.Write(sub.Attributes);
                bw.Write(0u);
            }
            for (var i = 0; i < matCount; i++) bw.Write(0);
            foreach (var off in boneOffsets) bw.Write(off);
            bw.Write((ushort)1);
            bw.Write((ushort)boneNames.Length);
            for (ushort b = 0; b < boneNames.Length; b++) bw.Write(b);
            while (bodyMs.Length % 4 != 0) bw.Write((byte)0);
        }
        var body = bodyMs.ToArray();

        var declBytes = meshes.Length * 17 * 8;
        var vertexStart = (uint)(68 + declBytes + body.Length);
        var indexStart = vertexStart + (uint)vertBytes.Length;

        var fileMs = new MemoryStream();
        using (var fw = new BinaryWriter(fileMs, Encoding.UTF8, leaveOpen: true))
        {
            fw.Write(version);
            fw.Write(new byte[8]);
            fw.Write((ushort)meshes.Length);
            fw.Write((ushort)0);
            fw.Write(vertexStart);
            fw.Write(new byte[8]);
            fw.Write(indexStart);
            fw.Write(new byte[36]);
            for (var m = 0; m < meshes.Length; m++)
            {
                var spec = meshes[m];
                byte off = 0;
                var emitted = 0;
                void Elem(byte type, byte usage, byte size)
                {
                    fw.Write((byte)0); fw.Write(off); fw.Write(type); fw.Write(usage); fw.Write((byte)0); fw.Write(new byte[3]);
                    off += size; emitted++;
                }
                if (spec.HalfPositionsAndNormals)
                {
                    Elem(14, 0, 8); // Half4 position
                    Elem(14, 3, 8); // Half4 normal
                }
                else
                {
                    Elem(2, 0, 12); // Single3 position
                    Elem(2, 3, 12); // Single3 normal
                }
                if (spec.IncludeUv) Elem(1, 4, 8); // Single2 UV0
                if (spec.EightInfluences)
                {
                    Elem(17, 1, 8); // 8-byte weights
                    Elem(17, 2, 8); // 8-byte indices
                }
                else
                {
                    Elem(8, 1, 4); // NByte4 weights
                    Elem(5, 2, 4); // UByte4 indices
                }
                fw.Write((byte)255); fw.Write(new byte[7]); emitted++;
                for (var e = emitted; e < 17; e++) fw.Write(new byte[8]);
            }
            fw.Write(body);
            fw.Write(vertBytes);
            fw.Write(idxBytes);
        }
        return fileMs.ToArray();
    }

    /// <summary>Builds a flat quad patch of size (width x height) at the given center facing +Z.</summary>
    public static MeshSpec BuildQuadPatch(int material, Vector3 center, float width, float height, int segs = 2,
        bool eightInfluences = false, bool halfFormat = false, List<SubmeshSpec>? submeshes = null)
    {
        var verts = new List<Vert>();
        var indices = new List<ushort>();
        for (var iy = 0; iy <= segs; iy++)
            for (var ix = 0; ix <= segs; ix++)
            {
                float u = ix / (float)segs, v = iy / (float)segs;
                var pos = center + new Vector3((u - 0.5f) * width, (v - 0.5f) * height, 0);
                verts.Add(Vert.Simple(pos, Vector3.UnitZ, new Vector2(u, v)));
            }
        var stride = segs + 1;
        for (var iy = 0; iy < segs; iy++)
            for (var ix = 0; ix < segs; ix++)
            {
                var a = (ushort)(iy * stride + ix);
                indices.AddRange([a, (ushort)(a + 1), (ushort)(a + stride + 1), a, (ushort)(a + stride + 1), (ushort)(a + stride)]);
            }
        return new MeshSpec(material, verts, indices, submeshes, eightInfluences, halfFormat);
    }

    /// <summary>Builds a valid human.pbd binary for testing RaceDeformer chain walks and cycle protection.</summary>
    public static byte[] BuildPbd((ushort Id, ushort ParentIndex, Dictionary<string, Matrix4x4> Bones)[] entries)
    {
        var count = entries.Length;
        var deformerStart = 4 + count * 12 + count * 8;
        var deformerChunks = new List<byte[]>();
        var offsets = new int[count];
        var cursor = deformerStart;
        for (var i = 0; i < count; i++)
        {
            var bones = entries[i].Bones;
            if (bones.Count == 0) { offsets[i] = 0; continue; }
            offsets[i] = cursor;
            var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                var list = bones.ToList();
                var pad = (list.Count & 1) * 2;
                var matStart = 4 + list.Count * 2 + pad;
                var nameStart = matStart + list.Count * 48;
                var nameCursor = nameStart;
                var nameBytes = new List<byte[]>();
                w.Write(list.Count);
                foreach (var (name, _) in list)
                {
                    w.Write((ushort)nameCursor);
                    var b = Encoding.UTF8.GetBytes(name + "\0");
                    nameBytes.Add(b);
                    nameCursor += b.Length;
                }
                if (pad > 0) w.Write((ushort)0);
                foreach (var (_, m) in list)
                {
                    // Stored row-major for column vectors: m0..m3 = row0 (M11,M21,M31,M41), etc.
                    w.Write(m.M11); w.Write(m.M21); w.Write(m.M31); w.Write(m.M41);
                    w.Write(m.M12); w.Write(m.M22); w.Write(m.M32); w.Write(m.M42);
                    w.Write(m.M13); w.Write(m.M23); w.Write(m.M33); w.Write(m.M43);
                }
                foreach (var nb in nameBytes) w.Write(nb);
                while (ms.Length % 4 != 0) w.Write((byte)0);
            }
            var bytes = ms.ToArray();
            deformerChunks.Add(bytes);
            cursor += bytes.Length;
        }

        var outMs = new MemoryStream();
        using (var w = new BinaryWriter(outMs, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(count);
            for (var i = 0; i < count; i++)
            {
                w.Write(entries[i].Id);
                w.Write((ushort)i); // link index
                w.Write(offsets[i]);
                w.Write(1.0f);
            }
            for (var i = 0; i < count; i++)
            {
                w.Write(entries[i].ParentIndex);
                w.Write(ushort.MaxValue); // first child
                w.Write(ushort.MaxValue); // next sibling
                w.Write((ushort)i);       // header index
            }
            foreach (var chunk in deformerChunks) w.Write(chunk);
        }
        return outMs.ToArray();
    }
}

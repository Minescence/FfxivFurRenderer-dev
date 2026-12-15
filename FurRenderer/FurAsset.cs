using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace FurRenderer;

/// <summary>
/// .furasset v3 (little endian), written by tools/pack_furasset.py:
///   char[4] "FURA"; u32 version = 3; u32 strandCount; u32 pointsPerStrand (= 4); u32 boneCount;
///   boneCount x { u8 byteLength; utf8 name }; zero padding to a 4-byte boundary;
///   strandCount x pointsPerStrand x { float3 position (game model/bind space, Y-up, metres); float radius };
///   strandCount x { u8[8] boneIndex (into the bone list); float[8] weights (sum 1; unused slots index 0, weight 0) };
///   u32 meshVertexCount; u32 meshIndexCount; meshVertexCount x { float3 position; float3 normal };
///   meshVertexCount x skin (as strands); meshIndexCount x u32 (triangle list). The mesh is the coat surface the fur grows
///   on, drawn as the undercoat.
/// Strand order is shuffled so any prefix is a uniform subsample (density control = draw fewer instances).
/// </summary>
internal sealed class FurAsset
{
    public const int PointsPerStrand = 4;

    public required string[] BoneNames { get; init; }
    public required int StrandCount { get; init; }
    /// <summary>Strands grown / strands the item's area wanted: below 1 when the strand cap thinned it, and the renderer widens them to match.</summary>
    public float DensityScale { get; init; } = 1f;
    public required StrandPoint[] Points { get; init; }
    public required StrandSkin[] Skins { get; init; }
    /// <summary>Per strand, where on the item's surface it is rooted; baked assets hold no UVs and use the first fur material.</summary>
    public required StrandSurface[] StrandSurfaces { get; init; }
    public required MeshVertex[] MeshVertices { get; init; }
    public required StrandSurface[] MeshSurfaces { get; init; }
    public required StrandSkin[] MeshSkins { get; init; }
    public required uint[] MeshIndices { get; init; }

    public static FurAsset Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var span = bytes.AsSpan();
        if (bytes.Length < 20 || !span[..4].SequenceEqual("FURA"u8)) throw new InvalidDataException($"{path}: not a .furasset");
        var version = BitConverter.ToUInt32(bytes, 4);
        var strands = checked((int)BitConverter.ToUInt32(bytes, 8));
        var ppc = BitConverter.ToUInt32(bytes, 12);
        var boneCount = checked((int)BitConverter.ToUInt32(bytes, 16));
        if (version != 3 || ppc != PointsPerStrand) throw new InvalidDataException($"{path}: unsupported version {version} / points {ppc}");
        if (boneCount > Renderer.MaxBones || boneCount > bytes.Length - 20) throw new InvalidDataException($"{path}: bone count out of range");
        var offset = 20;
        var names = new string[boneCount];
        for (var i = 0; i < boneCount; i++)
        {
            if (offset >= bytes.Length) throw new InvalidDataException($"{path}: truncated bone table");
            int len = bytes[offset++];
            if (len > bytes.Length - offset) throw new InvalidDataException($"{path}: truncated bone name");
            names[i] = Encoding.UTF8.GetString(bytes, offset, len);
            offset += len;
        }
        offset = (offset + 3) & ~3;
        var pointBytes = checked(strands * PointsPerStrand * Marshal.SizeOf<StrandPoint>());
        var skinBytes = checked(strands * Marshal.SizeOf<StrandSkin>());
        var meshAt = checked(offset + pointBytes + skinBytes);
        if (bytes.Length < meshAt + 8L) throw new InvalidDataException($"{path}: size mismatch");
        var meshVertices = checked((int)BitConverter.ToUInt32(bytes, meshAt));
        var meshIndices = checked((int)BitConverter.ToUInt32(bytes, meshAt + 4));
        var vertexBytes = checked(meshVertices * Marshal.SizeOf<MeshVertex>());
        var meshSkinBytes = checked(meshVertices * Marshal.SizeOf<StrandSkin>());
        if (bytes.Length != meshAt + 8L + vertexBytes + meshSkinBytes + meshIndices * 4L || meshIndices % 3 != 0)
            throw new InvalidDataException($"{path}: size mismatch");
        var points = MemoryMarshal.Cast<byte, StrandPoint>(span.Slice(offset, pointBytes)).ToArray();
        var skins = MemoryMarshal.Cast<byte, StrandSkin>(span.Slice(offset + pointBytes, skinBytes)).ToArray();
        var vertices = MemoryMarshal.Cast<byte, MeshVertex>(span.Slice(meshAt + 8, vertexBytes)).ToArray();
        var meshSkins = MemoryMarshal.Cast<byte, StrandSkin>(span.Slice(meshAt + 8 + vertexBytes, meshSkinBytes)).ToArray();
        var indices = MemoryMarshal.Cast<byte, uint>(span.Slice(meshAt + 8 + vertexBytes + meshSkinBytes, meshIndices * 4)).ToArray();
        foreach (var skin in skins.Concat(meshSkins))
            for (var k = 0; k < 32; k += 8)
                if ((skin.Bones0 >> k & 0xFF) >= boneCount || (skin.Bones1 >> k & 0xFF) >= boneCount)
                    throw new InvalidDataException($"{path}: bone index out of range");
        if (indices.Any(i => i >= meshVertices)) throw new InvalidDataException($"{path}: mesh index out of range");
        return new FurAsset
        {
            BoneNames = names, StrandCount = strands, Points = points, Skins = skins, StrandSurfaces = new StrandSurface[strands],
            MeshVertices = vertices, MeshSurfaces = new StrandSurface[meshVertices], MeshSkins = meshSkins, MeshIndices = indices,
        };
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct StrandPoint
{
    public float X, Y, Z, Radius;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct MeshVertex
{
    public Vector3 Position, Normal;
}

/// <summary>A point of an item's fur surface: which of its fur materials (rank among their bits) and, if known, its UV.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct StrandSurface
{
    public const uint HasUv = 0x10000;
    public uint Material; // rank | HasUv
    public uint Uv;       // u | v << 16 as halves

    public StrandSurface(uint material, Vector2? uv)
    {
        Material = material | (uv.HasValue ? HasUv : 0);
        if (uv is { } v) Uv = BitConverter.HalfToUInt16Bits((Half)v.X) | (uint)BitConverter.HalfToUInt16Bits((Half)v.Y) << 16;
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct StrandSkin
{
    public uint Bones0, Bones1; // u8 bone indices 0-3 and 4-7, little endian
    public Vector4 W0, W1;
}

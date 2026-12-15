using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace FurRenderer.Tests;

/// <summary>An RGBA image, 4 bytes a pixel; saved and read as PNG (only the plain PNGs these tests write).</summary>
internal sealed record Image(int Width, int Height, byte[] Rgba)
{
    /// <summary>Pixels whose largest colour channel difference exceeds <paramref name="tolerance"/> (alpha left out: the
    /// game's back buffer alpha isn't shown), out of the pixels either image changed from <paramref name="scene"/> (the fur).</summary>
    public static Difference Compare(Image a, Image b, Image scene, int tolerance)
    {
        if (a.Width != b.Width || a.Height != b.Height) throw new InvalidOperationException($"{a.Width}x{a.Height} vs {b.Width}x{b.Height}");
        int changed = 0, fur = 0, max = 0;
        long sum = 0;
        for (var i = 0; i < a.Rgba.Length; i += 4)
        {
            int d = 0, da = 0, db = 0;
            for (var c = 0; c < 3; c++)
            {
                d = Math.Max(d, Math.Abs(a.Rgba[i + c] - b.Rgba[i + c]));
                da = Math.Max(da, Math.Abs(a.Rgba[i + c] - scene.Rgba[i + c]));
                db = Math.Max(db, Math.Abs(b.Rgba[i + c] - scene.Rgba[i + c]));
            }
            if (da == 0 && db == 0) continue;
            fur++;
            sum += d;
            max = Math.Max(max, d);
            if (d > tolerance) changed++;
        }
        return new Difference(changed, fur, fur > 0 ? (double)sum / fur : 0, max);
    }

    /// <summary>Side by side, cropped to where any of them differs from <paramref name="scene"/> (with a margin): each image,
    /// then their difference x 4.</summary>
    public static Image Sheet(Image scene, Image a, Image b)
    {
        int x0 = a.Width, y0 = a.Height, x1 = -1, y1 = -1;
        for (var y = 0; y < a.Height; y++)
            for (var x = 0; x < a.Width; x++)
            {
                var i = (y * a.Width + x) * 4;
                if (a.Rgba.AsSpan(i, 3).SequenceEqual(scene.Rgba.AsSpan(i, 3)) && b.Rgba.AsSpan(i, 3).SequenceEqual(scene.Rgba.AsSpan(i, 3))) continue;
                (x0, y0, x1, y1) = (Math.Min(x0, x), Math.Min(y0, y), Math.Max(x1, x), Math.Max(y1, y));
            }
        if (x1 < 0) (x0, y0, x1, y1) = (0, 0, a.Width - 1, a.Height - 1);
        (x0, y0, x1, y1) = (Math.Max(x0 - 16, 0), Math.Max(y0 - 16, 0), Math.Min(x1 + 16, a.Width - 1), Math.Min(y1 + 16, a.Height - 1));
        int w = x1 - x0 + 1, h = y1 - y0 + 1, gap = 8;
        var sheet = new byte[(3 * w + 2 * gap) * h * 4];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var from = ((y0 + y) * a.Width + x0 + x) * 4;
                for (var panel = 0; panel < 3; panel++)
                {
                    var to = (y * (3 * w + 2 * gap) + panel * (w + gap) + x) * 4;
                    for (var c = 0; c < 3; c++)
                        sheet[to + c] = panel switch
                        {
                            0 => a.Rgba[from + c],
                            1 => b.Rgba[from + c],
                            _ => (byte)Math.Min(255, 4 * Math.Abs(a.Rgba[from + c] - b.Rgba[from + c])),
                        };
                    sheet[to + 3] = 255;
                }
            }
        return new Image(3 * w + 2 * gap, h, sheet);
    }

    /// <summary>Saved opaque: the game's back buffer alpha would make a viewer show the scene see-through.</summary>
    public void SavePng(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
            for (var y = 0; y < Height; y++)
            {
                z.WriteByte(0); // filter: none
                var row = Rgba.AsSpan(y * Width * 4, Width * 4).ToArray();
                for (var x = 3; x < row.Length; x += 4) row[x] = 255;
                z.Write(row);
            }
        using var file = File.Create(path);
        file.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, Width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), Height);
        (header[8], header[9]) = (8, 6); // 8 bits, RGBA
        Chunk(file, "IHDR", header);
        Chunk(file, "IDAT", raw.ToArray());
        Chunk(file, "IEND", []);
    }

    public static Image LoadPng(string path)
    {
        var bytes = File.ReadAllBytes(path);
        int width = 0, height = 0;
        var data = new MemoryStream();
        for (var at = 8; at + 8 <= bytes.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at));
            var type = Encoding.ASCII.GetString(bytes, at + 4, 4);
            var body = bytes.AsSpan(at + 8, length);
            if (type == "IHDR")
            {
                (width, height) = (BinaryPrimitives.ReadInt32BigEndian(body), BinaryPrimitives.ReadInt32BigEndian(body[4..]));
                if (body[8] != 8 || body[9] != 6 || body[12] != 0) throw new InvalidDataException($"{path}: not an 8-bit RGBA PNG written by these tests");
            }
            else if (type == "IDAT") data.Write(body);
            at += 12 + length;
        }
        data.Position = 0;
        var raw = new MemoryStream();
        using (var z = new ZLibStream(data, CompressionMode.Decompress)) z.CopyTo(raw);
        var rows = raw.ToArray();
        var rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            if (rows[y * (width * 4 + 1)] != 0) throw new InvalidDataException($"{path}: filtered rows (saved by another program?)");
            rows.AsSpan(y * (width * 4 + 1) + 1, width * 4).CopyTo(rgba.AsSpan(y * width * 4));
        }
        return new Image(width, height, rgba);
    }

    private static void Chunk(Stream s, string type, byte[] body)
    {
        var head = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(head, body.Length);
        Encoding.ASCII.GetBytes(type, head.AsSpan(4));
        s.Write(head);
        s.Write(body);
        var crc = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32([.. head.AsSpan(4).ToArray(), .. body]));
        s.Write(crc);
    }

    private static uint Crc32(byte[] bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }
}

/// <param name="Changed">Pixels past the tolerance.</param>
/// <param name="Fur">Pixels either image changed from the scene: what <see cref="Changed"/> is a share of.</param>
/// <param name="Mean">Mean of the largest channel difference over <see cref="Fur"/>, in 1/255.</param>
/// <param name="Max">Largest channel difference, in 1/255.</param>
internal readonly record struct Difference(int Changed, int Fur, double Mean, int Max)
{
    public double Share => Fur > 0 ? (double)Changed / Fur : 0;
    public override string ToString() => $"{Changed:N0} of {Fur:N0} fur pixels changed ({Share:P3}), mean {Mean:F3}/255, max {Max}/255";
}

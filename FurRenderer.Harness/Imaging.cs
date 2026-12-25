using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;

namespace FurRenderer.Harness;

internal readonly record struct DiffMetrics(int Changed, int FurPixels, double Mean, int Max, double Psnr,
    double LumaA, double LumaB, double WorstTileMean, int WorstTileX, int WorstTileY)
{
    public double Share => FurPixels > 0 ? (double)Changed / FurPixels : 0;
    public double LumaRatio => LumaA > 1e-6 ? LumaB / LumaA : 1.0;

    public override string ToString()
        => $"{Changed:N0}/{FurPixels:N0} fur px changed ({Share:P3}), mean {Mean:F3}/255, max {Max}/255, PSNR {(double.IsInfinity(Psnr) ? "inf" : $"{Psnr:F2} dB")}, luma ratio {LumaRatio:F4}, worst 16x16 tile {WorstTileMean:F2}/255 @({WorstTileX},{WorstTileY})";
}

/// <summary>RGBA image operations, metrics, labeled contact sheets, and ffmpeg H.264 MP4 export.</summary>
internal sealed record Image(int Width, int Height, byte[] Rgba)
{
    public static Image Blank(int width, int height, byte r = 18, byte g = 18, byte b = 22)
    {
        var rgba = new byte[width * height * 4];
        for (var i = 0; i < rgba.Length; i += 4) (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]) = (r, g, b, 255);
        return new Image(width, height, rgba);
    }

    public Image Crop(int x0, int y0, int w, int h)
    {
        x0 = Math.Clamp(x0, 0, Math.Max(0, Width - 1));
        y0 = Math.Clamp(y0, 0, Math.Max(0, Height - 1));
        w = Math.Clamp(w, 1, Width - x0);
        h = Math.Clamp(h, 1, Height - y0);
        var outRgba = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
            Rgba.AsSpan(((y0 + y) * Width + x0) * 4, w * 4).CopyTo(outRgba.AsSpan(y * w * 4, w * 4));
        return new Image(w, h, outRgba);
    }

    public Image Resize(int dstW, int dstH)
    {
        if (dstW == Width && dstH == Height) return this;
        var outRgba = new byte[dstW * dstH * 4];
        double sx = (double)Width / dstW, sy = (double)Height / dstH;
        for (var y = 0; y < dstH; y++)
        {
            var y0 = (int)(y * sy);
            var y1 = Math.Clamp((int)Math.Ceiling((y + 1) * sy), y0 + 1, Height);
            for (var x = 0; x < dstW; x++)
            {
                var x0 = (int)(x * sx);
                var x1 = Math.Clamp((int)Math.Ceiling((x + 1) * sx), x0 + 1, Width);
                long r = 0, g = 0, b = 0, a = 0, n = 0;
                for (var py = y0; py < y1; py++)
                    for (var px = x0; px < x1; px++)
                    {
                        var i = (py * Width + px) * 4;
                        r += Rgba[i]; g += Rgba[i + 1]; b += Rgba[i + 2]; a += Rgba[i + 3]; n++;
                    }
                var o = (y * dstW + x) * 4;
                outRgba[o] = (byte)(r / n); outRgba[o + 1] = (byte)(g / n); outRgba[o + 2] = (byte)(b / n); outRgba[o + 3] = (byte)(a / n);
            }
        }
        return new Image(dstW, dstH, outRgba);
    }

    public static (int X0, int Y0, int W, int H) FurBounds(Image scene, Image a, Image? b = null, int margin = 20)
    {
        int x0 = a.Width, y0 = a.Height, x1 = -1, y1 = -1;
        for (var y = 0; y < a.Height; y++)
            for (var x = 0; x < a.Width; x++)
            {
                var i = (y * a.Width + x) * 4;
                var diffA = !a.Rgba.AsSpan(i, 3).SequenceEqual(scene.Rgba.AsSpan(i, 3));
                var diffB = b != null && !b.Rgba.AsSpan(i, 3).SequenceEqual(scene.Rgba.AsSpan(i, 3));
                if (!diffA && !diffB) continue;
                (x0, y0, x1, y1) = (Math.Min(x0, x), Math.Min(y0, y), Math.Max(x1, x), Math.Max(y1, y));
            }
        if (x1 < 0) return (0, 0, a.Width, a.Height);
        x0 = Math.Max(x0 - margin, 0);
        y0 = Math.Max(y0 - margin, 0);
        x1 = Math.Min(x1 + margin, a.Width - 1);
        y1 = Math.Min(y1 + margin, a.Height - 1);
        return (x0, y0, x1 - x0 + 1, y1 - y0 + 1);
    }

    public static DiffMetrics Compare(Image a, Image b, Image scene, int tolerance = 0)
    {
        if (a.Width != b.Width || a.Height != b.Height)
            throw new InvalidOperationException($"{a.Width}x{a.Height} vs {b.Width}x{b.Height}");
        int changed = 0, fur = 0, max = 0;
        double sum = 0, mseSum = 0, lumaA = 0, lumaB = 0;
        var tilesX = (a.Width + 15) / 16;
        var tilesY = (a.Height + 15) / 16;
        var tileSum = new double[tilesX * tilesY];
        var tileCount = new int[tilesX * tilesY];

        for (var y = 0; y < a.Height; y++)
            for (var x = 0; x < a.Width; x++)
            {
                var i = (y * a.Width + x) * 4;
                int d = 0, da = 0, db = 0;
                for (var c = 0; c < 3; c++)
                {
                    var dc = Math.Abs(a.Rgba[i + c] - b.Rgba[i + c]);
                    d = Math.Max(d, dc);
                    da = Math.Max(da, Math.Abs(a.Rgba[i + c] - scene.Rgba[i + c]));
                    db = Math.Max(db, Math.Abs(b.Rgba[i + c] - scene.Rgba[i + c]));
                }
                if (da == 0 && db == 0) continue;
                fur++;
                sum += d;
                max = Math.Max(max, d);
                if (d > tolerance) changed++;
                for (var c = 0; c < 3; c++)
                {
                    var diff = a.Rgba[i + c] - b.Rgba[i + c];
                    mseSum += diff * diff;
                }
                lumaA += LinearLuma(a.Rgba[i], a.Rgba[i + 1], a.Rgba[i + 2]);
                lumaB += LinearLuma(b.Rgba[i], b.Rgba[i + 1], b.Rgba[i + 2]);
                var ti = (y / 16) * tilesX + (x / 16);
                tileSum[ti] += d;
                tileCount[ti]++;
            }

        double worstMean = 0;
        int worstX = 0, worstY = 0;
        for (var ty = 0; ty < tilesY; ty++)
            for (var tx = 0; tx < tilesX; tx++)
            {
                var ti = ty * tilesX + tx;
                if (tileCount[ti] < 16) continue;
                var m = tileSum[ti] / tileCount[ti];
                if (m > worstMean) (worstMean, worstX, worstY) = (m, tx * 16, ty * 16);
            }

        var mse = fur > 0 ? mseSum / (fur * 3.0) : 0;
        var psnr = mse > 0 ? 10.0 * Math.Log10(255.0 * 255.0 / mse) : double.PositiveInfinity;
        return new DiffMetrics(changed, fur, fur > 0 ? sum / fur : 0, max, psnr,
            fur > 0 ? lumaA / fur : 0, fur > 0 ? lumaB / fur : 0, worstMean, worstX, worstY);
    }

    /// <summary>Full-frame comparison between two arbitrary images (when no separate scene-before mask exists).</summary>
    public static DiffMetrics CompareAll(Image a, Image b, int tolerance = 0)
    {
        if (a.Width != b.Width || a.Height != b.Height)
            throw new InvalidOperationException($"{a.Width}x{a.Height} vs {b.Width}x{b.Height}");
        int changed = 0, total = a.Width * a.Height, max = 0;
        double sum = 0, mseSum = 0, lumaA = 0, lumaB = 0;
        var tilesX = (a.Width + 15) / 16;
        var tilesY = (a.Height + 15) / 16;
        var tileSum = new double[tilesX * tilesY];
        var tileCount = new int[tilesX * tilesY];
        for (var y = 0; y < a.Height; y++)
            for (var x = 0; x < a.Width; x++)
            {
                var i = (y * a.Width + x) * 4;
                int d = 0;
                for (var c = 0; c < 3; c++)
                {
                    var dc = Math.Abs(a.Rgba[i + c] - b.Rgba[i + c]);
                    d = Math.Max(d, dc);
                    mseSum += dc * dc;
                }
                sum += d;
                max = Math.Max(max, d);
                if (d > tolerance) changed++;
                lumaA += LinearLuma(a.Rgba[i], a.Rgba[i + 1], a.Rgba[i + 2]);
                lumaB += LinearLuma(b.Rgba[i], b.Rgba[i + 1], b.Rgba[i + 2]);
                var ti = (y / 16) * tilesX + (x / 16);
                tileSum[ti] += d;
                tileCount[ti]++;
            }
        double worstMean = 0;
        int worstX = 0, worstY = 0;
        for (var ty = 0; ty < tilesY; ty++)
            for (var tx = 0; tx < tilesX; tx++)
            {
                var ti = ty * tilesX + tx;
                if (tileCount[ti] == 0) continue;
                var m = tileSum[ti] / tileCount[ti];
                if (m > worstMean) (worstMean, worstX, worstY) = (m, tx * 16, ty * 16);
            }
        var mse = total > 0 ? mseSum / (total * 3.0) : 0;
        var psnr = mse > 0 ? 10.0 * Math.Log10(255.0 * 255.0 / mse) : double.PositiveInfinity;
        return new DiffMetrics(changed, total, total > 0 ? sum / total : 0, max, psnr,
            total > 0 ? lumaA / total : 0, total > 0 ? lumaB / total : 0, worstMean, worstX, worstY);
    }

    public static double LinearLuma(byte r, byte g, byte b)
        => 0.2126 * Math.Pow(r / 255.0, 2.2) + 0.7152 * Math.Pow(g / 255.0, 2.2) + 0.0722 * Math.Pow(b / 255.0, 2.2);

    /// <summary>Side-by-side labeled comparison: A | B | difference x gain, cropped to the fur.</summary>
    public static Image MakeAbSheet(Image scene, Image a, Image b, string labelA, string labelB, int diffGain = 4, bool cropToFur = true)
    {
        var (x0, y0, w, h) = cropToFur ? FurBounds(scene, a, b) : (0, 0, a.Width, a.Height);
        var ca = a.Crop(x0, y0, w, h);
        var cb = b.Crop(x0, y0, w, h);
        var diffRgba = new byte[w * h * 4];
        for (var i = 0; i < diffRgba.Length; i += 4)
        {
            diffRgba[i] = (byte)Math.Min(255, diffGain * Math.Abs(ca.Rgba[i] - cb.Rgba[i]));
            diffRgba[i + 1] = (byte)Math.Min(255, diffGain * Math.Abs(ca.Rgba[i + 1] - cb.Rgba[i + 1]));
            diffRgba[i + 2] = (byte)Math.Min(255, diffGain * Math.Abs(ca.Rgba[i + 2] - cb.Rgba[i + 2]));
            diffRgba[i + 3] = 255;
        }
        return MakeGrid([(labelA, ca), (labelB, cb), ($"DIFF x{diffGain}", new Image(w, h, diffRgba))], columns: 3, targetPanelWidth: Math.Min(w, 960));
    }

    /// <summary>Draws a clean labeled multi-panel contact sheet.</summary>
    public static Image MakeGrid(IReadOnlyList<(string Label, Image Img)> panels, int columns = 3, int targetPanelWidth = 480)
    {
        if (panels.Count == 0) return Blank(64, 64);
        columns = Math.Clamp(columns, 1, panels.Count);
        var rows = (panels.Count + columns - 1) / columns;
        var scaled = new List<(string Label, Image Img)>(panels.Count);
        int cellW = 0, cellH = 0;
        foreach (var (label, img) in panels)
        {
            var pw = Math.Min(targetPanelWidth, img.Width);
            var ph = Math.Max(1, (int)Math.Round(img.Height * ((double)pw / img.Width)));
            var s = img.Resize(pw, ph);
            scaled.Add((label, s));
            cellW = Math.Max(cellW, s.Width);
            cellH = Math.Max(cellH, s.Height);
        }
        const int headerH = 22, gap = 6;
        var totalW = columns * cellW + (columns + 1) * gap;
        var totalH = rows * (cellH + headerH) + (rows + 1) * gap;
        var canvas = Blank(totalW, totalH, 16, 17, 22);
        for (var idx = 0; idx < scaled.Count; idx++)
        {
            var (label, img) = scaled[idx];
            int col = idx % columns, row = idx / columns;
            int ox = gap + col * (cellW + gap);
            int oy = gap + row * (cellH + headerH + gap);
            canvas.FillRect(ox, oy, cellW, headerH, 32, 34, 44);
            canvas.DrawText(ox + 6, oy + 4, label, scale: 2, 235, 240, 250);
            canvas.Blit(img, ox + (cellW - img.Width) / 2, oy + headerH + (cellH - img.Height) / 2);
        }
        return canvas;
    }

    public void Blit(Image src, int dstX, int dstY)
    {
        for (var y = 0; y < src.Height; y++)
        {
            var ty = dstY + y;
            if (ty < 0 || ty >= Height) continue;
            for (var x = 0; x < src.Width; x++)
            {
                var tx = dstX + x;
                if (tx < 0 || tx >= Width) continue;
                var si = (y * src.Width + x) * 4;
                var di = (ty * Width + tx) * 4;
                Rgba[di] = src.Rgba[si]; Rgba[di + 1] = src.Rgba[si + 1]; Rgba[di + 2] = src.Rgba[si + 2]; Rgba[di + 3] = 255;
            }
        }
    }

    public void FillRect(int x0, int y0, int w, int h, byte r, byte g, byte b)
    {
        for (var y = Math.Max(0, y0); y < Math.Min(Height, y0 + h); y++)
            for (var x = Math.Max(0, x0); x < Math.Min(Width, x0 + w); x++)
            {
                var i = (y * Width + x) * 4;
                (Rgba[i], Rgba[i + 1], Rgba[i + 2], Rgba[i + 3]) = (r, g, b, 255);
            }
    }

    public void DrawText(int x, int y, string text, int scale = 2, byte r = 255, byte g = 255, byte b = 255)
    {
        var cx = x;
        foreach (var raw in text)
        {
            var ch = char.ToUpperInvariant(raw);
            if (!Font5x7.TryGetValue(ch, out var rows)) rows = Font5x7['?'];
            for (var ry = 0; ry < 7; ry++)
            {
                var bits = rows[ry];
                for (var rx = 0; rx < 5; rx++)
                {
                    if ((bits & (1 << (4 - rx))) == 0) continue;
                    FillRect(cx + rx * scale, y + ry * scale, scale, scale, r, g, b);
                }
            }
            cx += 6 * scale;
            if (cx + 5 * scale >= Width) break;
        }
    }

    public void SavePng(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var raw = new MemoryStream();
        var rowBuf = new byte[Width * 4];
        using (var z = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
            for (var y = 0; y < Height; y++)
            {
                z.WriteByte(0);
                Rgba.AsSpan(y * Width * 4, Width * 4).CopyTo(rowBuf);
                for (var x = 3; x < rowBuf.Length; x += 4) rowBuf[x] = 255;
                z.Write(rowBuf);
            }
        using var file = File.Create(path);
        file.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, Width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), Height);
        (header[8], header[9]) = (8, 6);
        Chunk(file, "IHDR", header);
        Chunk(file, "IDAT", raw.GetBuffer().AsSpan(0, (int)raw.Length));
        Chunk(file, "IEND", ReadOnlySpan<byte>.Empty);
    }

    /// <summary>Loads an 8-bit non-interlaced RGB or RGBA PNG file into an <see cref="Image"/>.</summary>
    public static Image LoadPng(string path)
    {
        var data = File.ReadAllBytes(path);
        if (data.Length < 8 || data[0] != 0x89 || data[1] != (byte)'P' || data[2] != (byte)'N' || data[3] != (byte)'G')
            throw new InvalidDataException($"{path}: not a PNG file");
        int w = 0, h = 0, bpp = 0;
        byte colorType = 0;
        using var idat = new MemoryStream();
        var pos = 8;
        while (pos + 12 <= data.Length)
        {
            var len = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos, 4));
            var type = Encoding.ASCII.GetString(data, pos + 4, 4);
            var bodyStart = pos + 8;
            if (len < 0 || bodyStart + len + 4 > data.Length) break;
            if (type == "IHDR" && len >= 13)
            {
                w = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(bodyStart, 4));
                h = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(bodyStart + 4, 4));
                var bitDepth = data[bodyStart + 8];
                colorType = data[bodyStart + 9];
                var interlace = data[bodyStart + 12];
                if (bitDepth != 8 || interlace != 0 || colorType is not (2 or 6))
                    throw new NotSupportedException($"{path}: unsupported PNG format (bitDepth={bitDepth}, colorType={colorType}, interlace={interlace})");
                bpp = colorType == 6 ? 4 : 3;
            }
            else if (type == "IDAT")
            {
                idat.Write(data, bodyStart, len);
            }
            else if (type == "IEND") break;
            pos = bodyStart + len + 4;
        }
        if (w <= 0 || h <= 0 || bpp == 0) throw new InvalidDataException($"{path}: missing IHDR");
        var stride = w * bpp;
        var scanlines = new byte[h * (stride + 1)];
        idat.Position = 0;
        using (var z = new ZLibStream(idat, CompressionMode.Decompress))
            z.ReadExactly(scanlines);

        var prev = new byte[stride];
        var cur = new byte[stride];
        var rgba = new byte[w * h * 4];
        static byte Paeth(byte a, byte b, byte c)
        {
            int p = a + b - c;
            int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }
        for (var y = 0; y < h; y++)
        {
            var rowOff = y * (stride + 1);
            var filter = scanlines[rowOff];
            for (var x = 0; x < stride; x++)
            {
                var rawByte = scanlines[rowOff + 1 + x];
                var a = x >= bpp ? cur[x - bpp] : (byte)0;
                var b = prev[x];
                var c = x >= bpp ? prev[x - bpp] : (byte)0;
                cur[x] = filter switch
                {
                    0 => rawByte,
                    1 => (byte)(rawByte + a),
                    2 => (byte)(rawByte + b),
                    3 => (byte)(rawByte + ((a + b) >> 1)),
                    4 => (byte)(rawByte + Paeth(a, b, c)),
                    _ => throw new InvalidDataException($"{path}: unknown PNG filter {filter}"),
                };
            }
            for (var x = 0; x < w; x++)
            {
                var di = (y * w + x) * 4;
                var si = x * bpp;
                rgba[di] = cur[si];
                rgba[di + 1] = cur[si + 1];
                rgba[di + 2] = cur[si + 2];
                rgba[di + 3] = bpp == 4 ? cur[si + 3] : (byte)255;
            }
            (prev, cur) = (cur, prev);
        }
        return new Image(w, h, rgba);
    }

    /// <summary>Encodes an H.264 MP4 directly via ffmpeg stdin (zero temporary frame files). Returns true if ffmpeg succeeded.</summary>
    public static bool EncodeMp4(IReadOnlyList<Image> frames, int fps, string outPath, out string? error)
    {
        error = null;
        if (frames.Count == 0) { error = "no frames"; return false; }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        // libx264 yuv420p requires even dimensions.
        var w = frames[0].Width & ~1;
        var h = frames[0].Height & ~1;
        var psi = new ProcessStartInfo("ffmpeg",
            $"-y -f rawvideo -pix_fmt rgb24 -s {w}x{h} -r {fps} -i - -c:v libx264 -preset fast -crf 18 -pix_fmt yuv420p -movflags +faststart \"{outPath}\"")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        try
        {
            using var proc = Process.Start(psi);
            if (proc == null) { error = "failed to start ffmpeg"; return false; }
            var stderrTask = proc.StandardError.ReadToEndAsync();
            var rgb = new byte[w * h * 3];
            using (var stdin = proc.StandardInput.BaseStream)
            {
                foreach (var frame in frames)
                {
                    for (var y = 0; y < h; y++)
                    {
                        var srcRow = y * frame.Width * 4;
                        var dstRow = y * w * 3;
                        for (var x = 0; x < w; x++)
                        {
                            rgb[dstRow + x * 3] = frame.Rgba[srcRow + x * 4];
                            rgb[dstRow + x * 3 + 1] = frame.Rgba[srcRow + x * 4 + 1];
                            rgb[dstRow + x * 3 + 2] = frame.Rgba[srcRow + x * 4 + 2];
                        }
                    }
                    stdin.Write(rgb, 0, rgb.Length);
                }
            }
            proc.WaitForExit();
            var err = stderrTask.GetAwaiter().GetResult();
            if (proc.ExitCode != 0) { error = err.Length > 300 ? err[^300..] : err; return false; }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void Chunk(Stream s, string type, ReadOnlySpan<byte> body)
    {
        Span<byte> head = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(head, body.Length);
        Encoding.ASCII.GetBytes(type, head[4..]);
        s.Write(head);
        s.Write(body);
        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(head[4..], body));
        s.Write(crc);
    }

    private static uint Crc32(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var v in a) { crc ^= v; for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1; }
        foreach (var v in b) { crc ^= v; for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1; }
        return ~crc;
    }

    // Compact 5x7 uppercase bitmap font for clean dependency-free sheet labels.
    private static readonly Dictionary<char, byte[]> Font5x7 = new()
    {
        [' '] = [0, 0, 0, 0, 0, 0, 0],
        ['A'] = [14, 17, 17, 31, 17, 17, 17], ['B'] = [30, 17, 17, 30, 17, 17, 30],
        ['C'] = [14, 17, 16, 16, 16, 17, 14], ['D'] = [28, 18, 17, 17, 17, 18, 28],
        ['E'] = [31, 16, 16, 30, 16, 16, 31], ['F'] = [31, 16, 16, 30, 16, 16, 16],
        ['G'] = [14, 17, 16, 23, 17, 17, 14], ['H'] = [17, 17, 17, 31, 17, 17, 17],
        ['I'] = [14, 4, 4, 4, 4, 4, 14],     ['J'] = [7, 2, 2, 2, 18, 18, 12],
        ['K'] = [17, 18, 20, 24, 20, 18, 17], ['L'] = [16, 16, 16, 16, 16, 16, 31],
        ['M'] = [17, 27, 21, 21, 17, 17, 17], ['N'] = [17, 25, 21, 19, 17, 17, 17],
        ['O'] = [14, 17, 17, 17, 17, 17, 14], ['P'] = [30, 17, 17, 30, 16, 16, 16],
        ['Q'] = [14, 17, 17, 17, 21, 18, 13], ['R'] = [30, 17, 17, 30, 20, 18, 17],
        ['S'] = [15, 16, 16, 14, 1, 1, 30],   ['T'] = [31, 4, 4, 4, 4, 4, 4],
        ['U'] = [17, 17, 17, 17, 17, 17, 14], ['V'] = [17, 17, 17, 17, 17, 10, 4],
        ['W'] = [17, 17, 17, 21, 21, 27, 17], ['X'] = [17, 17, 10, 4, 10, 17, 17],
        ['Y'] = [17, 17, 10, 4, 4, 4, 4],     ['Z'] = [31, 1, 2, 4, 8, 16, 31],
        ['0'] = [14, 17, 19, 21, 25, 17, 14], ['1'] = [4, 12, 4, 4, 4, 4, 14],
        ['2'] = [14, 17, 1, 6, 8, 16, 31],    ['3'] = [30, 1, 1, 14, 1, 1, 30],
        ['4'] = [2, 6, 10, 18, 31, 2, 2],     ['5'] = [31, 16, 30, 1, 1, 17, 14],
        ['6'] = [14, 16, 30, 17, 17, 17, 14], ['7'] = [31, 1, 2, 4, 8, 8, 8],
        ['8'] = [14, 17, 17, 14, 17, 17, 14], ['9'] = [14, 17, 17, 15, 1, 2, 12],
        ['-'] = [0, 0, 0, 31, 0, 0, 0],       ['_'] = [0, 0, 0, 0, 0, 0, 31],
        ['.'] = [0, 0, 0, 0, 0, 12, 12],      [','] = [0, 0, 0, 0, 4, 4, 8],
        [':'] = [0, 12, 12, 0, 12, 12, 0],    ['/'] = [1, 2, 2, 4, 8, 8, 16],
        ['('] = [2, 4, 8, 8, 8, 4, 2],        [')'] = [8, 4, 2, 2, 2, 4, 8],
        ['='] = [0, 0, 31, 0, 31, 0, 0],      ['+'] = [0, 4, 4, 31, 4, 4, 0],
        ['%'] = [25, 25, 2, 4, 8, 19, 19],    ['|'] = [4, 4, 4, 4, 4, 4, 4],
        ['['] = [14, 8, 8, 8, 8, 8, 14],      [']'] = [14, 2, 2, 2, 2, 2, 14],
        ['#'] = [10, 31, 10, 10, 31, 10, 0],  ['!'] = [4, 4, 4, 4, 4, 0, 4],
        ['?'] = [14, 17, 2, 4, 4, 0, 4],      ['~'] = [0, 8, 21, 2, 0, 0, 0],
    };
}

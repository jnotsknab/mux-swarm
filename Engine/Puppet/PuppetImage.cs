using System.IO.Compression;

namespace MuxSwarm.Engine.Puppet;

/// <summary>A captured frame as raw pixels: top-down 32-bit BGRA rows of <see cref="Width"/> x <see cref="Height"/>.</summary>
internal sealed record PuppetPixels(byte[] Bgra, int Width, int Height);

/// <summary>Image helpers that need no image library: PNG encoding, crop, and the changed region between two frames.</summary>
internal static class PuppetImage
{
    /// <summary>PNG (8-bit RGB, zlib) of <paramref name="p"/>.</summary>
    public static byte[] Png(PuppetPixels p)
    {
        int w = p.Width, h = p.Height;
        using var raw = new MemoryStream(h * (w * 3 + 1));
        var row = new byte[w * 3 + 1];
        for (int y = 0; y < h; y++)
        {
            row[0] = 0;   // filter: none
            int s = y * w * 4;
            for (int x = 0; x < w; x++, s += 4)
            {
                row[1 + x * 3] = p.Bgra[s + 2];
                row[2 + x * 3] = p.Bgra[s + 1];
                row[3 + x * 3] = p.Bgra[s];
            }
            raw.Write(row);
        }
        using var z = new MemoryStream();
        using (var zl = new ZLibStream(z, CompressionLevel.Fastest, leaveOpen: true)) { raw.Position = 0; raw.CopyTo(zl); }
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BE(ihdr, 0, (uint)w);
        BE(ihdr, 4, (uint)h);
        ihdr[8] = 8;    // bit depth
        ihdr[9] = 2;    // truecolour
        Chunk(png, "IHDR", ihdr);
        Chunk(png, "IDAT", z.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    /// <summary>The rectangle (<paramref name="x"/>,<paramref name="y"/>,<paramref name="w"/>,<paramref name="h"/>) of
    /// <paramref name="p"/>, clamped to the image. Throws when nothing is left.</summary>
    public static PuppetPixels Crop(PuppetPixels p, int x, int y, int w, int h)
    {
        int x0 = Math.Clamp(x, 0, p.Width), y0 = Math.Clamp(y, 0, p.Height);
        int x1 = Math.Clamp(x + w, 0, p.Width), y1 = Math.Clamp(y + h, 0, p.Height);
        if (x1 <= x0 || y1 <= y0) throw new ArgumentException("the crop is outside the screenshot");
        int cw = x1 - x0, ch = y1 - y0;
        var dst = new byte[cw * ch * 4];
        for (int r = 0; r < ch; r++)
            Buffer.BlockCopy(p.Bgra, ((y0 + r) * p.Width + x0) * 4, dst, r * cw * 4, cw * 4);
        return new PuppetPixels(dst, cw, ch);
    }

    /// <summary>
    /// Bounding box of the pixels that differ between two same-size frames (per-channel difference above
    /// <paramref name="threshold"/>), or null when nothing changed (or the sizes differ: treat as "everything").
    /// </summary>
    public static ScreenRect? Changed(PuppetPixels? before, PuppetPixels after, int threshold = 24)
    {
        if (before is null || before.Width != after.Width || before.Height != after.Height)
            return new ScreenRect(0, 0, after.Width, after.Height);
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        var a = before.Bgra; var b = after.Bgra;
        for (int y = 0; y < after.Height; y++)
        {
            int row = y * after.Width * 4;
            for (int x = 0; x < after.Width; x++)
            {
                int i = row + x * 4;
                if (Math.Abs(a[i] - b[i]) > threshold || Math.Abs(a[i + 1] - b[i + 1]) > threshold || Math.Abs(a[i + 2] - b[i + 2]) > threshold)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }
        return maxX < 0 ? null : new ScreenRect(minX, minY, maxX - minX + 1, maxY - minY + 1);
    }

    /// <summary>True when any pixel differs (same rule as <see cref="Changed"/>), stopping at the first one: the cheap
    /// check for "send this frame?" (no bounding box needed).</summary>
    public static bool Differs(PuppetPixels? before, PuppetPixels after, int threshold = 24)
    {
        if (before is null || before.Width != after.Width || before.Height != after.Height) return true;
        var a = before.Bgra; var b = after.Bgra;
        for (int i = 0; i < b.Length; i += 4)
            if (Math.Abs(a[i] - b[i]) > threshold || Math.Abs(a[i + 1] - b[i + 1]) > threshold || Math.Abs(a[i + 2] - b[i + 2]) > threshold)
                return true;
        return false;
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        BE(len, 0, (uint)data.Length);
        s.Write(len);
        var td = new byte[4 + data.Length];
        System.Text.Encoding.ASCII.GetBytes(type, 0, 4, td, 0);
        Buffer.BlockCopy(data, 0, td, 4, data.Length);
        s.Write(td);
        var crc = new byte[4];
        BE(crc, 0, Crc32(td));
        s.Write(crc);
    }

    private static readonly uint[] CrcTable = BuildCrc();

    private static uint[] BuildCrc()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }

    internal static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint c = 0xFFFFFFFFu;
        foreach (byte b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    private static void BE(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }
}

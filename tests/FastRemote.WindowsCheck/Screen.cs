using System.IO.Compression;
using System.Runtime.InteropServices;

namespace FastRemote.WindowsCheck;

/// <summary>Reads the screen, to see what a person would see.</summary>
internal static unsafe partial class Screen
{
    public sealed record Picture(int Width, int Height, uint[] Pixels)
    {
        public int Colors => Pixels.Select(p => p & 0xF0F0F0).Distinct().Count();
        public uint At(int x, int y) => Pixels[y * Width + x] & 0xFFFFFF;
    }

    public static Picture Take(int x, int y, int width, int height)
    {
        var screen = GetDC(0);
        var memory = CreateCompatibleDC(screen);
        var header = new Header { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
        uint* bits;
        var bitmap = CreateDIBSection(screen, &header, 0, &bits, 0, 0);
        var before = SelectObject(memory, bitmap);
        const uint copyWithLayers = 0x00CC0020 | 0x40000000;
        BitBlt(memory, 0, 0, width, height, screen, x, y, copyWithLayers);
        GdiFlush();
        var pixels = new ReadOnlySpan<uint>(bits, width * height).ToArray();
        SelectObject(memory, before);
        DeleteObject(bitmap);
        DeleteDC(memory);
        ReleaseDC(0, screen);
        return new Picture(width, height, pixels);
    }

    public static void Save(Picture picture, string path)
    {
        using var file = File.Create(path);
        file.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]);
        var head = new byte[13];
        Big(head, 0, picture.Width);
        Big(head, 4, picture.Height);
        (head[8], head[9]) = (8, 2);
        Chunk(file, "IHDR", head);
        using var packed = new MemoryStream();
        using (var zip = new ZLibStream(packed, CompressionLevel.Fastest, true))
        {
            var row = new byte[picture.Width * 3 + 1];
            for (var y = 0; y < picture.Height; y++)
            {
                for (var x = 0; x < picture.Width; x++)
                {
                    var p = picture.Pixels[y * picture.Width + x];
                    (row[x * 3 + 1], row[x * 3 + 2], row[x * 3 + 3]) = ((byte)(p >> 16), (byte)(p >> 8), (byte)p);
                }
                zip.Write(row);
            }
        }
        Chunk(file, "IDAT", packed.ToArray());
        Chunk(file, "IEND", []);
    }

    private static void Chunk(Stream file, string name, byte[] data)
    {
        var part = new byte[data.Length + 4];
        for (var i = 0; i < 4; i++) part[i] = (byte)name[i];
        data.CopyTo(part, 4);
        var number = new byte[4];
        Big(number, 0, data.Length);
        file.Write(number);
        file.Write(part);
        var crc = 0xFFFFFFFFu;
        foreach (var b in part)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320u : crc >> 1;
        }
        Big(number, 0, (int)~crc);
        file.Write(number);
    }

    private static void Big(byte[] to, int at, int value)
    {
        for (var i = 0; i < 4; i++) to[at + i] = (byte)(value >> 24 - i * 8);
    }

    private struct Header
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize;
        public int XPerMeter, YPerMeter;
        public uint Used, Important;
    }

    [LibraryImport("user32")] private static partial nint GetDC(nint window);
    [LibraryImport("user32")] private static partial int ReleaseDC(nint window, nint dc);
    [LibraryImport("gdi32")] private static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32")] private static partial nint CreateDIBSection(nint dc, Header* header, uint usage, uint** bits, nint section, uint offset);
    [LibraryImport("gdi32")] private static partial nint SelectObject(nint dc, nint thing);
    [LibraryImport("gdi32")] private static partial int DeleteObject(nint thing);
    [LibraryImport("gdi32")] private static partial int DeleteDC(nint dc);
    [LibraryImport("gdi32")] private static partial int GdiFlush();
    [LibraryImport("gdi32")] private static partial int BitBlt(nint to, int x, int y, int width, int height, nint from, int fromX, int fromY, uint how);
}

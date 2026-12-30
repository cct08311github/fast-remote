using System.Buffers.Binary;

namespace FastRemote.Core;

/// <summary>
/// One VNC desktop. The reader owns it until it hands the frame to the view, which copies it before the next update.
/// Coordinates and message fields are big-endian. We ask for little-endian true colour, one BGRX word per pixel.
/// </summary>
public sealed class VncFrame
{
    // Two 4K displays side by side fit. One peer cannot ask for an unbounded desktop or work per message.
    internal const int LargestSide = 8192, MostPixels = 16 * 1024 * 1024, MostRectangles = 8192;
    internal const int Raw = 0, CopyRect = 1, DesktopSize = -223;

    private byte[] _pixels = [];
    private readonly byte[] _header = new byte[12];
    // The input writer needs one consistent pair even while the reader is resizing the frame.
    internal sealed record Dimensions(int Width, int Height);
    private volatile Dimensions _size = new(0, 0);
    internal Dimensions Size => _size;
    public int Width => _size.Width;
    public int Height => _size.Height;
    public ReadOnlyMemory<byte> Pixels => _pixels.AsMemory(0, Width * Height * 4);

    internal VncFrame(int width, int height) => Resize(width, height);

    private void Resize(int width, int height)
    {
        if (width is < 1 or > LargestSide || height is < 1 or > LargestSide || width * height > MostPixels)
            throw new InvalidDataException("The VNC desktop size is not supported.");
        var length = width * height * 4;
        if (_pixels.Length < length) _pixels = new byte[length];
        else Array.Clear(_pixels);
        _size = new(width, height);
    }

    private void RequireArea(int x, int y, int width, int height)
    {
        if (width == 0 || height == 0 || x + width > Width || y + height > Height)
            throw new InvalidDataException("The rectangle is outside the VNC desktop.");
    }

    private int Field(int position) => BinaryPrimitives.ReadUInt16BigEndian(_header.AsSpan(position));

    /// <summary>After the update type. A desktop size change needs a new, full update.</summary>
    internal async ValueTask<bool> Update(Stream input, CancellationToken stop)
    {
        await input.ReadExactlyAsync(_header.AsMemory(0, 3), stop).ConfigureAwait(false);
        var count = Field(1);
        if (count > MostRectangles) throw new InvalidDataException("Too many VNC rectangles.");
        var remaining = 2 * MostPixels;
        for (var i = 0; i < count; i++)
        {
            stop.ThrowIfCancellationRequested();
            await input.ReadExactlyAsync(_header, stop).ConfigureAwait(false);
            var (x, y, width, height) = (Field(0), Field(2), Field(4), Field(6));
            var encoding = BinaryPrimitives.ReadInt32BigEndian(_header.AsSpan(8));
            if (encoding == DesktopSize)
            {
                if (i != count - 1) throw new InvalidDataException("A desktop size change must end the update.");
                Resize(width, height);
                return true;
            }
            RequireArea(x, y, width, height);
            remaining -= width * height;
            if (remaining < 0) throw new InvalidDataException("The VNC update is too large.");
            switch (encoding)
            {
                case Raw:
                    if (width == Width)
                        await input.ReadExactlyAsync(_pixels.AsMemory(y * Width * 4, width * height * 4), stop).ConfigureAwait(false);
                    else
                        for (var row = y; row < y + height; row++)
                            await input.ReadExactlyAsync(_pixels.AsMemory((row * Width + x) * 4, width * 4), stop).ConfigureAwait(false);
                    break;
                case CopyRect:
                    await input.ReadExactlyAsync(_header.AsMemory(0, 4), stop).ConfigureAwait(false);
                    var (left, top) = (Field(0), Field(2));
                    RequireArea(left, top, width, height);
                    // Span.CopyTo handles overlap within a row. Moving down needs the bottom row first.
                    for (var line = 0; line < height; line++)
                    {
                        var row = top < y ? height - line - 1 : line;
                        _pixels.AsSpan(((top + row) * Width + left) * 4, width * 4)
                            .CopyTo(_pixels.AsSpan(((y + row) * Width + x) * 4, width * 4));
                    }
                    break;
                default:
                    throw new InvalidDataException("Unexpected VNC encoding.");
            }
        }
        return false;
    }

    /// <summary>Map the fitted image, leaving the margins outside. Clamp only to finish an existing drag.</summary>
    public static (int X, int Y)? At(int width, int height, double boxWidth, double boxHeight, double x, double y, bool dragging)
    {
        if (width is < 1 or > LargestSide || height is < 1 or > LargestSide ||
            !double.IsFinite(boxWidth) || !double.IsFinite(boxHeight) || !double.IsFinite(x) || !double.IsFinite(y)) return null;
        var scale = Math.Min(boxWidth / width, boxHeight / height);
        if (scale <= 0) return null;
        var column = (x - (boxWidth - width * scale) / 2) / scale;
        var row = (y - (boxHeight - height * scale) / 2) / scale;
        if (!dragging && (column < 0 || column >= width || row < 0 || row >= height)) return null;
        return ((int)Math.Clamp(column, 0, width - 1), (int)Math.Clamp(row, 0, height - 1));
    }
}

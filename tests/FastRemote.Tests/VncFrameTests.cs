using System.Buffers.Binary;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class VncFrameTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    internal static byte[] Pair(int value) => [(byte)(value >> 8), (byte)value];

    internal static byte[] Rectangle(int x, int y, int width, int height, int encoding, params byte[] data)
    {
        var result = new byte[12 + data.Length];
        Pair(x).CopyTo(result, 0);
        Pair(y).CopyTo(result, 2);
        Pair(width).CopyTo(result, 4);
        Pair(height).CopyTo(result, 6);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(8), encoding);
        data.CopyTo(result, 12);
        return result;
    }

    private static MemoryStream Update(params byte[][] rectangles) =>
        new([0, .. Pair(rectangles.Length), .. rectangles.SelectMany(block => block)]);

    private static byte[] Pixels(params int[] values) => [.. values.SelectMany(v => new byte[] { (byte)v, 2, 3, 0 })];

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-1, 3)]
    [InlineData(42, 0)]
    [InlineData(8193, 1)]
    [InlineData(1, 8193)]
    [InlineData(8192, 2049)]
    [InlineData(65535, 65535)]
    public void Rejects_bad_sizes_before_allocating(int width, int height) =>
        Assert.Throws<InvalidDataException>(() => new VncFrame(width, height));

    [Fact]
    public async Task Rows_have_their_own_stride_and_copying_can_overlap_in_either_direction()
    {
        var frame = new VncFrame(3, 3);
        using var input = Update(Rectangle(0, 0, 3, 3, 0, Pixels(1, 2, 3, 4, 5, 6, 7, 8, 9)),
            Rectangle(1, 0, 1, 2, 0, Pixels(10, 11)), Rectangle(1, 1, 2, 2, 1, 0, 0, 0, 0));
        Assert.False(await frame.Update(input, None));
        Assert.Equal(Pixels(1, 10, 3, 4, 1, 10, 7, 4, 11), frame.Pixels.ToArray());
        using var again = Update(Rectangle(0, 0, 2, 2, 1, 0, 1, 0, 1), Rectangle(1, 2, 2, 1, 1, 0, 0, 0, 2));
        Assert.False(await frame.Update(again, None));
        Assert.Equal(Pixels(1, 10, 3, 4, 11, 10, 7, 7, 4), frame.Pixels.ToArray());
        Assert.Equal(again.Length, again.Position);
    }

    [Fact]
    public async Task Only_the_last_rectangle_can_change_the_size_and_no_old_pixels_reappear()
    {
        var frame = new VncFrame(2, 1);
        using var invalid = Update(Rectangle(0, 0, 1, 1, -223), Rectangle(0, 0, 1, 1, 0, Pixels(1)));
        await Assert.ThrowsAsync<InvalidDataException>(() => frame.Update(invalid, None).AsTask());
        Assert.Equal(2, frame.Width);
        using var smaller = Update(Rectangle(0, 0, 2, 1, 0, Pixels(1, 2)), Rectangle(0, 0, 1, 1, -223));
        Assert.True(await frame.Update(smaller, None));
        Assert.Equal(new byte[4], frame.Pixels.ToArray());
        using var taller = Update(Rectangle(0, 0, 1, 2, -223));
        Assert.True(await frame.Update(taller, None));
        Assert.Equal((1, 2), (frame.Width, frame.Height));
        Assert.Equal(new byte[8], frame.Pixels.ToArray());
    }

    [Fact]
    public async Task Out_of_range_sources_destinations_encodings_and_long_lists_are_refused()
    {
        var frame = new VncFrame(2, 2);
        foreach (var bad in new[]
        {
            Rectangle(0, 0, 1, 0, 0), Rectangle(0, 0, 0, 1, 1), Rectangle(1, 1, 2, 2, 0),
            Rectangle(65535, 0, 1, 1, 0), Rectangle(0, 65535, 1, 1, 1), Rectangle(0, 0, 1, 1, int.MaxValue),
            Rectangle(0, 0, 2, 2, 1, 0, 1, 0, 0), Rectangle(0, 0, 1, 1, 1, 0, 0, 0, 2),
            Rectangle(0, 0, 0, 2, -223), Rectangle(0, 0, 8192, 8192, -223),
        })
        {
            using var input = Update(bad);
            await Assert.ThrowsAsync<InvalidDataException>(() => frame.Update(input, None).AsTask());
        }
        using var many = new MemoryStream([0, 255, 255]);
        await Assert.ThrowsAsync<InvalidDataException>(() => frame.Update(many, None).AsTask());
        Assert.Equal(new byte[16], frame.Pixels.ToArray());
    }

    [Fact]
    public async Task Every_incomplete_header_payload_and_copy_stops_before_display()
    {
        using var input = Update(Rectangle(0, 0, 2, 2, 0, Pixels(1, 2, 3, 4)), Rectangle(0, 0, 1, 1, 1, 0, 1, 0, 1));
        var bytes = input.ToArray();
        for (var i = 0; i < bytes.Length; i++)
        {
            using var shortRead = new MemoryStream(bytes, 0, i);
            await Assert.ThrowsAsync<EndOfStreamException>(() => new VncFrame(2, 2).Update(shortRead, None).AsTask());
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new VncFrame(2, 2).Update(input, new CancellationToken(true)).AsTask());
    }

    [Fact]
    public async Task Short_random_updates_never_change_the_shape_outside_the_limits()
    {
        var random = new Random(9173);
        for (var n = 0; n < 2000; n++)
        {
            var frame = new VncFrame(13, 7);
            var raw = new byte[random.Next(3, 130)];
            random.NextBytes(raw);
            raw[1] = 0;
            raw[2] = (byte)random.Next(4);
            if (raw.Length >= 15 && n % 2 == 0)
                Rectangle(random.Next(15), random.Next(8), random.Next(15), random.Next(8), random.Next(3)).CopyTo(raw, 3);
            using var data = new MemoryStream(raw);
            try { await frame.Update(data, None); }
            catch (Exception problem) when (problem is InvalidDataException or EndOfStreamException) { }
            Assert.InRange(frame.Pixels.Length, 4, VncFrame.MostPixels * 4);
            Assert.Equal(frame.Width * frame.Height * 4, frame.Pixels.Length);
        }
    }

    [Fact]
    public void Only_the_image_accepts_clicks_and_an_existing_drag_can_finish_at_an_edge()
    {
        Assert.Null(VncFrame.At(100, 50, 300, 300, 150, 74, false));
        Assert.Null(VncFrame.At(100, 50, 300, 300, 150, 225, false));
        Assert.Equal((50, 25), VncFrame.At(100, 50, 300, 300, 150, 150, false));
        Assert.Equal((0, 0), VncFrame.At(100, 50, 300, 300, 0, 75, false));
        Assert.Equal((99, 49), VncFrame.At(100, 50, 300, 300, 301, 330, true));
        Assert.Null(VncFrame.At(100, 50, 300, 300, double.NaN, 150, true));
        Assert.Null(VncFrame.At(100, 50, 0, 300, 0, 0, true));
    }
}

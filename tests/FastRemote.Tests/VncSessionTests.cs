using System.Buffers.Binary;
using System.Collections;
using System.Security.Cryptography;
using System.Text;
using FastRemote.Core;
using Xunit;
using static FastRemote.Tests.VncFrameTests;

namespace FastRemote.Tests;

public sealed class VncSessionTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    // A separate, fragmented input and output. No sockets, local or remote, or saved sign-ins.
    private sealed class Wire(byte[] input) : MemoryStream(input, writable: false)
    {
        private readonly MemoryStream _sent = new();
        public byte[] Sent => _sent.ToArray();

        public bool WaitAtEnd { get; init; }

        private static async ValueTask<int> Pending(CancellationToken stop)
        {
            await Task.Delay(Timeout.Infinite, stop);
            return 0;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken stop = default) =>
            WaitAtEnd && Position == Length ? Pending(stop) : base.ReadAsync(buffer[..Math.Min(3, buffer.Length)], stop);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken stop = default) =>
            _sent.WriteAsync(buffer, stop);

        protected override void Dispose(bool disposing)
        {
            if (disposing) _sent.Dispose();
            base.Dispose(disposing);
        }
    }

    private static byte[] Password() => [.. Enumerable.Range(0, 8).Select(_ => (byte)RandomNumberGenerator.GetInt32(33, 125))];

    private static byte[] Size(int count)
    {
        var result = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(result, count);
        return result;
    }

    private static byte[] Welcome(int version) => Encoding.ASCII.GetBytes($"RFB 003.00{version}\n");

    private static byte[] Start(int version, byte[] challenge, int result = 0, int nameSize = 2) =>
    [
        .. Welcome(version), .. (version == 3 ? Size(2) : new byte[] { 3, 1, 2, 16 }), .. challenge, .. Size(result),
        .. Pair(300), .. Pair(100), .. new byte[16], .. Size(nameSize), 80, 67,
    ];

    [Theory]
    [InlineData(3, 1)]
    [InlineData(7, 7)]
    [InlineData(8, 8)]
    public async Task A_shared_view_uses_the_password_method_and_requests_a_whole_frame(int minor, int length)
    {
        var challenge = RandomNumberGenerator.GetBytes(16);
        using var wire = new Wire(Start(minor, challenge));
        var password = Password()[..length];
        using var session = await VncSession.Open(wire, password, None);
        var sent = wire.Sent;
        Assert.Equal(Welcome(minor), sent[..12]);
        var offset = minor == 3 ? 12 : 13;
        if (minor != 3) Assert.Equal(2, sent[12]);
        var key = new byte[8];
        for (var i = 0; i < password.Length; i++)
        {
            var bits = new BitArray(new[] { password[i] });
            new BitArray(bits.Cast<bool>().Reverse().ToArray()).CopyTo(key, i);
        }
        using var cipher = DES.Create();
        cipher.Key = key;
        Assert.True(cipher.EncryptEcb(challenge, PaddingMode.None).AsSpan().SequenceEqual(sent.AsSpan(offset, 16)));
        Assert.Equal(1, sent[offset + 16]);
        Assert.Equal(new byte[] { 0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0 }, sent[(offset + 17)..(offset + 37)]);
        Assert.Equal<byte>([2, 0, 0, 3, .. Size(1), .. Size(0), .. Size(-223)], sent[^26..^10]);
        Assert.Equal(new byte[] { 3, 0, 0, 0, 0, 0, 1, 44, 0, 100 }, sent[^10..]);
        Assert.Equal((300, 100), (session.Frame.Width, session.Frame.Height));
        Assert.Equal(wire.Length, wire.Position);
    }

    [Fact]
    public async Task Unsupported_versions_and_methods_never_start_a_session()
    {
        foreach (var message in new byte[][]
        {
            Welcome(6), [.. Welcome(3), .. Size(1)], [.. Welcome(7), 1, 1], [.. Welcome(8), 0], [.. Welcome(8), 2, 16, 1],
        })
        {
            using var wire = new Wire(message);
            await Assert.ThrowsAsync<NotSupportedException>(() => VncSession.Open(wire, Password(), None));
            Assert.Equal(message.Length == 12 ? 0 : 12, wire.Sent.Length);
        }
    }

    [Fact]
    public async Task A_refusal_does_not_retry_or_display_the_server_text()
    {
        using var wire = new Wire(Start(8, RandomNumberGenerator.GetBytes(16), result: 1));
        await Assert.ThrowsAsync<VncRefused>(() => VncSession.Open(wire, Password(), None));
        Assert.Equal(29, wire.Sent.Length);
        Assert.Equal(36, wire.Position);
    }

    [Fact]
    public async Task Bad_password_length_and_oversized_desktop_names_are_not_truncated()
    {
        foreach (var password in new[] { Array.Empty<byte>(), new byte[1], new byte[9] })
        {
            using var wire = new Wire([]);
            await Assert.ThrowsAsync<ArgumentException>(() => VncSession.Open(wire, password, None));
            Assert.Empty(wire.Sent);
        }
        using var longName = new Wire(Start(8, RandomNumberGenerator.GetBytes(16), nameSize: -1));
        await Assert.ThrowsAsync<InvalidDataException>(() => VncSession.Open(longName, Password(), None));
    }

    [Fact]
    public async Task A_size_change_requests_every_pixel_and_a_normal_update_only_requests_the_next_changes()
    {
        using var wire = new Wire([.. Start(8, RandomNumberGenerator.GetBytes(16)),
            0, 0, 0, 1, .. Rectangle(0, 0, 1, 2, -223),
            0, 0, 0, 1, .. Rectangle(0, 0, 1, 2, 0, 1, 2, 3, 0, 4, 5, 6, 0)]);
        using var session = await VncSession.Open(wire, Password(), None);
        Assert.Equal(VncNotice.Size, (await session.Read(false, None)).Notice);
        Assert.Equal(new byte[] { 3, 0, 0, 0, 0, 0, 0, 1, 0, 2 }, wire.Sent[^10..]);
        Assert.Equal(VncNotice.Frame, (await session.Read(false, None)).Notice);
        Assert.Equal(new byte[] { 3, 1, 0, 0, 0, 0, 0, 1, 0, 2 }, wire.Sent[^10..]);
        Assert.Equal(new byte[] { 1, 2, 3, 0, 4, 5, 6, 0 }, session.Frame.Pixels.ToArray());
        await Assert.ThrowsAsync<EndOfStreamException>(() => session.Read(false, None).AsTask());
    }

    [Fact]
    public async Task Palette_bell_and_clipboard_have_separate_messages_and_never_trigger_a_reply()
    {
        using var wire = new Wire([.. Start(8, RandomNumberGenerator.GetBytes(16)),
            1, 0, 0, 0, 0, 1, .. new byte[6], 2,
            3, 0, 0, 0, .. Size(4), 97, 98, 99, 100,
            3, 0, 0, 0, .. Size(3), 97, 10, 233,
            3, 0, 0, 0, .. Size(1), 0,
            3, 0, 0, 0, .. Size(VncSession.MostText + 1)]);
        using var session = await VncSession.Open(wire, Password(), None);
        var had = wire.Sent.Length;
        Assert.Equal(new VncUpdate(VncNotice.Ignored), await session.Read(true, None));
        Assert.Equal(new VncUpdate(VncNotice.Bell), await session.Read(true, None));
        Assert.Equal(new VncUpdate(VncNotice.Ignored), await session.Read(false, None));
        Assert.Equal(new VncUpdate(VncNotice.Text, "a" + Environment.NewLine + "é"), await session.Read(true, None));
        Assert.Equal(new VncUpdate(VncNotice.Ignored), await session.Read(true, None));
        await Assert.ThrowsAsync<InvalidDataException>(() => session.Read(false, None).AsTask());
        Assert.Equal(had, wire.Sent.Length);
    }

    [Fact]
    public async Task Both_directions_keep_Latin1_controls_except_for_CR_and_LF()
    {
        byte[] content = [0x0c, 13, 0x85, 10, 0x0b, 13, 10, 0xff];
        using var wire = new Wire([.. Start(8, RandomNumberGenerator.GetBytes(16)), 3, 0, 0, 0, .. Size(content.Length), .. content]);
        using var session = await VncSession.Open(wire, Password(), None);
        var had = wire.Sent.Length;
        var update = await session.Read(true, None);
        Assert.Equal(string.Join(Environment.NewLine, "\f", "\u0085", "\v", "ÿ"), update.Text);
        await session.SendText(Encoding.Latin1.GetString(content), None);
        Assert.Equal<byte>([6, 0, 0, 0, .. Size(7), 0x0c, 10, 0x85, 10, 0x0b, 10, 0xff], wire.Sent[had..]);
    }

    [Fact]
    public async Task A_pending_read_allows_input_and_stops_on_cancellation()
    {
        using var wire = new Wire(Start(8, RandomNumberGenerator.GetBytes(16))) { WaitAtEnd = true };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var session = await VncSession.Open(wire, Password(), stop.Token);
        var reading = session.Read(false, stop.Token).AsTask();
        Assert.False(reading.IsCompleted);
        await session.Key(0xff0d, true, stop.Token);
        Assert.Equal<byte>([4, 1, 0, 0, .. Size(0xff0d)], wire.Sent[^8..]);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task User_input_is_written_in_order_and_unsupported_text_is_never_replaced()
    {
        using var wire = new Wire([.. Start(8, RandomNumberGenerator.GetBytes(16)), 44]);
        using var session = await VncSession.Open(wire, Password(), None);
        var had = wire.Sent.Length;
        await session.Key(0xff0d, true, None);
        await session.Key(0xff0d, false, None);
        await session.Pointer(1, 299, 99, None);
        await session.SendText("é\r\na", None);
        byte[] expected =
        [
            4, 1, 0, 0, .. Size(0xff0d), 4, 0, 0, 0, .. Size(0xff0d), 5, 1, 1, 43, 0, 99,
            6, 0, 0, 0, .. Size(3), 233, 10, 97,
        ];
        Assert.Equal(expected, wire.Sent[had..]);
        foreach (var invalid in new[] { "中文", "a\0b", "", new string('x', VncSession.MostText + 1) })
            await Assert.ThrowsAsync<ArgumentException>(() => session.SendText(invalid, None));
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = session.Pointer(0, 300, 0, None); });
        await Assert.ThrowsAsync<InvalidDataException>(() => session.Read(true, None).AsTask());
        Assert.Equal(expected, wire.Sent[had..]);
    }
}

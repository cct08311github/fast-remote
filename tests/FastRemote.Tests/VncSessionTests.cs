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

        public Task? Hold { get; set; }
        public readonly TaskCompletionSource Released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken stop = default)
        {
            if (Hold is { } delay) await delay.WaitAsync(stop);
            await _sent.WriteAsync(buffer, stop);
            if (buffer.Length == 8 && buffer.Span[0] == 4 && buffer.Span[1] == 0) Released.TrySetResult();
        }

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
    public async Task Movement_is_coalesced_but_not_across_buttons_or_key_strokes()
    {
        using var wire = new Wire(Start(8, RandomNumberGenerator.GetBytes(16)));
        using var session = await VncSession.Open(wire, Password(), None);
        var had = wire.Sent.Length;
        var input = new VncInput();
        for (var i = 0; i < 4000; i++) Assert.True(input.Pointer(0, i % 100, 4, 300, 100));
        Assert.True(input.Pointer(1, 7, 5, 300, 100));
        Assert.True(input.Pointer(1, 8, 6, 300, 100));
        Assert.True(input.Pointer(1, 9, 7, 300, 100));
        Assert.True(input.Key(0xffe1, true));
        Assert.True(input.Pointer(1, 10, 8, 300, 100));
        Assert.True(input.Pointer(0, 10, 8, 300, 100));
        Assert.True(input.Key(0xffe1, false));
        Assert.True(input.Text("A"));
        Assert.False(input.Text("B"));
        using var stop = new CancellationTokenSource();
        var writing = input.Send(session, () => true, stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal<byte>([
            5, 0, 0, 99, 0, 4, 5, 1, 0, 7, 0, 5, 5, 1, 0, 9, 0, 7,
            4, 1, 0, 0, .. Size(0xffe1), 5, 1, 0, 10, 0, 8, 5, 0, 0, 10, 0, 8,
            4, 0, 0, 0, .. Size(0xffe1), 6, 0, 0, 0, .. Size(1), 65,
        ], wire.Sent[had..]);
    }

    [Fact]
    public async Task No_queued_click_after_resize_or_queued_text_after_sharing_stops()
    {
        using var wire = new Wire(Start(8, RandomNumberGenerator.GetBytes(16)));
        using var session = await VncSession.Open(wire, Password(), None);
        var had = wire.Sent.Length;
        var input = new VncInput();
        Assert.False(input.Pointer(1, -1, 0, 300, 100));
        Assert.True(input.Pointer(1, 10, 10, 200, 200));
        Assert.True(input.Pointer(0, 10, 10, 200, 200));
        Assert.True(input.Text("a"));
        using var stop = new CancellationTokenSource();
        var writing = input.Send(session, () => false, stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(had, wire.Sent.Length);
    }

    [Fact]
    public void The_input_queue_has_a_bound_and_never_silently_loses_a_key()
    {
        var input = new VncInput();
        Assert.False(input.Key(0, true));
        for (var i = 0; i < 256; i++) Assert.True(input.Key(0xff0d, i % 2 == 0));
        Assert.False(input.Key(0xff0d, false));
        Assert.False(input.Text("a"));
        Assert.False(input.Pointer(1, 1, 1, 10, 10));
    }

    [Fact]
    public async Task Revoking_sharing_while_text_waits_for_the_writer_prevents_the_write()
    {
        using var wire = new Wire(Start(8, RandomNumberGenerator.GetBytes(16)));
        using var session = await VncSession.Open(wire, Password(), None);
        var had = wire.Sent.Length;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.Hold = gate.Task;
        var first = session.Key(0xff51, true, None);
        var sharing = true;
        var input = new VncInput();
        Assert.True(input.Text("waiting"));
        Assert.True(input.Key(0xff51, false));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var writing = input.Send(session, () => Volatile.Read(ref sharing), stop.Token);
        Volatile.Write(ref sharing, false);
        gate.SetResult();
        await first;
        await wire.Released.Task.WaitAsync(stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing);
        Assert.Equal<byte>([4, 1, 0, 0, .. Size(0xff51), 4, 0, 0, 0, .. Size(0xff51)], wire.Sent[had..]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_resize_while_waiting_for_the_writer_only_releases_a_button_that_was_down(bool drag)
    {
        using var wire = new Wire([.. Start(8, RandomNumberGenerator.GetBytes(16)),
            0, 0, 0, 1, .. Rectangle(0, 0, 1, 2, -223)]);
        using var session = await VncSession.Open(wire, Password(), None);
        var had = wire.Sent.Length;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.Hold = gate.Task;
        var input = new VncInput();
        var first = drag ? Task.CompletedTask : session.Key(0xff51, true, None);
        if (drag)
        {
            Assert.True(input.Pointer(1, 8, 6, 300, 100));
            Assert.True(input.Key(0xff51, true));
        }
        Assert.True(input.Pointer(1, 299, 99, 300, 100));
        Assert.True(input.Pointer(0, 299, 99, 300, 100));
        Assert.True(input.Key(0xff51, false));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var writing = input.Send(session, () => false, stop.Token);
        var resizing = session.Read(false, stop.Token);
        Assert.Equal(1, session.Frame.Width);
        gate.SetResult();
        await first;
        Assert.Equal(VncNotice.Size, (await resizing).Notice);
        await wire.Released.Task.WaitAsync(stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing);
        var sent = wire.Sent[had..];
        Assert.Equal(16 + 10 + (drag ? 12 : 0), sent.Length);
        if (drag)
        {
            Assert.Equal<byte>([5, 1, 0, 8, 0, 6], sent[..6]);
            Assert.True(sent.AsSpan().IndexOf(new byte[] { 5, 0, 0, 0, 0, 1 }) >= 0);
        }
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

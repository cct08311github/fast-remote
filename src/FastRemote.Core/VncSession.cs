using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace FastRemote.Core;

public enum VncNotice { Frame, Size, Text, Bell, Ignored }

public readonly record struct VncUpdate(VncNotice Notice, string? Text = null);

/// <summary>The VNC server did not accept this sign-in. No server-supplied message is displayed or logged.</summary>
public sealed class VncRefused() : Exception("The VNC server did not accept the sign-in.");

/// <summary>
/// A single RFB session (RFC 6143 with errata). The owner supplies the transport and disposes it after the reader and
/// writer end. There is one reader, and one writer for user input. Frame requests share the writer's turn.
/// </summary>
public sealed class VncSession : IDisposable
{
    public const int MostText = 256 * 1024;
    private readonly Stream _wire;
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly byte[] _header = new byte[7];
    public VncFrame Frame { get; }

    private VncSession(Stream wire, int width, int height) => (_wire, Frame) = (wire, new(width, height));

    public void Dispose() => _writing.Dispose();

    /// <summary>Only standard VNC password sign-in, once. Never choose a session without authentication.</summary>
    public static async Task<VncSession> Open(Stream wire, ReadOnlyMemory<byte> password, CancellationToken stop)
    {
        if (password.Length is < 1 or > 8 || password.Span.Contains((byte)0))
            throw new ArgumentException("The VNC password must fit in eight non-zero bytes.", nameof(password));
        var header = new byte[24];
        await wire.ReadExactlyAsync(header.AsMemory(0, 12), stop).ConfigureAwait(false);
        var minor = Version(header.AsSpan(0, 12));
        await wire.WriteAsync(header.AsMemory(0, 12), stop).ConfigureAwait(false);
        if (minor == 3)
        {
            await wire.ReadExactlyAsync(header.AsMemory(0, 4), stop).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32BigEndian(header) != 2) throw Method();
        }
        else
        {
            await wire.ReadExactlyAsync(header.AsMemory(0, 1), stop).ConfigureAwait(false);
            if (header[0] == 0) throw Method();
            var methods = new byte[header[0]];
            await wire.ReadExactlyAsync(methods, stop).ConfigureAwait(false);
            if (!methods.Contains((byte)2)) throw Method();
            await wire.WriteAsync(new byte[] { 2 }, stop).ConfigureAwait(false);
        }

        var challenge = new byte[16];
        await wire.ReadExactlyAsync(challenge, stop).ConfigureAwait(false);
        var answer = Answer(challenge, password.Span);
        try { await wire.WriteAsync(answer, stop).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(answer); }
        await wire.ReadExactlyAsync(header.AsMemory(0, 4), stop).ConfigureAwait(false);
        if (BinaryPrimitives.ReadUInt32BigEndian(header) != 0) throw new VncRefused();

        // Sharing is requested so that opening this viewer does not ask the server to disconnect another one.
        await wire.WriteAsync(new byte[] { 1 }, stop).ConfigureAwait(false);
        await wire.ReadExactlyAsync(header, stop).ConfigureAwait(false);
        var name = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(20));
        if (name > 64 * 1024) throw new InvalidDataException("The desktop name is too long.");
        await Skip(wire, (int)name, stop).ConfigureAwait(false);
        var session = new VncSession(wire, BinaryPrimitives.ReadUInt16BigEndian(header), BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2)));
        try
        {
            // SetPixelFormat and SetEncodings. Every server understands Raw. Only ask for encodings we can read.
            byte[] setup =
            [
                0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0,
                2, 0, 0, 3, 0, 0, 0, VncFrame.CopyRect, 0, 0, 0, VncFrame.Raw, 255, 255, 255, unchecked((byte)VncFrame.DesktopSize),
            ];
            await wire.WriteAsync(setup, stop).ConfigureAwait(false);
            await session.Request(false, stop).ConfigureAwait(false);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private static NotSupportedException Method() => new("Standard VNC password sign-in is not offered.");

    private static int Version(ReadOnlySpan<byte> version) =>
        version.SequenceEqual("RFB 003.008\n"u8) ? 8 :
        version.SequenceEqual("RFB 003.007\n"u8) ? 7 :
        version.SequenceEqual("RFB 003.003\n"u8) ? 3 :
        throw new NotSupportedException("The server does not offer a supported RFB version.");

    // The legacy VNC protocol specifies DES with the bits in each password byte in reverse order.
    // This authenticates the viewer. Only the SSH transport encrypts the session.
    private static byte[] Answer(byte[] challenge, ReadOnlySpan<byte> password)
    {
        var key = new byte[8];
        try
        {
            for (var i = 0; i < password.Length; i++)
                for (var bit = 0; bit < 8; bit++)
                    key[i] = (byte)((key[i] << 1) | ((password[i] >> bit) & 1));
            using var des = DES.Create();
            des.Key = key;
            return des.EncryptEcb(challenge, PaddingMode.None);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>Read one server message. The caller displays the frame before asking for another message.</summary>
    public async ValueTask<VncUpdate> Read(bool allowText, CancellationToken stop)
    {
        await _wire.ReadExactlyAsync(_header.AsMemory(0, 1), stop).ConfigureAwait(false);
        switch (_header[0])
        {
            case 0:
                var resized = await Frame.Update(_wire, stop).ConfigureAwait(false);
                await Request(!resized, stop).ConfigureAwait(false);
                return new(resized ? VncNotice.Size : VncNotice.Frame);
            case 1:
                // We use true colour. Ignore any palette changes still in flight.
                await _wire.ReadExactlyAsync(_header.AsMemory(0, 5), stop).ConfigureAwait(false);
                await Skip(_wire, 6 * BinaryPrimitives.ReadUInt16BigEndian(_header.AsSpan(3)), stop).ConfigureAwait(false);
                return new(VncNotice.Ignored);
            case 2: return new(VncNotice.Bell);
            case 3:
                await _wire.ReadExactlyAsync(_header, stop).ConfigureAwait(false);
                var length = BinaryPrimitives.ReadUInt32BigEndian(_header.AsSpan(3));
                if (length > MostText) throw new InvalidDataException("The VNC text is too long.");
                if (!allowText)
                {
                    await Skip(_wire, (int)length, stop).ConfigureAwait(false);
                    return new(VncNotice.Ignored);
                }
                var bytes = new byte[length];
                try
                {
                    await _wire.ReadExactlyAsync(bytes, stop).ConfigureAwait(false);
                    if (bytes.AsSpan().Contains((byte)0)) return new(VncNotice.Ignored);
                    return new(VncNotice.Text, LineFeeds(Encoding.Latin1.GetString(bytes)).Replace("\n", Environment.NewLine));
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            default: throw new InvalidDataException("Unexpected VNC message.");
        }
    }

    private static async Task Skip(Stream input, int count, CancellationToken stop)
    {
        if (count == 0) return;
        var bytes = new byte[Math.Min(count, 8192)];
        try
        {
            while (count > 0)
            {
                var length = Math.Min(count, bytes.Length);
                await input.ReadExactlyAsync(bytes.AsMemory(0, length), stop).ConfigureAwait(false);
                count -= length;
            }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private async Task Send(byte[] message, CancellationToken stop, Func<bool>? allowed = null)
    {
        await _writing.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            if (allowed is null || allowed()) await _wire.WriteAsync(message, stop).ConfigureAwait(false);
        }
        finally { _writing.Release(); }
    }

    private Task Request(bool incremental, CancellationToken stop)
    {
        byte[] message = [3, incremental ? (byte)1 : (byte)0, 0, 0, 0, 0, 0, 0, 0, 0];
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(6), (ushort)Frame.Width);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(8), (ushort)Frame.Height);
        return Send(message, stop);
    }

    public Task Key(uint symbol, bool down, CancellationToken stop)
    {
        if (symbol == 0) throw new ArgumentOutOfRangeException(nameof(symbol));
        byte[] message = [4, down ? (byte)1 : (byte)0, 0, 0, 0, 0, 0, 0];
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(4), symbol);
        return Send(message, stop);
    }

    public Task Pointer(byte buttons, int x, int y, CancellationToken stop)
    {
        var size = Frame.Size;
        if (x < 0 || x >= size.Width || y < 0 || y >= size.Height) throw new ArgumentOutOfRangeException(nameof(x));
        return SendPointer(buttons, x, y, size.Width, size.Height, 0, stop);
    }

    // The reader may have resized the desktop while an input event waited for another write.
    internal async Task<byte> SendPointer(byte buttons, int x, int y, int width, int height, byte held, CancellationToken stop)
    {
        await _writing.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var size = Frame.Size;
            if (width != size.Width || height != size.Height)
            {
                if (held == 0) return 0;
                buttons = 0;
                x = Math.Min(x, size.Width - 1);
                y = Math.Min(y, size.Height - 1);
            }
            byte[] message = [5, buttons, 0, 0, 0, 0];
            BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(2), (ushort)x);
            BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(4), (ushort)y);
            await _wire.WriteAsync(message, stop).ConfigureAwait(false);
            return buttons;
        }
        finally { _writing.Release(); }
    }

    // ReplaceLineEndings would also convert form feeds and NEL in otherwise valid Latin-1.
    private static string LineFeeds(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    // Standard CutText is Latin-1. Do not replace unsupported characters with question marks.
    public static bool CanShare(string text) => text.Length is > 0 and <= MostText && text.All(c => c is > '\0' and <= '\xff');

    public async Task SendText(string text, CancellationToken stop, Func<bool>? sharing = null)
    {
        if (!CanShare(text)) throw new ArgumentException("Not standard VNC text.", nameof(text));
        var normalized = LineFeeds(text);
        var message = new byte[8 + normalized.Length];
        message[0] = 6;
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(4), (uint)normalized.Length);
        Encoding.Latin1.GetBytes(normalized, message.AsSpan(8));
        try { await Send(message, stop, sharing).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(message); }
    }
}

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CertificateTry;

/// <summary>
/// Reads what a TLS server sends first, up to its certificate, from bytes that come in any pieces. Nothing is decrypted
/// and nothing is changed. Whatever is not a full TLS 1.2 handshake that shows a certificate in the clear ends in a
/// reason to cut: the caller passes nothing on before <see cref="PublicKeyHash"/> is there.
/// </summary>
internal sealed class Handshake
{
    public const int LongestRecord = 16384 + 2048, LongestMessage = 64 * 1024, Most = 128 * 1024;
    private const byte ChangeCipherSpec = 20, Alert = 21, Records = 22;
    private readonly List<byte> _bytes = [], _messages = [];
    private int _total;
    private bool _over;

    /// <summary>Why the connection has to be cut, or null.</summary>
    public string? Cut { get; private set; }
    /// <summary>The SHA-256 of the SubjectPublicKeyInfo of the first certificate.</summary>
    public byte[]? PublicKeyHash { get; private set; }
    public int Version { get; private set; }
    public int SessionIdLength { get; private set; }
    /// <summary>The handshake messages seen in the clear, by name.</summary>
    public List<string> Messages { get; } = [];

    public void Add(ReadOnlySpan<byte> bytes)
    {
        if (_over || Cut is not null) return;
        // Once the certificate is read, more is only listed.
        _total += bytes.Length;
        if (PublicKeyHash is null && _total > Most) { Stop("the handshake is too long before the certificate"); return; }
        _bytes.AddRange(bytes);
        while (!_over && Cut is null && _bytes.Count >= 5)
        {
            var type = _bytes[0];
            if (type is < ChangeCipherSpec or > 23 || _bytes[1] != 3) { Stop("not a TLS record"); return; }
            var length = _bytes[3] << 8 | _bytes[4];
            if (length == 0 || length > LongestRecord) { Stop("a record of a length that TLS does not have"); return; }
            if (_bytes.Count < 5 + length) return;
            switch (type)
            {
                case Records:
                    _messages.AddRange(_bytes.GetRange(5, length));
                    Read();
                    break;
                case ChangeCipherSpec: Stop("no certificate before the change of keys: the session is resumed"); break;
                case Alert: Stop("an alert instead of a handshake"); break;
                default: Stop("data before the certificate"); break;
            }
            if (Cut is null && !_over) _bytes.RemoveRange(0, 5 + length);
        }
    }

    // After the certificate the reason to stop is only the end of the listing.
    private void Stop(string why)
    {
        if (PublicKeyHash is null) Cut = why;
        _over = true;
    }

    private void Read()
    {
        while (Cut is null && !_over && _messages.Count >= 4)
        {
            var type = _messages[0];
            var length = _messages[1] << 16 | _messages[2] << 8 | _messages[3];
            if (length > LongestMessage) { Stop("a handshake message that is too long"); return; }
            if (_messages.Count < 4 + length) return;
            var body = _messages.GetRange(4, length).ToArray();
            _messages.RemoveRange(0, 4 + length);
            Messages.Add(type switch
            {
                2 => "ServerHello", 4 => "NewSessionTicket", 11 => "Certificate", 12 => "ServerKeyExchange", 13 => "CertificateRequest",
                14 => "ServerHelloDone", 22 => "CertificateStatus", _ => $"message {type}",
            });
            if (PublicKeyHash is not null) continue;
            if (Messages.Count == 1)
            {
                if (type != 2) Stop("the first message is no ServerHello");
                else ServerHello(body);
            }
            else if (type == 11) Certificate(body);
            else Stop(type == 4 ? "no certificate: the session is resumed" : "another message where the certificate belongs");
        }
    }

    private void ServerHello(ReadOnlySpan<byte> body)
    {
        if (!TryHello(body, out var version, out var session, out var extensions)) { Stop("a ServerHello that cannot be read"); return; }
        (Version, SessionIdLength) = (version, session);
        // TLS 1.3 says so in an extension, and then everything after this message is encrypted.
        if (extensions.TryGetValue(43, out var selected))
        {
            if (selected.Length != 2) { Stop("a ServerHello that cannot be read"); return; }
            Version = BinaryPrimitives.ReadUInt16BigEndian(selected);
        }
        if (Version == 0x0304) Stop("TLS 1.3: the certificate is encrypted");
        else if (Version != 0x0303) Stop("older than TLS 1.2");
    }

    private void Certificate(byte[] body)
    {
        if (body.Length < 6 || (body[0] << 16 | body[1] << 8 | body[2]) != body.Length - 3) { Stop("a Certificate message that cannot be read"); return; }
        var length = body[3] << 16 | body[4] << 8 | body[5];
        if (length == 0 || length > body.Length - 6) { Stop("a Certificate message that cannot be read"); return; }
        try
        {
            using var certificate = X509CertificateLoader.LoadCertificate(body.AsSpan(6, length));
            PublicKeyHash = SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo());
        }
        catch (CryptographicException) { Stop("a certificate that cannot be read"); }
    }

    /// <summary>What ClientHello and ServerHello share: version, random, session id; then, of a ServerHello, the rest.</summary>
    private static bool TryHello(ReadOnlySpan<byte> body, out int version, out int session, out Dictionary<int, byte[]> extensions)
    {
        (version, session, extensions) = (0, 0, []);
        if (body.Length < 38 || body[34] > 32 || body.Length < 38 + body[34]) return false;
        (version, session) = (BinaryPrimitives.ReadUInt16BigEndian(body), body[34]);
        // Cipher suite and compression.
        return TryExtensions(body[(38 + session)..], extensions);
    }

    private static bool TryExtensions(ReadOnlySpan<byte> rest, Dictionary<int, byte[]> extensions)
    {
        if (rest.Length == 0) return true;
        if (rest.Length < 2 || BinaryPrimitives.ReadUInt16BigEndian(rest) != rest.Length - 2) return false;
        rest = rest[2..];
        while (rest.Length > 0)
        {
            if (rest.Length < 4) return false;
            int type = BinaryPrimitives.ReadUInt16BigEndian(rest), length = BinaryPrimitives.ReadUInt16BigEndian(rest[2..]);
            if (length > rest.Length - 4) return false;
            extensions[type] = rest.Slice(4, length).ToArray();
            rest = rest[(4 + length)..];
        }
        return true;
    }

    /// <summary>What a client offers in the first record of its ClientHello, in words.</summary>
    public static string Offer(ReadOnlySpan<byte> first)
    {
        const string unread = "a ClientHello that could not be read";
        if (first.Length < 9 || first[0] != Records || first[5] != 1) return unread;
        var length = first[6] << 16 | first[7] << 8 | first[8];
        if (length > first.Length - 9 || length < 35) return unread;
        var body = first.Slice(9, length);
        int session = body[34], at = 35 + session;
        if (at + 2 > body.Length) return unread;
        at += 2 + BinaryPrimitives.ReadUInt16BigEndian(body[at..]);
        if (at + 1 > body.Length) return unread;
        at += 1 + body[at];
        var extensions = new Dictionary<int, byte[]>();
        if (at > body.Length || !TryExtensions(body[at..], extensions)) return unread;
        var versions = $"version 0x{BinaryPrimitives.ReadUInt16BigEndian(body):X4}";
        if (extensions.TryGetValue(43, out var list) && list.Length > 0)
            versions = "versions " + string.Join(" ", Enumerable.Range(0, (list.Length - 1) / 2).Select(i => $"0x{BinaryPrimitives.ReadUInt16BigEndian(list.AsSpan(1 + 2 * i)):X4}"));
        var ticket = !extensions.TryGetValue(35, out var t) ? "no ticket extension" : t.Length == 0 ? "asks for a ticket" : "offers a ticket";
        return $"{versions}, session id of {session} bytes, {ticket}";
    }
}

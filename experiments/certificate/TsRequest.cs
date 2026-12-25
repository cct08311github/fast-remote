using System.Buffers.Binary;
using System.Formats.Asn1;

namespace CertificateTry;

/// <summary>
/// The messages of CredSSP, TSRequest in [MS-CSSP] 2.2.1. Only the kinds of their parts are told, never what is in them.
/// </summary>
internal static class TsRequest
{
    public const string Credentials = "authInfo", Proof = "NTLM AUTHENTICATE", Negotiation = "negoTokens", NotOne = "data that is not a TSRequest";
    private const int Longest = 1 << 20;

    /// <summary>The length of the whole element that starts here, 0 when more bytes are needed, -1 when it is no TSRequest.</summary>
    public static int Length(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return 0;
        if (data[0] != 0x30) return -1;
        if (data.Length < 2) return 0;
        int first = data[1], header = 2, length = first;
        if (first >= 0x80)
        {
            var count = first & 0x7F;
            if (count is 0 or > 3) return -1;
            if (data.Length < 2 + count) return 0;
            (header, length) = (2 + count, 0);
            for (var i = 0; i < count; i++) length = length << 8 | data[2 + i];
        }
        if (length > Longest) return -1;
        return data.Length >= header + length ? header + length : 0;
    }

    public static string Describe(ReadOnlyMemory<byte> message)
    {
        try
        {
            List<string> parts = [];
            var request = new AsnReader(message, AsnEncodingRules.BER).ReadSequence();
            while (request.HasData)
            {
                var tag = request.PeekTag();
                var part = request.ReadSequence(tag);
                switch (tag.TagValue)
                {
                    case 0: part.ReadInteger(); break;
                    case 1:
                        var tokens = part.ReadSequence();
                        while (tokens.HasData)
                        {
                            var token = tokens.ReadSequence().ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)).ReadOctetString();
                            parts.Add($"{Negotiation}({Kind(token)}, {token.Length} bytes)");
                        }
                        break;
                    case 2: parts.Add($"{Credentials}({part.ReadOctetString().Length} bytes)"); break;
                    case 3: parts.Add($"pubKeyAuth({part.ReadOctetString().Length} bytes)"); break;
                    case 4: parts.Add($"errorCode(0x{(uint)(long)part.ReadInteger():X8})"); break;
                    case 5: parts.Add("clientNonce"); break;
                    default: parts.Add($"field {tag.TagValue}"); break;
                }
            }
            return parts.Count == 0 ? "TSRequest with the version only" : string.Join("+", parts);
        }
        catch (Exception problem) when (problem is AsnContentException or InvalidOperationException or OverflowException) { return NotOne; }
    }

    private static string Kind(byte[] token)
    {
        var at = token.AsSpan().IndexOf("NTLMSSP\0"u8);
        if (at < 0 || token.Length < at + 12) return "no NTLM message in it";
        return BinaryPrimitives.ReadInt32LittleEndian(token.AsSpan(at + 8)) switch { 1 => "NTLM NEGOTIATE", 2 => "NTLM CHALLENGE", 3 => Proof, var other => $"NTLM type {other}" };
    }
}

/// <summary>Puts one direction of the stream inside TLS together again, up to what is no longer CredSSP.</summary>
internal sealed class TsRequests(Action<int, string> found)
{
    private readonly List<byte> _rest = [];
    private bool _over;

    public void Add(ReadOnlySpan<byte> bytes)
    {
        // Every byte after what is no TSRequest is counted, so that nothing the program sent is left out.
        if (_over) { found(bytes.Length, TsRequest.NotOne); return; }
        _rest.AddRange(bytes);
        while (_rest.Count > 0)
        {
            var all = _rest.ToArray();
            var length = TsRequest.Length(all);
            if (length == 0) return;
            if (length < 0)
            {
                _over = true;
                found(all.Length, TsRequest.NotOne);
                _rest.Clear();
                return;
            }
            found(length, TsRequest.Describe(all.AsMemory(0, length)));
            _rest.RemoveRange(0, length);
        }
    }

    /// <summary>At the end of the stream: what never became a whole TSRequest is other data.</summary>
    public void End()
    {
        if (_rest.Count > 0) found(_rest.Count, TsRequest.NotOne);
        _rest.Clear();
    }
}

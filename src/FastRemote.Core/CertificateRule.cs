using System.Buffers.Binary;

namespace FastRemote.Core;

/// <summary>What to do with the certificate that a Remote Desktop host showed, before any process is started for it.</summary>
public enum CertificateAnswer { Go, AskFirst, AskChanged }

/// <summary>What the host answered to the request for TLS and CredSSP, before TLS.</summary>
public enum Negotiation { Incomplete, CredSsp, NoTls, NoCredSsp, NotRdp }

public static class CertificateRule
{
    /// <summary>The kind of an accepted Remote Desktop certificate among the accepted servers of the list.</summary>
    public const string Kind = "rdp-certificate";

    /// <summary>
    /// A record decides alone: another certificate is asked about, also one that Windows would trust. Without a record one
    /// whose chain and name are valid goes through, and any other is asked about.
    /// </summary>
    public static CertificateAnswer Decide(string? recorded, string shown, bool isValid) =>
        recorded is not null ? string.Equals(recorded, shown, StringComparison.OrdinalIgnoreCase) ? CertificateAnswer.Go : CertificateAnswer.AskChanged
        : isValid ? CertificateAnswer.Go : CertificateAnswer.AskFirst;

    /// <summary>The X.224 connection request that asks for TLS and CredSSP (MS-RDPBCGR 2.2.1.1). It carries no name.</summary>
    public static ReadOnlySpan<byte> Request => [3, 0, 0, 19, 14, 0xE0, 0, 0, 0, 0, 0, 1, 0, 8, 0, 3, 0, 0, 0];

    /// <summary>
    /// The connection confirm, from what has come so far: 11 or 19 bytes and nothing more, since the host has to wait for
    /// TLS to start. Everything else is <see cref="Negotiation.NotRdp"/>.
    /// </summary>
    public static Negotiation Read(ReadOnlySpan<byte> received)
    {
        if (received.Length > 0 && received[0] != 3 || received.Length > 1 && received[1] != 0) return Negotiation.NotRdp;
        if (received.Length < 4) return Negotiation.Incomplete;
        var length = BinaryPrimitives.ReadUInt16BigEndian(received[2..]);
        if (length is not (11 or 19) || received.Length > length) return Negotiation.NotRdp;
        if (received.Length < length) return Negotiation.Incomplete;
        if (received[4] != length - 5 || (received[5] & 0xF0) != 0xD0) return Negotiation.NotRdp;
        // Without negotiation data: a host from before TLS.
        if (length == 11) return Negotiation.NoTls;
        if (BinaryPrimitives.ReadUInt16LittleEndian(received[13..]) != 8) return Negotiation.NotRdp;
        var value = BinaryPrimitives.ReadUInt32LittleEndian(received[15..]);
        return received[11] switch
        {
            // The protocol that the host selected: 2 is CredSSP, the only one that is of use here.
            2 => value switch { 2 => Negotiation.CredSsp, 0 => Negotiation.NoTls, 1 => Negotiation.NoCredSsp, _ => Negotiation.NotRdp },
            // A refusal: 2 and 3 say that the host has no TLS.
            3 => value is 2 or 3 ? Negotiation.NoTls : Negotiation.NoCredSsp,
            _ => Negotiation.NotRdp,
        };
    }
}

public sealed partial record Inventory
{
    private static bool IsCertificate(KnownServer server) => server.Kind == CertificateRule.Kind;

    /// <summary>
    /// The accepted certificate of this address and port, as the SHA-256 of it in hex, or null. Like an SSH key it belongs
    /// to the place and not to a host. Two different ones match nothing, so that the person is asked.
    /// </summary>
    public string? CertificateAt(string address, int port)
    {
        var there = Servers.Where(s => IsCertificate(s) && s.IsAt(address, port)).Select(s => s.Fingerprint).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return there.Length switch { 0 => null, 1 => there[0], _ => "" };
    }

    /// <summary>The person accepted this certificate: it takes the place of any earlier one of this address and port.</summary>
    public Inventory WithCertificate(string address, int port, string fingerprint) => this with
    {
        Servers = [.. Servers.Where(s => !IsCertificate(s) || !s.IsAt(address, port)), new KnownServer(address, port, CertificateRule.Kind, fingerprint)],
    };

    /// <summary>
    /// The certificates that <paramref name="before"/> had for a name and this list has for none of its ports any more.
    /// </summary>
    public IReadOnlyList<(string Host, string Fingerprint)> CertificatesGoneSince(Inventory before) =>
        [.. before.Servers.Where(s => IsCertificate(s) && !Servers.Any(now => IsCertificate(now)
            && string.Equals(now.Host, s.Host, StringComparison.OrdinalIgnoreCase) && string.Equals(now.Fingerprint, s.Fingerprint, StringComparison.OrdinalIgnoreCase)))
            .Select(s => (s.Host, s.Fingerprint))];

    /// <summary>
    /// A record goes when no Remote Desktop host leads to its place any more: the host was removed, or its address, port or
    /// protocol changed. So it does not count again when a change is taken back.
    /// </summary>
    private Inventory WithoutOrphanCertificates()
    {
        if (!Servers.Any(IsCertificate)) return this;
        var places = Hosts.Where(h => h.Protocol == Protocol.Rdp).Select(h => (h.Address.ToLowerInvariant(), h.RealPort)).ToHashSet();
        var kept = Servers.Where(s => !IsCertificate(s) || places.Contains((s.Host.ToLowerInvariant(), s.Port))).ToArray();
        return kept.Length == Servers.Count ? this : this with { Servers = kept };
    }
}

/// <summary>What the connection process reads back of the certificate that was written for the control.</summary>
public static class RecordedCertificate
{
    private const int Length = 32;

    /// <summary>Whether the stored value is exactly the SHA-256 that is expected. A text that is not one is never equal.</summary>
    public static bool Is(ReadOnlySpan<byte> stored, string expected)
    {
        if (stored.Length != Length || expected.Length != 2 * Length || expected.AsSpan().ContainsAnyExcept("0123456789ABCDEFabcdef")) return false;
        return stored.SequenceEqual(Convert.FromHexString(expected));
    }
}

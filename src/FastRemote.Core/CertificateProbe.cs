using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace FastRemote.Core;

/// <summary>How a look at a host ended. Only with <see cref="Shown"/> there is a certificate.</summary>
public enum ProbeEnd { Shown, Unreachable, TimedOut, NotRdp, NoTls, NoCredSsp, TlsFailed }

/// <summary>The certificate that the host showed, as its SHA-256 in hex, and what to do with it.</summary>
public sealed record ProbeResult(ProbeEnd End, string Fingerprint = "", CertificateAnswer Answer = CertificateAnswer.AskFirst)
{
    /// <summary>The handshake went through, so the host has the key of this certificate, and nobody needs to be asked.</summary>
    public bool MayGo => End == ProbeEnd.Shown && Answer == CertificateAnswer.Go;
}

/// <summary>
/// Reads the certificate of a Remote Desktop host over a connection of its own: the X.224 request, TLS, and then it closes.
/// No account, name or password is sent, and no certificate of ours.
/// </summary>
/// <remarks>
/// What this cannot see: it is another connection than the one that signs in. Somebody on the path can let this one reach the
/// real host and give the other one another certificate; the sign-in proof can then still leak. A name with several addresses
/// or certificates can be stopped without cause, or reach another machine the second time. An RD Gateway and the target of a
/// redirection are not looked at.
/// </remarks>
public static class CertificateProbe
{
    /// <summary>For all of it: name lookup, connection, answer and handshake.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Runs off the caller's thread. Throws <see cref="OperationCanceledException"/> only when <paramref name="cancel"/> asks
    /// for it.
    /// </summary>
    /// <param name="lookedUp">Gets the addresses of the host, on another thread, when the name lookup has given them.</param>
    public static Task<ProbeResult> Look(string host, int port, string? recorded, CancellationToken cancel, TimeSpan? limit = null,
        Action<IReadOnlyList<IPAddress>>? lookedUp = null) =>
        Task.Run(() => Read(host, port, recorded, limit ?? Limit, lookedUp, cancel), cancel);

    private static async Task<ProbeResult> Read(string host, int port, string? recorded, TimeSpan limit,
        Action<IReadOnlyList<IPAddress>>? lookedUp, CancellationToken cancel)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        time.CancelAfter(limit);
        ProbeResult? shown = null;
        var reached = false;
        try
        {
            using var client = new TcpClient();
            var addresses = await Dns.GetHostAddressesAsync(host, time.Token).ConfigureAwait(false);
            lookedUp?.Invoke(addresses);
            await client.ConnectAsync(addresses, port, time.Token).ConfigureAwait(false);
            reached = true;
            var stream = client.GetStream();
            await stream.WriteAsync(CertificateRule.Request.ToArray(), time.Token).ConfigureAwait(false);
            // One byte more than the longest answer, so that one which goes on is seen.
            var answer = new byte[20];
            var count = 0;
            var negotiation = Negotiation.Incomplete;
            while (negotiation == Negotiation.Incomplete)
            {
                var read = await stream.ReadAsync(answer.AsMemory(count), time.Token).ConfigureAwait(false);
                if (read == 0) return new(ProbeEnd.NotRdp);
                count += read;
                negotiation = CertificateRule.Read(answer.AsSpan(0, count));
            }
            if (negotiation != Negotiation.CredSsp)
                return new(negotiation switch { Negotiation.NoTls => ProbeEnd.NoTls, Negotiation.NoCredSsp => ProbeEnd.NoCredSsp, _ => ProbeEnd.NotRdp });
            using var tls = new SslStream(stream);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                // A resumed session would show no certificate of the host that answers now.
                AllowTlsResume = false,
                // The certificate comes from a host that is not known yet, so nothing that it names is fetched.
                CertificateChainPolicy = new X509ChainPolicy { RevocationMode = X509RevocationMode.NoCheck, DisableCertificateDownloads = true },
                // None, also not one that Windows would pick by itself.
                LocalCertificateSelectionCallback = (_, _, _, _, _) => null!,
                // The handshake proves that the host has the key. One that may not go is refused here; nothing is sent either way.
                RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                {
                    if (certificate is null) return false;
                    var print = Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
                    shown = new(ProbeEnd.Shown, print, CertificateRule.Decide(recorded, print, errors == SslPolicyErrors.None));
                    return shown.Answer == CertificateAnswer.Go;
                },
            }, time.Token).ConfigureAwait(false);
            return shown ?? new(ProbeEnd.TlsFailed);
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            cancel.ThrowIfCancellationRequested();
            // Ended by us, to ask the person.
            if (shown is { Answer: not CertificateAnswer.Go }) return shown;
            return new(time.IsCancellationRequested ? ProbeEnd.TimedOut : reached ? ProbeEnd.TlsFailed : ProbeEnd.Unreachable);
        }
    }
}

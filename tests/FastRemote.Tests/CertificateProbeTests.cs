using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class CertificateProbeTests
{
    private static readonly byte[] Yes = [3, 0, 0, 19, 14, 0xD0, 0, 0, 0, 0, 0, 2, 0, 8, 0, 2, 0, 0, 0];

    private static X509Certificate2 Certificate()
    {
        using var key = RSA.Create(2048);
        using var made = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Windows cannot serve with a key that is only in memory.
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
    }

    /// <summary>What the host saw: the request, whether TLS went through, and how many bytes came inside it.</summary>
    private sealed record Seen(byte[] Request, bool Finished, int After);

    private static (int Port, Task<Seen> Seen) Host(byte[] answer, X509Certificate2 certificate)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return (port, Task.Run(async () =>
        {
            using var stop = listener;
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var request = new byte[19];
            await stream.ReadExactlyAsync(request);
            // One byte at a time: the answer is put together however it comes.
            foreach (var one in answer) await stream.WriteAsync(new[] { one });
            var (finished, after) = (false, 0);
            try
            {
                using var tls = new SslStream(stream);
                // Offline, so that the made-up host fetches nothing either.
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificateContext = SslStreamCertificateContext.Create(certificate, null, offline: true) });
                finished = true;
                var rest = new byte[100];
                for (int read; (read = await tls.ReadAsync(rest)) > 0;) after += read;
            }
            catch (Exception problem) when (problem is IOException or System.Security.Authentication.AuthenticationException) { }
            return new Seen(request, finished, after);
        }));
    }

    private static string Print(X509Certificate2 certificate) => Convert.ToHexString(SHA256.HashData(certificate.RawData));
    [Fact]
    public async Task TheAddressesThatWereLookedUpAreHandedOn()
    {
        IReadOnlyList<System.Net.IPAddress> found = [];
        // Nothing has to answer there.
        await CertificateProbe.Look("127.0.0.1", 1, null, CancellationToken.None, lookedUp: addresses => found = addresses);
        Assert.Equal([System.Net.IPAddress.Loopback], found);
    }

    private static Task<ProbeResult> Look(int port, string? recorded, TimeSpan? limit = null) =>
        CertificateProbe.Look("127.0.0.1", port, recorded, CancellationToken.None, limit);

    /// <summary>A certificate from an authority that is not sent along, which it names a place to fetch it from.</summary>
    private static X509Certificate2 NamingItsIssuerAt(string url)
    {
        using var authorityKey = RSA.Create(2048);
        var authority = new CertificateRequest("CN=Made-up authority " + Guid.NewGuid(), authorityKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        authority.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var issuer = authority.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(2));
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509AuthorityInformationAccessExtension(null, [url]));
        using var made = request.Create(issuer, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), [1, 2, 3, 4]).CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
    }

    [Fact]
    public async Task NothingIsFetchedForTheCertificate()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var certificate = NamingItsIssuerAt($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/issuer.cer");
        var (port, _) = Host(Yes, certificate);
        Assert.Equal(CertificateAnswer.AskFirst, (await Look(port, null)).Answer);
        await Task.Delay(500);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task FirstTimeAsks()
    {
        using var certificate = Certificate();
        var (port, seen) = Host(Yes, certificate);
        var result = await Look(port, null);
        Assert.Equal(new ProbeResult(ProbeEnd.Shown, Print(certificate), CertificateAnswer.AskFirst), result);
        Assert.False(result.MayGo);
        var host = await seen;
        Assert.Equal(CertificateRule.Request.ToArray(), host.Request);
        Assert.Equal(0, host.After);
    }

    [Fact]
    public async Task RecordedGoesAndSendsNothing()
    {
        using var certificate = Certificate();
        var (port, seen) = Host(Yes, certificate);
        var result = await Look(port, Print(certificate));
        Assert.True(result.MayGo);
        var host = await seen;
        Assert.True(host.Finished);
        Assert.Equal(0, host.After);
    }

    [Fact]
    public async Task AnotherOneIsAskedAbout()
    {
        using var certificate = Certificate();
        var (port, _) = Host(Yes, certificate);
        var result = await Look(port, "AA11");
        Assert.Equal((ProbeEnd.Shown, CertificateAnswer.AskChanged, Print(certificate)), (result.End, result.Answer, result.Fingerprint));
        Assert.False(result.MayGo);
    }

    [Theory]
    [InlineData(2, 0, ProbeEnd.NoTls)]
    [InlineData(2, 1, ProbeEnd.NoCredSsp)]
    [InlineData(3, 3, ProbeEnd.NoTls)]
    public async Task WithoutWhatIsNeeded(byte type, byte value, ProbeEnd expected)
    {
        using var certificate = Certificate();
        var answer = (byte[])Yes.Clone();
        (answer[11], answer[15]) = (type, value);
        var (port, seen) = Host(answer, certificate);
        Assert.Equal(new ProbeResult(expected), await Look(port, null));
        Assert.False((await seen).Finished);
    }

    [Fact]
    public async Task SilentClosedAndCancelled()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Assert.Equal(ProbeEnd.TimedOut, (await Look(port, null, TimeSpan.FromMilliseconds(300))).End);
        using var closed = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CertificateProbe.Look("127.0.0.1", port, null, closed.Token));
        listener.Stop();
        Assert.Equal(ProbeEnd.Unreachable, (await Look(port, null)).End);
    }
}

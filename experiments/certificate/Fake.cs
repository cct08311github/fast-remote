using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace CertificateTry;

/// <summary>
/// A server that will not do CredSSP. It answers the first bytes of each connection as <see cref="Answer"/> says, and
/// notes what the program sends then, by kind and length only.
/// </summary>
internal sealed class Fake
{
    private readonly TcpListener _listener;
    private readonly List<string> _seen = [];

    /// <summary>Sent in the clear; or null to end TLS with <see cref="Certificate"/> first and then close on the first message.</summary>
    public byte[]? Answer { get; set; }
    public required X509Certificate2 Certificate { get; set; }
    public int Port { get; }
    public string[] Seen { get { lock (_seen) return [.. _seen]; } }

    /// <summary>X.224 connection confirm with RDP_NEG_RSP (type 2) or RDP_NEG_FAILURE (type 3).</summary>
    public static byte[] Confirm(byte type, byte value) => [3, 0, 0, 19, 14, 0xD0, 0, 0, 0, 0, 0, type, 0, 8, 0, value, 0, 0, 0];

    public Fake(IPEndPoint listen)
    {
        _listener = new TcpListener(listen);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync();
                _ = Task.Run(() => Serve(client, Answer, Certificate!));
            }
        });
    }

    private void Note(string what) { lock (_seen) _seen.Add(what); }

    private async Task Serve(TcpClient client, byte[]? answer, X509Certificate2 certificate)
    {
        using var from = client;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var stream = from.GetStream();
            var buffer = new byte[16384];
            if (answer is null)
            {
                await using var tls = new SslStream(stream);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, limit.Token);
                Note("TLS finished");
                var count = await tls.ReadAsync(buffer, limit.Token);
                Note(count == 0 ? "nothing inside TLS" : buffer[0] == 0x30 ? $"inside TLS a TSRequest: {TsRequest.Describe(buffer.AsMemory(0, count))}" : $"inside TLS {count} bytes, no TSRequest");
                return;
            }
            var first = await stream.ReadAsync(buffer, limit.Token);
            Note($"first {first} bytes, {(first > 0 && buffer[0] == 22 ? "TLS" : first > 0 && buffer[0] == 3 ? "X.224" : "other")}");
            await stream.WriteAsync(answer, limit.Token);
            var more = 0;
            while (await stream.ReadAsync(buffer, limit.Token) is var count and > 0) more += count;
            Note($"after the answer {more} bytes");
        }
        catch (Exception problem) when (problem is not OutOfMemoryException) { Note($"ended: {problem.GetType().Name}"); }
    }
}

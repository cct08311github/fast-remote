using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace CertificateTry;

/// <summary>One message inside TLS: when it was complete, who sent it, how long it is and what kinds of parts it has.</summary>
internal sealed record Sent(long At, bool FromClient, int Length, string Kinds);

/// <summary>What happened on one connection to the relay. Times are those of <see cref="Stopwatch.GetTimestamp"/>.</summary>
internal sealed class Passed
{
    public long Accepted { get; } = Stopwatch.GetTimestamp();
    public bool ClientNegotiated;
    public long? TlsDone;
    public long? Closed;
    public string? How;
    private readonly List<Sent> _sent = [];
    public void Add(Sent sent) { lock (_sent) _sent.Add(sent); }
    public Sent[] Messages { get { lock (_sent) return [.. _sent]; } }
}

/// <summary>
/// The server "in front": ends the client's TLS with <see cref="Certificate"/> and opens TLS to the real server. The
/// certificate has the key of the real server, so the binding of CredSSP holds and the sign-in completes, while the relay
/// sees every TSRequest. Only the real server's own key is accepted on the way to it.
/// </summary>
internal sealed class Relay
{
    public const string WithProgram = "TLS with the program";
    private readonly TcpListener _listener;
    private readonly IPEndPoint _server;
    private readonly bool _negotiates;
    private readonly byte[] _publicKey;
    private readonly List<Passed> _connections = [];

    public required X509Certificate2 Certificate { get; set; }
    public int Port { get; }
    public Passed[] Connections { get { lock (_connections) return [.. _connections]; } }

    /// <param name="negotiates">The server wants the X.224 negotiation before TLS, which a client that starts with TLS did not do.</param>
    /// <param name="publicKey">The SubjectPublicKeyInfo of the real server.</param>
    public Relay(IPEndPoint listen, IPEndPoint server, bool negotiates, byte[] publicKey)
    {
        (_server, _negotiates, _publicKey) = (server, negotiates, publicKey);
        _listener = new TcpListener(listen);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync();
                var passed = new Passed();
                lock (_connections) _connections.Add(passed);
                var certificate = Certificate!;
                _ = Task.Run(() => Pass(client, certificate, passed));
            }
        });
    }

    private async Task Pass(TcpClient client, X509Certificate2 certificate, Passed passed)
    {
        using var from = client;
        using var to = new TcpClient();
        var stage = "the first bytes";
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var raw = from.GetStream();
            var first = new byte[1];
            if (await raw.ReadAsync(first, limit.Token) == 0) { passed.How = "the client closed without a byte"; return; }
            await to.ConnectAsync(_server, limit.Token);
            var onward = to.GetStream();
            Stream clientSide = new Before(first, raw);
            if (first[0] == 3)
            {
                stage = "the client's X.224 negotiation";
                passed.ClientNegotiated = true;
                await onward.WriteAsync(await Tpkt(clientSide, limit.Token), limit.Token);
                await raw.WriteAsync(await Tpkt(onward, limit.Token), limit.Token);
                clientSide = raw;
            }
            else if (_negotiates)
            {
                stage = "the relay's X.224 negotiation";
                // TPKT, X.224 connection request, and RDP_NEG_REQ with PROTOCOL_HYBRID, which is CredSSP.
                await onward.WriteAsync(new byte[] { 3, 0, 0, 19, 14, 0xE0, 0, 0, 0, 0, 0, 1, 0, 8, 0, 2, 0, 0, 0 }, limit.Token);
                var answer = await Tpkt(onward, limit.Token);
                if (answer.Length < 19 || answer[11] != 2 || answer[15] != 2) { passed.How = "the server did not select CredSSP"; return; }
            }
            stage = "TLS to the server";
            await using var server = new SslStream(onward);
            await server.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "server.test",
                RemoteCertificateValidationCallback = (_, shown, _, _) =>
                    shown is X509Certificate2 real && real.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(_publicKey),
            }, limit.Token);
            stage = WithProgram;
            await using var program = new SslStream(clientSide);
            await program.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, AllowTlsResume = false }, limit.Token);
            passed.TlsDone = Stopwatch.GetTimestamp();
            stage = "the stream inside TLS";
            var up = Pump(program, server, true, passed);
            var down = Pump(server, program, false, passed);
            var ended = await Task.WhenAny(up, down);
            passed.How = ended == up ? "the client ended it" : "the server ended it";
            passed.Closed = Stopwatch.GetTimestamp();
            // The other direction gets a little more time, so that what is still on its way is seen.
            var other = ended == up ? down : up;
            await Task.WhenAny(other, Task.Delay(TimeSpan.FromSeconds(5)));
            // One that is still reading fails when the streams are closed below, which then means nothing.
            _ = other.ContinueWith(task => task.Exception, TaskScheduler.Default);
            await ended;
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            passed.Closed ??= Stopwatch.GetTimestamp();
            passed.How = $"{passed.How ?? "broke off"} at {stage}: {problem.GetType().Name}: {(problem.InnerException ?? problem).Message}";
        }
    }

    private static async Task Pump(Stream from, Stream to, bool fromClient, Passed passed)
    {
        var messages = new TsRequests((length, kinds) => passed.Add(new Sent(Stopwatch.GetTimestamp(), fromClient, length, kinds)));
        var buffer = new byte[16384];
        var isPassing = true;
        try
        {
            while (await from.ReadAsync(buffer) is var read and > 0)
            {
                // Noted first: what was sent has arrived, whatever becomes of passing it on.
                messages.Add(buffer.AsSpan(0, read));
                if (!isPassing) continue;
                try
                {
                    await to.WriteAsync(buffer.AsMemory(0, read));
                    await to.FlushAsync();
                }
                // Reading goes on: the other side being gone does not stop the sender.
                catch (Exception problem) when (problem is IOException or ObjectDisposedException or InvalidOperationException) { isPassing = false; }
            }
        }
        finally { messages.End(); }
    }

    /// <summary>One TPKT, which is 3, 0, its length in two bytes, and the rest.</summary>
    private static async Task<byte[]> Tpkt(Stream stream, CancellationToken limit)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, limit);
        var all = new byte[Math.Max(4, header[2] << 8 | header[3])];
        header.CopyTo(all, 0);
        await stream.ReadExactlyAsync(all.AsMemory(4), limit);
        return all;
    }

    /// <summary>A stream that gives back what was already read from it, then goes on.</summary>
    private sealed class Before(byte[] read, Stream rest) : Stream
    {
        private int _given;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken limit = default)
        {
            if (_given >= read.Length || buffer.Length == 0) return await rest.ReadAsync(buffer, limit);
            var count = Math.Min(buffer.Length, read.Length - _given);
            read.AsMemory(_given, count).CopyTo(buffer);
            _given += count;
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken limit) => ReadAsync(buffer.AsMemory(offset, count), limit).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken limit = default) => rest.WriteAsync(buffer, limit);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken limit) => rest.WriteAsync(buffer, offset, count, limit);
        public override void Write(byte[] buffer, int offset, int count) => rest.Write(buffer, offset, count);
        public override void Flush() => rest.Flush();
        public override Task FlushAsync(CancellationToken limit) => rest.FlushAsync(limit);
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

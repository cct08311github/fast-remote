using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace CertificateTry;

/// <summary>What the gate saw of one connection.</summary>
internal sealed class Gated
{
    public Handshake Server { get; } = new();
    public string Offer = "no ClientHello";
    public string? Cut;
    public bool IsPassed;
    /// <summary>Bytes of the server that reached the program.</summary>
    public long ToProgram;
    private readonly List<(int Type, int Length)> _records = [];
    public void Add(int type, int length) { lock (_records) _records.Add((type, length)); }
    public (int Type, int Length)[] FromProgram { get { lock (_records) return [.. _records]; } }
}

/// <summary>
/// The pass-through relay: it gives every byte on unchanged, and only reads the server's handshake. Until the certificate
/// is read and its public key is the recorded one, the program gets nothing from the server. TLS is not ended here: the
/// program itself checks that the server holds the key.
/// </summary>
internal sealed class Gate
{
    public const string NotRecorded = "the public key is not the recorded one";
    private readonly TcpListener _listener;
    private readonly IPEndPoint _server;
    private readonly bool _negotiates;
    private readonly List<Gated> _connections = [];

    /// <summary>The SHA-256 of the SubjectPublicKeyInfo that may pass.</summary>
    public required byte[] Record { get; set; }
    public int Port { get; }
    public Gated[] Connections { get { lock (_connections) return [.. _connections]; } }

    public Gate(IPEndPoint listen, IPEndPoint server, bool negotiates)
    {
        (_server, _negotiates) = (server, negotiates);
        _listener = new TcpListener(listen);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync();
                var gated = new Gated();
                lock (_connections) _connections.Add(gated);
                var record = Record!;
                _ = Task.Run(() => Pass(client, record, gated));
            }
        });
    }

    private async Task Pass(TcpClient client, byte[] record, Gated gated)
    {
        using var from = client;
        using var to = new TcpClient();
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var program = from.GetStream();
            var first = new byte[Handshake.LongestRecord + 5];
            var read = 0;
            // The whole first record, for what the program offers.
            do
            {
                var more = await program.ReadAsync(first.AsMemory(read), limit.Token);
                if (more == 0) break;
                read += more;
            }
            while (read < first.Length && first[0] == 22 && (read < 5 || read < 5 + (first[3] << 8 | first[4])));
            if (read == 0) { gated.Cut = "the program closed without a byte"; return; }
            if (first[0] != 22) { gated.Cut = "the program did not start with TLS"; return; }
            gated.Offer = Handshake.Offer(first.AsSpan(0, read));
            await to.ConnectAsync(_server, limit.Token);
            var server = to.GetStream();
            if (_negotiates)
            {
                await server.WriteAsync(new byte[] { 3, 0, 0, 19, 14, 0xE0, 0, 0, 0, 0, 0, 1, 0, 8, 0, 2, 0, 0, 0 }, limit.Token);
                var answer = new byte[19];
                await server.ReadExactlyAsync(answer, limit.Token);
                if (answer[0] != 3 || answer[11] != 2 || answer[15] != 2) { gated.Cut = "the server did not select CredSSP"; return; }
            }
            var records = new RecordList(gated);
            records.Add(first.AsSpan(0, read));
            await server.WriteAsync(first.AsMemory(0, read), limit.Token);
            var up = Task.Run(async () =>
            {
                var buffer = new byte[16384];
                try
                {
                    while (await program.ReadAsync(buffer) is var count and > 0)
                    {
                        records.Add(buffer.AsSpan(0, count));
                        try { if (gated.Cut is null) await server.WriteAsync(buffer.AsMemory(0, count)); }
                        catch (Exception problem) when (problem is IOException or ObjectDisposedException or InvalidOperationException) { }
                    }
                }
                catch (Exception problem) when (problem is IOException or ObjectDisposedException or InvalidOperationException) { }
            });
            var held = new MemoryStream();
            var chunk = new byte[16384];
            while (gated.Server.PublicKeyHash is null && gated.Server.Cut is null)
            {
                var count = await server.ReadAsync(chunk, limit.Token);
                if (count == 0) break;
                gated.Server.Add(chunk.AsSpan(0, count));
                held.Write(chunk, 0, count);
            }
            gated.Cut = gated.Server.Cut ?? (gated.Server.PublicKeyHash is not { } shown ? "the server closed before its certificate"
                : shown.AsSpan().SequenceEqual(record) ? null : NotRecorded);
            if (gated.Cut is not null)
            {
                // Nothing goes on. What the program still sends for a while is seen.
                to.Close();
                from.Client.Shutdown(SocketShutdown.Send);
                await Task.WhenAny(up, Task.Delay(TimeSpan.FromSeconds(5)));
                return;
            }
            gated.IsPassed = true;
            await program.WriteAsync(held.ToArray());
            gated.ToProgram += held.Length;
            var down = Task.Run(async () =>
            {
                while (await server.ReadAsync(chunk) is var count and > 0)
                {
                    gated.Server.Add(chunk.AsSpan(0, count));
                    await program.WriteAsync(chunk.AsMemory(0, count));
                    gated.ToProgram += count;
                }
            });
            var ended = await Task.WhenAny(up, down);
            await Task.WhenAny(ended == up ? down : up, Task.Delay(TimeSpan.FromSeconds(5)));
            _ = up.ContinueWith(task => task.Exception, TaskScheduler.Default);
            _ = down.ContinueWith(task => task.Exception, TaskScheduler.Default);
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            if (!gated.IsPassed) gated.Cut ??= $"{problem.GetType().Name}: {problem.Message}";
        }
    }

    /// <summary>The types and lengths of the TLS records of the program, without what is in them.</summary>
    private sealed class RecordList(Gated gated)
    {
        private readonly List<byte> _header = [];
        private int _left;

        public void Add(ReadOnlySpan<byte> bytes)
        {
            while (bytes.Length > 0)
            {
                if (_left > 0)
                {
                    var skip = Math.Min(_left, bytes.Length);
                    _left -= skip;
                    bytes = bytes[skip..];
                    continue;
                }
                _header.Add(bytes[0]);
                bytes = bytes[1..];
                if (_header.Count < 5) continue;
                _left = _header[3] << 8 | _header[4];
                gated.Add(_header[0], _left);
                _header.Clear();
            }
        }
    }
}

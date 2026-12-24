using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace FastRemote.WindowsCheck;

/// <summary>Answers the first packet of each connection with the bytes it was given, then only listens.</summary>
internal sealed class FakeServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _done = new();
    // What came in, one list for each connection. The control may try more than once.
    private readonly ConcurrentQueue<List<byte>> _got = new();
    private readonly byte[] _answer;
    private readonly Task _serving;

    public FakeServer(byte[] answer)
    {
        _answer = answer;
        _listener.Start();
        _serving = Serve();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    private async Task Serve()
    {
        var clients = new List<Task>();
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_done.Token);
                var bytes = new List<byte>();
                _got.Enqueue(bytes);
                clients.Add(Answer(client, bytes));
            }
        }
        catch (OperationCanceledException) { }
        await Task.WhenAll(clients);
    }

    private async Task Answer(TcpClient client, List<byte> bytes)
    {
        using var owned = client;
        var stream = client.GetStream();
        var buffer = new byte[4096];
        var isAnswered = false;
        try
        {
            while (await stream.ReadAsync(buffer, _done.Token) is > 0 and var count)
            {
                lock (bytes) bytes.AddRange(buffer.AsSpan(0, count));
                if (!isAnswered) await stream.WriteAsync(_answer, _done.Token);
                isAnswered = true;
            }
        }
        catch (Exception problem) when (problem is IOException or OperationCanceledException) { }
    }

    /// <summary>What each connection sent.</summary>
    public byte[][] Stop()
    {
        _done.Cancel();
        _serving.Wait(5000);
        return [.. _got.Select(bytes => { lock (bytes) return bytes.ToArray(); })];
    }

    public void Dispose()
    {
        _done.Cancel();
        _listener.Stop();
        _done.Dispose();
    }
}

using System.Net;
using System.Net.Sockets;

namespace PopupTry;

/// <summary>Passes connections on to a server, and can break or stop the ones that are open.</summary>
internal sealed class Forwarder : IDisposable
{
    private sealed class Pair(Socket near, Socket far)
    {
        public Socket Near => near;
        public Socket Far => far;
        public volatile bool IsFrozen;
    }

    private readonly TcpListener _listener;
    private readonly IPEndPoint _server;
    private readonly List<Pair> _pairs = [];
    private readonly CancellationTokenSource _done = new();

    public Forwarder(IPEndPoint front, IPEndPoint server)
    {
        _server = server;
        _listener = new TcpListener(front);
        _listener.Start();
        _ = Accept();
    }

    private async Task Accept()
    {
        try
        {
            while (true)
            {
                var near = await _listener.AcceptSocketAsync(_done.Token);
                var far = new Socket(SocketType.Stream, ProtocolType.Tcp);
                try { await far.ConnectAsync(_server, _done.Token); }
                // The server is not there just now: this one ends, and the next is taken all the same.
                catch (SocketException)
                {
                    far.Dispose();
                    near.Dispose();
                    continue;
                }
                var pair = new Pair(near, far);
                lock (_pairs) _pairs.Add(pair);
                _ = Pass(pair, near, far);
                _ = Pass(pair, far, near);
            }
        }
        catch (Exception problem) when (problem is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task Pass(Pair pair, Socket from, Socket to)
    {
        var buffer = new byte[65536];
        try
        {
            while (await from.ReceiveAsync(buffer, _done.Token) is > 0 and var count)
            {
                // Held back for good, and nothing more is read: the connection stands but says nothing.
                if (pair.IsFrozen) return;
                await to.SendAsync(buffer.AsMemory(0, count), _done.Token);
            }
            if (!pair.IsFrozen) to.Shutdown(SocketShutdown.Send);
        }
        catch (Exception problem) when (problem is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    /// <summary>The connections that are open now stop passing anything. New ones pass.</summary>
    public int Freeze()
    {
        lock (_pairs)
        {
            foreach (var pair in _pairs) pair.IsFrozen = true;
            return _pairs.Count;
        }
    }

    /// <summary>Ends the connections that are open now with a reset, on both sides.</summary>
    public int Cut()
    {
        lock (_pairs)
        {
            var count = _pairs.Count;
            foreach (var pair in _pairs)
                foreach (var socket in new[] { pair.Near, pair.Far })
                {
                    try
                    {
                        socket.LingerState = new LingerOption(true, 0);
                        socket.Dispose();
                    }
                    catch (Exception problem) when (problem is SocketException or ObjectDisposedException) { }
                }
            _pairs.Clear();
            return count;
        }
    }

    public void Dispose()
    {
        Cut();
        _done.Cancel();
        _listener.Stop();
    }
}

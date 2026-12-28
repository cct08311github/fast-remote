using System.Net;
using System.Net.Sockets;

namespace FastRemote.WindowsCheck;

/// <summary>
/// Stands between the program and the server of the check at low integrity, and counts the connections. The server wants
/// the X.224 negotiation first, and the product starts with TLS (PutNegotiateSecurity false). So for a client that starts
/// with TLS the relay can do that one exchange with the server itself, asking for CredSSP, and then passes every byte on
/// untouched. It reads nothing else. The program's own look at the certificate asks for TLS with an X.224 request of its
/// own, so it is passed on as it is and sets neither of the two properties below; it does count as a connection.
/// </summary>
internal sealed class LowSignInRelay
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private int _connections;

    public int Port { get; }
    /// <summary>
    /// Whether a client began with TLS, the server selected CredSSP for the relay's negotiation, and the server closed that
    /// connection first.
    /// </summary>
    public bool ServerClosedAfterNegotiating { get; private set; }
    /// <summary>Whether the server selected CredSSP for the relay's negotiation on any connection.</summary>
    public bool ServerSelectedCredSsp { get; private set; }
    public int Connections => Volatile.Read(ref _connections);

    public LowSignInRelay(IPEndPoint server, bool negotiates)
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync();
                _ = Task.Run(() => Pass(client, server, negotiates));
            }
        });
    }

    private async Task Pass(TcpClient client, IPEndPoint server, bool negotiates)
    {
        using var from = client;
        using var to = new TcpClient();
        try
        {
            var first = new byte[65536];
            var read = await from.GetStream().ReadAsync(first);
            if (read == 0) return;
            var number = Interlocked.Increment(ref _connections);
            void Say(string text) => Console.WriteLine($"  relay {number}: {text}");
            var startsWithTls = first[0] == 0x16;
            Say($"the program starts with {(startsWithTls ? "TLS" : first[0] == 3 ? "an X.224 request of its own" : $"byte {first[0]}")}");
            await to.ConnectAsync(server);
            var negotiated = negotiates && startsWithTls;
            if (negotiated)
            {
                // TPKT, X.224 connection request, and RDP_NEG_REQ with PROTOCOL_HYBRID, which is CredSSP.
                await to.GetStream().WriteAsync(new byte[] { 3, 0, 0, 19, 14, 0xE0, 0, 0, 0, 0, 0, 1, 0, 8, 0, 2, 0, 0, 0 });
                var answer = new byte[19];
                await to.GetStream().ReadExactlyAsync(answer);
                if (answer[11] != 2 || answer[15] != 2)
                {
                    Say($"the server refuses the negotiation: type {answer[11]}, value {answer[15]}");
                    return;
                }
                Say("the server selects CredSSP; from here every byte is passed on as it is");
                ServerSelectedCredSsp = true;
            }
            await to.GetStream().WriteAsync(first.AsMemory(0, read));
            var fromServer = to.GetStream().CopyToAsync(from.GetStream());
            var ended = await Task.WhenAny(from.GetStream().CopyToAsync(to.GetStream()), fromServer);
            if (ended == fromServer)
            {
                Say("the server closed the connection");
                ServerClosedAfterNegotiating |= negotiated;
            }
            await Task.Delay(300);
        }
        catch (Exception problem) when (problem is IOException or SocketException or ObjectDisposedException) { Console.WriteLine($"  relay: {problem.Message}"); }
    }
}

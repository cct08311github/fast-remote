using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace SandboxTry;

/// <summary>
/// Stands between the client and the server and writes down how far a connection gets: the two X.224 messages, then the
/// kind, size and direction of each TLS record. Nothing of the contents is kept.
/// </summary>
internal static class Relay
{
    private static int _connections;

    public static void Start(IPAddress listen, int port, IPEndPoint server)
    {
        var listener = new TcpListener(listen, port);
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync();
                var number = Interlocked.Increment(ref _connections);
                _ = Task.Run(() => Pass(number, client, server));
            }
        });
    }

    private static async Task Pass(int number, TcpClient client, IPEndPoint server)
    {
        var clock = Stopwatch.StartNew();
        void Say(string text) => Console.WriteLine($"  relay {number} +{clock.ElapsedMilliseconds} ms: {text}");
        using var from = client;
        using var to = new TcpClient();
        try
        {
            await to.ConnectAsync(server);
            Say("TCP connected to the server");
            await Task.WhenAny(Copy(from.GetStream(), to.GetStream(), "client > server", Say), Copy(to.GetStream(), from.GetStream(), "server > client", Say));
            await Task.Delay(300);
        }
        catch (Exception problem) when (problem is IOException or SocketException) { Say(problem.Message); }
    }

    private static async Task Copy(NetworkStream from, NetworkStream to, string way, Action<string> say)
    {
        var buffer = new byte[65536];
        List<byte> waiting = [];
        var told = 0;
        long all = 0;
        try
        {
            while (true)
            {
                var read = await from.ReadAsync(buffer);
                if (read == 0) break;
                await to.WriteAsync(buffer.AsMemory(0, read));
                all += read;
                if (told >= 14) continue;
                waiting.AddRange(buffer.AsSpan(0, read));
                while (told < 14 && Next(waiting) is { } message)
                {
                    told++;
                    say($"{way}: {message}");
                }
            }
            say($"{way}: closed by its sender");
        }
        catch (Exception problem) when (problem is IOException or SocketException or ObjectDisposedException) { say($"{way}: broken off"); }
        finally { say($"{way}: {all} bytes in all"); }
    }

    // The next whole TPKT packet or TLS record at the front, described and taken out; null when there is not yet one.
    private static string? Next(List<byte> data)
    {
        if (data.Count < 5) return null;
        var tpkt = data[0] == 3 && data[1] == 0;
        var length = tpkt ? data[2] << 8 | data[3] : 5 + (data[3] << 8 | data[4]);
        if (length < 5 || data.Count < length) return null;
        string text;
        if (tpkt)
        {
            // The negotiation data, when there is any, is the last eight bytes: type, flags, length 8, protocols.
            var at = length - 8;
            text = length >= 19 && data[at + 2] == 8 && data[at] is 1 or 2 or 3
                ? data[at] switch { 1 => "X.224 request, asks for protocols ", 2 => "X.224 answer, selects protocol ", _ => "X.224 answer, REFUSED with code " } + data[at + 4]
                : $"TPKT of {length} bytes";
        }
        else
            text = data[0] switch { 20 => "TLS change cipher", 21 => "TLS alert", 22 => "TLS handshake", 23 => "TLS data", _ => $"record type {data[0]}" } + $", {length} bytes";
        data.RemoveRange(0, length);
        return text;
    }
}

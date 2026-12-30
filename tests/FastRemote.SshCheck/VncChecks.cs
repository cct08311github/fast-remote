using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using FastRemote.Core;
using FastRemote.Ssh;

/// <summary>One disposable desktop in the same fixture as the OpenSSH server, using no desktop or clipboard.</summary>
internal static class VncChecks
{
    public static async Task Run(Func<string, Func<Task>, Task> check, SshSettings ssh, HostKeys trusted, Func<int> channelEvents)
    {
        using var desktop = new TcpListener(IPAddress.Loopback, 0);
        desktop.Start();
        var host = new Host
        {
            Id = Guid.NewGuid(), Name = "VNC", Protocol = Protocol.Vnc,
            Address = IPAddress.Loopback.ToString(), Port = ((IPEndPoint)desktop.LocalEndpoint).Port,
        };
        var password = new byte[8];
        using (var random = RandomNumberGenerator.Create()) random.GetNonZeroBytes(password);
        try
        {
            await check("VNC: an SSH desktop stays on one host and uses distinct services", async () =>
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                foreach (var settings in new[] { ssh with { Host = IPAddress.IPv6Loopback.ToString() }, ssh with { Port = host.RealPort } })
                {
                    try
                    {
                        await using var unexpected = await VncConnection.Open(host, password, settings, trusted, _ => throw new InvalidOperationException("Asked."), deadline.Token);
                        throw new InvalidOperationException("Unexpected desktop.");
                    }
                    catch (ArgumentException error) when (error.ParamName == "ssh") { }
                }
                if (desktop.Pending()) throw new InvalidOperationException("A connection was made.");
            });

            await check("VNC: an unknown SSH identity is shown before any desktop connection", async () =>
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                HostKey? shown = null;
                try
                {
                    await using var unexpected = await VncConnection.Open(host, password, ssh, new HostKeys([]), key => shown = key, deadline.Token);
                    throw new InvalidOperationException("An unknown SSH server was accepted.");
                }
                catch (SshFailure error) when (error.Problem == SshProblem.ServerNotAccepted)
                {
                    if (error.SignInBegan || shown is null || trusted.Check(shown) != KeyCheck.Known || desktop.Pending())
                        throw new InvalidOperationException("The first contact was not limited to checking the identity.");
                }
            });

            // Direct first, so no late SSH channel messages can count against it.
            foreach (var overSsh in new[] { false, true })
            {
                await check(overSsh ? "VNC: view and type over the same host SSH connection" : "VNC: view and type directly", async () =>
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    var stop = deadline.Token;
                    var before = channelEvents();
                    var server = Desktop(desktop, stop);
                    try
                    {
                        await using (var client = await VncConnection.Open(host, password, overSsh ? ssh : null, trusted, _ => throw new InvalidOperationException("Asked again."), stop))
                        {
                            var display = client.Session;
                            var update = await display.Read(false, stop);
                            if (update.Notice != VncNotice.Frame || !display.Frame.Pixels.Span.SequenceEqual(new byte[] { 1, 2, 3, 0 }))
                                throw new InvalidOperationException("The desktop did not arrive.");
                            await display.Key(0xff0d, true, stop);
                            await display.Key(0xff0d, false, stop);
                            if ((await display.Read(false, stop)).Notice != VncNotice.Bell) throw new InvalidOperationException("No reply.");
                        }
                        await server;
                        if ((channelEvents() > before) != overSsh) throw new InvalidOperationException("Unexpected SSH channel activity.");
                    }
                    finally
                    {
                        deadline.Cancel();
                        await server.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    }
                });
                await check(overSsh ? "VNC: cancel during the SSH desktop greeting" : "VNC: cancel during the direct greeting", async () =>
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                    var opening = VncConnection.Open(host, password, overSsh ? ssh : null, trusted, _ => throw new InvalidOperationException("Asked again."), cancel.Token);
                    try
                    {
                        using var peer = await desktop.AcceptTcpClientAsync(deadline.Token);
                        using var stream = peer.GetStream();
                        await stream.WriteAsync("R"u8.ToArray(), deadline.Token);
                        cancel.Cancel();
                        try
                        {
                            await using var unexpected = await opening.WaitAsync(deadline.Token);
                            throw new InvalidOperationException("The greeting was not cancelled.");
                        }
                        catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
                        try
                        {
                            if (await stream.ReadAsync(new byte[1], deadline.Token) != 0)
                                throw new InvalidOperationException("An incomplete greeting received a reply.");
                        }
                        catch (IOException error) when (error.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset }) { }
                    }
                    finally
                    {
                        cancel.Cancel();
                        await ((Task)opening).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    }
                });
            }
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    private static async Task Desktop(TcpListener listener, CancellationToken stop)
    {
        using var peer = await listener.AcceptTcpClientAsync(stop);
        using var stream = peer.GetStream();
        var banner = "RFB 003.008\n"u8.ToArray();
        await stream.WriteAsync(banner, stop);
        var answer = new byte[12];
        await stream.ReadExactlyAsync(answer, stop);
        if (!answer.SequenceEqual(banner)) throw new InvalidDataException("Wrong version.");
        await stream.WriteAsync(new byte[] { 1, 2 }, stop);
        var method = new byte[1];
        await stream.ReadExactlyAsync(method, stop);
        if (method[0] != 2) throw new InvalidDataException("Wrong method.");
        await stream.WriteAsync(RandomNumberGenerator.GetBytes(16), stop);
        await stream.ReadExactlyAsync(new byte[16], stop);
        await stream.WriteAsync(new byte[4], stop);
        await stream.ReadExactlyAsync(method, stop);
        if (method[0] != 1) throw new InvalidDataException("The session was not shared.");
        byte[] initial = [0, 1, 0, 1, .. new byte[20]];
        await stream.WriteAsync(initial, stop);
        await stream.ReadExactlyAsync(new byte[46], stop);
        await stream.WriteAsync(new byte[] { 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0, 0, 1, 2, 3, 0 }, stop);
        var input = new byte[26];
        await stream.ReadExactlyAsync(input, stop);
        if (!input.AsSpan(10).SequenceEqual(new byte[] { 4, 1, 0, 0, 0, 0, 255, 13, 4, 0, 0, 0, 0, 0, 255, 13 }))
            throw new InvalidDataException("Wrong key.");
        await stream.WriteAsync(new byte[] { 2 }, stop);
        if (await stream.ReadAsync(method, stop) != 0) throw new InvalidDataException("The viewer did not close.");
    }
}

using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using FastRemote.Core;
using Renci.SshNet;

namespace FastRemote.Ssh;

/// <summary>One VNC desktop, directly or over a dedicated SSH connection to the same host.</summary>
public sealed class VncConnection : IAsyncDisposable
{
    private SshClient? _ssh;
    private Socket? _local, _peer;
    private NetworkStream? _wire;
    private Task? _relay;
    private VncSession? _session;
    private int _disposed;
    private VncConnection() { }

    public VncSession Session => _session ?? throw new ObjectDisposedException(nameof(VncConnection));

    /// <summary>
    /// A new SSH key stops this attempt before sign-in. The caller can show it to the person, and only
    /// after acceptance start again with updated keys. The caller owns and wipes both passwords.
    /// </summary>
    public static async Task<VncConnection> Open(Host host, ReadOnlyMemory<byte> password,
        SshSettings? ssh, HostKeys keys, Action<HostKey> show, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (host.Protocol != Protocol.Vnc || host.RealPort is < 1 or > 65535 || string.IsNullOrWhiteSpace(host.Address))
            throw new ArgumentException("A VNC destination is required.", nameof(host));
        if (ssh is not null && (!string.Equals(host.Address, ssh.Host, StringComparison.OrdinalIgnoreCase)
            || ssh.Port is < 1 or > 65535 || ssh.Port == host.RealPort))
            throw new ArgumentException("SSH must be on a separate port of the same host.", nameof(ssh));
        if (password.Length is < 1 or > 8 || password.Span.Contains((byte)0)) throw new ArgumentException("Invalid VNC password.", nameof(password));

        var link = new VncConnection();
        try
        {
            if (ssh is null)
            {
                link._local = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await link._local.ConnectAsync(host.Address, host.RealPort, stop).ConfigureAwait(false);
            }
            else
            {
                link._ssh = await SshConnect.Open(ssh, keys, key => { show(key); return false; },
                    info => new SshClient(info), client => client, stop).ConfigureAwait(false);
                stop.ThrowIfCancellationRequested();
                await link.Pair(stop).ConfigureAwait(false);
                var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                link._relay = Task.Run(() => link.Relay(host.RealPort, ready), CancellationToken.None);
                if (!await ready.Task.WaitAsync(stop).ConfigureAwait(false))
                    throw new IOException("SSH did not open the VNC service.");
            }

            stop.ThrowIfCancellationRequested();
            link._wire = new NetworkStream(link._local!, ownsSocket: false);
            link._session = await VncSession.Open(link._wire, password, stop).ConfigureAwait(false);
            stop.ThrowIfCancellationRequested();
            return link;
        }
        catch
        {
            await link.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // SSH.NET takes a connected socket. Join our two ends on loopback, compare both endpoints and
    // close the listener before opening the channel. A different local client never gets a channel.
    private async Task Pair(CancellationToken stop)
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        _local = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await _local.ConnectAsync(listener.LocalEndPoint!, stop).ConfigureAwait(false);
        _peer = await listener.AcceptAsync(stop).ConfigureAwait(false);
        if (_local.LocalEndPoint is not IPEndPoint local || !local.Equals(_peer.RemoteEndPoint)
            || _local.RemoteEndPoint is not IPEndPoint remote || !remote.Equals(_peer.LocalEndPoint))
            throw new IOException("Could not pair the VNC sockets.");
        _peer.NoDelay = true;
    }

    private void Relay(int port, TaskCompletionSource<bool> ready)
    {
        try
        {
            using var lifetime = new Lifetime();
            using var channel = (IDisposable)ChannelOf(SessionOf(_ssh!));
            OpenChannel(channel, IPAddress.Loopback.ToString(), (uint)port, lifetime, _peer!);
            if (!IsOpen(channel)) return;
            ready.SetResult(true);
            Bind(channel);
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            // The reader observes a closed stream. Never pass on text supplied by the server.
        }
        finally
        {
            _peer!.Dispose();
            ready.TrySetResult(false);
        }
    }

    /// <summary>After the reader and the input writer have stopped. SSH shutdown can wait for the server.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _session?.Dispose();
        _session = null;
        _wire?.Dispose();
        _local?.Dispose();
        _peer?.Dispose();
        try { _ssh?.Dispose(); }
        finally { if (_relay is not null) await _relay.ConfigureAwait(false); }
    }

    // Only this one internal channel, never an SSH listener or a configurable forwarding destination.
    // Like the SFTP accessors, these bindings are checked in the Native AOT test with OpenSSH.
    private sealed class Lifetime : IForwardedPort
    {
        public event EventHandler? Closing;
        public void Dispose() => Closing?.Invoke(this, EventArgs.Empty);
    }

    private const string Channel = "Renci.SshNet.Channels.ChannelDirectTcpip, Renci.SshNet";

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Session")]
    [return: UnsafeAccessorType("Renci.SshNet.ISession, Renci.SshNet")]
    private static extern object SessionOf(BaseClient client);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Renci.SshNet.ISession.CreateChannelDirectTcpip")]
    [return: UnsafeAccessorType("Renci.SshNet.Channels.IChannelDirectTcpip, Renci.SshNet")]
    private static extern object ChannelOf([UnsafeAccessorType("Renci.SshNet.Session, Renci.SshNet")] object session);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Open")]
    private static extern void OpenChannel([UnsafeAccessorType(Channel)] object channel, string host, uint port, IForwardedPort owner, Socket peer);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsOpen")]
    private static extern bool IsOpen([UnsafeAccessorType("Renci.SshNet.Channels.Channel, Renci.SshNet")] object channel);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern void Bind([UnsafeAccessorType(Channel)] object channel);
}

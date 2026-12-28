using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using FastRemote.Core;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace FastRemote.Ssh;

/// <summary>
/// A signed-in SSH connection that runs one command over an exec channel: no pseudo terminal, no forwarding, no other
/// channel. Connecting, the check of the server's key and signing in are the same as for a terminal.
/// </summary>
public sealed class SshOneCommand : ICommandLink
{
    /// <summary>Of output and error output together.</summary>
    public const int MostKept = 1024 * 1024;

    private readonly SshClient _client;
    private int _used;

    private SshOneCommand(SshClient client) => _client = client;

    /// <summary>
    /// Connects and signs in. A password is sent once. A server that is not known already is never accepted: nothing is
    /// sent to it.
    /// </summary>
    public static Task<SshOneCommand> Open(SshSettings settings, HostKeys keys, CancellationToken stop = default) =>
        SshConnect.Open(settings, keys, _ => false, info => new SshClient(info), client =>
        {
            client.KeepAliveInterval = TimeSpan.FromSeconds(30);
            return new SshOneCommand(client);
        }, stop);

    /// <summary>Whether a key file opens without a passphrase. It is only read, and nothing is connected.</summary>
    public static KeyFileState StateOfKeyFile(string path)
    {
        try
        {
            using var key = new PrivateKeyFile(path);
            return KeyFileState.Fine;
        }
        catch (SshPassPhraseNullOrEmptyException) { return KeyFileState.NeedsPassphrase; }
        catch (Exception problem) when (problem is not OutOfMemoryException) { return KeyFileState.Unreadable; } // A damaged file fails in many ways.
    }

    /// <summary>
    /// Runs the command, once. Standard input is empty and closed. At the time limit, on a cancel and when there is too much
    /// output, the channel and the connection are closed; the host may go on with the command.
    /// </summary>
    public Task<CommandOutput> Run(string command, TimeSpan limit, CancellationToken stop)
    {
        if (Interlocked.Exchange(ref _used, 1) != 0) throw new InvalidOperationException("The connection has run its command.");
        return Task.Run(() => Execute(command, limit, stop), CancellationToken.None);
    }

    private async Task<CommandOutput> Execute(string text, TimeSpan limit, CancellationToken stop)
    {
        if (stop.IsCancellationRequested) { Dispose(); return new(CommandEnd.NotRun); }
        var clock = Stopwatch.StartNew();
        using var timeUp = new CancellationTokenSource(limit);
        using var full = new CancellationTokenSource();
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(stop, timeUp.Token, full.Token);
        var kept = new Kept(full);
        SshCommand? command = null;
        Task<Task>? opening = null;
        var ended = false;
        int? exit = null;
        string? signal = null;
        try
        {
            command = _client.CreateCommand(text, Encoding.UTF8);
            // Before the command starts: what the library would put into a stream of its own, without end, comes here.
            command.OutputStream.Dispose();
            command.ExtendedOutputStream.Dispose();
            SetOutput(command, kept.Output);
            SetError(command, kept.Error);
            // Opening the channel waits for the server, and a cancel must not wait for that.
            var running = command;
            opening = Task.Factory.StartNew(() => running.ExecuteAsync(CancellationToken.None), CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
            var run = await opening.WaitAsync(enough.Token).ConfigureAwait(false);
            CloseInput(command);
            await run.WaitAsync(enough.Token).ConfigureAwait(false);
            (ended, exit, signal) = (true, command.ExitStatus, command.ExitSignal);
        }
        catch (OperationCanceledException) when (enough.IsCancellationRequested) { }
        catch (Exception problem) when (problem is not OutOfMemoryException) { /* The connection has gone, or the server refused the channel. */ }
        finally
        {
            // While the channel is being opened it can only be ended by closing the connection under it.
            if (opening is { IsCompleted: false })
            {
                _client.Dispose();
                await Quietly(opening).ConfigureAwait(false);
            }
            // Takes the handlers off the channel and closes it.
            try { command?.Dispose(); }
            catch (Exception problem) when (problem is not OutOfMemoryException) { /* The connection has gone. */ }
            Dispose();
        }

        var end = kept.IsOver ? CommandEnd.TooLong
            : ended ? CommandEnd.Finished
            : stop.IsCancellationRequested ? CommandEnd.Stopped
            : timeUp.IsCancellationRequested ? CommandEnd.TimedOut
            : CommandEnd.Lost;
        return new(end, exit, signal, kept.Output.Text(), kept.Error.Text(), clock.Elapsed);
    }

    private static async Task Quietly(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception problem) when (problem is not OutOfMemoryException) { /* The end is told by the caller. */ }
    }

    // SSH.NET only tells the server that the input has ended when something was written to it, and the input is to be empty.
    // So the count of what was written is set by hand; nothing is sent but the end. The checks against a real server fail
    // if a new version of SSH.NET no longer works this way.
    private static void CloseInput(SshCommand command)
    {
        try
        {
            var input = command.CreateInputStream();
            Written(input) = 1;
            input.Dispose();
        }
        // The command has ended already.
        catch (Exception problem) when (problem is InvalidOperationException or SshException or ObjectDisposedException) { }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_OutputStream")]
    private static extern void SetOutput(SshCommand command, Stream stream);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ExtendedOutputStream")]
    private static extern void SetError(SshCommand command, Stream stream);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_totalPosition")]
    private static extern ref long Written([UnsafeAccessorType("Renci.SshNet.Common.ChannelInputStream, Renci.SshNet")] object input);

    public void Dispose() => _client.Dispose();

    /// <summary>
    /// What is kept of the two streams, at most <see cref="MostKept"/> together. SSH.NET writes into them as it receives,
    /// on the thread that receives, so what does not fit is dropped there and nothing of it is held.
    /// </summary>
    private sealed class Kept
    {
        private readonly CancellationTokenSource _full;
        private int _count;
        private volatile bool _over;

        public Kept(CancellationTokenSource full) => (_full, Output, Error) = (full, new(this), new(this));

        public Sink Output { get; }
        public Sink Error { get; }
        public bool IsOver => _over;

        /// <summary>Takes what is written and never refuses it: an error here would be one of the connection.</summary>
        public sealed class Sink(Kept kept) : Stream
        {
            private readonly MemoryStream _bytes = new();

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                lock (kept)
                {
                    var fits = Math.Min(buffer.Length, MostKept - kept._count);
                    _bytes.Write(buffer[..fits]);
                    kept._count += fits;
                    if (fits == buffer.Length || kept._over) return;
                    kept._over = true;
                }
                // What is waiting for this must not go on here, on the thread that receives.
                _ = kept._full.CancelAsync();
            }

            public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

            public string Text()
            {
                lock (kept) return Encoding.UTF8.GetString(_bytes.GetBuffer(), 0, (int)_bytes.Length);
            }

            // The library closes its streams when the command ends. What was kept is read after that.
            public override bool CanRead => false;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Flush() { }
        }
    }
}

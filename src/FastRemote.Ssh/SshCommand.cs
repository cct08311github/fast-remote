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
        Stream? output = null, error = null;
        Task? readers = null;
        Task<Task>? opening = null;
        var ended = false;
        int? exit = null;
        string? signal = null;
        try
        {
            command = _client.CreateCommand(text, Encoding.UTF8);
            // Before the command starts: SSH.NET keeps all that arrives until it is read.
            (output, error) = (command.OutputStream, command.ExtendedOutputStream);
            readers = Task.WhenAll(kept.Drain(output, kept.Output, other: error), kept.Drain(error, kept.Error, other: output));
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
            // Takes the handlers off the channel, closes it, and ends the two streams, which ends the readers.
            try { command?.Dispose(); }
            catch (Exception problem) when (problem is not OutOfMemoryException) { /* The connection has gone. */ }
            Dispose();
            // Also when closing the channel failed, or the readers would wait for ever.
            output?.Dispose();
            error?.Dispose();
        }
        if (readers is not null) await Quietly(readers).ConfigureAwait(false);

        var end = kept.IsOver ? CommandEnd.TooLong
            : ended ? CommandEnd.Finished
            : stop.IsCancellationRequested ? CommandEnd.Stopped
            : timeUp.IsCancellationRequested ? CommandEnd.TimedOut
            : CommandEnd.Lost;
        return new(end, exit, signal, kept.Text(kept.Output), kept.Text(kept.Error), clock.Elapsed);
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

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_totalPosition")]
    private static extern ref long Written([UnsafeAccessorType("Renci.SshNet.Common.ChannelInputStream, Renci.SshNet")] object input);

    public void Dispose() => _client.Dispose();

    /// <summary>
    /// What is kept of the two streams, at most <see cref="MostKept"/> together. SSH.NET takes output from the network as
    /// fast as it comes and holds what is not read, so both streams are read all the time, each on a thread of its own. When
    /// the limit is reached the streams are closed, so that nothing more is held.
    /// </summary>
    private sealed class Kept(CancellationTokenSource full)
    {
        private int _count;
        private volatile bool _over;

        public MemoryStream Output { get; } = new();
        public MemoryStream Error { get; } = new();
        public bool IsOver => _over;

        public Task Drain(Stream from, MemoryStream into, Stream other) => Task.Factory.StartNew(() =>
        {
            void Full()
            {
                _over = true;
                from.Dispose();
                other.Dispose();
                full.Cancel();
            }

            var buffer = new byte[64 * 1024];
            while (from.Read(buffer, 0, buffer.Length) is > 0 and var count)
            {
                if (!Take(into, buffer.AsSpan(0, count))) { Full(); return; }
                // What has arrived and is not read yet counts too, so that no more is taken in as soon as it is enough. What
                // is there can still be read from a closed stream. The count is looked at first, so that nothing counts twice.
                var have = Volatile.Read(ref _count);
                if (have + from.Length + other.Length > MostKept) Full();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        // False when it did not all fit.
        private bool Take(MemoryStream into, ReadOnlySpan<byte> bytes)
        {
            lock (this)
            {
                var fits = Math.Min(bytes.Length, MostKept - _count);
                into.Write(bytes[..fits]);
                _count += fits;
                return fits == bytes.Length;
            }
        }

        public string Text(MemoryStream stream)
        {
            lock (this) return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        }
    }
}

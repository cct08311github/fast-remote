using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Channels;
using Avalonia.Threading;
using FastRemote.Rdp;

namespace FastRemote.App;

/// <summary>The process of one Remote Desktop connection, seen from the main window. Nothing here waits for that process.</summary>
[SupportedOSPlatform("windows")]
internal sealed partial class RdpProcess : IDisposable
{
    private const int LongestReport = 64 * 1024;
    private readonly Process _process;
    private readonly Channel<SessionCommand> _commands = Channel.CreateUnbounded<SessionCommand>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Action<SessionEvent> _happened;
    private volatile bool _closed;

    /// <summary>Lets the self-test make a connection hang or crash.</summary>
    public static bool ForTests { get; set; }

    /// <summary>For the self-test: what a new connection is told before it connects.</summary>
    public static SessionCommand? AlsoSend { get; set; }

    /// <summary>How many questions in a row had no answer. Written by the watchdog and the reader.</summary>
    public int Unanswered;
    public int Id { get; }

    /// <param name="open">Where the window goes.</param>
    /// <param name="happened">Called on the thread of the main window. The last report is always "ended".</param>
    public RdpProcess(SessionCommand open, Action<SessionEvent> happened)
    {
        _happened = happened;
        _process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ForTests ? ["--rdp-session", "--for-tests"] : ["--rdp-session"])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = Environment.SystemDirectory,
        }) ?? throw new InvalidOperationException("No process.");
        Id = _process.Id;
        Leash.Hold(_process.Handle);
        Send(open);
        if (ForTests && AlsoSend is { } also) Send(also);
        _ = Task.Run(WriteCommands);
        new Thread(ReadReports) { IsBackground = true, Name = "Reports of a connection" }.Start();
        Watchdog.Watch(this);
    }

    public void Send(SessionCommand command) => _commands.Writer.TryWrite(command);
    public void Send(string what) => Send(new SessionCommand(what));

    private async Task WriteCommands()
    {
        try
        {
            await using var writer = new StreamWriter(_process.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
            await foreach (var command in _commands.Reader.ReadAllAsync().ConfigureAwait(false))
                await writer.WriteLineAsync(ProtocolJson.Write(command)).ConfigureAwait(false);
        }
        catch (Exception problem) when (problem is IOException or ObjectDisposedException or InvalidOperationException) { /* The process is gone, and the reader says so. */ }
    }

    private void ReadReports()
    {
        try
        {
            while (ReadLine(_process.StandardOutput) is { } line)
            {
                if (ProtocolJson.ReadEvent(line) is not { } report) continue;
                Interlocked.Exchange(ref Unanswered, 0);
                if (report.Kind != "pong") Dispatcher.UIThread.Post(() => Tell(report));
            }
        }
        catch (Exception problem) when (problem is IOException or System.Text.Json.JsonException or InvalidDataException or ObjectDisposedException or InvalidOperationException) { Kill(); }
        Watchdog.Forget(this);
        Dispatcher.UIThread.Post(() => Tell(new SessionEvent("ended")));
    }

    /// <summary>A session that a server has taken over could send a line without an end.</summary>
    private static string? ReadLine(StreamReader reader)
    {
        var line = new StringBuilder();
        while (reader.Read() is >= 0 and var c)
        {
            if (c == '\n') return line.ToString();
            if (line.Length == LongestReport) throw new InvalidDataException();
            line.Append((char)c);
        }
        return null;
    }

    private void Tell(SessionEvent report)
    {
        if (!_closed) _happened(report);
    }

    /// <summary>For a process that stopped answering. The reader notices the end.</summary>
    public void Kill()
    {
        try { _process.Kill(); }
        catch (Exception problem) when (problem is InvalidOperationException or System.ComponentModel.Win32Exception) { /* It has ended already. */ }
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        Send("exit");
        _commands.Writer.TryComplete();
        _ = Task.Run(async () =>
        {
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await _process.WaitForExitAsync(patience.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { Kill(); }
        });
    }

    /// <summary>Windows ends the connections when the main window ends, however that happens.</summary>
    private static unsafe partial class Leash
    {
        private static readonly nint Job = Make();

        private static nint Make()
        {
            const int extendedLimits = 9;
            const uint endWithJob = 0x2000;
            var job = CreateJobObjectW(0, 0);
            // JOBOBJECT_EXTENDED_LIMIT_INFORMATION has 144 bytes, with the flags at 16.
            var limits = stackalloc byte[144];
            new Span<byte>(limits, 144).Clear();
            *(uint*)(limits + 16) = endWithJob;
            SetInformationJobObject(job, extendedLimits, limits, 144);
            return job;
        }

        public static void Hold(nint process) => AssignProcessToJobObject(Job, process);

        [LibraryImport("kernel32")] private static partial nint CreateJobObjectW(nint security, nint name);
        [LibraryImport("kernel32")] private static partial int SetInformationJobObject(nint job, int kind, void* data, uint size);
        [LibraryImport("kernel32")] private static partial int AssignProcessToJobObject(nint job, nint process);
    }
}

/// <summary>
/// A connection that stops answering can stop the main window too, because Windows ties the two together while one shows the
/// other. This thread notices, and ends that connection within three seconds.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Watchdog
{
    private const int Step = 250, StopsAfter = 8;
    private static readonly List<RdpProcess> Watched = [];
    private static long _lastBeat;
    private static int _beatWaiting;

    public static void Watch(RdpProcess process)
    {
        lock (Watched)
        {
            Watched.Add(process);
            if (_lastBeat != 0) return;
            _lastBeat = Stopwatch.GetTimestamp();
            new Thread(Run) { IsBackground = true, Name = "Watchdog", Priority = ThreadPriority.AboveNormal }.Start();
        }
    }

    public static void Forget(RdpProcess process)
    {
        lock (Watched) Watched.Remove(process);
    }

    public static bool HasAny { get { lock (Watched) return Watched.Count > 0; } }
    public static bool Has(int process) { lock (Watched) return Watched.Exists(p => p.Id == process); }

    private static void Run()
    {
        // Steps are counted instead of time, so a computer that wakes from sleep does not look like one that stood still.
        var still = 0;
        while (true)
        {
            Thread.Sleep(Step);
            if (Interlocked.Exchange(ref _beatWaiting, 1) == 0)
            {
                still = 0;
                var asked = Stopwatch.GetTimestamp();
                Dispatcher.UIThread.Post(() =>
                {
                    Trial.LongestStop = Math.Max(Trial.LongestStop, Stopwatch.GetElapsedTime(asked).TotalMilliseconds);
                    Interlocked.Exchange(ref _beatWaiting, 0);
                }, DispatcherPriority.Send);
            }
            else still++;

            RdpProcess[] all;
            lock (Watched) all = [.. Watched];
            foreach (var process in all)
            {
                // One that is still starting has not asked for anything yet.
                process.Send("ping");
                var silent = Interlocked.Increment(ref process.Unanswered);
                if (still < StopsAfter || silent < StopsAfter) continue;
                Trial.Released++;
                process.Kill();
            }
        }
    }
}

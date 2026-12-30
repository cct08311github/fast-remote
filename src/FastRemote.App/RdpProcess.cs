using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Channels;
using Avalonia.Threading;
using FastRemote.Core;
using FastRemote.Rdp;

namespace FastRemote.App;

/// <summary>The process of one Remote Desktop connection, seen from the main window. Nothing here waits for that process.</summary>
[SupportedOSPlatform("windows")]
internal sealed partial class RdpProcess : IDisposable
{
    private const int LongestReport = 64 * 1024;
    /// <summary>The report, made here and never read from the process, that it was ended for what it sent.</summary>
    public const string Misbehaved = "misbehaved";
    /// <summary>The text of that report when it was ended for taking the keyboard again and again.</summary>
    public const string Grabbing = "keyboard";
    public const string Covering = "bar";
    public const string Unseen = "bar unseen";
    public const string NoRoom = "bar no room";
    private readonly ReportLimit _limit = new();
    private readonly ConnectionProcess _process;
    private readonly Channel<SessionCommand> _commands = Channel.CreateUnbounded<SessionCommand>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Action<SessionEvent> _happened;
    private volatile bool _closed;
    // Where the window goes, and whether it is there. Nothing but "open" is written before that.
    private readonly SessionCommand _open;
    private readonly TaskCompletionSource<bool> _in = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _moved, _isEnded;

#if FASTREMOTE_CHECKS
    /// <summary>Lets the self-test make a connection hang or crash.</summary>
    public static bool ForTests { get => field && Program.IsSelfTest; set; }

    /// <summary>For the self-test: what a new connection is told before it connects.</summary>
    public static SessionCommand? AlsoSend { get; set; }

    /// <summary>
    /// Set only by the self-tests that sign in to the computer they run on, with their made-up list: Windows does not let a
    /// process of low integrity do that. Nothing that works with the person's list sets it.
    /// </summary>
    public static bool SignsInHere { get => field && Program.IsSelfTest; set; }
#endif

    /// <summary>How many questions in a row had no answer. Written by the watchdog and the reader.</summary>
    public int Unanswered;
#if FASTREMOTE_CHECKS
    /// <summary>
    /// For a self-test that runs a connection as the person gets it, without <see cref="ForTests"/>: what the process writes
    /// to its standard error, as when it crashes, is written out here.
    /// </summary>
    public static bool ShowsErrors { get => field && Program.IsSelfTest; set; }

    /// <summary>For the checks: how long the last container took to make, with the read entry for it.</summary>
    public static long LastContainerMilliseconds { get; private set; }
#endif

    public int Id { get; }

    /// <param name="open">Where the window goes.</param>
    /// <param name="recordedHost">The host whose certificate was written for this start, or null when none was.</param>
    /// <param name="happened">Called on the thread of the main window. The last report is always "ended" or "misbehaved".</param>
    /// <exception cref="ContainerException">No container for it. Nothing is started with less.</exception>
    public RdpProcess(SessionCommand open, string? recordedHost, Action<SessionEvent> happened)
    {
        (_happened, _open) = (happened, open);
        // A process of low integrity runs in a container of its own, always. Start takes the container over.
#if FASTREMOTE_CHECKS
        var container = SignsInHere ? null : Contain(recordedHost);
        var name = container?.Name;
        _process = ConnectionProcess.Start(Environment.ProcessPath!, ForTests ? ["--rdp-session", "--for-tests"] : ["--rdp-session"],
            errors: ForTests || ShowsErrors, level: container is null ? ConnectionLevel.Medium : ConnectionLevel.Low, container: container);
        Id = _process.Id;
        if (name is not null && (ForTests || ShowsErrors)) Console.WriteLine($"container {name} made in {LastContainerMilliseconds} ms for process {Id}");
        Send(open);
        if (ForTests && AlsoSend is { } also) Send(also);
#else
        _process = ConnectionProcess.Start(Environment.ProcessPath!, ["--rdp-session"], errors: false,
            level: ConnectionLevel.Low, container: Contain(recordedHost));
        Id = _process.Id;
        Send(open);
#endif
        _ = Task.Run(WriteCommands);
        new Thread(ReadReports) { IsBackground = true, Name = "Reports of a connection" }.Start();
#if FASTREMOTE_CHECKS
        if (ForTests || ShowsErrors) new Thread(PassErrorsOn) { IsBackground = true, Name = "Errors of a connection" }.Start();
#endif
        Watchdog.Watch(this);
    }

    private static AppContainer Contain(string? recordedHost)
    {
#if FASTREMOTE_CHECKS
        var clock = Stopwatch.StartNew();
        // A new name is given to one key at most, the one below. A fixed name of the self-tests can have entries from before.
#endif
        var container =
#if FASTREMOTE_CHECKS
            Program.LoopbackContainers ? AppContainer.CreateForLoopbackTest(Program.Containers, ControlRecord.Withdraw) :
#endif
            AppContainer.Create(Program.Containers, Containers.NewName(), sid => recordedHost is null || ControlRecord.Withdraw(sid, recordedHost));
        try
        {
            if (recordedHost is not null) ControlRecord.Allow(recordedHost, container.SidText);
        }
        catch
        {
            // Not waited for on the thread of the main window.
            _ = Task.Run(container.Dispose);
            throw;
        }
#if FASTREMOTE_CHECKS
        LastContainerMilliseconds = clock.ElapsedMilliseconds;
#endif
        return container;
    }

    public void Send(SessionCommand command) => _commands.Writer.TryWrite(command);
    public void Send(string what) => Send(new SessionCommand(what));

    private async Task WriteCommands()
    {
        try
        {
            using var pipe = _process.Input;
            var isFirst = true;
            await foreach (var command in _commands.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                // So the control connects inside the main window, and the password is opened only then.
                var isIn = isFirst || await _in.Task.ConfigureAwait(false);
                isFirst = false;
                // A tab that is closed by now, or a process that ended before its window was in, needs no password.
                if ((_closed || !isIn) && command.Settings is not null) continue;
                if (CommandPipe.Write(pipe, command, Secrets.Unprotect) is { } refused) Dispatcher.UIThread.Post(() => Tell(refused));
            }
        }
        catch (Exception problem) when (problem is IOException or ObjectDisposedException or InvalidOperationException) { /* The process is gone, and the reader says so. */ }
    }

    private void ReadReports()
    {
        var last = "ended";
        try
        {
            using var reports = new StreamReader(_process.Output, Encoding.UTF8);
            while (ReadLine(reports) is { } line)
            {
                if (!_limit.Came(Environment.TickCount64) || ProtocolJson.ReadEvent(line) is not { } report || !ReportLimit.IsKnown(report.Kind)) throw new InvalidDataException();
                // Only the answer to a question says that the process still answers. Others could be sent without end.
                if (report.Kind == "pong")
                {
                    Interlocked.Exchange(ref Unanswered, 0);
                    continue;
                }
                if (!_limit.MayWait()) throw new InvalidDataException();
                report = Limited(report);
                Dispatcher.UIThread.Post(() =>
                {
                    _limit.Taken();
                    Tell(report);
                });
            }
        }
        catch (Exception problem) when (problem is System.Text.Json.JsonException or InvalidDataException)
        {
            last = Misbehaved;
            Kill();
        }
        catch (Exception problem) when (problem is IOException or ObjectDisposedException or InvalidOperationException) { Kill(); }
        _in.TrySetResult(false);
        Watchdog.Forget(this);
        // After any look that still found it there.
        Dispatcher.UIThread.Post(() => Keyboard.Over(this));
        // The pipe closes a moment before the process is gone.
        var end = new SessionEvent(last);
        if (last == "ended" && _process.ExitCode(2000) is { } code) end = end with { Code = unchecked((int)code), Text = $"0x{code:X8}" };
        Dispatcher.UIThread.Post(() => Tell(end));
    }

#if FASTREMOTE_CHECKS
    /// <summary>For the checks, which read what this program writes.</summary>
    private void PassErrorsOn()
    {
        try
        {
            using var errors = new StreamReader(_process.Errors);
            while (ReadLine(errors) is { } line)
                if (line.TrimEnd() is { Length: > 0 } text) Console.WriteLine($"error {Id} {text}");
        }
        catch (Exception problem) when (problem is IOException or ObjectDisposedException or InvalidDataException) { }
    }
#endif

    /// <summary>
    /// The words of the process are cut before anything shows or keeps them. What a "prompt shown" says is a number for
    /// the self-test, and no words.
    /// </summary>
    private static SessionEvent Limited(SessionEvent report) => report.Kind switch
    {
        "problem" or "fatal" => report with { Text = ReportedText.OnCard(report.Text) },
        "ready" => report with { Text = ReportedText.Line(report.Text, ReportedText.MostOfVersion) },
#if FASTREMOTE_CHECKS
        "prompt shown" => report,
#endif
        _ => report with { Text = report.Text is null ? null : ReportedText.Line(report.Text, ReportedText.MostOnCard) },
    };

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
        if (_closed || report.Kind == "ready" && !MoveIn(report)) return;
        _happened(report);
    }

    /// <summary>Moves the window that the process made into its place. False when there is no connection to go on with.</summary>
    private bool MoveIn(SessionEvent ready)
    {
        var window = (nint)ready.Window;
        // Only once, and only the process's own window: it could name any.
        if (_moved || !ConnectionWindow.IsOf(window, Id))
        {
            // One that crashed right after "ready" has no window any more. That is its end, which is reported next.
            if (!_moved && _process.WaitForExit(500)) return false;
            Kill();
            _happened(new SessionEvent(Misbehaved));
            return false;
        }
        var error = ConnectionWindow.MoveIn(window, (nint)_open.Parent, _open.X, _open.Y, _open.Width, _open.Height);
        if (error != 0)
        {
            if (_process.WaitForExit(500)) return false;
            Kill();
            _happened(new SessionEvent("problem") { Code = error, Text = "無法把連線畫面放進主視窗。" });
            return false;
        }
        _moved = true;
        _in.TrySetResult(true);
        return true;
    }

    /// <summary>
    /// Ends a process that takes the keyboard again and again (<see cref="Grabbing"/>), or keeps covering the bar
    /// (<see cref="Covering"/>), or one for which it cannot be made sure that the bar is free (<see cref="Unseen"/>), or one
    /// with a window that has no place off the bar (<see cref="NoRoom"/>), and tells the tab as of other bad behaviour. One
    /// whose tab is closing gets no more time to end by itself, and there is nobody to tell.
    /// </summary>
    public void EndForMisbehaving(string why)
    {
        if (_isEnded) return;
        _isEnded = true;
        // Posted first, so that it comes before the report of the reader that the process has ended.
        Dispatcher.UIThread.Post(() => Tell(new SessionEvent(Misbehaved) { Text = why }));
        Kill();
    }

    /// <summary>For a process that stopped answering. The reader notices the end.</summary>
    public void Kill() => _process.Kill();

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _in.TrySetResult(false);
        Send("exit");
        _commands.Writer.TryComplete();
        _ = Task.Run(() =>
        {
            if (!_process.WaitForExit(3000)) Kill();
            // Closing the Job ends whatever would still be left in it.
            _process.Dispose();
        });
    }
}

/// <summary>
/// A connection that stops answering can stop the main window too, because Windows ties the two together while one shows the
/// other. This thread notices, and ends that connection within three seconds.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Watchdog
{
    // No more questions go out while this many have no answer. A process that was busy then answers them all at once,
    // and that must stay well under what it may send.
    private const int Step = 250, StopsAfter = 8, MostAsked = 40;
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
    public static RdpProcess? Find(int process) { lock (Watched) return Watched.Find(p => p.Id == process); }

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
                var silent = Interlocked.Increment(ref process.Unanswered);
                if (silent <= MostAsked) process.Send("ping");
                if (still < StopsAfter || silent < StopsAfter) continue;
                Trial.Released++;
                process.Kill();
            }
        }
    }
}

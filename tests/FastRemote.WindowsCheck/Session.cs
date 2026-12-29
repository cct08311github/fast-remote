using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using FastRemote.Core;
using FastRemote.Rdp;

namespace FastRemote.WindowsCheck;

/// <summary>One session process of the real, natively compiled program, started and driven as the main window does it.</summary>
internal sealed class Session : IDisposable
{
    private readonly BlockingCollection<SessionEvent> _events = [];
    private readonly string _name;
    public ConnectionProcess Child { get; }
    public Process Process { get; }
    public List<SessionEvent> Seen { get; } = [];
    public Stopwatch Clock { get; } = Stopwatch.StartNew();
    public nint Window { get; private set; }
    /// <summary>The first line of its standard error that names an exception.</summary>
    public volatile string? Error;
    /// <summary>How often it said that it did not get the keyboard.</summary>
    public int NotGot;

    private readonly SessionCommand _open;

    /// <param name="signsIn">It signs in to this computer, which a process of low integrity cannot.</param>
    /// <param name="container">The AppContainer to start it in, which belongs to the process from then on.</param>
    /// <param name="beforeOpen">Done to the process once it is started and before it gets its first command.</param>
    /// <param name="forTests">False starts it as the product does, without the commands that only the checks use.</param>
    public Session(string program, string name, nint parent = 0, int x = 0, int y = 0, int width = 800, int height = 600, bool signsIn = false, Action<ConnectionProcess>? beforeOpen = null, AppContainer? container = null, bool forTests = true)
    {
        _name = name;
        _open = new SessionCommand("open") { Parent = parent, X = x, Y = y, Width = width, Height = height };
        Child = ConnectionProcess.Start(program, forTests ? ["--rdp-session", "--for-tests"] : ["--rdp-session"], errors: true, signsIn ? ConnectionLevel.Medium : ConnectionLevel.Low, container);
        Process = Process.GetProcessById(Child.Id);
        new Thread(() =>
        {
            using var errors = new StreamReader(Child.Errors);
            try
            {
                while (errors.ReadLine() is { } text)
                {
                    if (text.Length == 0) continue;
                    Console.WriteLine($"    {_name} error: {text}");
                    if (text.Contains("Exception")) Error ??= text;
                }
            }
            catch (Exception problem) when (problem is IOException or ObjectDisposedException) { }
        }) { IsBackground = true }.Start();
        new Thread(() =>
        {
            using var reports = new StreamReader(Child.Output, Encoding.UTF8);
            try
            {
                while (reports.ReadLine() is { } line)
                    if (ProtocolJson.ReadEvent(line) is { } report)
                    {
                        Console.WriteLine($"    {_name} +{Clock.ElapsedMilliseconds,6} ms: {report.Kind} {report.Code} {report.Extended} {report.Text}");
                        if (report is { Kind: "focus", Code: 0 }) Interlocked.Increment(ref NotGot);
                        _events.Add(report);
                    }
            }
            catch (Exception problem) when (problem is IOException or ObjectDisposedException) { }
            _events.CompleteAdding();
        }) { IsBackground = true }.Start();
        beforeOpen?.Invoke(Child);
        Send(_open);
    }

    public SessionEvent Ready()
    {
        var ready = Wait(20, "ready");
        Window = (nint)ready.Window;
        // As the program does it.
        if (!ConnectionWindow.IsOf(Window, Process.Id)) throw new InvalidOperationException($"{_name}: the window that was reported is not the process's own, or not one to move.");
        var error = ConnectionWindow.MoveIn(Window, (nint)_open.Parent, _open.X, _open.Y, _open.Width, _open.Height);
        if (error != 0) throw new InvalidOperationException($"{_name}: the window could not be moved in, error {error}.");
        return ready;
    }

    public void Send(SessionCommand command)
    {
        // A password that does not open never leaves this process, and the report of that is made here, as in the program.
        if (CommandPipe.Write(Child.Input, command, Secrets.Unprotect) is not { } refused) return;
        Console.WriteLine($"    {_name} +{Clock.ElapsedMilliseconds,6} ms: {refused.Kind} {refused.Code} {refused.Text}");
        _events.Add(refused);
    }
    public void Send(string what) => Send(new SessionCommand(what));

    /// <summary>Waits for one of these reports. A report of any other kind is kept in <see cref="Seen"/>.</summary>
    public SessionEvent Wait(double seconds, params string[] kinds) =>
        TryWait(seconds, kinds) ?? throw new TimeoutException($"{_name}: no \"{string.Join("\" or \"", kinds)}\" within {seconds} s. State: {string.Join(", ", Seen.Select(e => e.Kind))}");

    /// <summary>Waits until the remote desktop says that it has this size. Reports of other sizes can come first.</summary>
    public bool Resized(double seconds, int width, int height)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (TryWait((until - DateTime.UtcNow).TotalSeconds, "resized") is { } report)
            if (report.Code == width && report.Extended == height) return true;
        return false;
    }

    public SessionEvent? TryWait(double seconds, params string[] kinds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (until - DateTime.UtcNow is { Ticks: > 0 } left)
        {
            if (!_events.TryTake(out var report, left)) return null;
            Seen.Add(report);
            if (kinds.Contains(report.Kind)) return report;
        }
        return null;
    }

    public void Dispose()
    {
        try { Send("exit"); }
        catch (Exception problem) when (problem is IOException or ObjectDisposedException) { }
        if (!Process.WaitForExit(5000)) Process.Kill();
        Process.Dispose();
        Child.Dispose();
    }
}

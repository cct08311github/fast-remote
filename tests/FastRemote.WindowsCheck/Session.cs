using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using FastRemote.Rdp;

namespace FastRemote.WindowsCheck;

/// <summary>One session process of the real, natively compiled program, driven like the main window will drive it.</summary>
internal sealed class Session : IDisposable
{
    private readonly BlockingCollection<SessionEvent> _events = [];
    private readonly StreamWriter _commands;
    private readonly string _name;
    public Process Process { get; }
    public List<SessionEvent> Seen { get; } = [];
    public Stopwatch Clock { get; } = Stopwatch.StartNew();
    public nint Window { get; private set; }
    /// <summary>How often it said that it did not get the keyboard.</summary>
    public int NotGot;

    public Session(string program, string name, nint parent = 0, int x = 0, int y = 0, int width = 800, int height = 600)
    {
        _name = name;
        Process = Process.Start(new ProcessStartInfo(program, ["--rdp-session", "--for-tests"])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
        })!;
        _commands = new StreamWriter(Process.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
        Process.ErrorDataReceived += (_, line) => { if (line.Data is { Length: > 0 } text) Console.WriteLine($"    {_name} error: {text}"); };
        Process.BeginErrorReadLine();
        new Thread(() =>
        {
            while (Process.StandardOutput.ReadLine() is { } line)
                if (ProtocolJson.ReadEvent(line) is { } report)
                {
                    Console.WriteLine($"    {_name} +{Clock.ElapsedMilliseconds,6} ms: {report.Kind} {report.Code} {report.Extended} {report.Text}");
                    if (report is { Kind: "focus", Code: 0 }) Interlocked.Increment(ref NotGot);
                    _events.Add(report);
                }
            _events.CompleteAdding();
        }) { IsBackground = true }.Start();
        Send(new SessionCommand("open") { Parent = parent, X = x, Y = y, Width = width, Height = height });
    }

    public SessionEvent Ready()
    {
        var ready = Wait(20, "ready");
        Window = (nint)ready.Window;
        return ready;
    }

    public void Send(SessionCommand command) => _commands.WriteLine(ProtocolJson.Write(command));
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
        catch (IOException) { }
        if (!Process.WaitForExit(5000)) Process.Kill();
        Process.Dispose();
    }
}

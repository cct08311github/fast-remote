using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using FastRemote.Rdp;

namespace SandboxTry;

/// <summary>Talks with a connection process, like Session in the checks, for a process that was started here.</summary>
internal sealed class Link : IDisposable
{
    private readonly BlockingCollection<SessionEvent> _events = [];
    private readonly StreamWriter _commands;
    public Started Process { get; }
    public List<SessionEvent> Seen { get; } = [];
    public Stopwatch Clock { get; } = Stopwatch.StartNew();
    public nint Window { get; private set; }
    /// <summary>What the process wrote to its error output.</summary>
    public List<string> Errors { get; } = [];

    public Link(Started process, nint parent = 0, int width = 900, int height = 650, byte[]? password = null, bool hidden = false)
    {
        Process = process;
        // For --password-on-pipe: the length and the bytes, before the first command.
        if (password is not null)
        {
            try
            {
                process.Input.Write(BitConverter.GetBytes(password.Length));
                process.Input.Write(password);
                process.Input.Flush();
            }
            catch (IOException) { }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(password); }
        }
        _commands = new StreamWriter(process.Input, new UTF8Encoding(false)) { AutoFlush = true };
        new Thread(() =>
        {
            try
            {
                using var reader = new StreamReader(process.Output, Encoding.UTF8);
                while (reader.ReadLine() is { } line)
                    if (ProtocolJson.ReadEvent(line) is { } report)
                    {
                        if (report.Kind is not ("pong" or "focus")) Console.WriteLine($"    +{Clock.ElapsedMilliseconds} ms: {report.Kind} {report.Code} {report.Extended} {report.Text}");
                        _events.Add(report);
                    }
            }
            catch (Exception problem) when (problem is IOException or ObjectDisposedException) { }
            _events.CompleteAdding();
        }) { IsBackground = true }.Start();
        new Thread(() =>
        {
            try
            {
                using var reader = new StreamReader(process.Errors, Encoding.UTF8);
                for (var i = 0; i < 40 && reader.ReadLine() is { } line; i++)
                {
                    Console.WriteLine($"    error output: {line}");
                    lock (Errors) Errors.Add(line);
                }
            }
            catch (Exception problem) when (problem is IOException or ObjectDisposedException) { }
        }) { IsBackground = true }.Start();
        Send(new SessionCommand("open") { Parent = parent, X = parent != 0 ? 0 : hidden ? -4000 : 40, Y = parent == 0 ? 40 : 0, Width = width, Height = height });
    }

    public bool TryReady()
    {
        if (TryWait(25, "ready") is not { } ready) return false;
        Window = (nint)ready.Window;
        return true;
    }

    public void Send(SessionCommand command)
    {
        try { _commands.WriteLine(ProtocolJson.Write(command)); }
        catch (IOException) { }
    }

    public void Send(string what) => Send(new SessionCommand(what));

    public SessionEvent? TryWait(double seconds, params string[] kinds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (until - DateTime.UtcNow is { Ticks: > 0 } left)
        {
            if (!_events.TryTake(out var report, left))
            {
                if (_events.IsCompleted) return null;
                continue;
            }
            Seen.Add(report);
            if (kinds.Contains(report.Kind)) return report;
        }
        return null;
    }

    public void Dispose()
    {
        Send("exit");
        Process.WaitForExit(5000);
        Process.Dispose();
    }
}

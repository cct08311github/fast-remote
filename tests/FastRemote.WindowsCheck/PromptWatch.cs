using System.Diagnostics;

namespace FastRemote.WindowsCheck;

/// <summary>
/// Looks all the time, on a thread of its own, whether a dialog that nobody clicked has the keyboard, and for how long.
/// While it has, a key that is pressed goes to it, and Enter answers it.
/// </summary>
/// <remarks>
/// Windows gives a new dialog the keyboard by itself, and the program takes it back at its next look, 30 ms later or two.
/// So a short moment right after it came up is what the program does on purpose, and only its end can be asked for.
/// </remarks>
internal sealed class PromptWatch
{
    /// <summary>
    /// So long after a dialog came up it must be without the keyboard, and stay so. It is what the program's own test asks
    /// for: LiveTest.NeedsAClick has a real Enter pressed one Stage, 300 ms, after a prompt is shown, and it may not arrive.
    /// </summary>
    public const int Most = 300;

    private sealed class Dialog(long since)
    {
        public readonly long Since = since;
        public readonly List<(long From, long To)> Held = [];
        public bool HasIt;
        public long LastSeen = -1, LongestGap;
        public int Looks;
        public string Window = "";
    }

    private readonly Stopwatch _clock;
    private readonly int[] _processes;
    private readonly bool[] _clicked;
    private readonly Dialog?[] _open;
    private readonly List<(int Host, Dialog Dialog)> _all = [];
    private readonly Thread _thread;
    private volatile bool _isOver;
    private Exception? _problem;

    /// <param name="processes">The process of each host, 0 until it is known.</param>
    /// <param name="clicked">Whether the dialog of a host has the keyboard because of a click. Set before the click.</param>
    public PromptWatch(Stopwatch clock, int[] processes, bool[] clicked)
    {
        (_clock, _processes, _clicked, _open) = (clock, processes, clicked, new Dialog?[processes.Length]);
        _thread = new Thread(Run) { IsBackground = true, Name = "Keyboard of the dialogs" };
        _thread.Start();
    }

    private void Run()
    {
        try
        {
            for (var before = _clock.ElapsedMilliseconds; !_isOver; Thread.Sleep(5))
            {
                var now = _clock.ElapsedMilliseconds;
                Look(now, before);
                before = now;
            }
        }
        catch (Exception problem) { _problem = problem; }
    }

    private void Look(long now, long before)
    {
        for (var i = 0; i < _processes.Length; i++)
        {
            var process = Volatile.Read(ref _processes[i]);
            if (process == 0 || MainWindow.ShownOfProcess(process).Count == 0)
            {
                if (_open[i] is { } gone) End(gone, now);
                _open[i] = null;
                continue;
            }
            if (_open[i] is not { } dialog) _all.Add((i, dialog = _open[i] = new Dialog(now)));
            dialog.Looks++;
            // Only at the start: there it decides how exact the times are.
            if (before - dialog.Since < Most) dialog.LongestGap = Math.Max(dialog.LongestGap, now - before);
            var (window, owner) = MainWindow.Keyboard();
            if (owner != process || Volatile.Read(ref _clicked[i]))
            {
                End(dialog, now);
                continue;
            }
            if (!dialog.HasIt)
            {
                (dialog.HasIt, dialog.Window) = (true, MainWindow.ClassOf(window));
                dialog.Held.Add((now, now));
            }
            dialog.LastSeen = now;
        }
    }

    private static void End(Dialog dialog, long now)
    {
        if (dialog.HasIt) dialog.Held[^1] = (dialog.Held[^1].From, now);
        dialog.HasIt = false;
    }

    public void Stop() => _isOver = true;

    /// <summary>Ends the watch and writes down every dialog, also one that never had the keyboard.</summary>
    /// <param name="told">For each host when the program said "dialog shown", by the same clock.</param>
    /// <returns>What is wrong.</returns>
    public List<string> Finish(List<long>[] told, Action<string> fact)
    {
        Stop();
        var wrong = new List<string>();
        if (!_thread.Join(5000)) return ["the watch of the keyboard did not end"];
        if (_problem is not null) wrong.Add($"the watch of the keyboard stopped: {_problem.Message}");
        for (var i = 0; i < _open.Length; i++)
            if (_open[i] is { } open) End(open, _clock.ElapsedMilliseconds);
        foreach (var (host, dialog) in _all)
        {
            // The report comes by another way than the window, so the nearest one is meant.
            long? report = told[host].Count == 0 ? null : told[host].MinBy(t => Math.Abs(t - dialog.Since));
            string At(long time) => $"{time - dialog.Since} ms after it came up{(report is { } r ? $", {time - r} ms after \"dialog shown\"" : "")}";
            fact($"silent host {host}: its dialog came up at {dialog.Since} ms{(report is { } said ? $", {dialog.Since - said} ms after \"dialog shown\"" : "")}, without a click it "
                + (dialog.Held.Count == 0 ? "never had the keyboard"
                    : $"had the keyboard {string.Join("; ", dialog.Held.Take(10).Select(h => $"for {h.To - h.From} ms, from {At(h.From)}"))}{(dialog.Held.Count > 10 ? $"; {dialog.Held.Count} times" : "")}, the window was {dialog.Window}")
                + $" ({dialog.Looks} looks, at the start at most {dialog.LongestGap} ms apart, allowed until {Most} ms after it came up)");
            if (dialog.LastSeen - dialog.Since > Most) wrong.Add($"host {host}: the dialog had the keyboard without a click {dialog.LastSeen - dialog.Since} ms after it came up");
            if (dialog.LongestGap >= Most) wrong.Add($"host {host}: the keyboard was not looked at for {dialog.LongestGap} ms as the dialog came up");
        }
        return wrong;
    }

    /// <summary>Whether a dialog of this host was seen. Only after <see cref="Finish"/>.</summary>
    public bool Saw(int host) => _all.Exists(d => d.Host == host);
}

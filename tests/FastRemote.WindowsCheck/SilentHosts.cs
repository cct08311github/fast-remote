using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using FastRemote.Core;

namespace FastRemote.WindowsCheck;

/// <summary>
/// Connects to hosts that never answer through the program itself, so that its time limit is what ends them, and watches
/// from outside what the person could see.
/// </summary>
internal static class SilentHosts
{
    public sealed record Target(string Host, int Port, string Domain, string User, string Password);

    /// <summary>After the limit: the program looks once a second, and a process that ignores "exit" is ended after 3 s.</summary>
    private const int Margin = 20_000;

    /// <param name="mayAsk">
    /// The control may show a dialog of its own about the server. It is a prompt: it must not get the keyboard, Enter that is
    /// meant for something else must not answer it, the program must see it, and its time limit stands still while it is
    /// there. It has to stay after that Enter. Then it is written down and closed, never answered with yes, and the connection
    /// has to end with a clear message. A dialog with the one button "OK" is closed by a click on that button, as a person
    /// does: the task dialog of the control ignores a request to close. Then it is written down who has the keyboard, which the
    /// dialog of a host that was not clicked must not get then, however shortly. As a dialog comes up Windows gives it the
    /// keyboard, and it has to be without it after a short time, see <see cref="PromptWatch"/>. Any other dialog is asked to
    /// close, which is a no.
    /// Without this, no window may be visible at all.
    /// </param>
    /// <param name="containment">Looks at each connection process in a container as soon as the program names it.</param>
    /// <returns>What is wrong, or nothing. <paramref name="appeared"/> says that a window for a password came up.</returns>
    public static List<string> Run(string program, string results, Target[] targets, Action<string> fact, out bool appeared, bool mayAsk = false, bool signsIn = false, Containment? containment = null)
    {
        // So that the Chinese texts are readable in the log.
        Console.OutputEncoding = Encoding.UTF8;
        var folder = Directory.CreateDirectory($"{results}/silent").FullName;
        using var loopback = Loopback.Allow();
        using var app = Process.Start(new ProcessStartInfo(program, signsIn ? ["--selftest-silent", folder, "--signs-in", Loopback.Argument] : ["--selftest-silent", folder, Loopback.Argument])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8,
        })!;
        var clock = Stopwatch.StartNew();
        // Each with the time at which it came: the loop below can be late.
        var lines = new ConcurrentQueue<(long At, string Text)>();
        new Thread(() =>
        {
            while (app.StandardOutput.ReadLine() is { } line)
            {
                lines.Enqueue((clock.ElapsedMilliseconds, line));
                containment?.Line(line);
            }
        }) { IsBackground = true }.Start();
        var brokers = MainWindow.ShownBy("CredentialUIBroker");
        var processes = new int[targets.Length];
        var ends = new string?[targets.Length];
        var started = new long[targets.Length];
        var visible = new bool[targets.Length];
        var shownAt = new long[targets.Length];
        var closed = new int[targets.Length];
        var prompts = new bool[targets.Length];
        var pressed = new long[targets.Length];
        var entered = new bool[targets.Length];
        var asksPassword = new bool[targets.Length];
        // The keyboard is with the dialog because of the click here, until it is seen somewhere else.
        var clicked = new bool[targets.Length];
        var notBefore = new long[targets.Length];
        // The button "OK" of a dialog that a click reaches, and since when it has been so without a break.
        var reached = new (nint Button, long Since)[targets.Length];
        // The first dialog stays open for longer than the time limit.
        var held = -1;
        var wrong = new List<string>();
        List<int> crashed = [];
        List<(int Process, string Text)> errors = [];
        // When the program said "dialog shown" for each host.
        List<long>[] told = [.. targets.Select(_ => new List<long>())];
        var hadDialog = new bool[targets.Length];
        var watch = mayAsk ? new PromptWatch(clock, processes, clicked) : null;
        var isDone = false;
        appeared = false;
        try
        {
            foreach (var t in targets) app.StandardInput.WriteLine($"{t.Host}|{t.Port}|{t.Domain}|{t.User}|{t.Password}");
            app.StandardInput.WriteLine();
            while (!isDone && !app.HasExited && clock.ElapsedMilliseconds < ConnectLimit.Milliseconds + 2 * Margin + (mayAsk ? 2 * ConnectLimit.Milliseconds : 0))
            {
                while (lines.TryDequeue(out var next))
                {
                    var (at, line) = next;
                    Console.WriteLine($"    {at,6} ms: {line}");
                    var part = line.Split(' ', 3);
                    // Whatever a dialog is about, it must not take the connection process with it.
                    if (part[0] == "report" && line.Contains(": ended ", StringComparison.Ordinal))
                    {
                        wrong.Add($"host {part[1]}: the connection process ended by itself ({line})");
                        crashed.Add(processes[int.Parse(part[1])]);
                    }
                    if (part[0] == "report" && line.Contains(": dialog shown ", StringComparison.Ordinal)) told[int.Parse(part[1])].Add(at);
                    if (part[0] == "prompt") prompts[int.Parse(part[1])] |= part[2] == "yes";
                    else if (part[0] == "error") errors.Add((int.Parse(part[1]), part[2]));
                    else if (part[0] == "connection") (processes[int.Parse(part[1])], started[int.Parse(part[1])]) = (int.Parse(part[2]), clock.ElapsedMilliseconds);
                    else if (part[0] == "ended")
                    {
                        var i = int.Parse(part[1]);
                        ends[i] = part[2];
                        if (held == i && closed[i] == 0) wrong.Add($"host {i} was ended while its dialog was open");
                        var took = clock.ElapsedMilliseconds - started[i];
                        fact($"silent host {i}: ended with \"{part[2]}\" after {took} ms, {(closed[i] == 0 ? "no dialog appeared" : $"after {closed[i]} dialog(s) were closed")}");
                        // Without a dialog only the time limit can end it. After a "no", any clear end will do.
                        if (closed[i] == 0 ? part[2] != ConnectLimit.Title : BadEnd.Is(part[2]) || part[2] == "已連線")
                            wrong.Add($"host {i} ended with \"{part[2]}\"");
                        if (took > ConnectLimit.Milliseconds + Margin) wrong.Add($"host {i} took {took} ms");
                    }
                    else if (part[0] == "done") isDone = true;
                }
                for (var i = 0; i < targets.Length; i++)
                {
                    var shown = processes[i] == 0 || ends[i] is not null ? [] : MainWindow.ShownOfProcess(processes[i]);
                    if (shown.Count == 0)
                    {
                        // Still set, so nothing here has closed it yet.
                        if (pressed[i] != 0)
                            wrong.Add(entered[i] && clock.ElapsedMilliseconds - pressed[i] <= 1000 ? $"host {i}: Enter answered the dialog" : $"host {i}: the dialog went away by itself");
                        (shownAt[i], pressed[i], clicked[i], reached[i]) = (0, 0, false, default);
                        continue;
                    }
                    if (!mayAsk) { visible[i] = true; continue; }
                    hadDialog[i] = true;
                    // Whether it has the keyboard without a click is seen by the watch, which looks far more often.
                    if ((int)MainWindow.Focus().Process != processes[i]) clicked[i] = false;
                    var now = clock.ElapsedMilliseconds;
                    // Only a button that is the one button of its dialog and says "OK" is ever clicked.
                    nint dialog = 0, button = 0;
                    foreach (var window in shown)
                        if (MainWindow.Buttons(window) is [var only] && MainWindow.ReadText(only).Replace("&", "") == "OK") (dialog, button) = (window, only);
                    var (x, y) = button == 0 ? default : MainWindow.Middle(button);
                    // Looked at every time, so that it is known also when a dialog came up from under another by itself.
                    if (button == 0 || !MainWindow.IsAt(button, x, y)) reached[i] = default;
                    else if (reached[i].Button != button) reached[i] = (button, now);
                    if (shownAt[i] == 0) shownAt[i] = now;
                    // A moment to fill itself, then one look and Enter, which is meant for the window of the program.
                    else if (pressed[i] == 0 && now - shownAt[i] > 1500)
                    {
                        pressed[i] = now;
                        if (held < 0) held = i;
                        fact($"silent host {i}: a dialog of the control is visible, in front {MainWindow.Front()}");
                        asksPassword[i] = false;
                        foreach (var window in shown)
                            if (DialogWatch.Write(window, processes[i], line => fact($"silent host {i}: {line}")))
                            {
                                wrong.Add($"host {i}: the dialog asks for a password");
                                asksPassword[i] = true;
                            }
                        Screen.Save(Screen.Take(0, 0, 1024, 768), $"{results}/dialog-silent-{i}-{closed[i]}.png");
                        entered[i] = (int)MainWindow.Focus().Process == app.Id;
                        if (entered[i]) MainWindow.PressEnter();
                        else fact($"silent host {i}: NOT TESTED: Enter, the keyboard was not with the program");
                        // Writing the dialog down takes long. The second that it has to stay starts after Enter.
                        pressed[i] = clock.ElapsedMilliseconds;
                    }
                    else if (pressed[i] != 0 && now - pressed[i] > (held == i && closed[i] == 0 ? ConnectLimit.Milliseconds + 5000 : 1000) && now >= notBefore[i] && closed[i] < 3)
                    {
                        if (asksPassword[i]) (dialog, button) = (0, 0);
                        // The program counts no press on a prompt that has just come up from under another window, and takes
                        // the keyboard from it. A person has to see it first too.
                        const int seen = PromptClicks.Stands + 300;
                        if (button != 0 && !MainWindow.IsAt(button, x, y))
                        {
                            // Dialogs of two processes can lie exactly on top of each other.
                            fact($"silent host {i}: the button \"OK\" is under another window, so its dialog is put on top");
                            MainWindow.Raise(dialog);
                            // What lies over what has changed for all of them.
                            Array.Clear(reached);
                            var raised = clock.ElapsedMilliseconds;
                            while (!MainWindow.IsAt(button, x, y) && clock.ElapsedMilliseconds - raised < 200) Thread.Sleep(50);
                            // Waited for here: in a turn of another host its dialog could be put on top of this one, and the
                            // two would take turns without an end.
                            var (since, isReached) = (clock.ElapsedMilliseconds, MainWindow.IsAt(button, x, y));
                            while (isReached && clock.ElapsedMilliseconds - since < seen)
                            {
                                Thread.Sleep(50);
                                isReached = MainWindow.IsAt(button, x, y);
                            }
                            now = clock.ElapsedMilliseconds;
                            if (!isReached)
                            {
                                fact($"silent host {i}: the button \"OK\" is covered, so it is not clicked in this round");
                                notBefore[i] = clock.ElapsedMilliseconds + 1000;
                                continue;
                            }
                        }
                        // One that came up by itself, as when the dialog above it closed, is waited for over the looks.
                        else if (button != 0 && (reached[i].Button != button || clock.ElapsedMilliseconds - reached[i].Since < seen)) continue;
                        if (!prompts[i]) wrong.Add($"host {i}: the program did not see the dialog as a prompt");
                        if (held == i && closed[i] == 0) fact($"silent host {i}: after {now - shownAt[i]} ms with the dialog the connection {(ends[i] is null ? "was still waiting" : "had ended")}");
                        foreach (var window in shown)
                            if (window != dialog) MainWindow.PostMessageW(window, 0x0010, 0, 0);
                        if (button != 0)
                        {
                            // Before the click, or the watch could see the keyboard there first.
                            clicked[i] = true;
                            MainWindow.Click(x, y);
                            WatchKeyboard(i, dialog);
                            var (isReached, front) = (MainWindow.IsAt(button, x, y), MainWindow.Front());
                            // Looked at last: a dialog that has gone by now is not one that stayed.
                            if (MainWindow.IsShown(dialog))
                                fact($"silent host {i}: after that click a click there {(isReached ? "still reaches \"OK\"" : "reaches another window")}, in front {front}");
                            // What lies over what can have changed while nothing looked.
                            Array.Clear(reached);
                        }
                        closed[i]++;
                        // The time limit goes on after a dialog, so the time allowed starts again.
                        (started[i], shownAt[i], pressed[i]) = (now, 0, 0);
                    }
                }
                appeared |= MainWindow.ShownBy("CredentialUIBroker").Except(brokers).Any();
                Thread.Sleep(100);
            }
            if (watch is not null)
            {
                wrong.AddRange(watch.Finish(told, fact));
                for (var i = 0; i < targets.Length; i++)
                    if (hadDialog[i] && !watch.Saw(i)) wrong.Add($"host {i}: the watch of the keyboard did not see the dialog");
            }
            // Only now, when all that a crashed process wrote has arrived.
            foreach (var process in crashed) Crashes.Report(process, [.. errors.Where(e => e.Process == process).Select(e => e.Text)], fact);
            var closing = Stopwatch.StartNew();
            while (processes.Any(p => p != 0 && !IsGone(p)) && closing.Elapsed.TotalSeconds < 8) Thread.Sleep(100);
            for (var i = 0; i < targets.Length; i++)
            {
                if (processes[i] == 0) wrong.Add($"host {i}: no connection was started");
                else if (!IsGone(processes[i])) wrong.Add($"host {i}: the process or its windows stayed");
                if (ends[i] is null) wrong.Add($"host {i} was not ended");
                if (visible[i]) wrong.Add($"host {i}: a window was visible");
            }
            if (appeared) wrong.Add("there was a question for a password");
            if (isDone) app.StandardInput.WriteLine();
            if (!app.WaitForExit(10000) || app.ExitCode != 0) wrong.Add("the program did not end well");
        }
        finally
        {
            watch?.Stop();
            try { app.Kill(true); }
            catch (Exception problem) when (problem is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        return wrong;

        // From a click on the dialog of host i until 2 s after that dialog is gone: every change of who has the keyboard.
        // Nothing here gives it to anyone, because what Windows does with it then is what the program has to deal with.
        void WatchKeyboard(int i, nint dialog)
        {
            var from = clock.ElapsedMilliseconds;
            var (until, isGone, hadIt) = (from + 2000, false, false);
            // The host whose dialog has the keyboard without a click, since when.
            var (who, unclicked, since) = ("", -1, 0L);
            while (true)
            {
                var now = clock.ElapsedMilliseconds;
                if (!isGone && !MainWindow.IsShown(dialog))
                {
                    (isGone, until) = (true, now + 2000);
                    fact($"silent host {i}: the dialog is gone {now - from} ms after the click on \"OK\"");
                }
                var process = (int)MainWindow.Focus().Process;
                var host = process == 0 ? -1 : Array.IndexOf(processes, process);
                var next = process == 0 ? "nobody" : process == app.Id ? "the main program" : host >= 0 ? $"the dialog of host {host}" : $"another process, {process}";
                if (next != who)
                {
                    if (unclicked >= 0) fact($"silent host {unclicked}: its dialog had the keyboard without a click for {now - since} ms");
                    (who, unclicked) = (next, -1);
                    fact($"silent host {i}: {now - from} ms after the click the keyboard is with {who}");
                    // The click excuses its own host only until the keyboard has left it.
                    if (host == i) hadIt = true;
                    else if (hadIt) clicked[i] = false;
                    if (host >= 0 && !clicked[host])
                    {
                        (unclicked, since) = (host, now);
                        if (!wrong.Contains($"host {host}: the dialog had the keyboard without a click"))
                            wrong.Add($"host {host}: the dialog had the keyboard without a click");
                    }
                }
                if (now >= until) break;
                Thread.Sleep(20);
            }
            if (unclicked >= 0) fact($"silent host {unclicked}: its dialog had the keyboard without a click for {clock.ElapsedMilliseconds - since} ms, and still had it when the watch ended");
            if (!isGone) fact($"silent host {i}: the dialog is still there {clock.ElapsedMilliseconds - from} ms after the click on \"OK\"");
        }

        static bool IsGone(int number)
        {
            if (MainWindow.ShownOfProcess(number).Count > 0) return false;
            try
            {
                using var process = Process.GetProcessById(number);
                return process.HasExited;
            }
            catch (ArgumentException) { return true; }
        }
    }
}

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
    /// there. It is written down and closed, as by a person who says no, never answered with yes, and the connection then has
    /// to end with a clear message. Without this, no window may be visible at all.
    /// </param>
    /// <returns>What is wrong, or nothing. <paramref name="appeared"/> says that a window for a password came up.</returns>
    public static List<string> Run(string program, string results, Target[] targets, Action<string> fact, out bool appeared, bool mayAsk = false, bool signsIn = false)
    {
        // So that the Chinese texts are readable in the log.
        Console.OutputEncoding = Encoding.UTF8;
        var folder = Directory.CreateDirectory($"{results}/silent").FullName;
        using var app = Process.Start(new ProcessStartInfo(program, signsIn ? ["--selftest-silent", folder, "--signs-in"] : ["--selftest-silent", folder])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8,
        })!;
        var lines = new ConcurrentQueue<string>();
        new Thread(() => { while (app.StandardOutput.ReadLine() is { } line) lines.Enqueue(line); }) { IsBackground = true }.Start();
        var brokers = MainWindow.ShownBy("CredentialUIBroker");
        var processes = new int[targets.Length];
        var ends = new string?[targets.Length];
        var started = new long[targets.Length];
        var visible = new bool[targets.Length];
        var shownAt = new long[targets.Length];
        var closed = new int[targets.Length];
        var prompts = new bool[targets.Length];
        var pressed = new long[targets.Length];
        // The first dialog stays open for longer than the time limit.
        var held = -1;
        var wrong = new List<string>();
        List<int> crashed = [];
        List<(int Process, string Text)> errors = [];
        var clock = Stopwatch.StartNew();
        var isDone = false;
        appeared = false;
        try
        {
            foreach (var t in targets) app.StandardInput.WriteLine($"{t.Host}|{t.Port}|{t.Domain}|{t.User}|{t.Password}");
            app.StandardInput.WriteLine();
            while (!isDone && !app.HasExited && clock.ElapsedMilliseconds < ConnectLimit.Milliseconds + 2 * Margin + (mayAsk ? 2 * ConnectLimit.Milliseconds : 0))
            {
                while (lines.TryDequeue(out var line))
                {
                    Console.WriteLine($"    {clock.ElapsedMilliseconds,6} ms: {line}");
                    var part = line.Split(' ', 3);
                    // Whatever a dialog is about, it must not take the connection process with it.
                    if (part[0] == "report" && line.Contains(": ended ", StringComparison.Ordinal))
                    {
                        wrong.Add($"host {part[1]}: the connection process ended by itself ({line})");
                        crashed.Add(processes[int.Parse(part[1])]);
                    }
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
                        if (closed[i] == 0 ? part[2] != ConnectLimit.Title : part[2] is "停止運作" or "行為異常" or "已連線")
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
                        if (held == i && closed[i] == 0) wrong.Add($"host {i}: the dialog went away by itself");
                        (shownAt[i], pressed[i]) = (0, 0);
                        continue;
                    }
                    if (!mayAsk) { visible[i] = true; continue; }
                    if ((int)MainWindow.Focus().Process == processes[i] && !wrong.Contains($"host {i}: the dialog had the keyboard without a click"))
                        wrong.Add($"host {i}: the dialog had the keyboard without a click");
                    var now = clock.ElapsedMilliseconds;
                    if (shownAt[i] == 0) shownAt[i] = now;
                    // A moment to fill itself, then one look and Enter, which is meant for the window of the program.
                    else if (pressed[i] == 0 && now - shownAt[i] > 1500)
                    {
                        pressed[i] = now;
                        if (held < 0) held = i;
                        fact($"silent host {i}: a dialog of the control is visible, in front {MainWindow.Front()}");
                        foreach (var window in shown)
                            if (DialogWatch.Write(window, processes[i], line => fact($"silent host {i}: {line}"))) wrong.Add($"host {i}: the dialog asks for a password");
                        Screen.Save(Screen.Take(0, 0, 1024, 768), $"{results}/dialog-silent-{i}-{closed[i]}.png");
                        if ((int)MainWindow.Focus().Process == app.Id) MainWindow.PressEnter();
                        else fact($"silent host {i}: NOT TESTED: Enter, the keyboard was not with the program");
                    }
                    else if (pressed[i] != 0 && now - pressed[i] > (held == i && closed[i] == 0 ? ConnectLimit.Milliseconds + 5000 : 1000) && closed[i] < 3)
                    {
                        if (!prompts[i]) wrong.Add($"host {i}: the program did not see the dialog as a prompt");
                        if (held == i && closed[i] == 0) fact($"silent host {i}: after {now - shownAt[i]} ms with the dialog the connection {(ends[i] is null ? "was still waiting" : "had ended")}");
                        foreach (var window in shown) MainWindow.PostMessageW(window, 0x0010, 0, 0);
                        closed[i]++;
                        // The time limit goes on after a dialog, so the time allowed starts again.
                        (started[i], shownAt[i], pressed[i]) = (now, 0, 0);
                    }
                }
                appeared |= MainWindow.ShownBy("CredentialUIBroker").Except(brokers).Any();
                Thread.Sleep(100);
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
            try { app.Kill(true); }
            catch (Exception problem) when (problem is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        return wrong;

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

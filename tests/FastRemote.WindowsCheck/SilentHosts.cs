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

    /// <returns>What is wrong, or nothing. <paramref name="appeared"/> says that a window for a password came up.</returns>
    public static List<string> Run(string program, string results, Target[] targets, Action<string> fact, out bool appeared)
    {
        // So that the Chinese texts are readable in the log.
        Console.OutputEncoding = Encoding.UTF8;
        var folder = Directory.CreateDirectory($"{results}/silent").FullName;
        using var app = Process.Start(new ProcessStartInfo(program, ["--selftest-silent", folder])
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
        var wrong = new List<string>();
        var clock = Stopwatch.StartNew();
        var isDone = false;
        appeared = false;
        try
        {
            foreach (var t in targets) app.StandardInput.WriteLine($"{t.Host}|{t.Port}|{t.Domain}|{t.User}|{t.Password}");
            app.StandardInput.WriteLine();
            while (!isDone && !app.HasExited && clock.ElapsedMilliseconds < ConnectLimit.Milliseconds + 2 * Margin)
            {
                while (lines.TryDequeue(out var line))
                {
                    Console.WriteLine($"    {clock.ElapsedMilliseconds,6} ms: {line}");
                    var part = line.Split(' ', 3);
                    if (part[0] == "connection") (processes[int.Parse(part[1])], started[int.Parse(part[1])]) = (int.Parse(part[2]), clock.ElapsedMilliseconds);
                    else if (part[0] == "ended")
                    {
                        var i = int.Parse(part[1]);
                        ends[i] = part[2];
                        var took = clock.ElapsedMilliseconds - started[i];
                        fact($"silent host {i}: ended with \"{part[2]}\" after {took} ms");
                        if (part[2] != ConnectLimit.Title) wrong.Add($"host {i} ended with \"{part[2]}\" and not by the time limit");
                        if (took > ConnectLimit.Milliseconds + Margin) wrong.Add($"host {i} took {took} ms");
                    }
                    else if (part[0] == "done") isDone = true;
                }
                for (var i = 0; i < targets.Length; i++) visible[i] |= processes[i] != 0 && MainWindow.ShownOfProcess(processes[i]).Count > 0;
                appeared |= MainWindow.ShownBy("CredentialUIBroker").Except(brokers).Any();
                Thread.Sleep(100);
            }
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

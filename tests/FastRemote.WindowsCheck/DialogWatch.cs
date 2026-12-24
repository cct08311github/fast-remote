using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using FastRemote.Rdp;

namespace FastRemote.WindowsCheck;

/// <summary>
/// Follows one connection that is expected to go wrong, and writes down every window that the control opens: what it is,
/// after 1, 10 and 60 s, and whether closing the connection as the program does takes it away. Nothing in it is clicked.
/// Only for connections with a made-up sign-in or that of the tests, because the texts of the windows go into the log.
/// </summary>
internal static unsafe partial class DialogWatch
{
    /// <param name="End">The report that ended the connection, or null.</param>
    /// <param name="Dialogs">The reports about dialogs and the windows of its own that the process showed, or nothing.</param>
    /// <param name="Asked">A window of CredentialUIBroker appeared.</param>
    /// <param name="PasswordField">A window of the process had a field for a password.</param>
    /// <param name="IsGone">Closing ended the process and its windows within 5 s.</param>
    public sealed record Result(SessionEvent? End, string Dialogs, bool Asked, bool PasswordField, bool IsGone);

    /// <param name="session">A connection inside <paramref name="main"/>, as in the program.</param>
    /// <param name="main">The main window, to see whether a dialog closes it to input.</param>
    /// <param name="connect">Sends what starts the connection.</param>
    /// <param name="label">For the names of the pictures.</param>
    /// <param name="folder">Where the pictures go.</param>
    /// <param name="fact">Takes each line.</param>
    public static Result Follow(Session session, MainWindow main, Action connect, string label, string folder, Action<string> fact)
    {
        var process = session.Process.Id;
        var before = TopLevel().ToHashSet();
        var broker = MainWindow.ShownBy("CredentialUIBroker");
        SessionEvent? end = null;
        bool asked = false, password = false, own = false;
        var seenDialogs = new List<string>();
        var clock = Stopwatch.StartNew();
        var sinceDialog = new Stopwatch();
        var after = new Stopwatch();
        var looks = new Queue<int>([0, 1, 10, 60]);
        connect();
        // Without a dialog until the connection ends or signs in, at most 60 s. With one, until the last look at it.
        while (sinceDialog.IsRunning ? looks.Count > 0 : clock.Elapsed.TotalSeconds < 60 && after.Elapsed.TotalSeconds < 3)
        {
            if (session.TryWait(0.2, "disconnected", "signed in", "problem", "fatal", "dialog shown", "dialog closed") is { } report)
            {
                if (report.Kind.StartsWith("dialog", StringComparison.Ordinal))
                {
                    seenDialogs.Add($"{report.Kind} at {report.At} ms");
                    fact($"{report.Kind} at {report.At} ms");
                    if (report.Kind == "dialog shown") sinceDialog.Start();
                }
                else
                {
                    end ??= report;
                    after.Start();
                    fact($"\"{report.Kind}\" at {report.At} ms");
                }
            }
            asked |= MainWindow.ShownBy("CredentialUIBroker").Except(broker).Any();
            own |= MainWindow.ShownOfProcess(process).Count > 0;
            if (sinceDialog.IsRunning && looks.TryPeek(out var due) && sinceDialog.Elapsed.TotalSeconds >= due)
            {
                looks.Dequeue();
                password |= Look($"{due} s after \"dialog shown\"", $"{label}-{due}s");
            }
        }
        // Also without a dialog: what an ordinary connection has, to compare.
        if (!sinceDialog.IsRunning) password |= Look("at the end, without any \"dialog shown\"", $"{label}-end");
        fact($"ended with \"{end?.Kind ?? "nothing"}\" {end?.Code}/{end?.Extended} \"{end?.Text}\", watched for {clock.ElapsedMilliseconds} ms");

        // What the program does when the tab is closed or connected again, see RdpProcess.Dispose.
        var closing = Stopwatch.StartNew();
        if (!session.Process.HasExited)
        {
            try { session.Send("exit"); }
            catch (IOException) { }
        }
        var byItself = session.Process.WaitForExit(3000);
        if (!byItself) session.Process.Kill();
        var gone = false;
        while (!gone && closing.Elapsed.TotalSeconds < 5)
        {
            gone = session.Process.HasExited && MainWindow.ShownOfProcess(process).Count == 0;
            if (!gone) Thread.Sleep(100);
        }
        fact($"closed: the process {(byItself ? "ended at \"exit\"" : "did NOT end at \"exit\" within 3 s and was ended")}, {(gone ? $"gone with its windows after {closing.ElapsedMilliseconds} ms" : "still there after 5 s")}; "
            + $"the main window is {(MainWindow.IsOpen(main.Handle) ? "enabled" : "DISABLED")}, the keyboard with {Whose(MainWindow.Focus().Window)}");
        return new Result(end, string.Join(", ", seenDialogs) + (own ? "; a window of its own" : ""), asked, password, gone);

        // True when there is a field for a password in a window of the process.
        bool Look(string when, string picture)
        {
            var mine = TopLevel().Where(w => ProcessOf(w) == process).ToList();
            var others = TopLevel().Where(w => !before.Contains(w) && IsWindowVisible(w) != 0 && ProcessOf(w) is var p && p != process && p != Environment.ProcessId).ToList();
            var shown = mine.Where(w => IsWindowVisible(w) != 0).Concat(others).ToList();
            fact($"{when}: {(mine.Any(w => IsWindowVisible(w) != 0) ? "a window of the connection is shown" : "no window of the connection is shown")}; "
                + $"the main window is {(MainWindow.IsOpen(main.Handle) ? "enabled" : "DISABLED")}; the keyboard with {Whose(MainWindow.Focus().Window)}; in front {MainWindow.Front()}");
            var hasField = false;
            foreach (var window in mine.Concat(others))
            {
                fact($"  window {Describe(window)}");
                if (shown.Contains(window)) hasField |= Contents(window, process, fact);
            }
            // What is inside the place of the picture.
            foreach (var child in Inside(session.Window)) fact($"  in the place of the picture {Describe(child)}");
            Screen.Save(Screen.Take(0, 0, 1024, 768), $"{folder}/dialog-{picture}.png");
            return hasField;
        }
    }

    /// <summary>Writes down one window and what is in it. True when the process has a field for a password there.</summary>
    public static bool Write(nint window, int process, Action<string> fact)
    {
        fact($"  window {Describe(window)}");
        return Contents(window, process, fact);
    }

    private static bool Contents(nint window, int process, Action<string> fact)
    {
        var hasField = false;
        foreach (var child in Inside(window))
        {
            var isField = MainWindow.ClassOf(child) == "Edit" && (GetWindowLongPtrW(child, -16) & 0x20) != 0;
            hasField |= isField && ProcessOf(child) == process;
            fact($"    inside {Describe(child)}{(isField ? ", A FIELD FOR A PASSWORD" : "")}");
        }
        foreach (var line in Automation(window))
        {
            // A dialog that draws its parts itself has no window for a field.
            hasField |= line.EndsWith("password True", StringComparison.Ordinal);
            fact($"    automation {line}");
        }
        return hasField;
    }

    private static List<nint> TopLevel() => Children(0);

    private static List<nint> Children(nint parent)
    {
        List<nint> all = [];
        for (var window = FindWindowExW(parent, 0, 0, 0); window != 0; window = FindWindowExW(parent, window, 0, 0)) all.Add(window);
        return all;
    }

    private static IEnumerable<nint> Inside(nint window)
    {
        if (window == 0) yield break;
        foreach (var child in Children(window))
        {
            yield return child;
            foreach (var deeper in Inside(child)) yield return deeper;
        }
    }

    private static int ProcessOf(nint window)
    {
        uint process = 0;
        if (window != 0) GetWindowThreadProcessId(window, &process);
        return (int)process;
    }

    private static string Whose(nint window)
    {
        if (window == 0) return "nobody";
        var process = ProcessOf(window);
        string name;
        try
        {
            using var owner = Process.GetProcessById(process);
            name = owner.ProcessName;
        }
        catch (Exception problem) when (problem is ArgumentException or InvalidOperationException) { name = "a process that ended"; }
        return $"{window:X} {MainWindow.ClassOf(window)} of {(process == Environment.ProcessId ? "the main window's process" : $"{name} {process}")}";
    }

    private static string Describe(nint window)
    {
        var area = stackalloc int[4];
        GetWindowRect(window, area);
        var text = stackalloc char[1000];
        nint length = 0;
        // GetWindowText does not read the text of a control of another process. This message does.
        SendMessageTimeoutW(window, 0x000D, 1000, (nint)text, 2, 1000, &length);
        var owner = GetWindow(window, 4);
        return $"{Whose(window)}, \"{new string(text, 0, (int)length).ReplaceLineEndings(" / ")}\", {area[2] - area[0]}x{area[3] - area[1]} at {area[0]},{area[1]}, "
            + $"{(IsWindowVisible(window) != 0 ? "visible" : "hidden")}, {(MainWindow.IsOpen(window) ? "enabled" : "disabled")}, style {GetWindowLongPtrW(window, -16):X}, owner {(owner == 0 ? "none" : Whose(owner))}";
    }

    /// <summary>
    /// What UI Automation reads in the window, for windows that draw their parts themselves. Windows PowerShell has it, so
    /// that the check needs nothing of its own for it.
    /// </summary>
    private static string[] Automation(nint window)
    {
        var script = "[Console]::OutputEncoding=[Text.Encoding]::UTF8; Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes; "
            + $"$all=[Windows.Automation.AutomationElement]::FromHandle([IntPtr]{window}).FindAll([Windows.Automation.TreeScope]::Subtree,[Windows.Automation.Condition]::TrueCondition); "
            + "foreach($one in $all){$c=$one.Current; '{0} | {1} | {2} | password {3}' -f $c.ControlType.ProgrammaticName,$c.ClassName,$c.Name,$c.IsPassword}";
        using var shell = Process.Start(new ProcessStartInfo("powershell.exe", ["-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))])
            { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 })!;
        var (output, errors) = (shell.StandardOutput.ReadToEndAsync(), shell.StandardError.ReadToEndAsync());
        if (!shell.WaitForExit(20000))
        {
            shell.Kill();
            return ["no answer within 20 s"];
        }
        var lines = output.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length > 0 ? lines : [$"nothing, exit {shell.ExitCode}: {errors.Result[..Math.Min(errors.Result.Length, 300)]}"];
    }

    [LibraryImport("user32")] private static partial nint FindWindowExW(nint parent, nint after, nint windowClass, nint title);
    [LibraryImport("user32")] private static partial int IsWindowVisible(nint window);
    [LibraryImport("user32")] private static partial uint GetWindowThreadProcessId(nint window, uint* process);
    [LibraryImport("user32")] private static partial int GetWindowRect(nint window, int* area);
    [LibraryImport("user32")] private static partial nint GetWindow(nint window, uint which);
    [LibraryImport("user32")] private static partial nint GetWindowLongPtrW(nint window, int index);
    [LibraryImport("user32")] private static partial nint SendMessageTimeoutW(nint window, uint message, nint w, nint l, uint how, uint milliseconds, nint* result);
}

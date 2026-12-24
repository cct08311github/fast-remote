using System.Diagnostics;
using FastRemote.Rdp;
using FastRemote.WindowsCheck;
using static SandboxTry.Native;

namespace SandboxTry;

/// <summary>
/// The warning of the control about a certificate that is not trusted, which only the made-up server of the job has. It is
/// answered with the mouse on its own button, as a person does. No setting of the control is changed, nothing is accepted
/// by code, and "Don't ask me again" is left as it is.
/// </summary>
internal sealed partial class WayRun
{
    private void Warned(string answer)
    {
        var accepts = answer == "Yes";
        nint warning = 0;
        Step("warning", 60, () =>
        {
            var link = Live();
            link.Send(new SessionCommand("connect") { Settings = Settings() });
            var clock = Stopwatch.StartNew();
            Until(30_000, () => (warning = Windowing.Question(link.Process.Id)) != 0 || link.Process.HasExited);
            var after = clock.ElapsedMilliseconds;
            Thread.Sleep(500);
            Screen.Save(Screen.Take(0, 0, 1024, 768), Path.Combine(_results, $"{_way.Name}-warning.png"));
            if (warning == 0)
            {
                // What the process reported meanwhile, for the line of the failure.
                link.TryWait(0.3);
                throw new InvalidOperationException($"no warning within 30 s; windows: {Windowing.Dialogs((uint)link.Process.Id)}; {State(link)}");
            }
            var owner = Windowing.GetWindow(warning, 4);
            return $"after {after} ms: class {MainWindow.ClassOf(warning)}, title \"{Windowing.Text(warning)}\"; "
                + $"parts: {string.Join(", ", Windows(warning).Select(w => $"{Windowing.Class(w)} \"{Windowing.Text(w)}\""))}; "
                + $"owner: {(owner == 0 ? "none" : $"{MainWindow.ClassOf(owner)} of process {ProcessOf(owner)}")} (connection {link.Process.Id}, main {Environment.ProcessId}); "
                + $"the process of the warning: {Owner(ProcessOf(warning))}; main window {(Windowing.IsWindowEnabled(_main.Handle) != 0 ? "enabled" : "disabled")}";
        });
        Step("answer", 30, () =>
        {
            Live();
            Thread.Sleep(500);
            return Press(warning, Windowing.Button(warning, answer), $"\"{answer}\"");
        });
        Step("outcome", 75, () =>
        {
            var link = Live();
            if (accepts) return SignedIn(link, link.TryWait(45, "connected", "signed in", "disconnected", "problem", "fatal"));
            var refused = Refused(link);
            return $"{refused}; THE PROCESS AFTERWARDS: {End(link)}";
        });
        if (accepts) Step("picture", 100, Picture);
        else Report.Result(_way.Name, "picture", "NOT TESTED", _stopped is null ? "refused: there is no sign-in and no picture" : $"the way stopped at {_stopped}");
    }

    /// <summary>A real click of the left button on a button of the warning, and nothing else.</summary>
    private static string Press(nint warning, nint button, string what)
    {
        if (button == 0) throw new InvalidOperationException($"the warning has no button {what}");
        var (x, y) = Windowing.Middle(button);
        var raised = Windowing.At(x, y) != button;
        if (raised)
        {
            // As the program raises a prompt of a connection: on top, not moved, not activated.
            SetWindowPos(warning, 0, 0, 0, 0, 0, 0x1 | 0x2 | 0x10);
            Thread.Sleep(500);
            var there = Windowing.At(x, y);
            if (there != button) throw new InvalidOperationException($"the button {what} is covered by {MainWindow.ClassOf(there)} of process {ProcessOf(there)}, so it was not clicked");
        }
        MainWindow.Click(x, y);
        return $"the left button at {x},{y}, on {what}; {(raised ? "the warning was covered and was raised first" : "the button was in sight")}";
    }

    private string SignedIn(Link link, SessionEvent? end)
    {
        if (end?.Kind == "connected" && _events is not null) end = link.TryWait(10, "signed in", "disconnected") ?? end;
        return end?.Kind == "signed in" || end?.Kind == "connected" && _events is not null ? $"{end.Kind} after {link.Clock.ElapsedMilliseconds} ms from the start"
            : throw new InvalidOperationException($"ended with \"{end?.Kind ?? "nothing in time"}\" {end?.Code}/{end?.Extended} {end?.Text}; {State(link)}");
    }

    /// <summary>What has to hold after "No". How the process ends is not part of it, see End.</summary>
    private static string Refused(Link link)
    {
        var end = link.TryWait(45, "connected", "signed in", "disconnected", "problem", "fatal");
        var said = $"\"{end?.Kind ?? "nothing in time"}\" {end?.Code}/{end?.Extended} {end?.Text}";
        // 263 is what the control says when the person does not accept the certificate.
        if (end is not { Kind: "disconnected", Code: 263 } || link.Seen.Any(e => e.Kind is "connected" or "signed in"))
            throw new InvalidOperationException($"after refusing: {said}; {State(link)}");
        link.Send("ping");
        if (link.TryWait(5, "pong") is null) throw new InvalidOperationException($"ended with {said}, but the process does not answer; {State(link)}");
        if (Windowing.Question(link.Process.Id) != 0) throw new InvalidOperationException($"ended with {said}, but a question is still there");
        return $"no sign-in, ended with {said}; the process answered a ping and no question is left";
    }

    /// <summary>
    /// Asks the process to end and says what it did. One that does not end is ended here, as the program does after a few
    /// seconds; that is said and is no failure. One that ended before it was asked, or with another code than 0, is.
    /// </summary>
    private static string End(Link link)
    {
        if (link.Process.HasExited) throw new InvalidOperationException($"the process had ended BY ITSELF before it was asked to, with {link.Process.ExitCode}; {State(link)}");
        link.Send("exit");
        if (!link.Process.WaitForExit(5000))
        {
            link.Process.Kill();
            link.Process.WaitForExit(5000);
            return "it did NOT end at \"exit\" within 5 s and was ended";
        }
        return link.Process.ExitCode == "0x00000000" ? "it ended by itself at \"exit\" with 0"
            : throw new InvalidOperationException($"it ended at \"exit\" with {link.Process.ExitCode}; {State(link)}");
    }

    private static string Owner(uint process)
    {
        // PROCESS_QUERY_LIMITED_INFORMATION
        var handle = OpenProcess(0x1000, 0, process);
        if (handle == 0) return $"process {process}, which cannot be opened";
        try { return $"process {process}, {Tokens.Describe(handle)}"; }
        finally { CloseHandle(handle); }
    }
}

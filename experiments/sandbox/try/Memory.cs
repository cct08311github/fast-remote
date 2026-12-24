using FastRemote.Rdp;
using FastRemote.WindowsCheck;
using static SandboxTry.Native;

namespace SandboxTry;

/// <summary>
/// "Don't ask me again for connections to this computer", with the certificate not trusted: whether a process of low
/// integrity can keep that, whether it honours what was kept at medium, and whether it asks when that does not fit. The box
/// is checked with the mouse, as the button is pressed.
/// </summary>
internal sealed partial class WayRun
{
    private void Remembering(Memory memory)
    {
        var name = _way.Name;
        var ticks = memory is Memory.LowRemember or Memory.MediumRemember;
        var isFinding = memory is Memory.LowAgain or Memory.LowKnown;
        var answer = ticks ? "Yes" : "No";
        nint warning = 0;
        SessionEvent? without = null;

        Step("record", 20, () =>
        {
            // The first way starts with nothing remembered; the control way makes its own record from nothing.
            var cleared = memory == Memory.MediumRemember ? $"{Remembered.Remove()}; " : "";
            var before = Remembered.Describe();
            if (memory == Memory.LowRemember && !before.StartsWith("nothing", StringComparison.Ordinal))
                throw new InvalidOperationException($"something is remembered before the first way: {before}");
            return memory == Memory.LowChanged ? $"{Remembered.Change()}; before: {before}; now: {Remembered.Describe()}" : cleared + before;
        });
        Step("warning", 60, () =>
        {
            var link = Live();
            link.Send(new SessionCommand("connect") { Settings = Settings() });
            Until(30_000, () => (warning = Windowing.Question(link.Process.Id)) != 0 || link.Process.HasExited
                || (without = link.TryWait(0.2, "connected", "signed in", "disconnected", "problem", "fatal")) is not null);
            Thread.Sleep(500);
            Screen.Save(Screen.Take(0, 0, 1024, 768), Path.Combine(_results, $"{name}-warning.png"));
            if (warning != 0) return $"the warning appeared, in process {ProcessOf(warning)}, title \"{Windowing.Text(warning)}\"";
            var signed = without?.Kind is "connected" or "signed in";
            if (signed && isFinding) return $"no warning: {without!.Kind}";
            link.TryWait(0.3);
            throw new InvalidOperationException(signed ? $"SIGNED IN WITHOUT a warning: {without!.Kind}; {State(link)}"
                : $"no warning and no sign-in; windows: {Windowing.Dialogs((uint)link.Process.Id)}; {State(link)}");
        });
        if (isFinding && _stopped is null) Report.Result(name, "asked", "READ", warning != 0 ? "asked again" : "not asked");
        else Report.Result(name, "asked", "NOT TESTED", isFinding ? $"the way stopped at {_stopped}" : "this way has to be asked, see warning");

        if (_stopped is null && warning == 0) Report.Result(name, "answer", "NOT TESTED", "not asked, so there is nothing to answer");
        else
            Step("answer", 40, () =>
            {
                Live();
                var said = "";
                if (ticks)
                {
                    var box = Windowing.DontAsk(warning);
                    if (box == 0) throw new InvalidOperationException("the warning has no box \"Don't ask me again\"");
                    said = Press(warning, box, "\"Don't ask me again\"");
                    Thread.Sleep(500);
                    var state = Windowing.Checked(box);
                    if (state != 1) throw new InvalidOperationException($"{said}; read back, the box is NOT checked: {state}");
                    said += "; read back: checked; then ";
                }
                return said + Press(warning, Windowing.Button(warning, answer), $"\"{answer}\"");
            });
        var signedIn = Step("outcome", 75, () =>
        {
            var link = Live();
            if (warning == 0) return SignedIn(link, without);
            return ticks ? SignedIn(link, link.TryWait(45, "connected", "signed in", "disconnected", "problem", "fatal")) : Refused(link);
        }) && (ticks || warning == 0);
        if (signedIn) Step("picture", 100, Picture);
        else Report.Result(name, "picture", "NOT TESTED", _stopped is null ? "refused: there is no sign-in and no picture" : $"the way stopped at {_stopped}");

        // Also after a failure, as long as there is a process: a crash has to be seen.
        if (_link is { } open)
        {
            if (signedIn && !open.Process.HasExited)
            {
                open.Send("disconnect");
                open.TryWait(10, "disconnected");
            }
            Report.Item(name, "end", 20, () => End(open));
        }
        else Report.Result(name, "end", "NOT TESTED", $"the way stopped at {_stopped}");
        Report.Result(name, "written", "READ", Remembered.Describe());
    }
}

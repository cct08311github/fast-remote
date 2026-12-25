using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FastRemote.WindowsCheck;

/// <summary>
/// What the two checks at low integrity share for one stage: the server's word on a sign-in, and what there was on the
/// screen when something failed, so that a failed run tells why.
/// </summary>
internal static unsafe partial class LowSignIn
{
    private const string Activation = "shadow_client_post_connect]: Client from";
    /// <summary>The line of the program's check when it had to stand in the server's word for the report of a sign-in.</summary>
    private const string NeverTold = "NOTE: this server never tells";

    /// <summary>The answer to a stage of this kind, or null for another kind.</summary>
    private static string? CommonStage(string[] stage, string serverLog, string results, int program, (int X, int Y)? click, ref int mark)
    {
        switch (stage)
        {
            case ["stage", "mark"]:
                mark = Count(serverLog, Activation);
                return "ok";
            case ["stage", "confirm"]:
                var before = mark;
                var isNew = Until(15_000, () => Count(serverLog, Activation) > before);
                // The server's list of accounts has the one made-up user, so an activated client has signed in as that user.
                Console.WriteLine(isNew
                    ? "    the server, whose only account is the made-up user, has activated a new client since this sign-in began"
                    : "    the server has activated no client since this sign-in began");
                return isNew ? "ok" : "no";
            case ["stage", "look", var what]:
                Scene(results, what, program, click);
                return "ok";
            default:
                return null;
        }
    }

    private static void Scene(string results, string name, int program, (int X, int Y)? click)
    {
        try
        {
            Screen.Save(Screen.Take(0, 0, 1024, 768), $"{results}/failed-{name.Replace(' ', '-')}.png");
            void Say(string text) => Console.WriteLine($"    scene {name}: {text}");
            if (click is { } at) Say($"at the last click, {at.X},{at.Y}: {Describe(WindowFromPoint((uint)at.X | (long)at.Y << 32))}");
            Say($"in front: {Describe(GetForegroundWindow())}");
            foreach (var window in MainWindow.ShownOfProcess(program)) Say($"a window of the program {program}: {Describe(window)}");
        }
        catch (Exception problem) when (problem is not OutOfMemoryException) { Console.WriteLine($"    scene {name}: {problem.GetType().Name}: {problem.Message}"); }
    }

    private static string Describe(nint window)
    {
        if (window == 0) return "no window";
        const int extendedStyle = -20, owner = 4;
        const uint abortIfHung = 2;
        uint process = 0;
        GetWindowThreadProcessId(window, &process);
        var name = "?";
        try
        {
            using var of = Process.GetProcessById((int)process);
            name = of.ProcessName;
        }
        catch (Exception problem) when (problem is ArgumentException or InvalidOperationException) { }
        var area = stackalloc int[4];
        GetWindowRect(window, area);
        nint result = 0;
        var answers = SendMessageTimeoutW(window, 0, 0, 0, abortIfHung, 1000, &result) != 0;
        return $"0x{window:X} {MainWindow.ClassOf(window)} of {name} {process}, owned by 0x{GetWindow(window, owner):X}, at {area[0]},{area[1]}-{area[2]},{area[3]}, "
            + $"{(IsWindowEnabled(window) != 0 ? "enabled" : "disabled")}{((GetWindowLongW(window, extendedStyle) & 8) != 0 ? ", topmost" : "")}{(window == GetForegroundWindow() ? ", in front" : "")}, "
            + $"its thread {(answers ? "answers" : "does NOT answer")}";
    }

    [LibraryImport("user32")] private static partial nint WindowFromPoint(long point);
    [LibraryImport("user32")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32")] private static partial uint GetWindowThreadProcessId(nint window, uint* process);
    [LibraryImport("user32")] private static partial nint GetWindow(nint window, uint which);
    [LibraryImport("user32")] private static partial int GetWindowLongW(nint window, int index);
    [LibraryImport("user32")] private static partial int IsWindowEnabled(nint window);
    [LibraryImport("user32")] private static partial int GetWindowRect(nint window, int* area);
    [LibraryImport("user32")] private static partial nint SendMessageTimeoutW(nint window, uint message, nint w, nint l, uint how, uint milliseconds, nint* result);
}

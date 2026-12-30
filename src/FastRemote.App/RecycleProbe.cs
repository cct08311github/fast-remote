using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FastRemote.Core;
using Microsoft.Win32;

namespace FastRemote.App;

/// <summary>
/// For the self-test: what Windows does with a file that cannot go into the recycle bin. The settings of the bin of the
/// drive are changed for one start of this program, which asks to move one made-up file there and says what happened.
/// Every question of Windows is answered with no, never with yes. It changes settings of the person, so it runs only on the
/// build machine, which is thrown away.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class RecycleProbe
{
    private const string Switch = "--selftest-bin", Prefix = "fastremote-probe";
    private const uint Close = 0x0010, Command = 0x0111, ClickButton = 0x0400 + 102;
    private const nuint IdCancel = 2, IdNo = 7;

    public static bool MayRun => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true"
        && Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted";

    public static bool IsAsked(string[] arguments) => MayRun && arguments is [Switch, _];

    /// <summary>
    /// Sets the values of the recycle bin of the drive of <paramref name="path"/>, starts the probe, and puts back what was
    /// there, also the absence of a value.
    /// </summary>
    /// <returns>Whether the file stayed or was never at risk, and the line that says what was seen.</returns>
    public static async Task<(bool Good, string Line)> Run(string path, params (string Name, int Value)[] settings)
    {
        var name = $@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\{VolumeOf(Path.GetPathRoot(path)!)}";
        bool wasThere;
        using (var found = Registry.CurrentUser.OpenSubKey(name)) wasThere = found is not null;
        using var key = Registry.CurrentUser.CreateSubKey(name);
        var before = settings.Select(s => (s.Name, Value: key.GetValue(s.Name), Kind: key.GetValue(s.Name) is null ? RegistryValueKind.None : key.GetValueKind(s.Name))).ToArray();
        try
        {
            foreach (var (value, number) in settings) key.SetValue(value, number, RegistryValueKind.DWord);
            key.Flush();
            var start = new ProcessStartInfo(Environment.ProcessPath!, [Switch, path]) { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
            using var probe = Process.Start(start)!;
            using var enough = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                var line = await probe.StandardOutput.ReadToEndAsync(enough.Token);
                await probe.WaitForExitAsync(enough.Token);
                return (probe.ExitCode == 0, line.Length > 0 ? line.Trim() : $"the probe said nothing, exit code {probe.ExitCode}; file there: {File.Exists(path)}");
            }
            catch (OperationCanceledException)
            {
                try { probe.Kill(); }
                catch (InvalidOperationException) when (probe.HasExited) { }
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await probe.WaitForExitAsync(wait.Token); }
                catch (OperationCanceledException) { return (false, "the probe did not end after a stop request"); }
                return (false, $"the probe did not end; file there: {File.Exists(path)}");
            }
        }
        finally
        {
            foreach (var (value, was, kind) in before)
                if (was is null) key.DeleteValue(value, throwOnMissingValue: false);
                else key.SetValue(value, was, kind);
            if (!wasThere) Registry.CurrentUser.DeleteSubKey(name, throwOnMissingSubKey: false);
        }
    }

    /// <summary>The program that was started for one file. 0 when the file is where it was.</summary>
    public static int Probe(string[] arguments)
    {
        var path = arguments[1];
        // Only a file that the self-test has made: the switch moves nothing else of anybody.
        if (!Path.GetFileName(path).StartsWith(Prefix, StringComparison.Ordinal)) return 2;
        var content = File.ReadAllBytes(path);
        // An owner on the thread that handles its messages, as the main window is for the delete of a file tab.
        var owner = CreateWindowEx(0, "STATIC", "FastRemote probe", 0x10CF0000, 100, 100, 320, 200, 0, 0, 0, 0);
        var move = RecycleBin.Move([path], owner, CancellationToken.None);
        var clock = Stopwatch.StartNew();
        string? asked = null;
        var (isThereWhenAsked, tries) = (false, 0);
        long answered = 0;
        while (!move.IsCompleted && clock.ElapsedMilliseconds < (asked is null ? 20_000 : 40_000))
        {
            while (PeekMessage(out var message, 0, 0, 0, 1))
            {
                TranslateMessage(in message);
                DispatchMessage(in message);
            }
            if (Question(owner) is var question and not 0 && clock.ElapsedMilliseconds - answered >= 700)
            {
                if (asked is null) (asked, isThereWhenAsked) = ($"class \"{ClassOf(question)}\", title \"{TitleOf(question)}\"", File.Exists(path));
                // One way after the other to say no, as the kind of the window is not known.
                var (what, which) = (tries++ % 4) switch { 0 => (Command, IdNo), 1 => (ClickButton, IdNo), 2 => (Close, (nuint)0), _ => (Command, IdCancel) };
                PostMessage(question, what, which, 0);
                answered = clock.ElapsedMilliseconds;
            }
            Thread.Sleep(30);
        }
        var isDone = move.IsCompleted;
        var report = isDone ? move.Result : null;
        var isThere = File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(content);
        var good = isDone && isThere && report is { Files: 0, Folders: 0, Destroyed.Count: 0 } && (asked is null || isThereWhenAsked);
        var seen = RecycleBin.Last;
        var line = $"window: {(asked is null ? "none" : $"{asked}, file there then: {isThereWhenAsked}, answers sent: {tries}")}; "
            + $"PreDeleteItem flags: {Hex(seen?.LastFlags)}; PostDeleteItem result: {Hex(seen?.ItemResult)}; PerformOperations: {Hex(seen?.Performed)}; "
            + $"report: {(report is null ? "none, the call did not return" : $"files {report.Files}, failed {string.Join(' ', report.Failed.Select(f => f.Reason))}, destroyed {report.Destroyed.Count}")}; "
            + $"file there: {isThere}"
            + (File.Exists(path) ? "" : asked is null ? "; GONE WITHOUT A QUESTION" : "; GONE AFTER A NO");
        using (var output = new StreamWriter(Console.OpenStandardOutput())) output.Write(line);
        // A question that is still open goes with the process, and nothing was confirmed.
        Environment.Exit(good ? 0 : 1);
        return 1;

        static string Hex<T>(T? value) where T : struct, IFormattable => value is { } number ? $"0x{number.ToString("X8", null)}" : "none";
    }

    /// <summary>A visible window of this process besides the owner.</summary>
    private static nint Question(nint owner)
    {
        for (var window = FindWindowEx(0, 0, null, null); window != 0; window = FindWindowEx(0, window, null, null))
        {
            GetWindowThreadProcessId(window, out var process);
            if (window != owner && process == Environment.ProcessId && IsWindowVisible(window)) return window;
        }
        return 0;
    }

    private static unsafe string ClassOf(nint window)
    {
        var text = stackalloc char[256];
        return new string(text, 0, GetClassName(window, text, 256));
    }

    private static unsafe string TitleOf(nint window)
    {
        var text = stackalloc char[256];
        return new string(text, 0, GetWindowText(window, text, 256));
    }

    /// <summary>"{GUID}" of the volume that is mounted at the root.</summary>
    private static unsafe string VolumeOf(string root)
    {
        var name = stackalloc char[64];
        if (!GetVolumeNameForVolumeMountPoint(root, name, 64)) Marshal.ThrowExceptionForHR(Marshal.GetHRForLastWin32Error());
        // \\?\Volume{GUID}\
        var whole = new string(name);
        return whole[whole.IndexOf('{')..(whole.IndexOf('}') + 1)];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint First;
        public nint Second;
        public uint Time;
        public int X, Y;
    }

    [LibraryImport("kernel32", EntryPoint = "GetVolumeNameForVolumeMountPointW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetVolumeNameForVolumeMountPoint(string mountPoint, char* name, uint length);
    [LibraryImport("user32", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowEx(uint extended, string kind, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [LibraryImport("user32", EntryPoint = "PeekMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PeekMessage(out Message message, nint window, uint first, uint last, uint remove);
    [LibraryImport("user32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateMessage(in Message message);
    [LibraryImport("user32", EntryPoint = "DispatchMessageW")] private static partial nint DispatchMessage(in Message message);
    [LibraryImport("user32", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint window, uint message, nuint first, nint second);
    [LibraryImport("user32", EntryPoint = "FindWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowEx(nint parent, nint after, string? kind, string? title);
    [LibraryImport("user32")] private static partial uint GetWindowThreadProcessId(nint window, out uint process);
    [LibraryImport("user32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint window);
    [LibraryImport("user32", EntryPoint = "GetClassNameW")] private static unsafe partial int GetClassName(nint window, char* text, int most);
    [LibraryImport("user32", EntryPoint = "GetWindowTextW")] private static unsafe partial int GetWindowText(nint window, char* text, int most);
}

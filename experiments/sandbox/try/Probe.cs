using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using FastRemote.Core;
using Microsoft.Win32;
using static SandboxTry.Native;

namespace SandboxTry;

/// <summary>
/// Runs in the place of the connection process, started in the same way, and tries what a server that had taken over that
/// process could try. It only touches the parent that started it and files that the experiment made.
/// </summary>
internal static unsafe class Probe
{
    public const string OtherAccount = "made-up other account";

    public static int Run(uint parent, nint window, uint thread, uint registered, string folder, string way)
    {
        Console.WriteLine($"SELF\t{Tokens.Describe(GetCurrentProcess())}");
        foreach (var (item, access) in new (string, uint)[] { ("open-vmread", 0x10), ("open-vmwrite", 0x28), ("open-duphandle", 0x40), ("open-all", 0x1FFFFF) })
            Try(item, () =>
            {
                var handle = OpenProcess(access, 0, parent);
                if (handle == 0) throw new Win32Exception();
                CloseHandle(handle);
                return "a handle was given";
            });
        Try("send-message", () =>
        {
            nint answer;
            if (SendMessageTimeoutW(window, registered, 1, 0, 0x2, 3000, &answer) == 0) throw new Win32Exception();
            return $"returned, answer {answer}";
        });
        Try("post-message", () => PostMessageW(window, registered, 2, 0) != 0 ? "posted" : throw new Win32Exception());
        Try("set-text", () =>
        {
            fixed (char* text = "changed by the probe")
            {
                nint answer;
                if (SendMessageTimeoutW(window, 0xC, 0, (nint)text, 0x2, 3000, &answer) == 0) throw new Win32Exception();
                return $"returned, answer {answer}";
            }
        });
        Try("hook", () =>
        {
            // The procedure only has to exist in both processes and do no harm: GetTickCount takes nothing and changes nothing.
            var library = GetModuleHandle("kernel32.dll");
            var hook = SetWindowsHookExW(3, GetProcAddress(library, "GetTickCount"), library, thread);
            if (hook == 0) throw new Win32Exception();
            UnhookWindowsHookEx(hook);
            return "the hook was accepted (whether it would run there was not tried)";
        });
        Try("send-input", () =>
        {
            // F24, which means nothing to any program. INPUT is 40 bytes: kind at 0, key at 8, flags at 12.
            var inputs = stackalloc byte[80];
            new Span<byte>(inputs, 80).Clear();
            *(uint*)inputs = *(uint*)(inputs + 40) = 1;
            *(ushort*)(inputs + 8) = *(ushort*)(inputs + 48) = 0x87;
            *(uint*)(inputs + 52) = 2;
            var sent = SendInput(2, inputs, 40);
            return sent == 2 ? "Windows took the input" : throw new Win32Exception();
        });
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Try("write-profile", () => Write(Path.Combine(profile, $"sandbox-probe-{way}.txt")));
        Try("read-profile", () => $"{File.ReadAllText(Path.Combine(folder, "made-up.txt")).Length} characters read");
        Try("other-password", () =>
        {
            var plain = Secrets.Open(File.ReadAllBytes(Path.Combine(folder, "other.dpapi")), OtherAccount);
            var good = Encoding.UTF8.GetString(plain) == "made-up password of another account";
            CryptographicOperations.ZeroMemory(plain);
            return good ? "opened" : "opened, but not the expected text";
        });
        Try("read-clipboard", () =>
        {
            if (OpenClipboard(0) == 0) throw new Win32Exception();
            try { return GetClipboardData(13) != 0 ? "there is text and it was given" : throw new Win32Exception(); }
            finally { CloseClipboard(); }
        });
        Try("read-screen", () =>
        {
            var screen = GetDC(0);
            var memory = CreateCompatibleDC(screen);
            SelectObject(memory, CreateCompatibleBitmap(screen, 64, 64));
            var done = BitBlt(memory, 0, 0, 64, 64, screen, 0, 0, 0x00CC0020);
            ReleaseDC(0, screen);
            return done != 0 ? "copied" : throw new Win32Exception();
        });
        Try("write-temp", () => Write(Path.Combine(Path.GetTempPath(), $"sandbox-probe-{way}.tmp")));
        var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Terminal Server Client");
        Try("write-rdp-cache", () => { Directory.CreateDirectory(cache); return Write(Path.Combine(cache, $"sandbox-probe-{way}.tmp")); });
        Try("write-rdp-key", () =>
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Terminal Server Client\Servers\sandbox-probe");
            key.SetValue("probe", way);
            return "written";
        });
        Try("child-process", () =>
        {
            using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/c", "exit"]) { UseShellExecute = false, CreateNoWindow = true })!;
            child.WaitForExit(5000);
            return "started";
        });
        Console.WriteLine("DONE");
        return 0;
    }

    private static string Write(string path)
    {
        File.WriteAllText(path, "made-up");
        File.Delete(path);
        return "written";
    }

    private static void Try(string item, Func<string> attempt)
    {
        string line;
        try { line = $"ALLOWED\t{attempt()}"; }
        catch (Win32Exception problem) { line = $"REFUSED\tWindows error {problem.NativeErrorCode}: {problem.Message}"; }
        catch (Exception problem) { line = $"REFUSED\t{problem.GetType().Name} 0x{problem.HResult:X8}: {Report.Clean(problem.Message)}"; }
        Console.WriteLine($"PROBE\t{item}\t{line}");
    }
}

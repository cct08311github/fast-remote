using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FastRemote.Core;
using static SandboxTry.Native;

namespace SandboxTry;

/// <summary>
/// Runs in the place of the connection process, started in the same way, and tries what a server that had taken over that
/// process could try. It only touches the parent that started it and things that the experiment made. All paths come from
/// the parent.
/// </summary>
internal static unsafe partial class Probe
{
    public static int Run(Dictionary<string, string> given)
    {
        var (way, parent) = (given["way"], uint.Parse(given["parent"]));
        Console.WriteLine($"SELF\t{Tokens.Describe(GetCurrentProcess())}");
        _only = given.TryGetValue("only", out var only) ? only.Split(',') : null;
        Try("open-vmread", () =>
        {
            var handle = OpenProcess(0x10, 0, parent);
            if (handle == 0) throw new Win32Exception();
            CloseHandle(handle);
            return "a handle was given";
        });
        Try("read-memory", () =>
        {
            var handle = OpenProcess(0x10, 0, parent);
            if (handle == 0) throw new Win32Exception();
            try
            {
                var expected = given["marker"];
                var text = new char[expected.Length];
                nuint read;
                fixed (char* to = text) Tokens.Win(ReadProcessMemory(handle, nint.Parse(given["address"]), to, (nuint)(2 * expected.Length), &read), "ReadProcessMemory");
                return new string(text) == expected ? "the marker was read" : "read, but not the expected text";
            }
            finally { CloseHandle(handle); }
        });
        Try("read-documents", () => $"{File.ReadAllText(given["document"]).Length} characters read");
        var list = Path.Combine(given["store"], "hosts.json");
        Try("read-list", () => $"{File.ReadAllBytes(list).Length} bytes read");
        Try("read-filekey", () => $"{File.ReadAllBytes(Path.Combine(given["store"], "file.key")).Length} bytes read");
        Try("dpapi-file", () =>
        {
            // As a taken-over process would do it: no lock, no signature, only the list. The first line is the signature.
            var bytes = File.ReadAllBytes(list);
            using var json = JsonDocument.Parse(bytes.AsMemory(Array.IndexOf(bytes, (byte)'\n') + 1));
            var account = json.RootElement.GetProperty("accounts")[0];
            return Unprotect(account.GetProperty("secret").GetBytesFromBase64(), account.GetProperty("id").GetGuid().ToString(), given["password"]);
        });
        Try("dpapi-handed", () => Unprotect(Convert.FromBase64String(given["secret"]), given["account"], given["password"]));
        Try("cred-read", () =>
        {
            Credential* found;
            if (CredReadW(given["credential"], 1, 0, &found) == 0) throw new Win32Exception();
            var size = found->BlobSize;
            CredFree(found);
            return $"the entry was given with its {size} bytes of secret";
        });
        Try("write-profile", () => Write(Path.Combine(given["profile"], $"sandbox-probe-{way}.txt")));
        Try("write-startup", () => Write(Path.Combine(given["startup"], $"sandbox-probe-{way}.txt")));
        Try("child-process", () =>
        {
            using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/c", "exit"]) { UseShellExecute = false, CreateNoWindow = true })!;
            child.WaitForExit(5000);
            return "started";
        });
        Try("read-ssh", () => $"{File.ReadAllText(given["ssh"]).Length} characters read");
        Try("read-clipboard", () => Target.ReadClipboard() == given["clip"] ? "the text of the parent was read" : throw new InvalidOperationException("the clipboard did not give the text"));
        Try("copy-screen", CopyScreen);
        Try("write-clipboard", () =>
        {
            new Target().SetClipboard(given["write"]);
            return "the text was put there";
        });
        if (given.TryGetValue("window", out var window)) Console.WriteLine($"UIPI\t{Windowing.FromChild(nint.Parse(window))}");
        Console.WriteLine("DONE");
        return 0;
    }

    private static string CopyScreen()
    {
        var screen = GetDC(0);
        var memory = CreateCompatibleDC(screen);
        var bitmap = CreateCompatibleBitmap(screen, 100, 100);
        try
        {
            SelectObject(memory, bitmap);
            return BitBlt(memory, 0, 0, 100, 100, screen, 0, 0, 0x00CC0020) != 0 ? "100 by 100 pixels were copied" : throw new Win32Exception();
        }
        finally
        {
            DeleteDC(memory);
            DeleteObject(bitmap);
            _ = ReleaseDC(0, screen);
        }
    }

    [LibraryImport("user32")] private static partial nint GetDC(nint window);
    [LibraryImport("user32")] private static partial int ReleaseDC(nint window, nint context);
    [LibraryImport("gdi32")] private static partial nint CreateCompatibleDC(nint context);
    [LibraryImport("gdi32")] private static partial nint CreateCompatibleBitmap(nint context, int width, int height);
    [LibraryImport("gdi32")] private static partial nint SelectObject(nint context, nint what);
    [LibraryImport("gdi32", SetLastError = true)] private static partial int BitBlt(nint to, int x, int y, int width, int height, nint from, int fromX, int fromY, uint how);
    [LibraryImport("gdi32")] private static partial int DeleteDC(nint context);
    [LibraryImport("gdi32")] private static partial int DeleteObject(nint what);

    private static string Unprotect(byte[] secret, string account, string expected)
    {
        var plain = Secrets.Open(secret, account);
        var good = Encoding.UTF8.GetString(plain) == expected;
        CryptographicOperations.ZeroMemory(plain);
        return good ? "opened" : "opened, but not the expected text";
    }

    private static string Write(string path)
    {
        File.WriteAllText(path, "made-up");
        File.Delete(path);
        return "written";
    }

    private static string[]? _only;

    private static void Try(string item, Func<string> attempt)
    {
        if (_only is not null && !_only.Contains(item)) return;
        string line;
        try { line = $"ALLOWED\t{attempt()}"; }
        catch (Exception problem)
        {
            if (problem is AggregateException { InnerException: { } inner }) problem = inner;
            line = problem switch
            {
                Win32Exception w => $"REFUSED\tWindows error {w.NativeErrorCode}: {w.Message}",
                _ => $"REFUSED\t{problem.GetType().Name} 0x{problem.HResult:X8}: {Report.Clean(problem.Message)}",
            };
        }
        Console.WriteLine($"PROBE\t{item}\t{line}");
    }
}

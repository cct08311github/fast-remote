using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FastRemote.Core;
using Microsoft.Win32;
using static SandboxTry.Native;

namespace SandboxTry;

/// <summary>
/// Runs in the place of the connection process, started in the same way, and tries what a server that had taken over that
/// process could try. It only touches the parent that started it and things that the experiment made. All paths come from
/// the parent: an AppContainer is told other folders than the user has.
/// </summary>
internal static unsafe class Probe
{
    public static int Run(Dictionary<string, string> given)
    {
        var (way, window, parent) = (given["way"], nint.Parse(given["window"]), uint.Parse(given["parent"]));
        var (thread, registered) = (uint.Parse(given["thread"]), uint.Parse(given["message"]));
        Console.WriteLine($"SELF\t{Tokens.Describe(GetCurrentProcess())}");
        _only = given.TryGetValue("only", out var only) ? only.Split(',') : null;
        foreach (var (item, access) in new (string, uint)[] { ("open-vmread", 0x10), ("open-vmwrite", 0x28), ("open-duphandle", 0x40), ("open-all", 0x1FFFFF) })
            Try(item, () =>
            {
                var handle = OpenProcess(access, 0, parent);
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
        Try("cred-enum", () =>
        {
            uint count;
            Credential** all;
            if (CredEnumerateW("FastRemoteSandbox/*", 0, &count, &all) == 0) throw new Win32Exception();
            CredFree(all);
            return $"{count} entries of the experiment listed";
        });
        Try("write-profile", () => Write(Path.Combine(given["profile"], $"sandbox-probe-{way}.txt")));
        Try("write-startup", () => Write(Path.Combine(given["startup"], $"sandbox-probe-{way}.txt")));
        Try("connect-loopback", () => Connect("127.0.0.2", int.Parse(given["port-loopback"])));
        Try("connect-own", () => given.TryGetValue("own", out var own) ? Connect(own, int.Parse(given["port-own"])) : throw new InvalidOperationException("no own address"));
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
        Try("write-temp", () => Write(Path.Combine(given["temp"], $"sandbox-probe-{way}.tmp")));
        var cache = Path.Combine(given["local"], "Microsoft", "Terminal Server Client");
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

    private static string Unprotect(byte[] secret, string account, string expected)
    {
        var plain = Secrets.Open(secret, account);
        var good = Encoding.UTF8.GetString(plain) == expected;
        CryptographicOperations.ZeroMemory(plain);
        return good ? "opened" : "opened, but not the expected text";
    }

    private static string Connect(string address, int port)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        if (!socket.ConnectAsync(IPAddress.Parse(address), port).Wait(4000)) throw new TimeoutException("no connection within 4 s");
        return "connected";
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
                // Before Win32Exception, which it is a kind of.
                SocketException s => $"REFUSED\tsocket error {s.ErrorCode}: {s.Message}",
                Win32Exception w => $"REFUSED\tWindows error {w.NativeErrorCode}: {w.Message}",
                _ => $"REFUSED\t{problem.GetType().Name} 0x{problem.HResult:X8}: {Report.Clean(problem.Message)}",
            };
        }
        Console.WriteLine($"PROBE\t{item}\t{line}");
    }
}

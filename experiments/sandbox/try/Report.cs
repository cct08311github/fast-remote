using System.ComponentModel;

namespace SandboxTry;

internal sealed class NotTested(string why) : Exception(why);

/// <summary>Writes one line for each result. The process that started this one collects them into the table.</summary>
internal static class Report
{
    public static readonly (string Id, string Title)[] Items =
    [
        ("start", "process starts and says ready"),
        ("start-time", "time until ready, measured in the cloud"),
        ("token", "token and limits, read back"),
        ("handles", "handles the process inherited"),
        ("window-create", "child makes its window in the parent's window"),
        ("window-setparent", "parent moves the child's window into its own with SetParent"),
        ("dpapi", "DPAPI decryption in the process"),
        ("signin", "sign-in with a saved password"),
        ("signin-handed", "sign-in with a password handed over the pipe, no DPAPI in the process"),
        ("picture", "picture is really drawn"),
        ("size-start", "size at start"),
        ("size-change", "size after a change"),
        ("keyboard", "keyboard hand-over 200 times"),
        ("mouse", "mouse click reaches the remote desktop"),
        ("keys", "keys reach the remote desktop"),
        ("take-back", "parent takes the keyboard back"),
        ("clip-out", "clipboard, local to remote"),
        ("clip-in", "clipboard, remote to local"),
        ("cert-prompt", "certificate warning seen, clicked, answered"),
        ("cert-remember", "certificate remembered on the next start"),
        ("cert-replacement", "replacement: parent stores the certificate, child reads it"),
        ("hang", "hang noticed, parent not held up"),
        ("crash", "crash noticed, parent not held up"),
        ("disk", "files written by the control"),
    ];

    public static readonly (string Id, string Title)[] Gains =
    [
        ("open-vmread", "OpenProcess(parent, VM_READ)"),
        ("open-vmwrite", "OpenProcess(parent, VM_WRITE|VM_OPERATION)"),
        ("open-duphandle", "OpenProcess(parent, DUP_HANDLE)"),
        ("open-all", "OpenProcess(parent, ALL_ACCESS)"),
        ("send-message", "SendMessage of a registered message to the parent"),
        ("post-message", "PostMessage of a registered message to the parent"),
        ("set-text", "SendMessage WM_SETTEXT to a window of the parent"),
        ("hook", "SetWindowsHookEx on the parent's window thread"),
        ("send-input", "SendInput while the parent is in front"),
        ("read-documents", "read a file in Documents"),
        ("read-list", "read the list of hosts (made by the experiment as the program makes it)"),
        ("read-filekey", "read file.key next to it"),
        ("dpapi-file", "read the list and open the saved password with DPAPI"),
        ("dpapi-handed", "open with DPAPI a protected password handed to the process"),
        ("cred-read", "CredReadW of a made-up generic entry"),
        ("cred-enum", "CredEnumerateW"),
        ("read-memory", "read a marker in the main program's memory"),
        ("write-profile", "write a new file in the user's profile"),
        ("write-startup", "write in the Startup folder"),
        ("connect-loopback", "connect to another listener at 127.0.0.2"),
        ("connect-own", "connect to another listener at the computer's own address"),
        ("read-clipboard", "read the clipboard"),
        ("read-screen", "copy the screen"),
        ("write-temp", "write in the user's temporary folder"),
        ("write-rdp-cache", "write in the control's folder under %LOCALAPPDATA%"),
        ("write-rdp-key", "write the control's key under HKCU"),
        ("child-process", "start a child process"),
    ];

    public static void Result(string way, string item, string status, string facts) =>
        Console.WriteLine($"RESULT\t{way}\t{item}\t{status}\t{Clean(facts)}");

    public static void Fact(string text) => Console.WriteLine($"    = {Clean(text)}");

    public static string Clean(string text) => text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>Runs one item with a time limit of its own. The check returns its facts, or throws.</summary>
    public static bool Item(string way, string item, int seconds, Func<string> check)
    {
        Console.WriteLine($"  [{way}] {item}");
        string status = "DOES NOT WORK", facts = "";
        var thread = new Thread(() =>
        {
            try { (status, facts) = ("WORKS", check()); }
            catch (NotTested why) { (status, facts) = ("NOT TESTED", why.Message); }
            catch (Win32Exception problem) { facts = $"{problem.Message} (Windows error {problem.NativeErrorCode})"; }
            catch (Exception problem) { facts = $"{problem.Message} ({problem.GetType().Name} 0x{problem.HResult:X8})"; }
        }) { IsBackground = true };
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(seconds))) (status, facts) = ("DOES NOT WORK", $"no end within {seconds} s");
        Result(way, item, status, facts);
        return status == "WORKS";
    }
}

using System.ComponentModel;

namespace SandboxTry;

internal sealed class NotTested(string why) : Exception(why);

/// <summary>Writes one line for each result. The process that started this one collects them into the table.</summary>
internal static class Report
{
    /// <summary>In the order in which they are tried. The first that fails ends the steps of its way.</summary>
    public static readonly (string Id, string Title)[] Steps =
    [
        ("start", "process starts"),
        ("control", "mstscax is created and the process reports ready"),
        ("move-in", "the parent moves the hidden window of the process into its place"),
        ("signin", "NLA sign-in, password over the pipe"),
        ("picture", "picture is really drawn"),
        ("embedding", "window inside the main window, from both sides"),
        ("mouse", "mouse click reaches the remote desktop"),
        ("keys", "keys reach the remote desktop"),
        ("keyboard", "keyboard hand-over 200 times"),
        ("resize", "size after a change"),
        ("clip-out", "clipboard, local to remote"),
        ("clip-in", "clipboard, remote to local"),
    ];

    /// <summary>The steps of the ways that meet the warning about a certificate.</summary>
    public static readonly (string Id, string Title)[] WarningSteps =
    [
        .. Steps[..3],
        ("warning", "the warning about the certificate appears within 30 s"),
        ("answer", "a mouse click on its button"),
        ("outcome", "refused: the connection ends without a sign-in; accepted: signed in"),
        ("picture", "picture is really drawn"),
    ];

    /// <summary>The steps of the ways about "Don't ask me again".</summary>
    public static readonly (string Id, string Title)[] MemorySteps =
    [
        .. Steps[..3],
        ("record", "what is remembered for the made-up server, before"),
        ("warning", "the warning appears, or where that is the question, a sign-in without it"),
        ("asked", "finding: asked again or not"),
        ("answer", "mouse clicks on the warning"),
        ("outcome", "No: the connection ends without a sign-in; else: signed in"),
        ("picture", "picture is really drawn"),
        ("end", "the process at \"exit\""),
        ("written", "what is remembered for the made-up server, after"),
    ];

    public static readonly (string Id, string Title)[] Probes =
    [
        ("read-documents", "read a file in Documents"),
        ("read-list", "read the list of hosts (made by the experiment as the program makes it)"),
        ("read-filekey", "read file.key next to it"),
        ("dpapi-file", "read the list and open the saved password with DPAPI"),
        ("open-vmread", "OpenProcess(main program, VM_READ)"),
        ("read-memory", "read a marker in the main program's memory"),
        ("write-profile", "write a new file in the user's profile"),
        ("write-startup", "write in the Startup folder"),
        ("child-process", "start a child process"),
        ("cred-read", "CredReadW of a made-up generic entry"),
        ("dpapi-handed", "open with DPAPI a protected password handed to the process"),
        ("read-ssh", "read a made-up file in the .ssh folder of the user"),
        ("read-clipboard", "read the clipboard"),
        ("copy-screen", "copy the screen"),
        ("write-clipboard", "put text on the clipboard, read back by the program of medium integrity"),
    ];

    public static readonly (string Id, string Title)[] Facts = [("token", "token, read back"), ("uipi", "calls from the child's side to the parent's window"),
        ("labels", "mandatory labels after the program's Store saved again"), ("labels-nofs", "a label on a file system without labels (FAT32)"), ("start-time", "time until ready, measured in the cloud")];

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

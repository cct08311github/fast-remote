using System.Diagnostics;
using System.Text;
using FastRemote.Core;
using FastRemote.Rdp;
using static SandboxTry.Native;

namespace SandboxTry;

/// <summary>
/// What the connection process of today can reach: no sign-in, nothing of the computer changed but made-up files that are
/// removed again. The probe runs in the place of the connection process, started as RdpProcess starts it.
/// </summary>
internal static class Today
{
    private const string Items = "read-documents,read-list,read-filekey,dpapi-file,open-vmread,read-memory";

    /// <summary>Runs as GitHub runs it, and starts the rest with the rights of a normal user.</summary>
    public static int Run(string program, string results)
    {
        var user = Tokens.UserSid();
        foreach (var folder in new[] { Path.GetDirectoryName(program)!, Path.GetDirectoryName(Environment.ProcessPath!)!, results })
            Containers.Run("icacls", folder, "/grant", $"*{user}:(OI)(CI)M", "/T", "/Q");
        using var parent = Started.Parent(Environment.ProcessPath!, ["--today-parent", program, results]);
        var reading = Task.Run(() => Copy(parent.Output));
        var errors = Task.Run(() => Copy(parent.Errors));
        var ended = parent.WaitForExit(120_000);
        if (!ended) parent.Kill();
        Task.WaitAll([reading, errors], 5000);
        Console.WriteLine(ended ? $"parent ended with {parent.ExitCode}" : "NOT FINISHED: the parent was ended after 120 s");
        return ended && File.Exists(Path.Combine(results, "today.txt")) ? 0 : 1;

        static void Copy(Stream from)
        {
            using var reader = new StreamReader(from, Encoding.UTF8);
            while (reader.ReadLine() is { } line) Console.WriteLine(line);
        }
    }

    /// <summary>Stands for the main program.</summary>
    public static unsafe int Parent(string program, string results)
    {
        // The main program of today has no standard handles of its own to pass on.
        foreach (var standard in new[] { -10, -11, -12 }) SetHandleInformation(GetStdHandle(standard), 1, 0);
        var table = new StringBuilder($"==== the connection process as it is started today ====\nWindows {Environment.OSVersion.Version}\nparent: {Tokens.Describe(GetCurrentProcess())}\n");
        void Row(string item, string status, string facts) => table.AppendLine($"{item} | {status} | {Report.Clean(facts)}");
        var (standing, refusal) = Tokens.Standing();
        table.AppendLine($"parent stands as: {standing}");
        if (refusal is not null)
        {
            Row("all", "NOT TESTED", refusal);
            Console.WriteLine(table);
            File.WriteAllText(Path.Combine(results, "today.txt"), table.ToString());
            return 1;
        }

        string Folder(Environment.SpecialFolder kind) => Environment.GetFolderPath(kind, Environment.SpecialFolderOption.Create);
        var local = Folder(Environment.SpecialFolder.LocalApplicationData);
        // Beside the folder of the program, made as the program makes its own, so that the same rights come from above.
        var store = Path.Combine(local, "sandbox-made-up-store");
        var document = Path.Combine(Folder(Environment.SpecialFolder.MyDocuments), "sandbox-made-up.txt");
        const string password = "made-up password", markerText = "made-up marker of the main program";
        var marker = System.Runtime.InteropServices.Marshal.StringToHGlobalUni(markerText);
        const string inheritableName = "sandbox-inheritable.txt";
        using var inheritable = new FileStream(Path.Combine(results, inheritableName), FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        SetHandleInformation(inheritable.SafeFileHandle.DangerousGetHandle(), 1, 1);
        var done = false;
        try
        {
            File.WriteAllText(document, "made-up content that only the experiment wrote");
            var id = Guid.NewGuid();
            var account = new Account { Id = id, Name = "made-up", User = "made-up-user", Secret = Secrets.Protect(password, id.ToString()) };
            new Store(store, new WindowsProtection()).Save(new Inventory { Accounts = [account] });

            using (var probe = Start(Environment.ProcessPath!, ["--probe", "way=today", "window=0", "thread=0", "message=0", $"only={Items}",
                $"parent={Environment.ProcessId}", $"address={marker}", $"marker={markerText}", $"document={document}", $"store={store}",
                $"password={password}", $"local={local}"]))
            {
                var output = probe.StandardOutput.ReadToEndAsync();
                if (!output.Wait(40_000)) probe.Kill();
                var lines = output.Wait(5000) ? output.Result.Split('\n', StringSplitOptions.TrimEntries) : [];
                foreach (var line in lines)
                {
                    if (line.Split('\t') is ["SELF", var self]) table.AppendLine($"probe's token: {self}");
                    if (line.Split('\t') is ["PROBE", var item, var status, var facts]) Row(item, status, facts);
                }
                done = lines.Contains("DONE");
                if (!done) Row("probe", "NOT TESTED", "it did not finish");
            }

            // The handles of the real connection process, after it has made the control. No sign-in.
            try
            {
                using var child = Start(program, ["--rdp-session"]);
                child.StandardInput.WriteLine(ProtocolJson.Write(new SessionCommand("open") { X = 40, Y = 40, Width = 900, Height = 650 }));
                child.StandardInput.Flush();
                var ready = child.StandardOutput.ReadLineAsync();
                var answered = ready.Wait(30_000) && ready.Result is { } line && ProtocolJson.ReadEvent(line)?.Kind == "ready";
                Row("handles", answered ? "LISTED" : "LISTED before \"ready\", which did not come", Handles.Inherited(child.Handle, inheritableName));
                child.StandardInput.WriteLine(ProtocolJson.Write(new SessionCommand("exit")));
                child.StandardInput.Flush();
                if (!child.WaitForExit(5000)) child.Kill();
            }
            catch (Exception problem) { Row("handles", "NOT TESTED", problem.Message); }
        }
        catch (Exception problem) { Row("experiment", "NOT TESTED", $"{problem.GetType().Name} 0x{problem.HResult:X8} {problem.Message}"); }
        finally
        {
            foreach (var remove in new Action[] { () => Directory.Delete(store, true), () => File.Delete(document) })
            {
                try { remove(); }
                catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { }
            }
        }
        Console.WriteLine(table);
        File.WriteAllText(Path.Combine(results, "today.txt"), table.ToString());
        return done ? 0 : 1;
    }

    // As RdpProcess starts the connection process.
    private static Process Start(string program, string[] arguments) => Process.Start(new ProcessStartInfo(program, arguments)
    {
        RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, StandardOutputEncoding = Encoding.UTF8,
        WorkingDirectory = Environment.SystemDirectory,
    })!;
}

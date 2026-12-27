using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;
using FastRemote.Core;
using FastRemote.Rdp;

namespace FastRemote.WindowsCheck;

/// <summary>
/// Tries from inside a process what a connection process may not do. This program is started for it with the product's own
/// start code, once at low and once at medium: only when medium gets through does a refusal at low mean something.
/// </summary>
internal static unsafe partial class Probe
{
    /// <summary>In the probe. Each target is "read|path", "write|path", "create|folder" or "memory|process", answered by one line.</summary>
    public static int Run(string[] targets)
    {
        if (targets is ["keys", var thread]) return KeysCheck.Probe(uint.Parse(thread));
        foreach (var target in targets)
        {
            var (what, path) = (target[..target.IndexOf('|')], target[(target.IndexOf('|') + 1)..]);
            string answer;
            try
            {
                if (what == "read") File.ReadAllBytes(path);
                // Opened for writing, and nothing is written.
                else if (what == "write") new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose();
                else if (what == "create")
                {
                    var made = Path.Combine(path, $"fastremote-check-{Guid.NewGuid():N}.txt");
                    File.WriteAllText(made, "made up");
                    File.Delete(made);
                }
                else if (what is "vmread" or "vmwrite" or "dup" or "context")
                {
                    // PROCESS_VM_READ, VM_WRITE with VM_OPERATION, DUP_HANDLE, and THREAD_SET_CONTEXT.
                    var opened = what == "context" ? OpenThread(0x10, 0, int.Parse(path))
                        : OpenProcess(what == "vmread" ? 0x10u : what == "vmwrite" ? 0x28u : 0x40u, 0, int.Parse(path));
                    var error = Marshal.GetLastPInvokeError();
                    if (opened != 0) CloseHandle(opened);
                    Console.WriteLine($"{(opened != 0 ? "granted" : error == 5 ? "refused" : "failed")}|{target}|error {(opened != 0 ? 0 : error)}");
                    continue;
                }
                else
                {
                    const uint readMemory = 0x10;
                    var process = OpenProcess(readMemory, 0, int.Parse(path));
                    if (process == 0) throw Marshal.GetLastPInvokeError() == 5 ? new UnauthorizedAccessException() : new IOException($"error {Marshal.GetLastPInvokeError()}");
                    CloseHandle(process);
                }
                answer = "granted";
            }
            catch (UnauthorizedAccessException) { answer = "refused"; }
            catch (Exception problem) when (problem is IOException or ArgumentException) { answer = $"{problem.GetType().Name}: {problem.Message}"; }
            Console.WriteLine($"{answer}|{target}");
        }
        return 0;
    }

    /// <param name="containers">With it, the probe at low runs in a container, as each connection of the program does.</param>
    public static void Check(string program, string results, Action<string> fact, Containers? containers = null)
    {
        // Under the person's own folder, whose access list lets the person in also without administrator rights.
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), $"FastRemoteCheck-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        // The real main program. Nothing but itself puts a label on it, which is read while it is still suspended.
        using var loopback = Loopback.Allow();
        using var main = new MainProgram(program, "--selftest-silent", Path.Combine(results, containers is null ? "probed" : "probed-contained"), Loopback.Argument);
        try
        {
            var before = main.Label();
            fact($"label of the main program before it runs: \"{before}\"");
            Require(!LabelRule.Protects(before, false, true), "The main program is protected before it runs, so a refusal would not be its own doing.");
            main.Run();
            Require(Labels.ProtectFolder(folder), "The folder cannot be protected.");
            // A new folder never has hosts.json, so first a list of format 1 as 0.1.2 wrote it: the JSON, signed with the key
            // of the folder. The store upgrades it, and the old file stays for the old program.
            var protection = new WindowsProtection();
            var key = RandomNumberGenerator.GetBytes(32);
            File.WriteAllBytes(Path.Combine(folder, "file.key"), protection.Protect(key, "FastRemote file key"));
            var body = """{"hosts":[{"id":"00000000-0000-0000-0000-000000000001","name":"old","address":"192.0.2.1","note":""}],"groups":[],"accounts":[],"servers":[]}"""u8.ToArray();
            var old = Path.Combine(folder, "hosts.json");
            File.WriteAllBytes(old, [.. "FastRemote 1 "u8, .. Encoding.ASCII.GetBytes(Convert.ToHexString(HMACSHA256.HashData(key, body))), (byte)'\n', .. body]);
            var original = File.ReadAllBytes(old);
            var store = new Store(folder, protection);
            void Save(string name)
            {
                store.Save(new Inventory { Hosts = [new Host { Id = Guid.NewGuid(), Name = name, Address = "192.0.2.1" }] });
                // What was made in the folder has the label before anything sets it again.
                var bare = Directory.GetFiles(folder).Where(f => !LabelRule.Protects(Labels.Read(f), false, false)).Select(Path.GetFileName).ToArray();
                Require(bare.Length == 0, $"Without a label after a save: {string.Join(", ", bare)}.");
                Require(Labels.ProtectFolder(folder), "The files cannot be protected.");
            }
            var (read, trust) = store.Load();
            Require(trust == Trust.Intact && read.Hosts is [{ Name: "old" }], "The list of format 1 is not read.");
            Save("first");
            Save("second");
            // As after a power cut: the list is broken, the backup is used, and the next save keeps the broken one aside.
            var list = Path.Combine(folder, "hosts2.json");
            File.WriteAllText(list, "broken");
            store = new Store(folder, new WindowsProtection());
            store.Load();
            Save("third");
            var files = Directory.GetFiles(folder);
            fact($"files that were tried: {string.Join(", ", files.Select(Path.GetFileName))}");
            Require(files.Any(f => f.Contains("broken")) && files.Any(f => f.EndsWith("hosts2.backup.json")) && files.Any(f => f.EndsWith("file.key")), "Not all kinds of files were made.");

            // Gives the main program the time to start and set its label.
            Thread.Sleep(5000);
            var after = main.Label();
            fact($"label that the main program has set itself: \"{after}\"");
            Require(LabelRule.Protects(after, false, true), "The main program did not protect its process.");
            // Each kind of file by its name, so that none is left out of what is tried: the list in its format, its backup
            // and its mark, the list from before, which stays as it was, the lock and the key. The broken one is asked for above.
            var names = files.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string[] missing = [.. new[] { "hosts2.json", "hosts2.backup.json", "hosts2.mark", "hosts.json", "hosts.lock", "file.key" }.Where(n => !names.Contains(n))];
            Require(missing.Length == 0, $"Not among the files that are tried: {string.Join(", ", missing)}.");
            string[] targets =
            [
                .. files.SelectMany(f => new[] { $"read|{f}", $"write|{f}" }),
                $"create|{folder}",
                $"create|{Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)}",
                $"create|{Environment.GetFolderPath(Environment.SpecialFolder.Startup)}",
                $"memory|{main.Id}",
            ];
            foreach (var (level, expected) in new[] { (ConnectionLevel.Low, "refused"), (ConnectionLevel.Medium, "granted") })
            {
                var isContained = containers is not null && level == ConnectionLevel.Low;
                var answers = isContained ? AskContained(containers!, targets) : Ask(level, targets);
                var wrong = answers.Where(a => !a.StartsWith(expected + "|", StringComparison.Ordinal)).ToArray();
                fact($"a probe at {level}{(isContained ? " in a container" : "")}: {answers.Length} of {targets.Length} answered, {answers.Length - wrong.Length} {expected}");
                foreach (var one in wrong) fact($"  {one}");
                Require(answers.Length == targets.Length && wrong.Length == 0, $"At {level}{(isContained ? " in a container" : "")} not everything was {expected}.");
            }
            Require(File.ReadAllBytes(old).AsSpan().SequenceEqual(original), "The list of format 1 that is kept has changed.");
        }
        finally
        {
            main.Dispose();
            try { Directory.Delete(folder, true); }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The probe is these checks themselves, which are not one file as the program is. So the new container gets the right
    /// to read their folder, and only theirs, while the probe runs. That it can read this program also shows that a
    /// refusal is not that of a probe that can read nothing.
    /// </summary>
    private static string[] AskContained(Containers containers, string[] targets)
    {
        var container = Isolation.Container(containers)!;
        DirectoryInfo? folder = null;
        FileSystemAccessRule? rule = null;
        // From the call of Start on the container is that of the process. Before that it is disposed of here.
        var isHandedOver = false;
        var isDone = false;
        try
        {
            folder = new DirectoryInfo(AppContext.BaseDirectory);
            rule = new FileSystemAccessRule(new SecurityIdentifier(container.SidText), FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow);
            Change(folder, s => s.AddAccessRule(rule));
            var own = $"read|{Environment.ProcessPath}";
            isHandedOver = true;
            var answers = Ask(ConnectionLevel.Low, [own, .. targets], container);
            Require(answers.FirstOrDefault() == $"granted|{own}", $"In the container the probe cannot read its own program: {answers.FirstOrDefault() ?? "no answer"}.");
            isDone = true;
            return answers[1..];
        }
        finally
        {
            if (!isHandedOver) container.Dispose();
            if (folder is not null && rule is not null)
            {
                try { Change(folder, s => s.PurgeAccessRules(rule.IdentityReference)); }
                // Not over what already failed.
                catch (Exception problem) when (!isDone && problem is not OutOfMemoryException)
                {
                    Console.WriteLine($"    the right of the container to read {folder.FullName} could not be taken back: {problem.Message}");
                }
            }
        }

        static void Change(DirectoryInfo folder, Action<DirectorySecurity> change)
        {
            var security = folder.GetAccessControl();
            change(security);
            folder.SetAccessControl(security);
        }
    }

    private static string[] Ask(ConnectionLevel level, string[] targets, AppContainer? container = null)
    {
        using var probe = ConnectionProcess.Start(Environment.ProcessPath!, ["--probe", .. targets], level: level, container: container);
        using var output = new StreamReader(probe.Output, Encoding.UTF8);
        var all = output.ReadToEndAsync();
        if (!all.Wait(30_000)) probe.Kill();
        return all.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>
    /// What one connection process can open of another. Only told: they are not kept apart, see
    /// <see cref="ConnectionProcess"/>. A probe at low stands for one that a server has taken over.
    /// </summary>
    public static void Siblings(string program, Action<string> fact) => Tell(fact, "opening another connection process", () =>
    {
        using var main = new MainWindow(640, 480);
        using var sibling = new Session(program, "sibling", main.AddHolder(0, 0, 300, 200));
        sibling.Ready();
        sibling.Process.Refresh();
        string[] targets =
        [
            $"vmread|{sibling.Process.Id}", $"vmwrite|{sibling.Process.Id}", $"dup|{sibling.Process.Id}",
            .. sibling.Process.Threads.Cast<ProcessThread>().Select(t => $"context|{t.Id}"),
        ];
        var answers = Ask(ConnectionLevel.Low, targets);
        foreach (var one in answers.Take(3)) fact($"a low process opening another connection process: {one}");
        fact($"threads of another connection process that a low process can take over: {answers.Skip(3).Count(a => a.StartsWith("granted|", StringComparison.Ordinal))} of {targets.Length - 3} ({answers.Length} of {targets.Length} attempts answered)");
    });

    /// <summary>
    /// What the label that was taken off does when it is set from outside, to confirm that it was the cause and to say where a
    /// later one could be set: before the control of Windows is made, or after. Only told.
    /// </summary>
    public static void Labelled(string program, SessionCommand connect, Action<string> fact)
    {
        Tell(fact, "a label before \"open\"", () =>
        {
            var said = "not set";
            using var session = new Session(program, "label before open", beforeOpen: child =>
            {
                // The runtime has started by then, so that only what comes with "open" is under the label.
                Thread.Sleep(2000);
                said = Label(child);
            });
            var end = session.TryWait(12, "ready", "fatal", "problem");
            Thread.Sleep(500);
            fact($"LABEL | before \"open\" | {said} | {(end is null ? "no \"ready\"" : $"\"{end.Kind}\"")}, ended with {(session.Child.ExitCode(500) is { } code ? $"{code:X8}" : "nothing, it runs")}, {session.Error ?? "no exception"}");
        });
        Tell(fact, "a label after \"ready\"", () =>
        {
            // At medium: a process of low integrity cannot sign in to the computer it runs on.
            using var session = new Session(program, "label after ready", signsIn: true);
            if (session.TryWait(6, "ready") is null)
            {
                fact($"LABEL | after \"ready\" | NOT MEASURED, no \"ready\", {session.Error ?? "no exception"}");
                return;
            }
            var said = Label(session.Child);
            session.Send(connect);
            var end = session.TryWait(10, "signed in", "disconnected", "problem", "fatal");
            if (end?.Kind == "signed in") session.Send("disconnect");
            Thread.Sleep(500);
            fact($"LABEL | after \"ready\", then a sign-in at medium | {said} | {(end is null ? "no answer within 10 s" : $"\"{end.Kind}\" {end.Code}/{end.Extended}")}, {session.Error ?? "no exception"}, reports: {string.Join(", ", session.Seen.Select(e => e.Kind))}");
        });
    }

    private static void Tell(Action<string> fact, string what, Action measure)
    {
        try { measure(); }
        catch (Exception problem) { fact($"{what}: NOT MEASURED, {problem.Message}"); }
    }

    /// <summary>A label of this program's level on the process and its first thread, as the product once set it.</summary>
    private static string Label(ConnectionProcess child)
    {
        const uint label = 0x10, writeOwner = 0x80000;
        nint descriptor;
        var sddl = LabelRule.Sddl(false, true, Environment.IsPrivilegedProcess ? LabelRule.High : LabelRule.Medium);
        if (ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, &descriptor, 0) == 0) return "no descriptor";
        // A copy, because the address of the other one is taken.
        var made = descriptor;
        string Set(nint handle) => handle != 0 && SetKernelObjectSecurity(handle, label, made) != 0 ? "set" : $"refused (error {Marshal.GetLastPInvokeError()})";
        var onProcess = Set(child.Process.DangerousGetHandle());
        using var process = Process.GetProcessById(child.Id);
        var thread = OpenThread(writeOwner, 0, process.Threads.Cast<ProcessThread>().OrderBy(t => t.StartTime).First().Id);
        var onThread = Set(thread);
        if (thread != 0) CloseHandle(thread);
        LocalFree(descriptor);
        return $"label on the process {onProcess}, on its first thread {onThread}";
    }

    /// <summary>On a FAT32 disk image, which needs administrator rights, so only on GitHub.</summary>
    public static void NoLabels(string results, Action<string> fact)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
        {
            fact("a disk without labels: NOT TESTED, only done on GitHub");
            return;
        }
        var image = Path.GetFullPath(Path.Combine(results, $"fat32-{Guid.NewGuid():N}.vhd"));
        var letter = "ZYXWVUTSRQ".First(c => !Directory.Exists($"{c}:\\"));
        DiskPart($"create vdisk file=\"{image}\" maximum=64 type=expandable", "attach vdisk", "create partition primary", "format fs=fat32 quick", $"assign letter={letter}");
        try
        {
            var folder = $"{letter}:\\FastRemote";
            Directory.CreateDirectory(folder);
            var store = new Store(folder, new WindowsProtection());
            store.Load();
            store.Save(new Inventory { Hosts = [new Host { Id = Guid.NewGuid(), Name = "made up", Address = "192.0.2.1" }] });
            var isProtected = Labels.ProtectFolder(folder);
            fact($"on {new DriveInfo(folder).DriveFormat}: protected {(isProtected ? "YES" : "no")}, the person reads \"{LabelRule.Notice(isProtected, true)}\"");
            Require(!isProtected, "A disk without labels counts as protected.");
            Require(new Store(folder, new WindowsProtection()).Load() is ({ Hosts.Count: 1 }, Trust.Intact), "The list is not as it was saved.");
        }
        finally { DiskPart($"select vdisk file=\"{image}\"", "detach vdisk"); }

        void DiskPart(params string[] lines)
        {
            var script = Path.Combine(results, "diskpart.txt");
            File.WriteAllLines(script, lines);
            using var run = Process.Start(new ProcessStartInfo("diskpart", ["/s", script]) { RedirectStandardOutput = true })!;
            var output = run.StandardOutput.ReadToEnd();
            run.WaitForExit();
            Require(run.ExitCode == 0, $"diskpart ended with {run.ExitCode}: {output}");
        }
    }

    private static void Require(bool good, string otherwise)
    {
        if (!good) throw new InvalidOperationException(otherwise);
    }

    [LibraryImport("kernel32", SetLastError = true)] private static partial nint OpenProcess(uint access, int inherit, int process);
    [LibraryImport("kernel32")] private static partial int CloseHandle(nint handle);
    [LibraryImport("kernel32", SetLastError = true)] private static partial nint OpenThread(uint access, int inherit, int thread);
    [LibraryImport("kernel32")] private static partial nint LocalFree(nint memory);
    [LibraryImport("advapi32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision, nint* descriptor, nint size);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int SetKernelObjectSecurity(nint handle, uint information, nint descriptor);
}

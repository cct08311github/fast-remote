using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using FastRemote.Core;
using FastRemote.Rdp;

namespace FastRemote.WindowsCheck;

/// <summary>
/// Tries from inside a process what a connection process may not do. This program is started for it with the product's own
/// start code, once at low and once at medium: only when medium gets through does a refusal at low mean something.
/// </summary>
internal static partial class Probe
{
    /// <summary>In the probe. Each target is "read|path", "write|path", "create|folder" or "memory|process", answered by one line.</summary>
    public static int Run(string[] targets)
    {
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

    public static void Check(string program, string results, Action<string> fact)
    {
        // Under the person's own folder, whose access list lets the person in also without administrator rights.
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), $"FastRemoteCheck-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        // The real main program, started so that it has the rights of a person who is no administrator. It labels itself.
        using var main = ConnectionProcess.Start(program, ["--selftest-silent", Path.Combine(results, "probed")], level: ConnectionLevel.Medium);
        try
        {
            Require(Labels.ProtectFolder(folder), "The folder cannot be protected.");
            var store = new Store(folder, new WindowsProtection());
            void Save(string name)
            {
                store.Save(new Inventory { Hosts = [new Host { Id = Guid.NewGuid(), Name = name, Address = "192.0.2.1" }] });
                // What was made in the folder has the label before anything sets it again.
                var bare = Directory.GetFiles(folder).Where(f => !LabelRule.Protects(Labels.Read(f), false, false)).Select(Path.GetFileName).ToArray();
                Require(bare.Length == 0, $"Without a label after a save: {string.Join(", ", bare)}.");
                Require(Labels.ProtectFolder(folder), "The files cannot be protected.");
            }
            store.Load();
            Save("first");
            Save("second");
            // As after a power cut: the list is broken, the backup is used, and the next save keeps the broken one aside.
            var list = Path.Combine(folder, "hosts.json");
            File.WriteAllText(list, "broken");
            store = new Store(folder, new WindowsProtection());
            store.Load();
            Save("third");
            var files = Directory.GetFiles(folder);
            fact($"files that were tried: {string.Join(", ", files.Select(Path.GetFileName))}");
            Require(files.Any(f => f.Contains("broken")) && files.Any(f => f.EndsWith("hosts.backup.json")) && files.Any(f => f.EndsWith("file.key")), "Not all kinds of files were made.");

            // Gives the main program the time to start and set its label.
            Thread.Sleep(5000);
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
                var answers = Ask(level, targets);
                var wrong = answers.Where(a => !a.StartsWith(expected + "|", StringComparison.Ordinal)).ToArray();
                fact($"a probe at {level}: {answers.Length} of {targets.Length} answered, {answers.Length - wrong.Length} {expected}");
                foreach (var one in wrong) fact($"  {one}");
                Require(answers.Length == targets.Length && wrong.Length == 0, $"At {level} not everything was {expected}.");
            }
        }
        finally
        {
            main.Kill();
            try { Directory.Delete(folder, true); }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { }
        }

        static string[] Ask(ConnectionLevel level, string[] targets)
        {
            using var probe = ConnectionProcess.Start(Environment.ProcessPath!, ["--probe", .. targets], level: level);
            using var output = new StreamReader(probe.Output, Encoding.UTF8);
            var all = output.ReadToEndAsync();
            if (!all.Wait(30_000)) probe.Kill();
            return all.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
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
}

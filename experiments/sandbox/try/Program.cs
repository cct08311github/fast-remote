using System.Diagnostics;
using System.Net;
using System.Text;
using FastRemote.Rdp;
using SandboxTry;

// Experiment for issue 10: can the connection process run with fewer rights? Arguments: the set of ways (target, warning or remember),
// FastRemote.Connection.exe and a folder for the results. It needs target.ps1.
// Not by the console: a helper has none.
Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
switch (args)
{
    case ["--selfcheck"]:
        return SelfCheck();
    case ["--today", var program, var results]:
        return Today.Run(Path.GetFullPath(program), Directory.CreateDirectory(results).FullName);
    case ["--today-parent", var program, var results]:
        return Today.Parent(program, results);
    case ["--probe", .. var pairs]:
        return Probe.Run(pairs.Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]));
    case ["--way", var way, var connection, var results]:
        new WayRun(Way.Named(way), connection, results).Run();
        return 0;
    case [var set, var connection, var results] when Sets.ContainsKey(set):
        return All(set, Path.GetFullPath(connection), Directory.CreateDirectory(results).FullName);
    default:
        Console.WriteLine("Usage: SandboxTry target|warning|remember <FastRemote.Connection.exe> <results folder>");
        return 2;
}

// What can be checked without Windows: the sizes that the structures have for Windows on 64 bit, and the lists.
static unsafe int SelfCheck()
{
    var wrong = new (string, int, int)[]
    {
        ("SECURITY_ATTRIBUTES", sizeof(Native.SecurityAttributes), 24), ("STARTUPINFOW", sizeof(Native.StartupInfo), 104),
        ("STARTUPINFOEXW", sizeof(Native.StartupInfoEx), 112), ("PROCESS_INFORMATION", sizeof(Native.ProcessInformation), 24),
        ("SID_AND_ATTRIBUTES", sizeof(Native.SidAndAttributes), 16), ("LUID_AND_ATTRIBUTES", sizeof(Native.LuidAndAttributes), 12),
        ("JOBOBJECT_EXTENDED_LIMIT_INFORMATION", sizeof(Native.JobLimits), 144), ("CREDENTIALW", sizeof(Native.Credential), 80),
    }.Where(s => s.Item2 != s.Item3).ToArray();
    foreach (var (name, got, expected) in wrong) Console.WriteLine($"{name}: {got} bytes instead of {expected}");
    var ids = Report.Steps.Concat(Report.Probes).Concat(Report.Facts).Select(i => i.Id).ToArray();
    var names = Way.All.Select(w => w.Name).ToArray();
    var warning = Report.WarningSteps.Select(i => i.Id).ToArray();
    var memory = Report.MemorySteps.Select(i => i.Id).ToArray();
    var good = wrong.Length == 0 && ids.Distinct().Count() == ids.Length && warning.Distinct().Count() == warning.Length && memory.Distinct().Count() == memory.Length && names.Distinct().Count() == names.Length
        && Sets.Values.SelectMany(s => s).All(names.Contains);
    Console.WriteLine(good ? $"selfcheck passed: 8 structures, {Report.Steps.Length} steps, {Report.Probes.Length} probes, {Way.All.Length} ways" : "selfcheck FAILED");
    return good ? 0 : 1;
}

static int All(string set, string connection, string results)
{
    if (SelfCheck() != 0) return 1;
    var user = Tokens.UserSid();
    // The parent with the rights of a normal user has to read the programs and to write the results.
    string[] programs = [Path.GetDirectoryName(connection)!, Path.GetDirectoryName(Environment.ProcessPath!)!];
    foreach (var folder in programs.Append(results)) Console.WriteLine(Tool.Run("icacls", folder, "/grant", $"*{user}:(OI)(CI)M", "/T", "/Q"));
    Console.WriteLine($"Windows {Environment.OSVersion.Version}, mstscax {FileVersionInfo.GetVersionInfo(Path.Combine(Environment.SystemDirectory, "mstscax.dll")).FileVersion}");
    Console.WriteLine($"starter (as GitHub runs it): {Tokens.Describe(Native.GetCurrentProcess())}");

    // Every connection goes through the relay: to this computer's own server, or to the one named in SANDBOX_RELAY_TO.
    var other = Environment.GetEnvironmentVariable("SANDBOX_RELAY_TO");
    var (listen, server) = other is null
        ? (IPAddress.Parse("127.0.0.2"), new IPEndPoint(IPAddress.Parse("127.0.0.2"), 3389))
        : (IPAddress.Loopback, IPEndPoint.Parse(other));
    const int relayPort = 13390;
    Relay.Start(listen, relayPort, server);
    Environment.SetEnvironmentVariable("SANDBOX_PORT", relayPort.ToString());
    var given = new List<string> { $"server: {(other is null ? "this computer's own Remote Desktop service" : "the one that does not share this computer's accounts, " + other)}, through a relay on {listen}:{relayPort}" };
    if (other is not null) given.Add("the connection program of this job differs from the product in one value: PutNegotiateSecurity true, so that the X.224 request comes first; the server allows NLA only");
    foreach (var line in given) Console.WriteLine(line);
    var serverLog = Environment.GetEnvironmentVariable("SANDBOX_SERVER_LOG");

    var table = new Dictionary<(string, string), (string Status, string Facts)>();
    var ends = new Dictionary<string, string>();
    List<(string Label, Way Way)> runs = [];
    var clock = Stopwatch.StartNew();
    // The ways with the warning run after those of the target, in the same step of the job: each set has a time of its own.
    var isWarning = set == "warning";
    var isMemory = set == "remember";
    var allSeconds = isWarning ? 4 * 60 : isMemory ? 6 * 60 : 14 * 60;
    var steps = isWarning ? Report.WarningSteps : isMemory ? Report.MemorySteps : Report.Steps;

    string Child(string label, string[] arguments, int seconds)
    {
        var limit = (int)Math.Min(seconds, allSeconds - clock.Elapsed.TotalSeconds);
        if (limit < 40) return "not run, the time for the whole experiment was used up";
        using var process = Started.Parent(Environment.ProcessPath!, arguments);
        var reading = Task.Run(() =>
        {
            using var reader = new StreamReader(process.Output, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                Console.WriteLine(line);
                lock (table)
                {
                    if (line.Split('\t') is ["RESULT", _, var item, var status, var facts]) table[(label, item)] = (status, facts);
                }
            }
        });
        var errors = Task.Run(() =>
        {
            using var reader = new StreamReader(process.Errors, Encoding.UTF8);
            while (reader.ReadLine() is { } line) Console.WriteLine("    parent error: " + line);
        });
        var ended = process.WaitForExit(limit * 1000);
        var how = ended ? process.ExitCode == "0x00000000" ? "" : $"the parent ended with {process.ExitCode}" : $"the parent was ended after {limit} s";
        if (!ended) process.Kill();
        reading.Wait(5000);
        errors.Wait(1000);
        // Only what this experiment started runs under these names on the test computer.
        foreach (var left in Process.GetProcessesByName("FastRemote.Connection"))
        {
            try { left.Kill(); }
            catch (Exception problem) when (problem is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        return how;
    }

    // The step at which a way ended, or null when all its steps passed.
    string? Failed(string label)
    {
        lock (table)
        {
            foreach (var (item, _) in steps)
                if (!table.TryGetValue((label, item), out var found) || found.Status == "DOES NOT WORK")
                    return $"{item}: {(found.Status is null ? "no result, " + ends.GetValueOrDefault(label) : found.Facts)}";
            return null;
        }
    }

    // What the server of the other target wrote during one way, so that each attempt has its own lines.
    var told = 0;
    void ServerLines()
    {
        if (serverLog is null) return;
        try
        {
            using var stream = new FileStream(serverLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var lines = new StreamReader(stream).ReadToEnd().Split('\n');
            string[] wanted = ["gfx", "shadow", "activat", "surface", "codec", "drdynvc", "sspi", "ntlm", "ERROR", "WARN"];
            foreach (var line in lines.Skip(told).Where(l => wanted.Any(w => l.Contains(w, StringComparison.OrdinalIgnoreCase))).TakeLast(30))
                Console.WriteLine($"    server: {(line.Length > 220 ? line[..220] : line)}");
            told = Math.Max(0, lines.Length - 1);
        }
        catch (IOException problem) { Console.WriteLine($"    server log not read: {problem.Message}"); }
    }

    // A label on a file system that has none: a small disk of the throwaway machine, only where a way needs it.
    var disk = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath!)!, "nolabel.vhd");
    var names = Sets[set];
    // The warning ways try nothing with the made-up folder, so they need no such disk.
    if (set == "target" && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" && names.Any(n => Way.Named(n).Labels))
        Environment.SetEnvironmentVariable("SANDBOX_NOLABEL", FatDisk(disk, true));
    ServerLines();
    if (isMemory) Console.WriteLine($"remembered before the first way: {Remembered.Describe()}");
    try
    {
        var queue = new Queue<string>(names);
        while (queue.TryDequeue(out var name))
        {
            var way = Way.Named(name);
            if (runs.Count > 0) Thread.Sleep(5_000);
            var again = runs.Count(r => r.Way.Name == way.Name);
            var label = again == 0 ? way.Name : $"{way.Name}#{again + 1}";
            runs.Add((label, way));
            Console.WriteLine($"==== {label} at {clock.Elapsed.TotalSeconds:F0} s");
            try { ends[label] = Child(label, ["--way", way.Name, connection, results], 200); }
            catch (Exception problem) { ends[label] = $"not started: {problem.Message} {(problem as System.ComponentModel.Win32Exception)?.NativeErrorCode}"; }
            if (Failed(label) is { } step) Console.WriteLine($"  {label} STOPPED or failed at {step}");
            ServerLines();
            // Without a picture in the control the others would say nothing about low integrity.
            bool shown;
            lock (table) shown = table.TryGetValue((label, "picture"), out var seen) && seen.Status == "WORKS";
            if (set == "target" && label == "none" && !shown)
            {
                Console.WriteLine("  the control saw no picture: the other ways are not run");
                break;
            }
        }
    }
    finally
    {
        if (Environment.GetEnvironmentVariable("SANDBOX_NOLABEL") is not null) FatDisk(disk, false);
        if (isMemory) Console.WriteLine($"at the end, {Remembered.Remove()}; then: {Remembered.Describe()}");
    }

    var text = new StringBuilder($"\n==================== TABLE of the set {set} ====================\n{string.Join('\n', given)}\nway | item | status | facts\n");
    var rows = isWarning || isMemory ? steps.Concat(Report.Facts.Take(1)).ToArray()
        : Report.Steps.Concat(Report.Facts.Take(1)).Concat(Report.Probes).Concat(Report.Facts.Skip(1)).ToArray();
    foreach (var (label, way) in runs)
    {
        text.AppendLine($"---- {label}: {way.What} {ends.GetValueOrDefault(label)}");
        text.AppendLine(Failed(label) is { } step ? $"first failure at {step}" : "no step failed");
        lock (table)
            foreach (var (item, title) in rows)
            {
                // In the last set, what a way could not report because its time was over is named as such.
                var missing = isMemory && !string.IsNullOrEmpty(ends.GetValueOrDefault(label)) ? "NOT FINISHED" : "NOT TESTED";
                var (status, facts) = table.TryGetValue((label, item), out var found) ? found : (missing, "no result: " + ends.GetValueOrDefault(label));
                text.AppendLine($"{label} | {item} ({title}) | {status} | {facts}");
            }
    }
    text.AppendLine("\n---- overview");
    text.AppendLine("item | " + string.Join(" | ", runs.Select(r => r.Label)));
    lock (table)
        foreach (var (item, _) in rows)
            text.AppendLine($"{item} | " + string.Join(" | ", runs.Select(r => table.TryGetValue((r.Label, item), out var found) ? Short(found.Status)
                : isMemory && !string.IsNullOrEmpty(ends.GetValueOrDefault(r.Label)) ? "NOT FINISHED" : "-")));
    text.AppendLine("yes = WORKS, NO = DOES NOT WORK, open = ALLOWED, shut = REFUSED, - = NOT TESTED.");
    if (isMemory)
        lock (table) text.AppendLine(Remembered.Proves(table.GetValueOrDefault(("warn-low-known", "asked")).Facts, table.GetValueOrDefault(("warn-low-changed", "record")).Facts));
    Console.WriteLine(text);
    File.WriteAllText(Path.Combine(results, "table.txt"), text.ToString());
    // The one thing that has to hold: where the control can accept the warning and sign in, low integrity can too.
    if (isWarning && Failed("warn-medium-yes") is null && Failed("warn-low-yes") is { } lowFailed)
    {
        Console.WriteLine($"FAILED: the warning was accepted and signed in at medium integrity, but not at low: {lowFailed}");
        return 1;
    }
    // Every way of this set has to run through. The findings, asked again or not, fail nothing.
    if (isMemory && runs.Select(r => Failed(r.Label)).FirstOrDefault(f => f is not null) is { } broken)
    {
        Console.WriteLine($"FAILED: a way about what is remembered did not finish or did not work: {broken}");
        return 1;
    }
    // Otherwise red only if nothing could be measured. What does not work is a result, not a failure of the experiment.
    return table.ContainsKey((Sets[set][0], "start")) ? 0 : 1;

    static string Short(string status) => status switch { "WORKS" => "yes", "DOES NOT WORK" => "NO", "ALLOWED" => "open", "REFUSED" => "shut", _ => "-" };
}

internal static partial class Program
{
    // Makes, or takes away, a FAT32 disk of 64 MB with diskpart. Returns a path on it, or null when there is none.
    private static string? FatDisk(string disk, bool make)
    {
        var script = disk + ".txt";
        File.WriteAllLines(script, make
            ? [$"create vdisk file=\"{disk}\" maximum=64 type=fixed", "attach vdisk", "create partition primary", "format fs=fat32 unit=512 quick", "assign letter=V"]
            : [$"select vdisk file=\"{disk}\"", "detach vdisk"]);
        if (make && Directory.Exists(@"V:\")) return null;
        Console.WriteLine(Tool.Run("diskpart", "/s", script));
        return make && Directory.Exists(@"V:\") && new DriveInfo("V").DriveFormat == "FAT32" ? @"V:\sandbox-made-up.txt" : null;
    }

    // Each set is one job of the workflow.
    private static readonly Dictionary<string, string[]> Sets = new()
    {
        // Against the other server: the control, then low integrity, and once with a wrong password.
        ["target"] = ["none", "low-labels-product", "none-wrong"],
        // After the server's certificate was taken out of what Windows trusts. Each way shows again that nothing was kept.
        ["warning"] = ["warn-medium-no", "warn-medium-yes", "warn-low-no", "warn-low-yes"],
        // With the certificate still not trusted: "Don't ask me again". The order matters, each way meets what the one before left.
        ["remember"] = ["warn-low-remember", "warn-low-again", "warn-medium-remember", "warn-low-known", "warn-low-changed"],
    };
}

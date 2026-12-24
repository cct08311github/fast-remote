using System.Diagnostics;
using System.Text;
using FastRemote.Rdp;
using SandboxTry;

// Experiment for issue 10: can the connection process run with fewer rights? Arguments: FastRemote.exe,
// FastRemote.Connection.exe and a folder for the results. It needs tools/prepare-loopback.ps1 and install-agent.ps1.
// Not by the console: a helper has none.
Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
switch (args)
{
    case ["--selfcheck"]:
        return SelfCheck();
    case ["--probe", var parent, var window, var thread, var message, var folder, var way]:
        return Probe.Run(uint.Parse(parent), nint.Parse(window), uint.Parse(thread), uint.Parse(message), folder, way);
    case ["--way", var way, var program, var results]:
        new WayRun(Way.Named(way), program, results).Run();
        return 0;
    case ["--timing", var program, var connection]:
        Timing.Run(program, connection);
        return 0;
    case [var program, var connection, var results]:
        return All(Path.GetFullPath(program), Path.GetFullPath(connection), Directory.CreateDirectory(results).FullName);
    default:
        Console.WriteLine("Usage: SandboxTry <FastRemote.exe> <FastRemote.Connection.exe> <results folder>");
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
    }.Where(s => s.Item2 != s.Item3).ToArray();
    foreach (var (name, got, expected) in wrong) Console.WriteLine($"{name}: {got} bytes instead of {expected}");
    var ids = Report.Items.Concat(Report.Gains).Select(i => i.Id).ToArray();
    var good = wrong.Length == 0 && ids.Distinct().Count() == ids.Length && Way.All.Select(w => w.Name).Distinct().Count() == Way.All.Length;
    Console.WriteLine(good ? $"selfcheck passed: 6 structures, {Report.Items.Length} items, {Report.Gains.Length} gains, {Way.All.Length} ways" : "selfcheck FAILED");
    return good ? 0 : 1;
}

static int All(string program, string connection, string results)
{
    if (SelfCheck() != 0) return 1;
    var user = Tokens.UserSid();
    // The parent with the rights of a normal user has to read the programs and to write the results.
    foreach (var folder in new[] { Path.GetDirectoryName(program)!, Path.GetDirectoryName(connection)!, Path.GetDirectoryName(Environment.ProcessPath!)!, results })
        using (var icacls = Process.Start(new ProcessStartInfo("icacls", [folder, "/grant", $"*{user}:(OI)(CI)M", "/T", "/Q"]) { UseShellExecute = false })!) icacls.WaitForExit(30_000);
    Console.WriteLine($"Windows {Environment.OSVersion.Version}, mstscax {FileVersionInfo.GetVersionInfo(Path.Combine(Environment.SystemDirectory, "mstscax.dll")).FileVersion}");
    Console.WriteLine($"starter (as GitHub runs it): {Tokens.Describe(Native.GetCurrentProcess())}");

    var table = new Dictionary<(string, string), (string Status, string Facts)>();
    var timing = new List<string>();
    var ends = new Dictionary<string, string>();
    var clock = Stopwatch.StartNew();
    const int allSeconds = 18 * 60;

    string Child(string[] arguments, int seconds)
    {
        var limit = (int)Math.Min(seconds, allSeconds - clock.Elapsed.TotalSeconds);
        if (limit < 40) return "not run, the time for the whole experiment was used up";
        var token = Tokens.NormalUser();
        using var process = Started.WithToken(token, new Way("parent", "normal user"), Environment.ProcessPath!, arguments, []);
        Native.CloseHandle(token);
        var reading = Task.Run(() =>
        {
            using var reader = new StreamReader(process.Output, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                Console.WriteLine(line);
                lock (table)
                {
                    if (line.Split('\t') is ["RESULT", var way, var item, var status, var facts]) table[(way, item)] = (status, facts);
                    if (line.StartsWith("TIMING\t", StringComparison.Ordinal)) timing.Add(line[7..]);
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
        foreach (var left in new[] { "FastRemote", "FastRemote.Connection" }.SelectMany(Process.GetProcessesByName))
        {
            try { left.Kill(); }
            catch (Exception problem) when (problem is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        return how;
    }

    // The diagnostic ways come last, so that a lack of time costs them first.
    foreach (var name in new[] { "a", "b", "c", "d", "timing", "c-noui", "e", "c-dyncode" })
    {
        Console.WriteLine($"==== {name} at {clock.Elapsed.TotalSeconds:F0} s");
        try { ends[name] = Child(name == "timing" ? ["--timing", program, connection] : ["--way", name, program, results], name == "timing" ? 150 : 330); }
        catch (Exception problem) { ends[name] = $"not started: {problem.Message} {(problem as System.ComponentModel.Win32Exception)?.NativeErrorCode}"; }
        if (ends[name].Length > 0) Console.WriteLine($"  {ends[name]}");
    }

    var text = new StringBuilder("\n==================== TABLE ====================\nway | item | status | facts\n");
    lock (table)
    {
        foreach (var way in Way.All)
        {
            text.AppendLine($"---- {way.Name}: {way.What} {ends.GetValueOrDefault(way.Name)}");
            foreach (var (item, title) in Report.Items.Concat(Report.Gains))
            {
                var (status, facts) = table.TryGetValue((way.Name, item), out var found) ? found : ("NOT TESTED", "no result: " + (ends.GetValueOrDefault(way.Name) is { Length: > 0 } why ? why : "the way did not come to this item"));
                text.AppendLine($"{way.Name} | {item} ({title}) | {status} | {facts}");
            }
        }
        text.AppendLine($"---- executable of its own {ends.GetValueOrDefault("timing")}");
        foreach (var line in timing) text.AppendLine(line);
        if (table.TryGetValue(("own-exe", "signin"), out var own)) text.AppendLine($"own-exe | signin | {own.Status} | {own.Facts}");
        text.AppendLine("\n---- overview");
        text.AppendLine("item | " + string.Join(" | ", Way.All.Select(w => w.Name)));
        foreach (var (item, _) in Report.Items.Concat(Report.Gains))
            text.AppendLine($"{item} | " + string.Join(" | ", Way.All.Select(w => table.TryGetValue((w.Name, item), out var found) ? Short(found.Status) : "-")));
        text.AppendLine("yes = WORKS, NO = DOES NOT WORK, open = ALLOWED, shut = REFUSED, - = NOT TESTED. Way a is the control: an item that fails there is measured wrongly.");
    }
    Console.WriteLine(text);
    File.WriteAllText(Path.Combine(results, "table.txt"), text.ToString());
    // Red only if nothing could be measured. What does not work is a result, not a failure of the experiment.
    return table.ContainsKey(("a", "start")) ? 0 : 1;

    static string Short(string status) => status switch { "WORKS" => "yes", "DOES NOT WORK" => "NO", "ALLOWED" => "open", "REFUSED" => "shut", _ => "-" };
}

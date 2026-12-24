using System.Diagnostics;
using System.Text;
using FastRemote.Rdp;
using SandboxTry;

// Experiment for issue 10: can the connection process run with fewer rights? Arguments: the set of ways (low,
// restricted or container), FastRemote.Connection.exe and a folder for the results. It needs
// tools/prepare-loopback.ps1 and install-agent.ps1.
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
        Console.WriteLine("Usage: SandboxTry low|restricted|container <FastRemote.Connection.exe> <results folder>");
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
        ("SECURITY_CAPABILITIES", sizeof(Native.SecurityCapabilities), 24), ("CREDENTIALW", sizeof(Native.Credential), 80),
    }.Where(s => s.Item2 != s.Item3).ToArray();
    foreach (var (name, got, expected) in wrong) Console.WriteLine($"{name}: {got} bytes instead of {expected}");
    var ids = Report.Steps.Concat(Report.Probes).Concat(Report.Facts).Select(i => i.Id).ToArray();
    var names = Way.All.Select(w => w.Name).ToArray();
    var good = wrong.Length == 0 && ids.Distinct().Count() == ids.Length && names.Distinct().Count() == names.Length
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
    void Grant(string folder, string sid, string rights) => Console.WriteLine(Containers.Run("icacls", folder, "/grant", $"*{sid}:(OI)(CI){rights}", "/T", "/Q"));
    foreach (var folder in programs.Append(results)) Grant(folder, user, "M");
    Console.WriteLine($"Windows {Environment.OSVersion.Version}, mstscax {FileVersionInfo.GetVersionInfo(Path.Combine(Environment.SystemDirectory, "mstscax.dll")).FileVersion}");
    Console.WriteLine($"starter (as GitHub runs it): {Tokens.Describe(Native.GetCurrentProcess())}");

    var ways = Sets[set].Select(Way.Named).ToList();
    var given = new List<string>();
    // Read and execute on the folders of the programs, for the ways that need it.
    if (ways.Any(w => w.Restricting is not null))
    {
        foreach (var folder in programs) Grant(folder, "S-1-5-12", "RX");
        given.Add("restricted tokens: read and execute on the folders of the programs for S-1-5-12 (restricted code)");
    }
    Dictionary<string, string> containers = [];
    var onGitHub = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";
    if (ways.Any(w => w.Container is not null))
    {
        foreach (var profile in ways.Select(w => w.Container).OfType<string>().Distinct())
        {
            try
            {
                var sid = containers[profile] = Containers.Create(profile);
                foreach (var folder in programs) Grant(folder, sid, "RX");
                given.Add($"AppContainer {profile} is {sid}: read and execute on the folders of the programs");
                if (profile == Way.Exempt && onGitHub) given.Add(Containers.Loopback(true, sid));
            }
            catch (Exception problem) when (problem is System.ComponentModel.Win32Exception or EntryPointNotFoundException) { given.Add($"AppContainer {profile} NOT MADE: {problem.Message}"); }
        }
    }
    var address = Containers.OwnAddress();
    given.Add($"the computer's own address: {address?.ToString() ?? "none found"}");
    foreach (var line in given) Console.WriteLine(line);

    // For the ways at the own address, the name of the test server points there for their time. The certificate is for
    // that name, so nothing about the check of the certificate changes. Only on the throwaway machines of GitHub.
    var hosts = Path.Combine(Environment.SystemDirectory, "drivers", "etc", "hosts");
    var hostsBefore = onGitHub && ways.Any(w => w.OwnAddress) && address is not null ? File.ReadAllText(hosts) : null;
    void PointName(bool own)
    {
        if (hostsBefore is null) return;
        File.WriteAllText(hosts, own ? hostsBefore.Replace("127.0.0.2 loopback.test", $"{address} loopback.test") : hostsBefore);
        Console.WriteLine(Containers.Run("ipconfig", "/flushdns"));
    }

    var table = new Dictionary<(string, string), (string Status, string Facts)>();
    var ends = new Dictionary<string, string>();
    var clock = Stopwatch.StartNew();
    const int allSeconds = 11 * 60;

    string Child(string[] arguments, int seconds)
    {
        var limit = (int)Math.Min(seconds, allSeconds - clock.Elapsed.TotalSeconds);
        if (limit < 40) return "not run, the time for the whole experiment was used up";
        var token = Tokens.NormalUser();
        using var process = Started.WithToken(token, new Way("parent", "normal user"), Environment.ProcessPath!, arguments);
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
    string? Failed(string name)
    {
        lock (table)
        {
            foreach (var (item, _) in Report.Steps)
                if (!table.TryGetValue((name, item), out var found) || found.Status != "WORKS")
                    return $"{item}: {(found.Status is null ? "no result, " + ends.GetValueOrDefault(name) : found.Facts)}";
            return null;
        }
    }

    void Measure(Way way)
    {
        Console.WriteLine($"==== {way.Name} at {clock.Elapsed.TotalSeconds:F0} s");
        try
        {
            // Without the name pointing at the own address, a failure would look like a limit of the AppContainer.
            if (way.OwnAddress)
            {
                if (hostsBefore is null) { ends[way.Name] = "not run: the computer's own address could not be used"; return; }
                PointName(true);
            }
            ends[way.Name] = Child(["--way", way.Name, connection, results], 240);
        }
        catch (Exception problem) { ends[way.Name] = $"not started: {problem.Message} {(problem as System.ComponentModel.Win32Exception)?.NativeErrorCode}"; }
        finally { if (way.OwnAddress) PointName(false); }
        if (Failed(way.Name) is { } step) Console.WriteLine($"  {way.Name} STOPPED at {step}");
    }

    try
    {
        foreach (var way in ways.ToArray()) Measure(way);
        // A restricted token that fails: two looser ones, at medium integrity if that failed too, so that integrity is
        // not mistaken for the SIDs.
        if (set == "restricted" && (Failed("restricted-medium") is not null || Failed("restricted-low") is not null))
        {
            var level = Failed("restricted-medium") is not null ? "medium" : "low";
            foreach (var way in new[] { Way.Named($"loose1-{level}"), Way.Named($"loose2-{level}") })
            {
                ways.Add(way);
                Measure(way);
            }
        }
    }
    finally
    {
        foreach (var (profile, sid) in containers)
        {
            if (profile == Way.Exempt && onGitHub) Console.WriteLine(Containers.Loopback(false, sid));
            Containers.Delete(profile);
        }
    }

    var text = new StringBuilder($"\n==================== TABLE of the set {set} ====================\n{string.Join('\n', given)}\nway | item | status | facts\n");
    var rows = Report.Steps.Concat(Report.Facts.Take(1)).Concat(Report.Probes).Concat(Report.Facts.Skip(1)).ToArray();
    foreach (var way in ways)
    {
        text.AppendLine($"---- {way.Name}: {way.What} {ends.GetValueOrDefault(way.Name)}");
        text.AppendLine(Failed(way.Name) is { } step ? $"STOPPED at {step}" : "all steps passed");
        lock (table)
            foreach (var (item, title) in rows)
            {
                var (status, facts) = table.TryGetValue((way.Name, item), out var found) ? found : ("NOT TESTED", "no result: " + ends.GetValueOrDefault(way.Name));
                text.AppendLine($"{way.Name} | {item} ({title}) | {status} | {facts}");
            }
    }
    text.AppendLine("\n---- overview");
    text.AppendLine("item | " + string.Join(" | ", ways.Select(w => w.Name)));
    lock (table)
        foreach (var (item, _) in rows)
            text.AppendLine($"{item} | " + string.Join(" | ", ways.Select(w => table.TryGetValue((w.Name, item), out var found) ? Short(found.Status) : "-")));
    text.AppendLine("yes = WORKS, NO = DOES NOT WORK, open = ALLOWED, shut = REFUSED, - = NOT TESTED.");
    Console.WriteLine(text);
    File.WriteAllText(Path.Combine(results, "table.txt"), text.ToString());
    // Red only if nothing could be measured. What does not work is a result, not a failure of the experiment.
    return table.ContainsKey((Sets[set][0], "start")) ? 0 : 1;

    static string Short(string status) => status switch { "WORKS" => "yes", "DOES NOT WORK" => "NO", "ALLOWED" => "open", "REFUSED" => "shut", _ => "-" };
}

internal static partial class Program
{
    // Each set is one job of the workflow.
    private static readonly Dictionary<string, string[]> Sets = new()
    {
        ["low"] = ["low"],
        ["restricted"] = ["restricted-medium", "restricted-low"],
        ["container"] = ["appcontainer", "appcontainer-own"],
    };
}

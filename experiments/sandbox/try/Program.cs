using System.Diagnostics;
using System.Text;
using FastRemote.Rdp;
using SandboxTry;

// Experiment for issue 10: can the connection process run with fewer rights? Arguments: the set of ways (plain,
// restricted or container), FastRemote.exe, FastRemote.Connection.exe and a folder for the results. It needs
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
    case ["--way", var way, var program, var connection, var results]:
        new WayRun(Way.Named(way), program, connection, results).Run();
        return 0;
    case ["--timing", var program, var connection]:
        Timing.Run(program, connection);
        return 0;
    case [var set, var program, var connection, var results] when Sets.ContainsKey(set):
        return All(set, Path.GetFullPath(program), Path.GetFullPath(connection), Directory.CreateDirectory(results).FullName);
    default:
        Console.WriteLine("Usage: SandboxTry plain|restricted|container <FastRemote.exe> <FastRemote.Connection.exe> <results folder>");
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
    var ids = Report.Items.Concat(Report.Gains).Select(i => i.Id).ToArray();
    var names = Way.All.Select(w => w.Name).ToArray();
    var good = wrong.Length == 0 && ids.Distinct().Count() == ids.Length && names.Distinct().Count() == names.Length
        && names.Order().SequenceEqual(Sets.Values.SelectMany(s => s).Where(s => s != "timing").Distinct().Order());
    Console.WriteLine(good ? $"selfcheck passed: 8 structures, {Report.Items.Length} items, {Report.Gains.Length} gains, {Way.All.Length} ways" : "selfcheck FAILED");
    return good ? 0 : 1;
}

static int All(string set, string program, string connection, string results)
{
    if (SelfCheck() != 0) return 1;
    var user = Tokens.UserSid();
    // The parent with the rights of a normal user has to read the programs and to write the results.
    string[] programs = [Path.GetDirectoryName(program)!, Path.GetDirectoryName(connection)!, Path.GetDirectoryName(Environment.ProcessPath!)!];
    void Grant(string folder, string sid, string rights) => Console.WriteLine(Containers.Run("icacls", folder, "/grant", $"*{sid}:(OI)(CI){rights}", "/T", "/Q"));
    foreach (var folder in programs.Append(results)) Grant(folder, user, "M");
    Console.WriteLine($"Windows {Environment.OSVersion.Version}, mstscax {FileVersionInfo.GetVersionInfo(Path.Combine(Environment.SystemDirectory, "mstscax.dll")).FileVersion}");
    Console.WriteLine($"starter (as GitHub runs it): {Tokens.Describe(Native.GetCurrentProcess())}");

    var ways = Sets[set].Where(n => n != "timing").Select(Way.Named).ToArray();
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
    var timing = new List<string>();
    var ends = new Dictionary<string, string>();
    var clock = Stopwatch.StartNew();
    const int allSeconds = 21 * 60;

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

    // The variants come last, so that a lack of time costs them first.
    try
    {
        foreach (var name in Sets[set])
        {
            Console.WriteLine($"==== {name} at {clock.Elapsed.TotalSeconds:F0} s");
            var way = name == "timing" ? null : Way.Named(name);
            try
            {
                if (way?.OwnAddress == true) PointName(true);
                ends[name] = way is null ? Child(["--timing", program, connection], 150) : Child(["--way", name, program, connection, results], way.Short ? 150 : 320);
            }
            catch (Exception problem) { ends[name] = $"not started: {problem.Message} {(problem as System.ComponentModel.Win32Exception)?.NativeErrorCode}"; }
            finally { if (way?.OwnAddress == true) PointName(false); }
            if (ends[name].Length > 0) Console.WriteLine($"  {ends[name]}");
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
    lock (table)
    {
        foreach (var way in ways)
        {
            text.AppendLine($"---- {way.Name}: {way.What} {ends.GetValueOrDefault(way.Name)}");
            foreach (var (item, title) in Report.Items.Concat(Report.Gains))
            {
                var (status, facts) = table.TryGetValue((way.Name, item), out var found) ? found : ("NOT TESTED", "no result: " + (ends.GetValueOrDefault(way.Name) is { Length: > 0 } why ? why : "the way did not come to this item"));
                text.AppendLine($"{way.Name} | {item} ({title}) | {status} | {facts}");
            }
        }
        if (ends.ContainsKey("timing")) text.AppendLine($"---- executable of its own {ends["timing"]}");
        foreach (var line in timing) text.AppendLine(line);
        if (table.TryGetValue(("own-exe", "signin"), out var own)) text.AppendLine($"own-exe | signin | {own.Status} | {own.Facts}");
        text.AppendLine("\n---- overview");
        text.AppendLine("item | " + string.Join(" | ", ways.Select(w => w.Name)));
        foreach (var (item, _) in Report.Items.Concat(Report.Gains))
            text.AppendLine($"{item} | " + string.Join(" | ", ways.Select(w => table.TryGetValue((w.Name, item), out var found) ? Short(found.Status) : "-")));
        text.AppendLine("yes = WORKS, NO = DOES NOT WORK, open = ALLOWED, shut = REFUSED, - = NOT TESTED. Way a is the control: an item that fails there is measured wrongly.");
    }
    Console.WriteLine(text);
    File.WriteAllText(Path.Combine(results, "table.txt"), text.ToString());
    // Red only if nothing could be measured. What does not work is a result, not a failure of the experiment.
    return table.ContainsKey(("a", "start")) ? 0 : 1;

    static string Short(string status) => status switch { "WORKS" => "yes", "DOES NOT WORK" => "NO", "ALLOWED" => "open", "REFUSED" => "shut", _ => "-" };
}

internal static partial class Program
{
    // Each set is one job of the workflow. Way a is in each, as the control and for the CertHash that others copy.
    private static readonly Dictionary<string, string[]> Sets = new()
    {
        ["plain"] = ["a", "b", "c", "d", "timing"],
        ["restricted"] = ["a", "e", "e-med", "e-user", "e-noeveryone", "e-nousers", "e-min", "e-rc"],
        ["container"] = ["a", "f", "f-own", "f-none", "f-ent", "f-lpac"],
    };
}

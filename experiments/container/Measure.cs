using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using FastRemote.Rdp;
using Microsoft.Win32;

namespace ContainerTry;

/// <summary>
/// The two things that could overturn docs/design/appcontainer.md. Every result is one line "MEASURED: ..." or
/// "NOT MEASURED: ...". The run fails on a line of the second kind, and on a result that the design does not allow, which
/// says so.
/// </summary>
internal static partial class Measure
{
    private const string AllPackages = "S-1-15-2-1";
    private const string Servers = @"Software\Microsoft\Terminal Server Client\Servers";
    private static bool _failed;

    private static void Measured(string what) => Console.WriteLine($"MEASURED: {what}");

    private static void Against(string what)
    {
        _failed = true;
        Console.WriteLine($"MEASURED: AGAINST THE DESIGN: {what}");
    }

    private static void Expect(bool allowed, string what)
    {
        if (allowed) Measured(what);
        else Against(what);
    }

    private static void NotMeasured(string what)
    {
        _failed = true;
        Console.WriteLine($"NOT MEASURED: {what}");
    }

    /// <summary>
    /// The computer of the test runs elevated. The measurements run as the same person without that, as the main program
    /// does, and this process writes down what they say.
    /// </summary>
    public static int AsNormalUser(string published, string results)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
        {
            Console.Error.WriteLine("This changes the settings of the computer. It only runs on GitHub.");
            return 2;
        }
        Directory.CreateDirectory(results);
        using var summary = new StreamWriter(Path.Combine(results, "summary.md")) { AutoFlush = true };
        void Say(string line)
        {
            Console.WriteLine(line);
            summary.WriteLine(line);
            summary.WriteLine();
        }
        Say("# AppContainer: read entries on the program's files and on one key");
        Say("Answered before, not measured again: with an inherited read entry on the whole folder, a connection process starts and signs in inside an AppContainer (experiments/identity, three capabilities); loopback works only inside one container (experiments/certificate).");
        Say("Still open: whether the Remote Desktop control itself reads CertHash inside the container. That is a later step.");
        using var child = Child.Start(Environment.ProcessPath!, ["measure", Path.GetFullPath(published)], 0, ConnectionLevel.Medium, alone: false);
        child.Input.Dispose();
        while (child.Line(180) is { } line) Say(line);
        var code = child.ExitCode();
        if (code is not (0 or 1)) Say($"NOT MEASURED: the measuring process did not finish: {child.Ending(0)}");
        return code;
    }

    public static int Run(string published)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var (where, parent) in new[] { ("a folder under the user's profile", profile), ("a folder in Downloads", Path.Combine(profile, "Downloads")) })
        {
            try { Files(published, where, parent); }
            catch (Exception problem) { NotMeasured($"{where}: {One(problem)}"); }
        }
        try { CertHash(profile); }
        catch (Exception problem) { NotMeasured($"CertHash: {One(problem)}"); }
        return _failed ? 1 : 0;
    }

    private static string One(Exception problem) => $"{problem.GetType().Name}: {problem.Message.ReplaceLineEndings(" ")}";

    private static string NewFolder(string parent) =>
        Directory.CreateDirectory(Path.Combine(parent, $"fastremote-experiment-{RandomNumberGenerator.GetHexString(8, true)}")).FullName;

    // ---- The program's files.

    private static void Files(string published, string where, string parent)
    {
        var folder = NewFolder(parent);
        Container? container = null;
        try
        {
            var files = Directory.GetFiles(published).Where(f => Path.GetExtension(f).ToLowerInvariant() is ".exe" or ".dll")
                .Select(f => Path.Combine(folder, Path.GetFileName(f))).ToList();
            foreach (var file in files) File.Copy(Path.Combine(published, Path.GetFileName(file)), file);
            var program = Path.Combine(folder, "FastRemote.exe");
            var probe = Path.Combine(folder, "probe.exe");
            File.Copy(Environment.ProcessPath!, probe);
            var unrelated = Path.Combine(folder, "unrelated.txt");
            File.WriteAllText(unrelated, "made up");
            var libraries = files.Where(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).Select(f => Path.GetFileName(f)!).ToArray();
            var (folderBefore, unrelatedBefore) = (Access(new DirectoryInfo(folder)), Access(new FileInfo(unrelated)));
            Measured($"{where}: before anything, the folder's access list {(HasPackages(new DirectoryInfo(folder)) ? "already names" : "names no")} application package; {files.Count} program files, of which {libraries.Length} libraries");

            var control = Connection(program, 0);
            if (!control.Ready)
            {
                NotMeasured($"{where}: the control without a container did not get ready: {control.Said}");
                return;
            }
            if (control.InContainer)
            {
                NotMeasured($"{where}: the control without a container says that it is in one: {control.Said}");
                return;
            }
            Measured($"{where}: control without a container: {control.Said}");

            container = new Container();
            var without = Connection(program, container.Sid);
            if (without.Ready)
            {
                if (!without.Confined) Against($"{where}: without the entry, ready but not confined as designed: {without.Said}");
                NotMeasured($"{where}: files only: it starts without the entry too, so a start with it proves nothing: {without.Said}");
                return;
            }
            Measured($"{where}: in a new AppContainer without the entry: {without.Said}");

            foreach (var file in files.Append(probe)) Grant(file);
            var with = Connection(program, container.Sid);
            if (!with.Ready) Against($"{where}: with the entry on the files only, no start: {with.Said}");
            else Expect(with.Confined, $"{where}: in a new AppContainer with read and execute for {AllPackages} on the files only{(with.Confined ? "" : ", but not confined as designed")}: {with.Said}");

            using (var child = Child.Start(probe, ["probe-files", unrelated, .. libraries], container.Sid))
            {
                var said = child.Line(30);
                if (said is null) NotMeasured($"{where}: the probe in the container said nothing: {child.Ending(5)}");
                else if (libraries.Length == 0) NotMeasured($"{where}: no library beside the program, so none was loaded in the container: {said["probe: ".Length..]}");
                else Expect(said.Contains($"loaded {libraries.Length} of {libraries.Length} ") && said.EndsWith("unrelated file: refused", StringComparison.Ordinal),
                    $"{where}: in the container, {said["probe: ".Length..]}");
            }

            var (folderAfter, unrelatedAfter) = (Access(new DirectoryInfo(folder)), Access(new FileInfo(unrelated)));
            Expect(folderAfter == folderBefore && unrelatedAfter == unrelatedBefore,
                $"{where}: access list of the folder {(folderAfter == folderBefore ? "unchanged" : "CHANGED")}, of the unrelated file {(unrelatedAfter == unrelatedBefore ? "unchanged" : "CHANGED")}");

            // Whether it was the entry that was not enough, or something else: with the whole folder, as experiment 2 had it.
            if (!with.Ready)
            {
                GrantFolder(folder);
                var whole = Connection(program, container.Sid);
                if (whole.Ready) Expect(whole.Confined, $"{where}: control with an inherited entry on the whole folder{(whole.Confined ? "" : ", but not confined as designed")}: {whole.Said}");
                else NotMeasured($"{where}: no start with an inherited entry on the whole folder either, so the files-only result says nothing: {whole.Said}");
            }
        }
        finally
        {
            container?.Dispose();
            Delete(folder);
        }
    }

    /// <summary>Starts the published program as a connection process and asks it to make its window and control.</summary>
    private static (bool Ready, string Said, bool InContainer, bool Confined) Connection(string program, nint container)
    {
        try
        {
            using var child = Child.Start(program, ["--rdp-session"], container);
            string? problem = null;
            try { _ = CommandPipe.Write(child.Input, new SessionCommand("open") { Width = 800, Height = 600 }, (_, _) => []); }
            catch (IOException failed) { problem = One(failed); }
            for (var i = 0; problem is null && i < 10; i++)
            {
                if (child.Line(30) is not { } line) break;
                var report = ProtocolJson.ReadEvent(line);
                if (report?.Kind == "ready") return (true, $"ready ({report.Text}); {child.Token}", child.InContainer, child.Confined);
                problem = report?.Kind == "problem" ? report.Text : null;
            }
            return (false, $"not ready, {child.Ending(5)}{(problem is null ? "" : $", {problem}")}; {child.Token}", child.InContainer, child.Confined);
        }
        catch (Win32Exception failed) { return (false, $"not started, {failed.Message}", false, false); }
    }

    private static string Access(FileSystemInfo entry)
    {
        FileSystemSecurity security = entry is DirectoryInfo directory
            ? directory.GetAccessControl(AccessControlSections.Access)
            : ((FileInfo)entry).GetAccessControl(AccessControlSections.Access);
        return security.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
    }

    private static bool HasPackages(DirectoryInfo folder) => folder.GetAccessControl(AccessControlSections.Access)
        .GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
        .Any(rule => rule.IdentityReference.Value.StartsWith("S-1-15-2-", StringComparison.Ordinal));

    private static void Grant(string path)
    {
        var file = new FileInfo(path);
        var security = file.GetAccessControl(AccessControlSections.Access);
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(AllPackages), FileSystemRights.ReadAndExecute, AccessControlType.Allow));
        file.SetAccessControl(security);
    }

    private static void GrantFolder(string path)
    {
        var folder = new DirectoryInfo(path);
        var security = folder.GetAccessControl(AccessControlSections.Access);
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(AllPackages), FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(security);
    }

    private static void Delete(string folder)
    {
        // A library can stay open for a moment after its process ended.
        for (var i = 0; ; i++)
        {
            try
            {
                Directory.Delete(folder, true);
                return;
            }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
            {
                if (i == 10)
                {
                    Console.WriteLine($"cleanup: a folder of the experiment stays: {One(problem)}");
                    return;
                }
                Thread.Sleep(500);
            }
        }
    }

    // ---- CertHash.

    private static void CertHash(string profile)
    {
        var host = $"fr-experiment-{RandomNumberGenerator.GetHexString(8, true)}.test";
        var path = $@"{Servers}\{host}";
        var (hadClient, hadServers) = (Exists(Path.GetDirectoryName(Servers)!), Exists(Servers));
        var hash = RandomNumberGenerator.GetBytes(32);
        var expected = Convert.ToHexString(hash);
        var folder = NewFolder(profile);
        Container? first = null, second = null;
        try
        {
            var probe = Path.Combine(folder, "probe.exe");
            File.Copy(Environment.ProcessPath!, probe);
            Grant(probe);
            void Reset()
            {
                using var made = Registry.CurrentUser.CreateSubKey(path);
                made.SetValue("CertHash", hash, RegistryValueKind.Binary);
            }
            Reset();
            string Ask(nint container, ConnectionLevel level = ConnectionLevel.Low)
            {
                using var child = Child.Start(probe, ["probe-registry", path, expected], container, level);
                return child.Line(30) is { } line ? line["probe: ".Length..] : throw new InvalidOperationException($"the probe said nothing: {child.Ending(5)}");
            }

            var control = Ask(0, ConnectionLevel.Medium);
            if (control != "read=same write=written")
            {
                NotMeasured($"CertHash: the control, no container and medium integrity, did not both read and write: {control}");
                return;
            }
            Measured($"CertHash: control, no container, medium integrity: {control}");
            Reset();
            first = new Container();
            second = new Container();
            using var key = Registry.CurrentUser.OpenSubKey(path, RegistryKeyPermissionCheck.ReadWriteSubTree,
                RegistryRights.ReadKey | RegistryRights.ReadPermissions | RegistryRights.ChangePermissions)
                ?? throw new InvalidOperationException("The key is not there.");
            var (rulesBefore, textBefore) = Rules(key);
            Measured($"CertHash: access list of the new key: {textBefore}");

            var before = Ask(first.Sid);
            Expect(!before.StartsWith("read=same", StringComparison.Ordinal) && !before.EndsWith("write=written", StringComparison.Ordinal),
                $"CertHash: container before the entry: {before}");

            var rule = new RegistryAccessRule(new SecurityIdentifier(Child.Text(first.Sid)), RegistryRights.ReadKey, AccessControlType.Allow);
            var security = key.GetAccessControl(AccessControlSections.Access);
            security.AddAccessRule(rule);
            key.SetAccessControl(security);
            Expect(Ask(first.Sid) is var after && after == "read=same write=refused", $"CertHash: container with a read entry for its own SID on this key: {after}");
            var other = Ask(second.Sid);
            Expect(!other.StartsWith("read=same", StringComparison.Ordinal) && !other.EndsWith("write=written", StringComparison.Ordinal),
                $"CertHash: second container, which has no entry: {other}");

            security = key.GetAccessControl(AccessControlSections.Access);
            security.RemoveAccessRuleSpecific(rule);
            key.SetAccessControl(security);
            var (rulesAfter, textAfter) = Rules(key);
            Expect(rulesAfter == rulesBefore,
                $"CertHash: after removing only the own entry, the entries are {(rulesAfter == rulesBefore ? "the same as before" : "NOT the same as before")}; the text of the list is {(textAfter == textBefore ? "identical" : $"different: {textAfter}")}");
            var removed = Ask(first.Sid);
            Expect(!removed.StartsWith("read=same", StringComparison.Ordinal), $"CertHash: container after the entry was removed: {removed}");
            Expect(key.GetValue("CertHash") is byte[] value && value.AsSpan().SequenceEqual(hash), "CertHash: the value the main process wrote, after all of that");
        }
        finally
        {
            first?.Dispose();
            second?.Dispose();
            using (var servers = Registry.CurrentUser.OpenSubKey(Servers, writable: true)) servers?.DeleteSubKeyTree(host, throwOnMissingSubKey: false);
            // Only what this run made, and only when nothing else is in it.
            if (!hadServers) DeleteEmpty(Servers);
            if (!hadClient) DeleteEmpty(Path.GetDirectoryName(Servers)!);
            Delete(folder);
        }
    }

    private static bool Exists(string path)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path);
        return key is not null;
    }

    private static void DeleteEmpty(string path)
    {
        using (var key = Registry.CurrentUser.OpenSubKey(path))
            if (key is null || key.SubKeyCount != 0 || key.ValueCount != 0) return;
        Registry.CurrentUser.DeleteSubKey(path, throwOnMissingSubKey: false);
    }

    private static (string Entries, string Text) Rules(RegistryKey key)
    {
        var security = key.GetAccessControl(AccessControlSections.Access);
        var entries = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<RegistryAccessRule>()
            .Select(r => $"{r.IdentityReference.Value} {r.AccessControlType} {(int)r.RegistryRights:X} {r.InheritanceFlags} {r.PropagationFlags} {r.IsInherited}");
        return (string.Join(";", entries), security.GetSecurityDescriptorSddlForm(AccessControlSections.Access));
    }

    /// <summary>An AppContainer made for this run, deleted when disposed.</summary>
    private sealed partial class Container : IDisposable
    {
        private readonly string _name = $"fastremote.experiment.{Guid.NewGuid():N}";
        public nint Sid { get; }

        public Container()
        {
            var result = CreateAppContainerProfile(_name, _name, _name, 0, 0, out var sid);
            Marshal.ThrowExceptionForHR(result);
            Sid = sid;
        }

        public void Dispose()
        {
            FreeSid(Sid);
            var result = DeleteAppContainerProfile(_name);
            if (result != 0) Console.WriteLine($"cleanup: a profile of the experiment stays, 0x{result:X8}");
        }

        [LibraryImport("userenv", StringMarshalling = StringMarshalling.Utf16)]
        private static partial int CreateAppContainerProfile(string name, string display, string description, nint capabilities, uint count, out nint sid);
        [LibraryImport("userenv", StringMarshalling = StringMarshalling.Utf16)] private static partial int DeleteAppContainerProfile(string name);
        [LibraryImport("advapi32")] private static partial nint FreeSid(nint sid);
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static SandboxTry.Native;

namespace SandboxTry;

/// <summary>One way of starting the connection process.</summary>
internal sealed record Way(string Name, string What)
{
    public bool AsToday { get; init; }
    public bool Low { get; init; }
    public bool NoPrivileges { get; init; }
    public bool Job { get; init; }
    public bool UiLimits { get; init; }
    public ulong Policies { get; init; }
    /// <summary>Restricting SIDs: "user", "logon" or a SID. Null for a token that is not restricted.</summary>
    public string[]? Restricting { get; init; }
    /// <summary>Name of the AppContainer profile, or null.</summary>
    public string? Container { get; init; }
    public string[] Capabilities { get; init; } = [];
    /// <summary>Less privileged AppContainer: not a member of "all application packages".</summary>
    public bool Lpac { get; init; }
    /// <summary>The test server is reached over the computer's own address instead of 127.0.0.2.</summary>
    public bool OwnAddress { get; init; }
    /// <summary>A variant: only start, sign-in, picture, keys and what can be reached.</summary>
    public bool Short { get; init; }

    // PROCESS_CREATION_MITIGATION_POLICY_*: heap terminate, bottom-up and high-entropy ASLR, strict handle checks, no
    // extension points, no images from remote or low places, System32 first. CFG is built into the program already.
    private const ulong Usual = 1UL << 12 | 1UL << 16 | 1UL << 20 | 1UL << 24 | 1UL << 32 | 1UL << 52 | 1UL << 56 | 1UL << 60;
    // S-1-5-12 is "restricted code", S-1-1-0 Everyone, S-1-5-32-545 Users.
    private const string Code = "S-1-5-12", Everyone = "S-1-1-0", Users = "S-1-5-32-545";

    // An AppContainer with the exemption for loopback, and one without it.
    public const string Exempt = "FastRemote.Sandbox.Exempt", Plain = "FastRemote.Sandbox.Plain";
    private static readonly string[] Network = ["internetClient", "privateNetworkClientServer"];

    private static Way Restricted(string name, string what, params string[] sids) =>
        new(name, what) { Low = true, NoPrivileges = true, Job = true, UiLimits = true, Policies = Usual, Restricting = sids, Short = true };

    public static readonly Way[] All =
    [
        new("a", "as today") { AsToday = true },
        new("b", "low integrity") { Low = true },
        new("c", "low, no privileges, job with UI limits, policies") { Low = true, NoPrivileges = true, Job = true, UiLimits = true, Policies = Usual },
        new("d", "medium, no privileges, job with UI limits, policies") { NoPrivileges = true, Job = true, UiLimits = true, Policies = Usual },
        Restricted("e", "as c plus groups for refusing only, restricting SIDs restricted-code, Everyone, Users, logon", Code, Everyone, Users, "logon") with { Short = false },
        Restricted("e-med", "as e at medium integrity", Code, Everyone, Users, "logon") with { Low = false, Short = false },
        Restricted("e-user", "as e, plus the user's own SID among the restricting SIDs", Code, Everyone, Users, "logon", "user"),
        Restricted("e-noeveryone", "as e without Everyone", Code, Users, "logon"),
        Restricted("e-nousers", "as e without Users", Code, Everyone, "logon"),
        Restricted("e-min", "as e, only restricted-code and logon", Code, "logon"),
        Restricted("e-rc", "as e, only restricted-code", Code),
        new("f", "AppContainer: internetClient, privateNetworkClientServer; loopback exemption") { Container = Exempt, Capabilities = Network },
        new("f-own", "AppContainer as f, no exemption, server at the computer's own address") { Container = Plain, Capabilities = Network, OwnAddress = true, Short = true },
        new("f-none", "AppContainer without capabilities, server at the computer's own address") { Container = Plain, OwnAddress = true, Short = true },
        new("f-ent", "AppContainer as f plus enterpriseAuthentication") { Container = Exempt, Capabilities = [.. Network, "enterpriseAuthentication"], Short = true },
        new("f-lpac", "as f, less privileged AppContainer, plus registryRead and lpacCom") { Container = Exempt, Capabilities = [.. Network, "registryRead", "lpacCom"], Lpac = true, Short = true },
    ];

    public static Way Named(string name) => All.Single(w => w.Name == name);
}

/// <summary>A process that was started here, with pipes as its standard input and output.</summary>
internal sealed unsafe class Started : IDisposable
{
    private readonly Process? _plain;
    private nint _process, _job;
    public int Id { get; private set; }
    public nint Handle => _process;
    public Stream Input { get; private set; } = Stream.Null;
    public Stream Output { get; private set; } = Stream.Null;
    public Stream Errors { get; private set; } = Stream.Null;
    /// <summary>What could not be set as asked.</summary>
    public List<string> Notes { get; } = [];

    private Started(Process plain)
    {
        _plain = plain;
        (Id, _process) = (plain.Id, plain.Handle);
        (Input, Output, Errors) = (plain.StandardInput.BaseStream, plain.StandardOutput.BaseStream, plain.StandardError.BaseStream);
    }

    private Started() { }

    /// <summary>The way of the program today, see RdpProcess.</summary>
    public static Started Plain(string program, params string[] arguments) => new(Process.Start(new ProcessStartInfo(program, arguments)
    {
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        WorkingDirectory = Environment.SystemDirectory,
    })!);

    /// <param name="windows">Windows of this process that a job with UI limits may still use.</param>
    public static Started As(Way way, string program, string[] arguments, params nint[] windows)
    {
        if (way.AsToday) return Plain(program, arguments);
        var token = Tokens.ForWay(way);
        try { return WithToken(token, way, program, arguments, windows); }
        finally { CloseHandle(token); }
    }

    public static Started WithToken(nint token, Way way, string program, string[] arguments, nint[] windows)
    {
        try { return Create(token, way, program, arguments, windows, 0); }
        catch (Win32Exception problem) when (way.UiLimits && problem.Message.Contains("AssignProcessToJobObject", StringComparison.Ordinal))
        {
            // A job with UI limits cannot be nested in another one.
            try
            {
                var again = Create(token, way, program, arguments, windows, BreakAway);
                again.Notes.Add($"the job needed CREATE_BREAKAWAY_FROM_JOB, first error {problem.NativeErrorCode}");
                return again;
            }
            catch (Win32Exception second)
            {
                var without = Create(token, way with { UiLimits = false }, program, arguments, windows, 0);
                without.Notes.Add($"UI LIMITS NOT APPLIED: error {problem.NativeErrorCode}, with breakaway error {second.NativeErrorCode}");
                return without;
            }
        }
    }

    private static Started Create(nint token, Way way, string program, string[] arguments, nint[] windows, uint extraFlags)
    {
        var result = new Started();
        var ours = stackalloc nint[3];
        var theirs = stackalloc nint[3];
        var security = new SecurityAttributes { Length = (uint)sizeof(SecurityAttributes), Inherit = 1 };
        for (var i = 0; i < 3; i++)
        {
            nint read, write;
            Tokens.Win(CreatePipe(&read, &write, &security, 0), "CreatePipe");
            (theirs[i], ours[i]) = i == 0 ? (read, write) : (write, read);
            Tokens.Win(SetHandleInformation(ours[i], 1, 0), "SetHandleInformation");
        }

        var count = 1 + (way.Policies != 0 ? 1 : 0) + (way.Container is not null ? 1 : 0) + (way.Lpac ? 1 : 0);
        nuint size = 0;
        InitializeProcThreadAttributeList(0, count, 0, &size);
        var list = (nint)NativeMemory.Alloc(size);
        var policies = way.Policies;
        var optOut = 1u;
        nint jobHandle = 0;
        var capabilities = (SidAndAttributes*)NativeMemory.AllocZeroed(8, (nuint)sizeof(SidAndAttributes));
        SecurityCapabilities container = default;
        try
        {
            Tokens.Win(InitializeProcThreadAttributeList(list, count, 0, &size), "InitializeProcThreadAttributeList");
            // Only these three handles go to the new process.
            Tokens.Win(UpdateProcThreadAttribute(list, 0, 0x20002, theirs, (nuint)(3 * sizeof(nint)), 0, 0), "UpdateProcThreadAttribute handles");
            if (way.Policies != 0) Tokens.Win(UpdateProcThreadAttribute(list, 0, 0x20007, &policies, sizeof(ulong), 0, 0), "UpdateProcThreadAttribute mitigation");
            if (way.Container is { } profile)
            {
                // SECURITY_CAPABILITIES and the attribute for it, as in "Launch an AppContainer".
                for (var i = 0; i < way.Capabilities.Length; i++) capabilities[i] = new SidAndAttributes { Sid = Containers.Capability(way.Capabilities[i]), Attributes = 0x4 };
                container = new SecurityCapabilities { AppContainerSid = Containers.Sid(profile), Capabilities = capabilities, CapabilityCount = (uint)way.Capabilities.Length };
                Tokens.Win(UpdateProcThreadAttribute(list, 0, 0x20009, &container, (nuint)sizeof(SecurityCapabilities), 0, 0), "UpdateProcThreadAttribute security capabilities");
                if (way.Lpac) Tokens.Win(UpdateProcThreadAttribute(list, 0, 0x2000F, &optOut, sizeof(uint), 0, 0), "UpdateProcThreadAttribute all application packages");
            }

            if (way.Job) jobHandle = MakeJob(way, windows, result.Notes);

            var startup = new StartupInfoEx { Attributes = list };
            startup.Info.Size = (uint)sizeof(StartupInfoEx);
            startup.Info.Flags = 0x100;
            (startup.Info.Input, startup.Info.Output, startup.Info.Error) = (theirs[0], theirs[1], theirs[2]);
            var line = ($"\"{program}\" " + string.Join(" ", arguments.Select(a => $"\"{a}\"")) + "\0").ToCharArray();
            ProcessInformation made;
            fixed (char* application = program, commandLine = line, directory = Environment.SystemDirectory)
                Tokens.Win(CreateProcessAsUserW(token, application, commandLine, 0, 0, 1, Suspended | Detached | ExtendedStartup | extraFlags, 0, directory, &startup, &made), "CreateProcessAsUserW");
            if (jobHandle != 0 && AssignProcessToJobObject(jobHandle, made.Process) == 0)
            {
                var error = Marshal.GetLastPInvokeError();
                TerminateProcess(made.Process, 1);
                CloseHandle(made.Thread);
                CloseHandle(made.Process);
                throw new Win32Exception(error, "AssignProcessToJobObject");
            }
            ResumeThread(made.Thread);
            CloseHandle(made.Thread);
            (result._process, result.Id, result._job) = (made.Process, (int)made.ProcessId, jobHandle);
        }
        finally
        {
            DeleteProcThreadAttributeList(list);
            NativeMemory.Free((void*)list);
            NativeMemory.Free(capabilities);
            for (var i = 0; i < 3; i++) CloseHandle(theirs[i]);
        }
        result.Input = new FileStream(new SafeFileHandle(ours[0], true), FileAccess.Write, 1);
        result.Output = new FileStream(new SafeFileHandle(ours[1], true), FileAccess.Read, 1);
        result.Errors = new FileStream(new SafeFileHandle(ours[2], true), FileAccess.Read, 1);
        return result;
    }

    private static nint MakeJob(Way way, nint[] windows, List<string> notes)
    {
        var job = CreateJobObjectW(0, 0);
        if (job == 0) throw new Win32Exception();
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION: 144 bytes, the flags at 16, the number of processes at 40.
        var limits = stackalloc byte[144];
        new Span<byte>(limits, 144).Clear();
        *(uint*)(limits + 16) = 0x2000 | 0x8;
        *(uint*)(limits + 40) = 1;
        Tokens.Win(SetInformationJobObject(job, 9, limits, 144), "SetInformationJobObject limits");
        if (!way.UiLimits) return job;
        // Handles, desktop, display settings, system parameters, global atoms, leaving Windows. Not the clipboard: it is
        // something the person uses with a connection.
        uint ui = 0x1 | 0x40 | 0x10 | 0x8 | 0x20 | 0x80;
        Tokens.Win(SetInformationJobObject(job, 4, &ui, sizeof(uint)), "SetInformationJobObject UI limits");
        // With the limit on handles the process may use no window of another one, unless it is granted.
        foreach (var window in windows)
            notes.Add(UserHandleGrantAccess(window, job, 1) != 0 ? "UserHandleGrantAccess for a window of the parent: done" : $"UserHandleGrantAccess failed, error {Marshal.GetLastPInvokeError()}");
        return job;
    }

    public bool HasExited => WaitForExit(0);
    public bool WaitForExit(int milliseconds) => _plain?.WaitForExit(milliseconds) ?? WaitForSingleObject(_process, (uint)milliseconds) == 0;

    public string ExitCode
    {
        get
        {
            uint code = 0;
            return GetExitCodeProcess(_process, &code) != 0 ? $"0x{code:X8}" : "unknown";
        }
    }

    public void Kill() => TerminateProcess(_process, 1);

    public void Dispose()
    {
        if (!WaitForExit(0)) Kill();
        Input.Dispose();
        Output.Dispose();
        Errors.Dispose();
        if (_plain is not null) _plain.Dispose();
        else CloseHandle(_process);
        if (_job != 0) CloseHandle(_job);
        (_process, _job) = (0, 0);
    }
}

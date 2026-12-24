using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static SandboxTry.Native;

namespace SandboxTry;

/// <summary>One way of starting the connection process.</summary>
internal sealed record Way(string Name, string What)
{
    public bool Low { get; init; }
    /// <summary>
    /// Restricting SIDs: "user", "logon" or a SID. Null for a token that is not restricted. Anything else than null also
    /// sets the groups to refusing only and removes the privileges.
    /// </summary>
    public string[]? Restricting { get; init; }
    /// <summary>Name of the AppContainer profile, or null.</summary>
    public string? Container { get; init; }
    public string[] Capabilities { get; init; } = [];
    /// <summary>The test server is reached over the computer's own address instead of 127.0.0.2.</summary>
    public bool OwnAddress { get; init; }

    // An AppContainer with the exemption for loopback, and one without it.
    public const string Exempt = "FastRemote.Sandbox.Exempt", Plain = "FastRemote.Sandbox.Plain";
    private static readonly string[] Network = ["internetClient", "privateNetworkClientServer"];
    // Restricted code, Everyone, Users and the logon SID.
    private static readonly string[] Base = ["S-1-5-12", "S-1-1-0", "S-1-5-32-545", "logon"];

    private static IEnumerable<Way> Restricted(string name, string what, string[] sids) =>
    [
        new($"{name}-medium", $"{what}, medium integrity") { Restricting = sids },
        new($"{name}-low", $"{what}, low integrity") { Restricting = sids, Low = true },
    ];

    public static readonly Way[] All =
    [
        new("low", "low integrity (control)") { Low = true },
        .. Restricted("restricted", "restricted token: restricted-code, Everyone, Users, logon; groups for refusing only; no privileges", Base),
        .. Restricted("loose1", "looser: as restricted, plus the user's own SID", [.. Base, "user"]),
        .. Restricted("loose2", "looser: no restricting SIDs; groups for refusing only; no privileges", []),
        new("appcontainer", "AppContainer: internetClient, privateNetworkClientServer; loopback exemption; server at 127.0.0.2") { Container = Exempt, Capabilities = Network },
        new("appcontainer-own", "the same without exemption, server at the computer's own address") { Container = Plain, Capabilities = Network, OwnAddress = true },
    ];

    public static Way Named(string name) => All.Single(w => w.Name == name);
}

/// <summary>A process that was started here, with pipes as its standard input and output.</summary>
internal sealed unsafe class Started : IDisposable
{
    private nint _process;
    public int Id { get; private set; }
    public nint Handle => _process;
    public Stream Input { get; private set; } = Stream.Null;
    public Stream Output { get; private set; } = Stream.Null;
    public Stream Errors { get; private set; } = Stream.Null;

    private Started() { }

    public static Started As(Way way, string program, string[] arguments)
    {
        var token = Tokens.ForWay(way);
        try { return WithToken(token, way, program, arguments); }
        finally { CloseHandle(token); }
    }

    public static Started WithToken(nint token, Way way, string program, string[] arguments)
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

        var count = way.Container is null ? 1 : 2;
        nuint size = 0;
        InitializeProcThreadAttributeList(0, count, 0, &size);
        var list = (nint)NativeMemory.Alloc(size);
        var capabilities = (SidAndAttributes*)NativeMemory.AllocZeroed(8, (nuint)sizeof(SidAndAttributes));
        SecurityCapabilities container = default;
        try
        {
            Tokens.Win(InitializeProcThreadAttributeList(list, count, 0, &size), "InitializeProcThreadAttributeList");
            // Only these three handles go to the new process.
            Tokens.Win(UpdateProcThreadAttribute(list, 0, 0x20002, theirs, (nuint)(3 * sizeof(nint)), 0, 0), "UpdateProcThreadAttribute handles");
            if (way.Container is { } profile)
            {
                // SECURITY_CAPABILITIES and the attribute for it, as in "Launch an AppContainer".
                for (var i = 0; i < way.Capabilities.Length; i++) capabilities[i] = new SidAndAttributes { Sid = Containers.Capability(way.Capabilities[i]), Attributes = 0x4 };
                container = new SecurityCapabilities { AppContainerSid = Containers.Sid(profile), Capabilities = capabilities, CapabilityCount = (uint)way.Capabilities.Length };
                Tokens.Win(UpdateProcThreadAttribute(list, 0, 0x20009, &container, (nuint)sizeof(SecurityCapabilities), 0, 0), "UpdateProcThreadAttribute security capabilities");
            }

            var startup = new StartupInfoEx { Attributes = list };
            startup.Info.Size = (uint)sizeof(StartupInfoEx);
            startup.Info.Flags = 0x100;
            (startup.Info.Input, startup.Info.Output, startup.Info.Error) = (theirs[0], theirs[1], theirs[2]);
            var line = ($"\"{program}\" " + string.Join(" ", arguments.Select(a => $"\"{a}\"")) + "\0").ToCharArray();
            ProcessInformation made;
            fixed (char* application = program, commandLine = line, directory = Environment.SystemDirectory)
                Tokens.Win(CreateProcessAsUserW(token, application, commandLine, 0, 0, 1, Detached | ExtendedStartup, 0, directory, &startup, &made), "CreateProcessAsUserW");
            CloseHandle(made.Thread);
            (result._process, result.Id) = (made.Process, (int)made.ProcessId);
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

    public bool HasExited => WaitForExit(0);
    public bool WaitForExit(int milliseconds) => WaitForSingleObject(_process, (uint)milliseconds) == 0;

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
        CloseHandle(_process);
        _process = 0;
    }
}

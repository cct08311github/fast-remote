using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FastRemote.Rdp;

namespace FastRemote.Identity;

/// <summary>One way of giving connection processes their identity.</summary>
internal sealed record Way(string Name, string What)
{
    /// <summary>An AppContainer of its own for each process.</summary>
    public bool Container { get; init; }
    /// <summary>A restricted token with a restricting SID that only this process has.</summary>
    public bool Restricted { get; init; }
    /// <summary>Access lists without the person, set at creation or once the process says that it is ready.</summary>
    public bool ClosedAtStart { get; init; }
    public bool ClosedAfterReady { get; init; }
    /// <summary>Limits of the Job on windows and hooks, and on the table of atoms.</summary>
    public bool Windows { get; init; }
    /// <summary>Only whether it signs in, draws and takes keys; no attacker.</summary>
    public bool Short { get; init; }
    /// <summary>After this many seconds its processes are ended.</summary>
    public int Seconds => Short ? 30 : 150;

    // The first one is the control: what the product does today, and what every way of the attacker must get through.
    public static readonly Way[] All =
    [
        new("today", "low integrity, as the product starts it (control)"),
        new("container", "a, an AppContainer for each connection") { Container = true },
        new("closed-at-start", "b, low, access lists without the person from creation") { ClosedAtStart = true },
        new("restricted", "c, low, restricted with a SID of its own") { Restricted = true },
        new("restricted+job", "c, with d, Job limits on USER handles and atoms") { Restricted = true, Windows = true },
        new("closed-after-ready", "b, lists closed after ready: only whether that breaks the control") { ClosedAfterReady = true, Short = true },
    ];
}

/// <summary>The identity of one process: its token, the access lists for its process and first thread, its container.</summary>
internal sealed unsafe class Identity : IDisposable
{
    public Way Way { get; }
    public nint Token { get; private set; }
    /// <summary>Null: what Windows gives from the creator's token, as the product has it.</summary>
    public string? AccessList { get; }
    public nint ContainerSid { get; }
    /// <summary>Where the named objects of the container are, or null without one.</summary>
    public string? ObjectPath { get; }
    private readonly string? _container;

    public Identity(Way way)
    {
        Way = way;
        if (way.Restricted)
        {
            var unique = Pure.MadeUpSid(() => RandomNumberGenerator.GetInt32(1_000_000, int.MaxValue));
            Token = Tokens.Restricted(unique);
            AccessList = Pure.Restricted(Tokens.UserSid(), unique);
            Tokens.DefaultAccess(Token, AccessList);
        }
        else
        {
            // An AppContainer makes the token low by itself.
            Token = ConnectionToken.Make(way.Container ? ConnectionLevel.Medium : ConnectionLevel.Low);
            if (way.ClosedAtStart)
            {
                AccessList = Pure.Closed;
                Tokens.DefaultAccess(Token, Pure.Closed);
            }
        }
        if (!way.Container) return;
        _container = $"fastremote.experiment.{Guid.NewGuid():N}";
        nint sid;
        fixed (char* name = _container)
        {
            var result = Native.CreateAppContainerProfile(name, name, name, null, 0, &sid);
            if (result != 0) throw new InvalidOperationException($"CreateAppContainerProfile 0x{result:X8}");
        }
        ContainerSid = sid;
        var path = stackalloc char[400];
        uint length;
        Tokens.Win(Native.GetAppContainerNamedObjectPath(0, sid, 400, path, &length), "GetAppContainerNamedObjectPath");
        ObjectPath = new string(path);
    }

    public void Dispose()
    {
        Native.CloseHandle(Token);
        Token = 0;
        if (_container is null) return;
        Native.FreeSid(ContainerSid);
        fixed (char* name = _container) Native.DeleteAppContainerProfile(name);
    }
}

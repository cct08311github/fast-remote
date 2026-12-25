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

    // The first one is the control: what the product does today, and what every way of the attacker must get through.
    public static readonly Way[] All =
    [
        new("today", "low integrity, as the product starts it (control)"),
        new("container", "a, an AppContainer for each connection") { Container = true },
        new("closed-at-start", "b, low, access lists without the person from creation") { ClosedAtStart = true },
        new("closed-after-ready", "b, low, access lists closed after ready, before the password") { ClosedAfterReady = true },
        new("restricted", "c, low, restricted with a SID of its own") { Restricted = true },
        new("job-windows", "d, low, Job limits on USER handles and atoms") { Windows = true },
        new("restricted+job", "c and d together") { Restricted = true, Windows = true },
    ];
}

/// <summary>The identity of one process: its token, the access lists for its process and first thread, its container.</summary>
internal sealed unsafe class Identity : IDisposable
{
    public const string Closed = "D:P(A;;GA;;;SY)(A;;RC;;;OW)";
    public Way Way { get; }
    public nint Token { get; private set; }
    /// <summary>Null: what Windows gives from the creator's token, as the product has it.</summary>
    public string? AccessList { get; }
    public nint ContainerSid { get; }
    private readonly string? _container;

    public Identity(Way way)
    {
        Way = way;
        if (way.Restricted)
        {
            // A SID that no account has.
            var own = string.Join("-", Enumerable.Range(0, 4).Select(_ => RandomNumberGenerator.GetInt32(1_000_000, int.MaxValue)));
            var unique = $"S-1-5-21-{own}";
            Token = Tokens.Restricted(unique);
            AccessList = $"D:P(A;;GA;;;SY)(A;;GA;;;{Tokens.UserSid()})(A;;GA;;;{unique})";
            Tokens.DefaultAccess(Token, AccessList);
        }
        else
        {
            // An AppContainer makes the token low by itself.
            Token = ConnectionToken.Make(way.Container ? ConnectionLevel.Medium : ConnectionLevel.Low);
            if (way.ClosedAtStart)
            {
                AccessList = Closed;
                Tokens.DefaultAccess(Token, Closed);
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

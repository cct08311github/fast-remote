namespace FastRemote.Core;

/// <summary>One request to wait for one RDP host. No password is sent by a wait. There is at most one
/// sign-in after it, through the ordinary certificate, approval and sign-in checks.</summary>
public sealed class RdpReturn(Host host, Account? account, bool automatic, bool another = false)
{
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(10);
    private int _attempt;
    private bool _kept;

    /// <summary>Only the card for this manual wait can save its own answer. Bind the wait before the
    /// synchronous list notification, then require that exact account, password and approval until send.</summary>
    public bool ExpectKept(Inventory book, Account next, Func<Guid, bool> refused)
    {
        if (automatic || another || _kept || !Current(book, refused)
            || next is not { Protocol: Protocol.Rdp, User.Length: > 0, Secret.Length: > 0, Refused: false }
            || next.Id == Guid.Empty || refused(next.Id)) return false;
        if (book.Accounts.Any(a => a.Id == next.Id)
            && (account is null || account.Id != next.Id || !book.IsAsItWas(host, next))) return false;
        account = next;
        _kept = true;
        return true;
    }

    // OnDisconnected: a socket closed, a receive/send failed, or a timeout. A normal session end, a refusal
    // or an unknown extended code takes precedence. MS-RDPBCGR 2.2.5.1.1: shutdown 0x19, reboot 0x1A.
    private static bool Interrupted(int code, int extended) => extended switch
    {
        0 => code is 2308 or 1028 or 772 or 264 or 1796,
        25 or 26 => code is 0 or 3 or 2308 or 1028 or 772 or 264 or 1796,
        _ => false,
    };

    public static bool CanResume(int code, int extended, bool signedIn, bool saved, bool another) =>
        signedIn && saved && !another && Interrupted(code, extended);

    public static bool MayOfferWait(int code, int extended) =>
        Interrupted(code, extended) || extended == 0 && code is 260 or 520 or 516;

    public static bool MayWait(ProbeEnd end) => end is ProbeEnd.Unreachable or ProbeEnd.TimedOut;

    /// <summary>Rechecked on edits and after each wait. Do not transfer an outstanding request to another destination,
    /// identity or newly stored password. Turning off automatic reconnect cancels an automatic request only.</summary>
    public bool Current(Inventory book, Func<Guid, bool> refused)
    {
        if (book.Doubted || book.Hosts.FirstOrDefault(h => h.Id == host.Id) is not { } listed
            || host.Protocol != Protocol.Rdp || listed.Protocol != Protocol.Rdp || listed.Address != host.Address
            || listed.RealPort != host.RealPort || automatic && !book.SettingsOf(listed).Reconnect.Value) return false;
        // "Open as" never takes an account from the list, including one that has already been refused.
        if (another) return !automatic && account is null;
        if (account is null) return !automatic && book.AccountOf(listed) is null;
        if (!book.IsAsItWas(host, account) || !book.IsStillSaved(account.Id, account.Secret)
            || refused(account.Id) || book.AccountOf(listed)?.Refused != false) return false;
        return !automatic && !_kept || account is { Secret.Length: > 0, User.Length: > 0 } && book.MaySendPassword(listed);
    }

    public static TimeSpan CheckLimit(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero || elapsed >= Limit) return TimeSpan.Zero;
        var left = Limit - elapsed;
        return left < CertificateProbe.Limit ? left : CertificateProbe.Limit;
    }

    public TimeSpan? Delay(TimeSpan elapsed)
    {
        var delay = TimeSpan.FromSeconds(_attempt++ switch { 0 => 3, 1 => 5, 2 => 10, 3 => 20, _ => 30 });
        return elapsed < TimeSpan.Zero || elapsed > Limit - delay ? null : delay;
    }
}

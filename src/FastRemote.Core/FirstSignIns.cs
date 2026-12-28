namespace FastRemote.Core;

/// <summary>A tab that signs in, as far as the others need to know it.</summary>
public interface ISigningIn
{
    string HostName { get; }
}

/// <summary>
/// A saved password goes to one host first. The others that use the same account wait until it has worked there once. So a
/// password that is out of date counts as one failed sign-in, and not as one for every tab that was opened together, which
/// would lock the account. Only used on the thread of the main window.
/// </summary>
/// <param name="clock">In milliseconds. The tests bring one of their own.</param>
public sealed class FirstSignIns(Func<long>? clock = null)
{
    // A password can run out during the day, so it does not count as good for long.
    private const long GoodFor = 15 * 60 * 1000;
    private readonly Func<long> _clock = clock ?? (() => Environment.TickCount64);
    private readonly Dictionary<Guid, long> _good = [];
    private readonly HashSet<Guid> _refused = [];
    private readonly Dictionary<Guid, (ISigningIn Tab, TaskCompletionSource<bool> Over)> _first = [];

    /// <summary>
    /// Whether an attempt that uses <paramref name="secret"/> of <paramref name="account"/> is stopped when a server has
    /// refused <paramref name="refusedSecret"/> of <paramref name="refused"/>. Several can be under way together, because a
    /// password that has worked counts as good for a while. One typed since is another password.
    /// </summary>
    public static bool IsStoppedBy(Guid account, byte[] secret, Guid refused, byte[]? refusedSecret) =>
        account == refused && refusedSecret is not null && secret.AsSpan().SequenceEqual(refusedSecret);

    /// <summary>
    /// Null when this tab may go on. Otherwise something to wait for before asking again. It gives false when nobody knows
    /// whether a server has seen the password.
    /// </summary>
    public Task<bool>? Before(Guid account, ISigningIn tab)
    {
        if (_good.TryGetValue(account, out var since) && _clock() - since < GoodFor) return null;
        if (_first.TryGetValue(account, out var first)) return first.Tab == tab ? null : first.Over.Task;
        _first[account] = (tab, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        return null;
    }

    public string? NameOfFirst(Guid account) => _first.TryGetValue(account, out var first) ? first.Tab.HostName : null;
    public bool IsRefused(Guid account) => _refused.Contains(account);
    /// <summary>Whether this one is the one that finds out about the password now.</summary>
    public bool IsFirst(Guid account, ISigningIn tab) => _first.TryGetValue(account, out var first) && first.Tab == tab;

    public void Worked(Guid account)
    {
        _good[account] = _clock();
        End(account);
    }

    public void Refused(Guid account)
    {
        _good.Remove(account);
        _refused.Add(account);
        End(account);
    }

    /// <summary>The person has typed a new password.</summary>
    public void NewPassword(Guid account)
    {
        _good.Remove(account);
        _refused.Remove(account);
        End(account);
    }

    /// <summary>The tab ended without an answer about the password.</summary>
    public void Over(ISigningIn tab, bool nothingSent)
    {
        foreach (var account in _first.Where(f => f.Value.Tab == tab).Select(f => f.Key).ToArray()) End(account, nothingSent);
    }

    private void End(Guid account, bool goOn = true)
    {
        if (_first.Remove(account, out var first)) first.Over.SetResult(goOn);
    }
}

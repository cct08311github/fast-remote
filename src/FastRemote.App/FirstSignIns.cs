namespace FastRemote.App;

/// <summary>
/// A saved password goes to one host first. The others that use the same account wait until it has worked there once. So a
/// password that is out of date counts as one failed sign-in, and not as one for every tab that was opened together, which
/// would lock the account. Only used on the thread of the main window.
/// </summary>
internal sealed class FirstSignIns
{
    // A password can run out during the day, so it does not count as good for long.
    private const long GoodFor = 15 * 60 * 1000;
    private readonly Dictionary<Guid, long> _good = [];
    private readonly HashSet<Guid> _refused = [];
    private readonly Dictionary<Guid, (Tab Tab, TaskCompletionSource<bool> Over)> _first = [];

    /// <summary>
    /// Null when this tab may go on. Otherwise something to wait for before asking again. It gives false when nobody knows
    /// whether a server has seen the password.
    /// </summary>
    public Task<bool>? Before(Guid account, Tab tab)
    {
        if (_good.TryGetValue(account, out var since) && Environment.TickCount64 - since < GoodFor) return null;
        if (_first.TryGetValue(account, out var first)) return first.Tab == tab ? null : first.Over.Task;
        _first[account] = (tab, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        return null;
    }

    public string? NameOfFirst(Guid account) => _first.TryGetValue(account, out var first) ? first.Tab.Host.Name : null;
    public bool IsRefused(Guid account) => _refused.Contains(account);

    public void Worked(Guid account)
    {
        _good[account] = Environment.TickCount64;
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
    public void Over(Tab tab, bool nothingSent)
    {
        foreach (var account in _first.Where(f => f.Value.Tab == tab).Select(f => f.Key).ToArray()) End(account, nothingSent);
    }

    private void End(Guid account, bool goOn = true)
    {
        if (_first.Remove(account, out var first)) first.Over.SetResult(goOn);
    }
}

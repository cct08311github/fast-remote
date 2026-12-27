using Fast.Log;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>The hosts, groups and accounts while the program runs. Every change is written at once.</summary>
internal sealed class HostBook
{
    private Store? _store;
    // The store of a list that is only shown, until the person says to go on without the key file.
    private Store? _withoutKey;
    private bool _fromBackup;
    private Search? _search;
    private readonly Leftover _leftover = new();

    public HostBook(Inventory now, Store? store = null) => (Now, _store) = (now, store);

    public Inventory Now { get; private set; }
    /// <summary>Set when the file could not be read. The program then writes nothing, so nothing can be lost.</summary>
    public string? Problem { get; private set; }
    /// <summary>Something to tell about an old file, after the list was written.</summary>
    public string? Notice => _leftover.IsLeft ? "主機清單已儲存，但有一份舊檔可能還留著先前的密碼（已加密），目前無法刪除。FastRemote 會再試，下次儲存和啟動時也會。資料夾：" + Folder : _fromBackup ? Store.FromBackup : null;
    public bool CanGoOnWithoutKey => _withoutKey is not null;
    /// <summary>Whether <see cref="Clean"/> is worth calling again after a while.</summary>
    public bool MayCleanAgain => _leftover.MayRetry;
    /// <summary>After <see cref="Clean"/>, which changes no list.</summary>
    public event Action? Cleaned;
    /// <summary>Whether the connection processes are kept from the program's memory, and from the files of the list.</summary>
    public static bool ProcessProtected { get; set; } = true;
    private bool _filesProtected = true;
    /// <summary>One quiet sentence when something cannot be protected from the connection processes, else null.</summary>
    public string? Exposed => LabelRule.Notice(_filesProtected, ProcessProtected);
    public Search Search => _search ??= new Search(Now);
    public event Action? Changed;

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastRemote");

    public static HostBook Open()
    {
        if (!OperatingSystem.IsWindows()) return new HostBook(new Inventory());
        // Before the first file is made, so that each has the label from the start.
        var isProtected = Protect();
        var store = new Store(Folder, new WindowsProtection());
        var book = Read(store);
        // Reading can have made the lock file.
        book._filesProtected = isProtected & Labels.ProtectFolder(Folder);
        return book;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static bool Protect()
    {
        try { Directory.CreateDirectory(Folder); }
        // Saving says what is wrong with the folder.
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { }
        return Labels.ProtectFolder(Folder);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static HostBook Read(Store store)
    {
        try
        {
            var (list, trust) = store.Load();
            if (trust == Trust.Locked) ErrorLog.Error(Stage.HostsKeyLocked, 0);
            if (trust == Trust.NoKey) ErrorLog.Error(Stage.HostsKeyMissing, 0);
            // Without a store nothing is written, as when the list cannot be read.
            return trust switch
            {
                Trust.Locked => new HostBook(list) { Problem = Store.KeyCannotBeOpened + "資料夾：" + Folder },
                Trust.NoKey => new HostBook(list) { Problem = Store.KeyIsMissing + "資料夾：" + Folder, _withoutKey = store },
                _ => new HostBook(list, store) { _fromBackup = store.UsedBackup },
            };
        }
        catch (IOException problem) when (problem.Message == Store.BusyAtStart) { return new HostBook(new Inventory()) { Problem = problem.Message }; }
        catch (Exception problem) when (problem is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            ErrorLog.Error(Stage.ReadHosts, problem);
            return new HostBook(new Inventory()) { Problem = Store.WhyNotRead(problem, Folder) };
        }
    }

    /// <summary>After the person has said so: the files are kept as they are, and the list can be changed again.</summary>
    public void GoOnWithoutKey()
    {
        if (_withoutKey is not { } store) return;
        (Now, var trust) = store.Load(goOnWithoutKey: true);
        _search = null;
        (_withoutKey, _fromBackup) = (null, store.UsedBackup);
        if (trust == Trust.Locked) Problem = Store.KeyCannotBeOpened + "資料夾：" + Folder;
        else (_store, Problem) = (store, null);
        Changed?.Invoke();
    }

    /// <summary>A change that can be taken back, under the name the person is told.</summary>
    public void Step(string name, Func<Inventory, Inventory> change)
    {
        var before = Now;
        Change(change);
        if (!ReferenceEquals(before, Now)) Undo.Remember(before, Now, name);
    }

    public Undo Undo { get; } = new();

    public void Change(Func<Inventory, Inventory> change)
    {
        var next = change(Now);
        if (ReferenceEquals(next, Now)) return;
        Write(next.WithoutNewSharing(Now).WithoutStaleApprovals());
    }

    /// <summary>What taking the last step back would give, and how many hosts and groups would share less than before it.</summary>
    public (Inventory List, IReadOnlyList<string> Held, UndoLoss Lost) TakenBack()
    {
        var step = Undo.Last!.Value;
        var list = Undo.Peek(Now, out var lost).TakenBack(step.Before, step.After, Now, out var held);
        return (list, held, lost);
    }

    /// <summary>
    /// Takes the last step back. This does not go through the rule for moves in <see cref="Change"/>, which would keep a
    /// host that goes back from sharing what it did; <see cref="Inventory.TakenBack"/> sees to sharing instead.
    /// </summary>
    public void TakeBack()
    {
        if (!Undo.Can) return;
        var list = TakenBack().List;
        Undo.Back(Now, _ => Write(list.WithoutStaleApprovals()));
    }

    private void Write(Inventory next)
    {
        // The old state stays when the file cannot be written.
        // Once the file has the new list, this does not throw, so the old state is never written back over it.
        _leftover.Saved(_store?.Save(next) != false);
        if (_store is not null && OperatingSystem.IsWindows()) _filesProtected = Labels.ProtectFolder(Folder);
        if (OperatingSystem.IsWindows())
            foreach (var (host, fingerprint) in next.CertificatesGoneSince(Now)) ControlRecord.Forget(host, fingerprint);
        Now = next;
        _search = null;
        Changed?.Invoke();
    }

    /// <summary>Tries to take removed passwords out of old files. Writes nothing when there are none.</summary>
    public void Clean()
    {
        if (_store is null) return;
        _leftover.Tried(_store.Clean(Now));
        // A backup that was written again is labelled as after a save.
        if (OperatingSystem.IsWindows()) _filesProtected = Labels.ProtectFolder(Folder);
        Cleaned?.Invoke();
    }

    public void Put(Host host) => Change(i => i with { Hosts = Replace(i.Hosts, host, h => h.Id == host.Id) });
    public void Put(Group group) => Change(i => i with { Groups = Replace(i.Groups, group, g => g.Id == group.Id) });
    public void Put(Account account) => Change(i => i with { Accounts = Replace(i.Accounts, account, a => a.Id == account.Id) });
    public void Remove(Host host) => Change(i => i with { Hosts = [.. i.Hosts.Where(h => h.Id != host.Id)] });

    /// <summary>What was in the group moves to the group around it.</summary>
    public void Remove(Group group) => Change(i => i.WithoutGroup(group.Id));

    public void Remove(Account account) => Change(i => i with
    {
        Accounts = [.. i.Accounts.Where(a => a.Id != account.Id)],
        Groups = [.. i.Groups.Select(g => g.Account == account.Id ? g with { Account = null } : g)],
        Hosts = [.. i.Hosts.Select(h => h.Account == account.Id ? h with { Account = null } : h)],
    });

    private static IReadOnlyList<T> Replace<T>(IReadOnlyList<T> list, T item, Func<T, bool> same)
    {
        var result = list.ToList();
        var at = result.FindIndex(x => same(x));
        if (at < 0) result.Add(item);
        else result[at] = item;
        return result;
    }
}

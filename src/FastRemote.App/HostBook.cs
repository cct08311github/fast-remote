using FastRemote.Core;

namespace FastRemote.App;

/// <summary>The hosts, groups and accounts while the program runs. Every change is written at once.</summary>
internal sealed class HostBook
{
    private readonly Store? _store;
    private Search? _search;
    private readonly Leftover _leftover = new();

    public HostBook(Inventory now, Store? store = null) => (Now, _store) = (now, store);

    public Inventory Now { get; private set; }
    /// <summary>Set when the file could not be read. The program then writes nothing, so nothing can be lost.</summary>
    public string? Problem { get; private init; }
    /// <summary>Something to tell about an old file, after the list was written.</summary>
    public string? Notice => _leftover.IsLeft ? "主機清單已儲存，但有一份舊檔可能還留著先前的密碼（已加密），目前無法刪除。FastRemote 會再試，下次儲存和啟動時也會。資料夾：" + Folder : null;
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
    private static bool Protect()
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
            // Without a store nothing is written, as when the list cannot be read.
            return trust == Trust.Locked ? new HostBook(list) { Problem = Store.KeyCannotBeOpened + "資料夾：" + Folder } : new HostBook(list, store);
        }
        catch (IOException problem) when (problem.Message == Store.BusyAtStart) { return new HostBook(new Inventory()) { Problem = problem.Message }; }
        catch (Exception problem) when (problem is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return new HostBook(new Inventory()) { Problem = "主機清單無法讀取，這次的變更不會儲存。清單檔在：" + Folder };
        }
    }

    public void Change(Func<Inventory, Inventory> change)
    {
        var next = change(Now);
        if (ReferenceEquals(next, Now)) return;
        // The old state stays when the file cannot be written.
        // Once the file has the new list, this does not throw, so the old state is never written back over it.
        _leftover.Saved(_store?.Save(next) != false);
        if (_store is not null && OperatingSystem.IsWindows()) _filesProtected = Labels.ProtectFolder(Folder);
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
    public void Remove(Group group) => Change(i => i with
    {
        Groups = [.. i.Groups.Where(g => g.Id != group.Id).Select(g => g.Parent == group.Id ? g with { Parent = group.Parent } : g)],
        Hosts = [.. i.Hosts.Select(h => h.Group == group.Id ? h with { Group = group.Parent } : h)],
    });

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

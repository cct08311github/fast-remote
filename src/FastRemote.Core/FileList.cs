using System.Globalization;

namespace FastRemote.Core;

public enum EntryKind { Folder, File, Link, Other }

public enum FileColumn { Name, Size, Time }

/// <summary>One line of a pane of files, here or on a server.</summary>
public sealed record FileEntry(string Name, string Path, EntryKind Kind, long Size, DateTime Modified)
{
    /// <summary>False for a name of a server that cannot be said back to it.</summary>
    public bool IsUsable { get; init; } = true;
    /// <summary>What the server said, for what is done there. Null for a file of this computer.</summary>
    public RemoteItem? Remote { get; init; }
    public string Shown => FileNames.Shown(Name);
    // A list finds a typed name by this.
    public override string ToString() => Shown;
}

/// <summary>What a folder held when it was read.</summary>
public sealed record FolderList(string Folder, IReadOnlyList<FileEntry> Items, int Hidden, bool IsCut);

/// <summary>The lists of the two panes: reading, sorting, and what is said about them.</summary>
public static class FileList
{
    internal const int MostListed = 50_000;
    private static readonly string[] Units = ["KB", "MB", "GB", "TB"];

    /// <summary>Folders first whatever the column and the direction. Equal sizes and times are in the order of the names, in either direction.</summary>
    public static FileEntry[] Sort(IEnumerable<FileEntry> items, FileColumn column, bool descending)
    {
        var sorted = items.ToArray();
        var turn = descending ? -1 : 1;
        Array.Sort(sorted, (one, other) =>
        {
            if ((one.Kind == EntryKind.Folder) != (other.Kind == EntryKind.Folder)) return one.Kind == EntryKind.Folder ? -1 : 1;
            var by = column switch { FileColumn.Size => one.Size.CompareTo(other.Size), FileColumn.Time => one.Modified.CompareTo(other.Modified), _ => 0 };
            if (by != 0) return by * turn;
            by = StringComparer.OrdinalIgnoreCase.Compare(one.Name, other.Name);
            if (by == 0) by = string.CompareOrdinal(one.Name, other.Name);
            return column == FileColumn.Name ? by * turn : by;
        });
        return sorted;
    }

    /// <summary>Takes as long as the disk or the share takes, so never on the thread of a window.</summary>
    /// <exception cref="IOException">Also when there is no such folder.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder may not be read.</exception>
    public static FolderList ReadLocal(string folder, CancellationToken stop)
    {
        if (OperatingSystem.IsWindows() && FileNames.AnyLosesItsEnd(folder))
            throw new PlanRefused("資料夾名稱結尾有點或空白，Windows 可能開啟另一個資料夾。");
        var items = new List<FileEntry>();
        var cut = false;
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
        {
            stop.ThrowIfCancellationRequested();
            if (items.Count >= MostListed) { cut = true; break; }
            // A cloud file is a reparse point too, but no link.
            var kind = entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && entry.LinkTarget is not null ? EntryKind.Link : entry is DirectoryInfo ? EntryKind.Folder : EntryKind.File;
            items.Add(new(entry.Name, entry.FullName, kind, kind == EntryKind.File && entry is FileInfo file ? file.Length : 0, entry.LastWriteTimeUtc));
        }
        return new(folder, items, 0, cut);
    }

    public static FolderList From(RemoteList list) => new(list.Path, [.. list.Items.Select(item => new FileEntry(item.Name, item.Path,
        item.Kind switch { RemoteKind.Folder => EntryKind.Folder, RemoteKind.File => EntryKind.File, RemoteKind.Link => EntryKind.Link, _ => EntryKind.Other },
        item.Size, item.Modified)
    {
        IsUsable = item.IsUsable && RemotePath.IsName(item.Name), Remote = item,
    })], list.Hidden, list.IsCut);

    /// <summary>What is said under a list that is not the whole folder, or null.</summary>
    public static string? Missing(FolderList list)
    {
        var parts = new List<string>();
        if (list.IsCut) parts.Add($"項目太多，只顯示前 {list.Items.Count:N0} 個");
        if (list.Hidden > 0) parts.Add($"{list.Hidden} 個項目的名稱無法使用，沒有列出");
        return parts.Count == 0 ? null : string.Join("；", parts);
    }

    /// <summary>Said after a transfer that could not remove its unfinished files, which are where it was writing to.</summary>
    public static string LeftUnfinished(Direction direction) => $"。{(direction == Direction.Download ? "這台電腦" : "主機")}上可能留下未完成的暫存檔（.part）";

    /// <summary>
    /// Whether a server says that less than 1 MB is free for new content. False when it says nothing that can be used:
    /// some file systems give 0 for the size of their blocks or for their number.
    /// </summary>
    public static bool IsFullDisk(ulong blockSize, ulong blocks, ulong available) =>
        blockSize != 0 && blocks != 0 && (double)available * blockSize < 1024 * 1024;

    public static string Size(long bytes)
    {
        if (bytes < 1000) return $"{Math.Max(0, bytes)} B";
        double value = bytes;
        var unit = -1;
        do
        {
            value /= 1024;
            unit++;
        }
        while (value >= 999.5 && unit < 3);
        return value.ToString(value < 99.95 ? "0.#" : "0", CultureInfo.InvariantCulture) + " " + Units[unit];
    }

    /// <summary>In the time of this computer. A server can name any time, also one that no calendar has here.</summary>
    public static string Time(DateTime utc) => utc.Year is < 1971 or > 9000 ? "" : utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>What the person typed into the path box of this computer, or null when it is no path.</summary>
    public static string? LocalTyped(string typed, string current, string home)
    {
        var text = typed.Trim();
        if (text.Length == 0 || text.Contains('\0')) return null;
        if (OperatingSystem.IsWindows() && FileNames.AnyLosesItsEnd(typed)) return null;
        if (text == "~" || text.StartsWith("~/", StringComparison.Ordinal) || text.StartsWith("~" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            text = Path.Join(home, text[1..]);
        // "C:" alone would be the folder that the program was last in on that drive.
        if (OperatingSystem.IsWindows() && text is [_, ':']) text += Path.DirectorySeparatorChar;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(text, current)); }
        catch (Exception problem) when (problem is ArgumentException or PathTooLongException or NotSupportedException) { return null; }
    }

    /// <summary>The same for the path box of a server. The server itself makes "." and ".." what they stand for.</summary>
    public static string? RemoteTyped(string typed, string current, string home)
    {
        var text = typed.Trim();
        if (text.Length == 0) return null;
        if (text == "~") return home;
        text = text.StartsWith("~/", StringComparison.Ordinal) ? RemotePath.Join(home, text[2..]) : text.StartsWith('/') ? text : RemotePath.Join(current, text);
        var end = text.TrimEnd('/');
        text = end.Length == 0 ? "/" : end;
        return RemotePath.IsSayable(text) ? text : null;
    }

    /// <summary>
    /// How many folders and files of this computer a delete takes away, for the question. A link counts as itself and is
    /// not gone into. Null when there are more than <paramref name="most"/>.
    /// </summary>
    public static WorkCount? CountLocal(IReadOnlyList<string> paths, CancellationToken stop, int most = TransferPlan.MostEntries) =>
        CountLocal(paths, stop, most, folder => folder.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }));

    internal static WorkCount? CountLocal(IReadOnlyList<string> paths, CancellationToken stop, int most, Func<DirectoryInfo, IEnumerable<FileSystemInfo>> inside)
    {
        var (folders, files) = (0, 0);
        var left = new Stack<FileSystemInfo>(paths.Select(path => Directory.Exists(path) ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path)));
        while (left.TryPop(out var entry))
        {
            stop.ThrowIfCancellationRequested();
            if (entry is DirectoryInfo folder && folder.LinkTarget is null)
            {
                folders++;
                // A folder can hold any number, so both are looked at while it is read, not after.
                foreach (var child in inside(folder))
                {
                    stop.ThrowIfCancellationRequested();
                    left.Push(child);
                    if (folders + files + left.Count > most) return null;
                }
            }
            else files++;
            if (folders + files + left.Count > most) return null;
        }
        return new(folders, files);
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FastRemote.Core;

/// <summary>Encrypts for the signed-in Windows user. The tests bring one of their own.</summary>
public interface IProtection
{
    byte[] Protect(byte[] data, string purpose);
    byte[] Open(byte[] secret, string purpose);
}

public enum Trust
{
    /// <summary>The file is as this program wrote it.</summary>
    Intact,
    /// <summary>
    /// Somebody or something else wrote it. An address may have been changed to catch a password, so the passwords and the
    /// accepted servers in it are not used until the person has looked.
    /// </summary>
    Changed,
    /// <summary>The key cannot be opened just now. The list is shown as a changed one is, and nothing is written.</summary>
    Locked,
    /// <summary>
    /// There is no key file, so nothing can tell whether the list is as it was written. Nothing is written until the person
    /// says to go on, and then the files are kept as they are first.
    /// </summary>
    NoKey,
}

/// <summary>What became of cleaning the old files.</summary>
public enum Cleaning
{
    /// <summary>No old file that can be told of has a password that the list does not have.</summary>
    Done,
    /// <summary>Something is left, or an old file cannot be read now.</summary>
    Left,
    /// <summary>Not looked at: the file is not the one that this store knows as its own, or another window has the lock.</summary>
    NotLooked,
}

/// <summary>A newer FastRemote wrote the file. Nothing is read from it and nothing is written over it.</summary>
public sealed class NewerVersionException() : IOException("這份清單是較新版本的 FastRemote 建立的，請改用較新的版本開啟。清單沒有被更改。");

/// <summary>The files of the list are gone from a folder that has been upgraded.</summary>
public sealed class ListMissingException() : IOException("找不到主機清單檔（hosts2.json 和它的備份）。這個資料夾已經升級過，所以不會改讀舊版的 hosts.json。請把清單檔放回來；如果確定要從舊版清單重新開始（升級後的修改不在裡面），請刪除 hosts2.mark 後重新啟動。");

/// <summary>
/// The file with the hosts, hosts2.json. Its first line says the format and has a signature, made with a key that only the
/// same Windows user can open. It is written next to the old one and then put in its place, and there is a backup. The files
/// of version 0.1, hosts.json and its backup, are read while there is no file of format 2. They stay for the old program,
/// and are only written to take out passwords that have been removed since. Once a list of format 2 has been written,
/// hosts2.mark says so, and the old files are not read as the list again.
/// </summary>
public sealed partial class Store(string folder, IProtection protection)
{
    public const string KeyCannotBeOpened = "Windows 目前無法解開金鑰檔，已儲存的密碼暫時停用，清單也暫時不能修改；原有資料都保留著。請重新登入 Windows 後再開啟 FastRemote。如果仍然不行，請把資料夾裡的 file.key 改名後再開啟，之後需要重新輸入密碼。";
    public const string BusyAtStart = "另一個 FastRemote 正在讀寫主機清單，這次沒有讀到清單，也不會儲存任何變更。請重新啟動 FastRemote。";
    private const string KeyPurpose = "FastRemote file key";
    public const string KeyIsMissing = "找不到金鑰檔（file.key），無法確認清單有沒有被改過，所以目前不寫入任何資料。請把金鑰檔放回來後重新啟動。如果放不回來，可以選擇繼續使用：原來的清單檔會先另存一份，之後需要重新確認主機位址、重新輸入密碼。";
    public const string FromBackup = "主機清單檔讀不出來，這次改用備份，最後一次的修改可能不見了。請確認清單內容。";
    private const string WrittenElsewhere = "清單已被另一個 FastRemote 視窗更新，這次的變更沒有儲存。請重新啟動 FastRemote 後再改一次。";
    private const string Busy = "另一個 FastRemote 正在讀寫主機清單，這次沒有寫入任何資料。請稍後再試一次。";
    private const string NoLock = "無法使用主機清單資料夾裡的 hosts.lock，這次沒有寫入任何資料。請確認它是一般檔案，而且目前的使用者可以讀取它、也可以在資料夾裡建立檔案。";
    // Two seconds in all.
    private const int LockTries = 80, LockWait = 25;
    private const int LargestFile = 32 * 1024 * 1024;
    private const int SignatureLength = 64, MostBroken = 3;
    private static ReadOnlySpan<byte> Start => "FastRemote 2 "u8;
    private static ReadOnlySpan<byte> OldStart => "FastRemote 1 "u8;
    private static int HeadLength => Start.Length + SignatureLength + 1;
    internal string FilePath => Path.Combine(folder, "hosts2.json");
    private string BackupPath => Path.Combine(folder, "hosts2.backup.json");
    private string MarkPath => Path.Combine(folder, "hosts2.mark");
    private string OldPath => Path.Combine(folder, "hosts.json");
    private string OldBackupPath => Path.Combine(folder, "hosts.backup.json");
    private string KeyPath => Path.Combine(folder, "file.key");

    /// <summary>For the tests: called before each step that changes a file, so that any one of them can be made to fail.</summary>
    internal Action<string>? BeforeStep { get; set; }

    /// <summary>Tests can also fail the listing after a successful save.</summary>
    internal Func<string, string, string[]> ListFiles { get; set; } = Directory.GetFiles;

    /// <summary>Waits between two tries. The tests bring one that does not take time.</summary>
    internal Action<int> Wait { get; set; } = Thread.Sleep;

    // A virus scanner holds a file for a moment now and then. All the waits for one file come to half a second.
    private static ReadOnlySpan<int> Waits => [20, 40, 80, 160, 200];

    // What the file held when this store last read or wrote it: "" for no file, null before the first look.
    private string? _last;

    private static string Print(byte[]? bytes) => bytes is null ? "" : Convert.ToHexString(SHA256.HashData(bytes));

    // Set when the list was loaded in a way that does not allow writing it.
    private string? _readOnly;
    // Set when the last load found no list of format 2 and no mark: what another window has made since is not this one's.
    private bool _wasOld;
    // With that: what hosts.json of version 0.1 held. The old program can still be running, and what it saves until the first
    // save here would not be in the new list.
    private string? _oldSeen;

    /// <summary>Whether the last <see cref="Load"/> had to use a backup, which can be one change older.</summary>
    public bool UsedBackup { get; private set; }

    /// <param name="goOnWithoutKey">The person was told that there is no key file and wants to go on.</param>
    public (Inventory Inventory, Trust Trust) Load(bool goOnWithoutKey = false)
    {
        (_readOnly, UsedBackup) = (null, false);
        var isBusy = false;
        using var alone = Directory.Exists(folder) ? LockToRead(out isBusy) : null;
        // Also when only the backup is newer: the next change would write over it. Before anything is removed.
        RefuseNewer();
        if (alone is not null) RemoveFresh();
        var main = BytesOf(FilePath);
        _last = Print(main);
        var isNew = main is not null || File.Exists(BackupPath);
        var isUpgraded = isNew || File.Exists(MarkPath);
        _wasOld = !isUpgraded;
        var first = isUpgraded ? main : BytesOf(OldPath);
        if (_wasOld) _oldSeen = Print(first);
        // Whoever has the lock puts a new file in its place in one step, so one that this program signed is whole. Anything
        // else needs the lock: the file may be about to be written for the first time.
        if (isBusy) return first is not null && Read(first) is (var own, Trust.Intact) ? (own.WithoutStaleApprovals(), Trust.Intact) : throw new IOException(BusyAtStart);
        // Never back to the old files by itself: they may be far behind, with passwords that have been removed since.
        if (isUpgraded && !isNew) throw new ListMissingException();
        var second = isUpgraded ? BackupPath : OldBackupPath;
        if (first is null && !File.Exists(second)) return (new Inventory(), Trust.Intact);
        // A power cut can leave a broken file behind. A file that only cannot be read just now, because another program holds
        // it, is an error instead: with the backup in use, the next change would write over the newest one.
        var found = Read(first);
        if (found is null && (found = Read(BytesOf(second))) is not null) UsedBackup = true;
        var (list, trust) = found ?? throw new InvalidDataException("The list of hosts cannot be read, and neither can its backup.");
        // An old approval that does not fit the host any more would count again when the account is switched back.
        list = list.WithoutStaleApprovals();
        if (!File.Exists(KeyPath))
        {
            _readOnly = KeyIsMissing;
            if (!goOnWithoutKey) return (list, Trust.NoKey);
            KeepOriginals();
            _readOnly = null;
        }
        // Not "changed by somebody" when it is only that the signature cannot be checked.
        else if (trust == Trust.Changed && OpenKey(ReadAll(KeyPath)) is null)
        {
            _readOnly = KeyCannotBeOpened;
            return (list, Trust.Locked);
        }
        return (list, trust);
    }

    /// <summary>A copy of each file of the list, which nothing here writes over or deletes.</summary>
    private void KeepOriginals()
    {
        var time = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var kept = Directory.GetFiles(folder, "hosts2.nokey-*.json");
        foreach (var path in new[] { FilePath, BackupPath, OldPath, OldBackupPath })
        {
            // A file too big to parse is not an empty original. If a full copy cannot be made, stay read-only.
            if (BytesOf(path, forCopy: true) is not { } bytes) continue;
            if (kept.Any(p => TryBytes(p, forCopy: true) is { } copy && copy.AsSpan().SequenceEqual(bytes))) continue;
            var name = $"hosts2.nokey-{time}-{Guid.NewGuid():N}-{Path.GetFileName(path)}";
            Replace(Path.Combine(folder, name), bytes, overwrite: false);
        }
    }

    /// <summary>What the person is told when <see cref="Load"/> fails.</summary>
    public static string WhyNotRead(Exception problem, string folder) =>
        problem is NewerVersionException ? problem.Message
        : problem is ListMissingException ? problem.Message + "資料夾：" + folder
        : "主機清單無法讀取，這次的變更不會儲存。清單檔在：" + folder;

    /// <summary>Null for a file that is not there or cannot be used.</summary>
    private (Inventory, Trust)? Read(byte[]? bytes)
    {
        if (bytes is null || Parse(bytes) is not { } inventory) return null;
        // Names are read and approved by the person, so nothing that cannot be seen stays in them.
        inventory = WithCleanNames(inventory);
        // The signature is checked on the bytes as they are. The next save writes the merged list.
        return IsOurs(bytes) ? (inventory.WithoutRepeatedServers(), Trust.Intact) : (Doubt(inventory), Trust.Changed);
    }

    private bool IsOurs(byte[] bytes) => IsHeaded(bytes) && IsSigned(bytes.AsSpan(Start.Length, SignatureLength), bytes.AsSpan(HeadLength));

    private static bool IsHeaded(ReadOnlySpan<byte> bytes) => (bytes.StartsWith(Start) || bytes.StartsWith(OldStart)) && bytes.Length > HeadLength && bytes[HeadLength - 1] == '\n';

    /// <summary>The list in the file, whoever signed it, or null when there is no whole one in it.</summary>
    private static Inventory? Parse(byte[] bytes)
    {
        try
        {
            var inventory = JsonSerializer.Deserialize(bytes.AsSpan(IsHeaded(bytes) ? HeadLength : 0), InventoryJson.Default.Inventory);
            return inventory is not null && IsWhole(inventory) ? inventory : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Null for a missing file. Only the reader may treat an oversized file as a broken list.</summary>
    private byte[]? BytesOf(string path, bool forCopy = false)
    {
        try
        {
            if (!forCopy) return new FileInfo(path).Length > LargestFile ? [] : ReadAll(path);
            byte[] bytes = [];
            Patiently(() =>
            {
                using var file = File.OpenRead(path);
                var length = file.Length;
                if (length > LargestFile) throw new IOException("主機清單或備份超過 32 MiB，無法完整另存原檔。清單仍為唯讀。");
                bytes = new byte[(int)length];
                file.ReadExactly(bytes);
                if (file.ReadByte() != -1) throw new IOException(WrittenElsewhere);
            }, IsHeld);
            return bytes;
        }
        catch (Exception problem) when (problem is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    /// <summary>
    /// Takes out everything that decides where a password goes: the passwords, the addresses that were approved for them, the
    /// SSH servers that were accepted, and the key files. Also the saved commands, which would run on servers, and every option that shares something with a server, in all three
    /// layers, and the clipboard is turned off.
    /// </summary>
    private static Inventory Doubt(Inventory inventory) => inventory with
    {
        Accounts = [.. inventory.Accounts.Select(a => a with { Secret = null })], Servers = [], Snippets = [],
        Hosts = [.. inventory.Hosts.Select(h => h with { Allowed = null, KeyFile = null, Options = h.Options?.WithoutSharing() })],
        Groups = [.. inventory.Groups.Select(g => g with { Options = g.Options?.WithoutSharing() })],
        Defaults = (inventory.Defaults?.WithoutSharing() ?? new HostOptions()) with { Clipboard = false }, Doubted = true,
    };

    /// <summary>A name that holds nothing else gives way to the address. The same list when there is nothing to take out.</summary>
    private static Inventory WithCleanNames(Inventory inventory)
    {
        static string Name(Host host) => Core.Clean.Text(host.Name) is { Length: > 0 } name ? name : Core.Clean.Text(host.Address);
        static string Display(string text, string fallback) => Core.Clean.Text(text, text.Length) is { Length: > 0 } shown ? shown : fallback;
        var result = inventory;
        if (inventory.Hosts.Any(h => Name(h) != h.Name))
            result = result with { Hosts = [.. inventory.Hosts.Select(h => h with { Name = Name(h) })] };
        if (inventory.Groups.Any(g => Display(g.Name, "未命名群組") != g.Name))
            result = result with { Groups = [.. inventory.Groups.Select(g => g with { Name = Display(g.Name, "未命名群組") })] };
        if (inventory.Accounts.Any(a => Display(a.Name, "未命名帳號") != a.Name))
            result = result with { Accounts = [.. inventory.Accounts.Select(a => a with { Name = Display(a.Name, "未命名帳號") })] };
        if (inventory.SmartGroups.Any(g => Display(g.Name, "未命名群組") != g.Name))
            result = result with { SmartGroups = [.. inventory.SmartGroups.Select(g => g with { Name = Display(g.Name, "未命名群組") })] };
        return result;
    }

    // JSON can put null where the program never does.
    private static bool IsWhole(Inventory i) =>
        i.Hosts is not null && i.Groups is not null && i.Accounts is not null && i.Servers is not null
        && i.Hosts.All(h => h is { Name: not null, Address: not null, Note: not null } && Enum.IsDefined(h.Protocol))
        && i.Groups.All(g => g is { Name: not null } && Enum.IsDefined(g.Place))
        && i.Accounts.All(a => a is { Name: not null, User: not null, Domain: not null } && Enum.IsDefined(a.Protocol))
        && i.SmartGroups.All(g => g is { Name: not null } && (g.Protocol is not { } p || Enum.IsDefined(p)) && (g.Place is not { } place || Enum.IsDefined(place)))
        && i.Snippets.All(s => s is { Name: not null, Text: not null })
        && i.Servers.All(s => s is { Host: not null, Kind: not null, Fingerprint: not null });

    private bool IsSigned(ReadOnlySpan<byte> signature, ReadOnlySpan<byte> json)
    {
        try
        {
            var key = protection.Open(ReadAll(KeyPath), KeyPurpose);
            try { return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Convert.ToHexString(HMACSHA256.HashData(key, json))), signature); }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        catch (Exception problem) when (problem is FileNotFoundException or DirectoryNotFoundException or CryptographicException or System.ComponentModel.Win32Exception) { return false; }
    }

    /// <summary>
    /// Writes the list. A password that an old file has and the new list does not have, because it was changed, deleted or
    /// taken out of a changed file, does not stay in the backup, in a kept file or in the files of version 0.1.
    /// </summary>
    /// <returns>False when the new list is written, but the backup or an old file with such a password could not be replaced or
    /// deleted. <see cref="Clean"/> and the next save try again.</returns>
    public bool Save(Inventory inventory)
    {
        if (_readOnly is not null) throw new IOException(_readOnly);
        var json = JsonSerializer.SerializeToUtf8Bytes(inventory, InventoryJson.Default.Inventory);
        // A larger file would never be read again.
        if (HeadLength + json.Length > LargestFile) throw new IOException("The list of hosts is too large to be saved.");
        Directory.CreateDirectory(folder);
        using var alone = Lock();
        RefuseNewer();
        // Before anything is written or removed.
        RefuseOldChanged();
        var clean = RemoveFresh();
        // Looked at first: when a file is there and cannot be read now, this fails and nothing has changed.
        var before = BytesOf(FilePath);
        var backup = BytesOf(BackupPath);
        // A list that this program signed and this store has not seen was written by another window since. Writing the
        // older list over it would lose what was done there, and could bring a removed password back.
        var ours = before is not null && IsOurs(before);
        if (ours && _last is not null && Print(before) != _last || _wasOld && before is null && (File.Exists(MarkPath) || backup is not null))
            throw new IOException(WrittenElsewhere);
        var seen = Print(before);
        var bytes = Signed(json);
        var held = Held(inventory);
        var main = before is null ? null : Parse(before);
        var spare = backup is null ? null : Parse(backup);
        var broken = Kept();
        var forget = HasForgotten(before, main, held) || HasForgotten(backup, spare, held) || broken.Any(b => HasForgotten(b.Bytes, b.List, held));
        // A file that somebody else changed, or that is broken, is kept aside and never goes over the backup.
        if (before is not null && !ours)
        {
            if (!forget) KeepFile();
            // With something to forget, only what can be read is kept, and only without those passwords.
            else if (main is not null) KeepStripped(main, held);
        }
        // The new backup is the list from before this change. With a password to forget it is the new list, and after a file
        // that somebody else changed it stays as it is, without such a password.
        var keep = ours ? (forget ? bytes : before!)
            : spare is null || !IsOurs(backup!) ? bytes
            : !HasForgotten(backup, spare, held) ? backup!
            : main is null ? bytes : Signed(spare, held);

        // The file is written first, so that a cut at any step leaves one whole list. Once more, for whoever writes without
        // the lock, it is looked at right before the new one takes its place.
        Replace(FilePath, bytes, () =>
        {
            if (Print(BytesOf(FilePath)) != seen) throw new IOException(WrittenElsewhere);
            // 0.1.2 takes the same lock to write its list, so it cannot write between this look and the end of the
            // cleaning below. 0.1.1 and older take none: what such a one writes in that short time is not seen. That limit is
            // accepted, as a program that does not know the new files cannot be made to write its own ones in step with them.
            RefuseOldChanged();
        });
        (_last, _wasOld) = (Print(bytes), false);

        // From here on nothing is thrown: the new list is in the file, and the caller must not go back to the old one.
        var all = Possible(() => Replace(BackupPath, keep));
        // Also after the upgrade, or the first save: from now on the old files are not the list any more. One that cannot be
        // written now is written by a later save.
        if (!File.Exists(MarkPath)) Possible(() => Replace(MarkPath, "FastRemote 2\n"u8.ToArray()));
        all &= CleanOld(held);
        if (forget) all &= Forget(broken, held);
        // What cannot be read now may have a removed password, so it is not clean yet.
        return all && clean && broken.All(b => b.Bytes is not null || !File.Exists(b.Path));
    }

    /// <summary>
    /// Before the first save of an upgrade: throws when the old program has written its list since it was read. Every save of
    /// it writes hosts.json, so the backup says nothing more. A file that cannot be read now throws as well.
    /// </summary>
    private void RefuseOldChanged()
    {
        if (_wasOld && Print(BytesOf(OldPath)) != _oldSeen) throw new IOException(WrittenElsewhere);
    }

    /// <summary>
    /// Does only the cleaning of <see cref="Save"/>, for a list that is saved already: after an old file could not be replaced
    /// or deleted, and after a stop between the file and its backup. The file itself is never written, and nothing at all
    /// is when no old file has a password that is not held any more.
    /// </summary>
    public Cleaning Clean(Inventory inventory)
    {
        if (!Directory.Exists(folder)) return Cleaning.Done;
        FileStream alone;
        try { alone = Lock(); }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { return Cleaning.NotLooked; }
        using (alone)
        {
            try
            {
                var main = BytesOf(FilePath);
                var backup = BytesOf(BackupPath);
                // Only the file that this program signed, as this store knows it, says which passwords are still held.
                // Without the file nothing is known to be held, and every kept password would look removed.
                if (_readOnly is not null || main is null || !IsOurs(main) || _last is not null && Print(main) != _last) return Cleaning.NotLooked;
                var broken = Kept();
                // A newer version wrote one of them: what is in it cannot be told, so it is neither written over nor deleted.
                RefuseNewer();
                if (broken.Any(b => b.Bytes is not null && IsNewer(b.Bytes))) return Cleaning.NotLooked;
                var clean = RemoveFresh();
                var held = Held(inventory);
                var spare = backup is null ? null : Parse(backup);
                // Our own backup stays the list that it is, only without the old passwords.
                if (HasForgotten(backup, spare, held))
                {
                    var keep = spare is not null && IsOurs(backup!) ? Signed(spare, held) : main;
                    clean &= Possible(() => Replace(BackupPath, keep));
                }
                clean &= CleanOld(held);
                if (broken.Any(b => HasForgotten(b.Bytes, b.List, held))) clean &= Forget(broken, held);
                // One that cannot be read now may have such a password.
                return clean && broken.All(b => b.Bytes is not null) ? Cleaning.Done : Cleaning.Left;
            }
            catch (NewerVersionException) { return Cleaning.NotLooked; }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { return Cleaning.Left; }
        }
    }

    /// <summary>
    /// Takes removed passwords out of the files of version 0.1, so that the old program can still use them: one that it signed
    /// stays signed, one that somebody changed stays a changed one, and one that is no list is deleted. False when it could not
    /// be done, or a file cannot be read now.
    /// </summary>
    private bool CleanOld(HashSet<string> held)
    {
        string[] broken = [];
        var all = Possible(() => broken = BrokenFiles("hosts"));
        foreach (var path in new[] { OldPath, OldBackupPath }.Concat(broken))
        {
            if (!File.Exists(path)) continue;
            if (TryBytes(path) is not { } bytes) { all = false; continue; }
            var list = Parse(bytes);
            if (!HasForgotten(bytes, list, held)) continue;
            all &= Possible(() =>
            {
                if (list is null) Delete(path);
                else if (IsOurs(bytes)) Replace(path, Signed(JsonSerializer.SerializeToUtf8Bytes(Without(list, held), InventoryJson.Default.Inventory), OldStart));
                else Replace(path, JsonSerializer.SerializeToUtf8Bytes(Without(list, held), InventoryJson.Default.Inventory));
            });
        }
        return all;
    }

    private static HashSet<string> Held(Inventory inventory) => [.. inventory.Accounts.Where(a => a.Secret is not null).Select(a => Convert.ToBase64String(a.Secret!))];

    /// <summary>
    /// Whether an old file has a saved password that is not held any more. A file that is no list can still have one in it,
    /// to be read with the eyes, so it is looked for in the text.
    /// </summary>
    private static bool HasForgotten(byte[]? bytes, Inventory? list, HashSet<string> held) =>
        list is null ? ShowsForgotten(bytes, held) : list.Accounts.Any(a => a.Secret is { } secret && !held.Contains(Convert.ToBase64String(secret)));

    private List<(string Path, byte[]? Bytes, Inventory? List)> Kept() =>
        [.. BrokenFiles("hosts2").Select(path => (path, TryBytes(path))).Select(b => (b.path, b.Item2, b.Item2 is null ? null : Parse(b.Item2)))];

    /// <summary>Deletes the kept files that have to go. False when not all of it could be done.</summary>
    private bool Forget(List<(string Path, byte[]? Bytes, Inventory? List)> broken, HashSet<string> held)
    {
        var all = true;
        // What cannot be read as a list may hold anything, and goes too when something is to be forgotten.
        foreach (var (path, bytes, list) in broken)
            if (list is null || HasForgotten(bytes, list, held))
                all &= Possible(() => Delete(path));
        return all;
    }

    private byte[] Signed(Inventory old, HashSet<string> held) =>
        Signed(JsonSerializer.SerializeToUtf8Bytes(Without(old, held), InventoryJson.Default.Inventory));

    /// <summary>
    /// The lock for reading, or none. Without the rights for it the list can still be shown, and saving says what is wrong.
    /// </summary>
    private FileStream? LockToRead(out bool isBusy)
    {
        isBusy = false;
        try { return Lock(); }
        catch (UnauthorizedAccessException) { return null; }
        catch (IOException problem) when (problem.Message == Busy)
        {
            isBusy = true;
            return null;
        }
    }

    /// <summary>
    /// One reader or writer at a time, also from another Windows session of the same user. The lock is a file that is held
    /// open, so it has no name that others can take, and it goes with the process.
    /// </summary>
    private FileStream Lock()
    {
        for (var i = 0; ; i++)
        {
            // Only for reading, so that a file that is marked read-only still serves.
            try { return new FileStream(Path.Combine(folder, "hosts.lock"), FileMode.OpenOrCreate, FileAccess.Read, FileShare.None); }
            catch (UnauthorizedAccessException problem) { throw new UnauthorizedAccessException(NoLock, problem); }
            catch (IOException problem) when (IsHeld(problem))
            {
                if (i == LockTries) throw new IOException(Busy, problem);
                Wait(LockWait);
            }
        }
    }

    /// <summary>
    /// Removes files that were being written when the program was stopped: they can have a password in them that has been
    /// removed since. Only with the lock, so that none of them is being written now. False when one could not be removed.
    /// </summary>
    private bool RemoveFresh()
    {
        var all = true;
        foreach (var path in Directory.GetFiles(folder, "*.new").Where(f => FreshName().IsMatch(Path.GetFileName(f))))
            all &= Possible(() => Delete(path));
        return all;
    }


    private static Inventory Without(Inventory old, HashSet<string> held) => old with
    {
        Accounts = [.. old.Accounts.Select(a => a.Secret is { } secret && !held.Contains(Convert.ToBase64String(secret)) ? a with { Secret = null } : a)],
    };

    private byte[]? TryBytes(string path, bool forCopy = false)
    {
        try { return BytesOf(path, forCopy); }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Whether the text has a saved password that is not held any more. A cut one that starts like a held one is held.</summary>
    private static bool ShowsForgotten(byte[]? bytes, HashSet<string> held)
    {
        if (bytes is null) return false;
        foreach (System.Text.RegularExpressions.Match found in SecretInText().Matches(Encoding.UTF8.GetString(bytes)))
        {
            // The writer spells "+" as an escape; a cut can leave half of one at the end.
            var value = found.Groups[1].Value.Replace("\\u002B", "+", StringComparison.OrdinalIgnoreCase).Split('\\')[0];
            var whole = found.Groups[2].Success;
            if (value.Length > 0 && !(whole ? held.Contains(value) : held.Any(h => h.StartsWith(value, StringComparison.Ordinal)))) return true;
        }
        return false;
    }

    [System.Text.RegularExpressions.GeneratedRegex("\"secret\"\\s*:\\s*\"([^\"\r\n]*)(\")?")]
    private static partial System.Text.RegularExpressions.Regex SecretInText();

    /// <summary>The names that the stores give to kept files, and no others: "hosts2" here, "hosts" in version 0.1.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^hosts2?\.broken-\d{8}-\d{9}-\d{3}\.json(\.new)?$")]
    private static partial System.Text.RegularExpressions.Regex KeptName();

    [System.Text.RegularExpressions.GeneratedRegex(@"^(hosts2?(\.backup)?\.json|hosts2\.mark|file\.key|hosts2?\.broken-\d{8}-\d{9}-\d{3}\.json|hosts2\.nokey-[\w.-]+\.json)(\.[0-9a-f]{32})?\.new$")]
    private static partial System.Text.RegularExpressions.Regex FreshName();

    private void Delete(string path) => Patiently(() =>
    {
        if (!File.Exists(path)) return;
        // A copy takes over the read-only mark of its source, and Windows does not delete a file that has it.
        var marks = File.GetAttributes(path);
        if ((marks & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, marks & ~FileAttributes.ReadOnly);
        Step("delete", path);
        File.Delete(path);
    }, MayBeHeld);


    private byte[] Signed(byte[] json) => Signed(json, Start);

    private byte[] Signed(byte[] json, ReadOnlySpan<byte> start)
    {
        var key = Key();
        try { return [.. start, .. Encoding.ASCII.GetBytes(Convert.ToHexString(HMACSHA256.HashData(key, json))), (byte)'\n', .. json]; }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static bool Possible(Action act)
    {
        try
        {
            act();
            return true;
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { return false; }
    }

    private void RefuseNewer()
    {
        foreach (var path in new[] { FilePath, BackupPath })
        {
            byte[] start;
            try { start = File.Exists(path) ? StartOf(path) : []; }
            // A held backup does not stop the use of a good file. An error of the file goes on from here, so that the
            // waiting is not done twice.
            catch (Exception problem) when (path == BackupPath && problem is IOException or UnauthorizedAccessException) { continue; }
            if (IsNewer(start)) throw new NewerVersionException();
        }
    }

    /// <summary>Whether a newer version wrote what starts like this.</summary>
    // Any whole word here that is not a known one is from a newer version. A cut one is damage.
    private static bool IsNewer(ReadOnlySpan<byte> line)
    {
        if (!line.StartsWith("FastRemote "u8)) return false;
        line = line["FastRemote ".Length..];
        var end = line.IndexOfAny((byte)' ', (byte)'\n', (byte)'\r');
        return end > 0 && !line[..end].SequenceEqual("1"u8) && !line[..end].SequenceEqual("2"u8);
    }

    private byte[] StartOf(string path)
    {
        var head = new byte[128];
        var length = 0;
        Patiently(() =>
        {
            using var file = File.OpenRead(path);
            length = file.ReadAtLeast(head, head.Length, false);
        }, IsHeld);
        return head[..length];
    }

    private byte[]? OpenKey(byte[] kept)
    {
        try { return kept.Length > 0 && protection.Open(kept, KeyPurpose) is { Length: 32 } key ? key : null; }
        catch (Exception problem) when (problem is CryptographicException or System.ComponentModel.Win32Exception) { return null; }
    }

    private byte[] Key()
    {
        // A new key only when there is none. One that cannot be opened now may open later, and a new one in its place
        // would turn every saved password into a changed list's, which drops them.
        try { return OpenKey(ReadAll(KeyPath)) ?? throw new IOException(KeyCannotBeOpened); }
        catch (Exception problem) when (problem is FileNotFoundException or DirectoryNotFoundException)
        {
            var key = RandomNumberGenerator.GetBytes(32);
            Replace(KeyPath, protection.Protect(key, KeyPurpose));
            return key;
        }
    }

    private void Replace(string path, byte[] bytes, Action? lastLook = null, bool overwrite = true)
    {
        var fresh = $"{path}.{Guid.NewGuid():N}.new";
        Step("write", path + ".new");
        try
        {
            using (var file = new FileStream(fresh, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(true);
            }
            MoveIntoPlace(fresh, path, overwrite, lastLook);
        }
        catch (Exception)
        {
            // It can have a newly typed password in it. What made the write fail is what goes on to the caller.
            Possible(() => { if (File.Exists(fresh)) Delete(fresh); });
            throw;
        }
    }

    private void MoveIntoPlace(string from, string to, bool overwrite, Action? lastLook = null) => Patiently(() =>
    {
        Step("replace", to);
        lastLook?.Invoke();
        File.Move(from, to, overwrite);
    }, MayBeHeld);

    private byte[] ReadAll(string path)
    {
        byte[] bytes = [];
        Patiently(() => bytes = File.ReadAllBytes(path), IsHeld);
        return bytes;
    }

    /// <summary>Does one thing with a file, and again after a moment while what stops it may pass. Then the error goes on.</summary>
    private void Patiently(Action act, Func<Exception, bool> mayPass)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                act();
                return;
            }
            catch (Exception problem) when (i < Waits.Length && mayPass(problem)) { Wait(Waits[i]); }
        }
    }

    /// <summary>A sharing or lock violation. Elsewhere than on Windows it is what a refused lock gives, for the tests.</summary>
    private static bool IsHeld(Exception problem) => problem is IOException && (OperatingSystem.IsWindows()
        ? problem.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021)
        : problem.HResult == (OperatingSystem.IsMacOS() ? 35 : 11));

    private static bool MayBeHeld(Exception problem) =>
        problem is UnauthorizedAccessException or IOException and not (FileNotFoundException or DirectoryNotFoundException);

    private void Step(string what, string path) => BeforeStep?.Invoke($"{what} {Path.GetFileName(path)}");

    private string[] BrokenFiles(string list) =>
        Directory.Exists(folder) ? [.. ListFiles(folder, list + ".broken-*").Where(f => KeptName().IsMatch(Path.GetFileName(f)))] : [];

    /// <summary>Keeps a copy of a file that cannot be used.</summary>
    private void KeepFile()
    {
        // An empty file holds nothing, and would only push out one that does.
        if (new FileInfo(FilePath).Length == 0) return;
        var kept = NewKeptName();
        Step("copy", kept);
        Patiently(() => File.Copy(FilePath, kept + ".new", true), IsHeld);
        MoveIntoPlace(kept + ".new", kept, false);
        Prune(kept);
    }

    /// <summary>Keeps a changed file without the passwords that are to be forgotten. It stays unsigned, so it counts as changed.</summary>
    private void KeepStripped(Inventory changed, HashSet<string> held)
    {
        var kept = NewKeptName();
        Replace(kept, JsonSerializer.SerializeToUtf8Bytes(Without(changed, held), InventoryJson.Default.Inventory));
        Prune(kept);
    }

    private string NewKeptName()
    {
        var time = DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", System.Globalization.CultureInfo.InvariantCulture);
        var number = 0;
        string kept;
        do kept = Path.Combine(folder, $"hosts2.broken-{time}-{number++:000}.json");
        while (File.Exists(kept));
        return kept;
    }

    /// <summary>Only the last few kept files stay.</summary>
    private void Prune(string newest)
    {
        var older = BrokenFiles("hosts2").Where(f => f != newest && f.EndsWith(".json", StringComparison.Ordinal));
        // One that cannot be deleted now is no reason to lose the change that is being saved.
        foreach (var old in older.OrderDescending(StringComparer.Ordinal).Skip(MostBroken - 1)) Possible(() => Delete(old));
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class WindowsProtection : IProtection
{
    public byte[] Protect(byte[] data, string purpose) => Secrets.ProtectBytes(data, purpose);
    public byte[] Open(byte[] secret, string purpose) => Secrets.OpenBytes(secret, purpose);
}

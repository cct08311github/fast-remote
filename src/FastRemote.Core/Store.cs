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

/// <summary>
/// The file with the hosts. Its first line is a signature, made with a key that only the same Windows user can open. It is
/// written next to the old one and then put in its place, and the old one stays as a backup.
/// </summary>
public sealed partial class Store(string folder, IProtection protection)
{
    public const string KeyCannotBeOpened = "Windows 目前無法解開金鑰檔，已儲存的密碼暫時停用，清單也暫時不能修改；原有資料都保留著。請重新登入 Windows 後再開啟 FastRemote。如果仍然不行，請把資料夾裡的 file.key 改名後再開啟，之後需要重新輸入密碼。";
    public const string BusyAtStart = "另一個 FastRemote 正在讀寫主機清單，這次沒有讀到清單，也不會儲存任何變更。請重新啟動 FastRemote。";
    private const string KeyPurpose = "FastRemote file key";
    private const string WrittenElsewhere = "清單已被另一個 FastRemote 視窗更新，這次的變更沒有儲存。請重新啟動 FastRemote 後再改一次。";
    private const string Busy = "另一個 FastRemote 正在讀寫主機清單，這次沒有寫入任何資料。請稍後再試一次。";
    private const string NoLock = "無法使用主機清單資料夾裡的 hosts.lock，這次沒有寫入任何資料。請確認它是一般檔案，而且目前的使用者可以讀取它、也可以在資料夾裡建立檔案。";
    // Two seconds in all.
    private const int LockTries = 80, LockWait = 25;
    private const int LargestFile = 32 * 1024 * 1024;
    private const int SignatureLength = 64, MostBroken = 3;
    private static ReadOnlySpan<byte> Start => "FastRemote 1 "u8;
    private static int HeadLength => Start.Length + SignatureLength + 1;
    private string FilePath => Path.Combine(folder, "hosts.json");
    private string BackupPath => Path.Combine(folder, "hosts.backup.json");
    private string KeyPath => Path.Combine(folder, "file.key");

    /// <summary>For the tests: called before each step that changes a file, so that any one of them can be made to fail.</summary>
    internal Action<string>? BeforeStep { get; set; }

    /// <summary>Waits between two tries. The tests bring one that does not take time.</summary>
    internal Action<int> Wait { get; set; } = Thread.Sleep;

    // A virus scanner holds a file for a moment now and then. All the waits for one file come to half a second.
    private static ReadOnlySpan<int> Waits => [20, 40, 80, 160, 200];

    // What the file held when this store last read or wrote it: "" for no file, null before the first look.
    private string? _last;

    private static string Print(byte[]? bytes) => bytes is null ? "" : Convert.ToHexString(SHA256.HashData(bytes));

    public (Inventory Inventory, Trust Trust) Load()
    {
        var isBusy = false;
        using var alone = Directory.Exists(folder) ? LockToRead(out isBusy) : null;
        if (alone is not null) RemoveFresh();
        var main = BytesOf(FilePath);
        _last = Print(main);
        // Whoever has the lock puts a new file in its place in one step, so one that this program signed is whole. Anything
        // else needs the lock: the file may be about to be written for the first time.
        if (isBusy) return main is not null && Read(main) is (var own, Trust.Intact) ? (own, Trust.Intact) : throw new IOException(BusyAtStart);
        if (main is null && !File.Exists(BackupPath)) return (new Inventory(), Trust.Intact);
        // A power cut can leave a broken file behind. The backup is at most one change older. A file that only cannot be read
        // just now, because another program holds it, is an error instead: with the older backup in use, the next change
        // would write over the newest one.
        var (list, trust) = Read(main) ?? Read(BytesOf(BackupPath)) ?? throw new InvalidDataException("The list of hosts cannot be read, and neither can its backup.");
        // Not "changed by somebody" when it is only that the signature cannot be checked.
        return (list, trust == Trust.Changed && File.Exists(KeyPath) && OpenKey(ReadAll(KeyPath)) is null ? Trust.Locked : trust);
    }

    /// <summary>Null for a file that is not there or cannot be used.</summary>
    private (Inventory, Trust)? Read(byte[]? bytes)
    {
        if (bytes is null || Parse(bytes) is not { } inventory) return null;
        // The signature is checked on the bytes as they are. The next save writes the merged list.
        return IsOurs(bytes) ? (inventory.WithoutRepeatedServers(), Trust.Intact) : (Doubt(inventory), Trust.Changed);
    }

    private bool IsOurs(byte[] bytes) => IsHeaded(bytes) && IsSigned(bytes.AsSpan(Start.Length, SignatureLength), bytes.AsSpan(HeadLength));

    private static bool IsHeaded(byte[] bytes) => bytes.AsSpan().StartsWith(Start) && bytes.Length > HeadLength && bytes[HeadLength - 1] == '\n';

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

    /// <summary>Null when there is no such file, and nothing for one that is too large to be a list.</summary>
    private byte[]? BytesOf(string path)
    {
        try { return new FileInfo(path).Length > LargestFile ? [] : ReadAll(path); }
        catch (Exception problem) when (problem is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    /// <summary>
    /// Takes out everything that decides where a password goes: the passwords, the addresses that were approved for them, the
    /// SSH servers that were accepted, and the key files.
    /// </summary>
    private static Inventory Doubt(Inventory inventory) => inventory with
    {
        Accounts = [.. inventory.Accounts.Select(a => a with { Secret = null })], Servers = [],
        Hosts = [.. inventory.Hosts.Select(h => h with { Allowed = null, KeyFile = null })], Doubted = true,
    };

    // JSON can put null where the program never does.
    private static bool IsWhole(Inventory i) =>
        i.Hosts is not null && i.Groups is not null && i.Accounts is not null && i.Servers is not null
        && i.Hosts.All(h => h is { Name: not null, Address: not null, Note: not null })
        && i.Groups.All(g => g is { Name: not null }) && i.Accounts.All(a => a is { Name: not null, User: not null, Domain: not null })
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
    /// taken out of a changed file, does not stay in the backup or in a kept broken file.
    /// </summary>
    /// <returns>False when the new list is written, but an old file with such a password could not be replaced or deleted.
    /// <see cref="Clean"/> and the next save try again.</returns>
    public bool Save(Inventory inventory)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(inventory, InventoryJson.Default.Inventory);
        // A larger file would never be read again.
        if (HeadLength + json.Length > LargestFile) throw new IOException("The list of hosts is too large to be saved.");
        Directory.CreateDirectory(folder);
        using var alone = Lock();
        var clean = RemoveFresh();
        // Looked at first: when a file is there and cannot be read now, this fails and nothing has changed.
        var before = BytesOf(FilePath);
        // A list that this program signed and this store has not seen was written by another window since. Writing the
        // older list over it would lose what was done there, and could bring a removed password back.
        if (_last is not null && before is not null && Print(before) != _last && IsOurs(before))
            throw new IOException(WrittenElsewhere);
        // And once more right before the new one takes its place, for whoever writes without the lock.
        var seen = Print(before);
        void Unchanged()
        {
            if (Print(BytesOf(FilePath)) != seen) throw new IOException(WrittenElsewhere);
        }
        var backup = BytesOf(BackupPath);
        var bytes = Signed(json);

        var held = Held(inventory);
        var main = before is null ? null : Parse(before);
        var spare = backup is null ? null : Parse(backup);
        var broken = Kept();

        if (!HasForgotten(before, main, held) && !HasForgotten(backup, spare, held) && !broken.Any(b => HasForgotten(b.Bytes, b.List, held)))
        {
            // A file that cannot be used never goes over the backup, which may then be the only whole list. It is kept aside.
            if (main is not null) Replace(BackupPath, before!);
            else if (before is not null) KeepBroken();
            Replace(FilePath, bytes, Unchanged);
            _last = Print(bytes);
            // Also after the first save there is a backup to go back to.
            if (before is null && backup is null) Possible(() => Replace(BackupPath, bytes));
            // A kept file that cannot be read now may have a removed password, so it is not clean yet.
            return clean && broken.All(b => b.Bytes is not null);
        }

        // The file is written first, so that a cut at any step leaves one whole list. The backup of a file that somebody
        // else changed is the last list this program wrote itself: it stays that list, only without the old passwords.
        // This is chosen before the file is written, because afterwards there is no telling whether the old one was ours.
        var keep = main is not null && !IsOurs(before!) && spare is not null && IsOurs(backup!) ? Signed(spare, held) : bytes;
        Replace(FilePath, bytes, Unchanged);
        _last = Print(bytes);

        // From here on nothing is thrown: the new list is in the file, and the caller must not go back to the old one.
        return Forget(keep, broken, held) && clean;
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
                if (main is null || !IsOurs(main) || _last is not null && Print(main) != _last) return Cleaning.NotLooked;
                var clean = RemoveFresh();
                var held = Held(inventory);
                var spare = backup is null ? null : Parse(backup);
                var broken = Kept();
                // One that cannot be read now may have such a password.
                var isRead = broken.All(b => b.Bytes is not null);
                var inBackup = HasForgotten(backup, spare, held);
                if (inBackup || broken.Any(b => HasForgotten(b.Bytes, b.List, held)))
                {
                    // Our own backup stays the list that it is, only without the old passwords.
                    var keep = !inBackup ? null : spare is not null && IsOurs(backup!) ? Signed(spare, held) : main;
                    clean &= Forget(keep, broken, held);
                }
                return clean && isRead ? Cleaning.Done : Cleaning.Left;
            }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { return Cleaning.Left; }
        }
    }

    private static HashSet<string> Held(Inventory inventory) => [.. inventory.Accounts.Where(a => a.Secret is not null).Select(a => Convert.ToBase64String(a.Secret!))];

    /// <summary>
    /// Whether an old file has a saved password that is not held any more. A file that is no list can still have one in it,
    /// to be read with the eyes, so it is looked for in the text.
    /// </summary>
    private static bool HasForgotten(byte[]? bytes, Inventory? list, HashSet<string> held) =>
        list is null ? ShowsForgotten(bytes, held) : list.Accounts.Any(a => a.Secret is { } secret && !held.Contains(Convert.ToBase64String(secret)));

    private List<(string Path, byte[]? Bytes, Inventory? List)> Kept() =>
        [.. BrokenFiles().Select(path => (path, TryBytes(path))).Select(b => (b.path, b.Item2, b.Item2 is null ? null : Parse(b.Item2)))];

    /// <summary>
    /// Writes <paramref name="backup"/> over the backup, when there is one to write, and deletes the kept files that have to
    /// go. False when not all of it could be done.
    /// </summary>
    private bool Forget(byte[]? backup, List<(string Path, byte[]? Bytes, Inventory? List)> broken, HashSet<string> held)
    {
        var all = backup is null || Possible(() => Replace(BackupPath, backup));
        // What cannot be read as a list may hold anything, and goes too when something is to be forgotten.
        foreach (var (path, bytes, list) in broken)
            if (list is null || HasForgotten(bytes, list, held))
                all &= Possible(() => Delete(path));
        return all;
    }

    private byte[] Signed(Inventory old, HashSet<string> held) => Signed(JsonSerializer.SerializeToUtf8Bytes(Without(old, held), InventoryJson.Default.Inventory));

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

    private static bool Possible(Action act)
    {
        try
        {
            act();
            return true;
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { return false; }
    }

    private byte[]? TryBytes(string path)
    {
        try { return BytesOf(path); }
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

    /// <summary>The names this store gives to kept files, and no others.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^hosts\.broken-\d{8}-\d{9}-\d{3}\.json(\.new)?$")]
    private static partial System.Text.RegularExpressions.Regex KeptName();

    [System.Text.RegularExpressions.GeneratedRegex(@"^(hosts(\.backup)?\.json|file\.key|hosts\.broken-\d{8}-\d{9}-\d{3}\.json)(\.[0-9a-f]{32})?\.new$")]
    private static partial System.Text.RegularExpressions.Regex FreshName();

    private void Delete(string path) => Patiently(() =>
    {
        // A copy takes over the read-only mark of its source, and Windows does not delete a file that has it.
        var marks = File.GetAttributes(path);
        if ((marks & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, marks & ~FileAttributes.ReadOnly);
        Step("delete", path);
        File.Delete(path);
    }, MayBeHeld);

    private byte[] Signed(byte[] json)
    {
        var key = Key();
        try { return [.. Start, .. Encoding.ASCII.GetBytes(Convert.ToHexString(HMACSHA256.HashData(key, json))), (byte)'\n', .. json]; }
        finally { CryptographicOperations.ZeroMemory(key); }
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

    private void Replace(string path, byte[] bytes, Action? lastLook = null)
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
            MoveIntoPlace(fresh, path, true, lastLook);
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

    /// <summary>Keeps a copy of a file that cannot be used, under a name of its own. The last few of them stay.</summary>
    private void KeepBroken()
    {
        // An empty file holds nothing, and would only push out one that does.
        if (new FileInfo(FilePath).Length == 0) return;
        var time = DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", System.Globalization.CultureInfo.InvariantCulture);
        var number = 0;
        string kept;
        do kept = Path.Combine(folder, $"hosts.broken-{time}-{number++:000}.json");
        while (File.Exists(kept));
        Step("copy", kept);
        Patiently(() => File.Copy(FilePath, kept + ".new", true), IsHeld);
        MoveIntoPlace(kept + ".new", kept, false);
        foreach (var old in BrokenFiles().Where(f => f != kept && f.EndsWith(".json", StringComparison.Ordinal)).OrderDescending(StringComparer.Ordinal).Skip(MostBroken - 1))
        {
            // One that cannot be deleted now is no reason to lose the change that is being saved.
            try { Delete(old); }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { }
        }
    }

    private string[] BrokenFiles() =>
        Directory.Exists(folder) ? [.. Directory.GetFiles(folder, "hosts.broken-*").Where(f => KeptName().IsMatch(Path.GetFileName(f)))] : [];
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class WindowsProtection : IProtection
{
    public byte[] Protect(byte[] data, string purpose) => Secrets.ProtectBytes(data, purpose);
    public byte[] Open(byte[] secret, string purpose) => Secrets.OpenBytes(secret, purpose);
}

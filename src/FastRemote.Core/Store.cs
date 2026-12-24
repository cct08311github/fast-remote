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
}

/// <summary>
/// The file with the hosts. Its first line is a signature, made with a key that only the same Windows user can open. It is
/// written next to the old one and then put in its place, and the old one stays as a backup.
/// </summary>
public sealed class Store(string folder, IProtection protection)
{
    private const string KeyPurpose = "FastRemote file key";
    private const int LargestFile = 32 * 1024 * 1024;
    private const int SignatureLength = 64;
    private static ReadOnlySpan<byte> Start => "FastRemote 1 "u8;
    private static int HeadLength => Start.Length + SignatureLength + 1;
    private string FilePath => Path.Combine(folder, "hosts.json");
    private string BackupPath => Path.Combine(folder, "hosts.backup.json");
    private string KeyPath => Path.Combine(folder, "file.key");

    public (Inventory Inventory, Trust Trust) Load()
    {
        if (!File.Exists(FilePath) && !File.Exists(BackupPath)) return (new Inventory(), Trust.Intact);
        // A power cut can leave a broken file behind. The backup is at most one change older.
        return Read(FilePath) ?? Read(BackupPath) ?? throw new InvalidDataException("The list of hosts cannot be read, and neither can its backup.");
    }

    private (Inventory, Trust)? Read(string path)
    {
        try
        {
            if (new FileInfo(path).Length > LargestFile) return null;
            var bytes = File.ReadAllBytes(path);
            var signed = bytes.AsSpan().StartsWith(Start) && bytes.Length > HeadLength && bytes[HeadLength - 1] == '\n';
            var json = bytes.AsSpan(signed ? HeadLength : 0);
            if (JsonSerializer.Deserialize(json, InventoryJson.Default.Inventory) is not { } inventory || !IsWhole(inventory)) return null;
            return signed && IsSigned(bytes.AsSpan(Start.Length, SignatureLength), json) ? (inventory, Trust.Intact) : (Doubt(inventory), Trust.Changed);
        }
        catch (Exception problem) when (problem is JsonException or IOException or UnauthorizedAccessException) { return null; }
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
            var key = protection.Open(File.ReadAllBytes(KeyPath), KeyPurpose);
            try { return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Convert.ToHexString(HMACSHA256.HashData(key, json))), signature); }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or CryptographicException or System.ComponentModel.Win32Exception) { return false; }
    }

    /// <param name="inventory">What to write.</param>
    /// <param name="forget">Also replaces the backup, because the old file has a password that must not stay anywhere.</param>
    public void Save(Inventory inventory, bool forget = false)
    {
        Directory.CreateDirectory(folder);
        var json = JsonSerializer.SerializeToUtf8Bytes(inventory, InventoryJson.Default.Inventory);
        var key = Key();
        byte[] signature;
        try { signature = HMACSHA256.HashData(key, json); }
        finally { CryptographicOperations.ZeroMemory(key); }

        byte[] bytes = [.. Start, .. Encoding.ASCII.GetBytes(Convert.ToHexString(signature)), (byte)'\n', .. json];
        if (File.Exists(FilePath)) File.Copy(FilePath, BackupPath, true);
        Replace(FilePath, bytes);
        if (forget) Replace(BackupPath, bytes);
    }

    private byte[] Key()
    {
        try { return protection.Open(File.ReadAllBytes(KeyPath), KeyPurpose); }
        catch (Exception problem) when (problem is IOException or CryptographicException or System.ComponentModel.Win32Exception)
        {
            var key = RandomNumberGenerator.GetBytes(32);
            Replace(KeyPath, protection.Protect(key, KeyPurpose));
            return key;
        }
    }

    private static void Replace(string path, byte[] bytes)
    {
        var fresh = path + ".new";
        using (var file = new FileStream(fresh, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(bytes);
            file.Flush(true);
        }
        File.Move(fresh, path, true);
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class WindowsProtection : IProtection
{
    public byte[] Protect(byte[] data, string purpose) => Secrets.ProtectBytes(data, purpose);
    public byte[] Open(byte[] secret, string purpose) => Secrets.OpenBytes(secret, purpose);
}

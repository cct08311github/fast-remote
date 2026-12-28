using System.Security.Cryptography;
using System.Text;
using FastRemote.Core;

namespace FastRemote.Tests;

/// <summary>Stands in for Windows: opens only with the same purpose.</summary>
internal sealed class FakeProtection : IProtection
{
    public byte[] Protect(byte[] data, string purpose) => [.. SHA256.HashData(Encoding.UTF8.GetBytes(purpose)), .. data];
    public byte[] Open(byte[] secret, string purpose) =>
        secret.AsSpan(0, 32).SequenceEqual(SHA256.HashData(Encoding.UTF8.GetBytes(purpose))) ? secret[32..] : throw new CryptographicException();
}

/// <summary>A production group with a Windows account and a database group inside it, and one host in that.</summary>
internal static class Sample
{
    public static readonly Guid Production = Guid.NewGuid(), Databases = Guid.NewGuid(), Windows = Guid.NewGuid(), Db = Guid.NewGuid();

    /// <summary>The path of an imported host without the group that the import put around it.</summary>
    public static string Imported(Inventory all, Host host) => string.Join(" / ", all.GroupsOf(host).Select(g => g.Name).Reverse().Skip(1));

    public static Inventory Inventory() => new()
    {
        Groups =
        [
            new() { Id = Production, Name = "正式環境", Place = Place.Production, Account = Windows },
            new() { Id = Databases, Name = "資料庫", Parent = Production },
        ],
        Accounts = [new() { Id = Windows, Name = "維運", User = "admin", Secret = [1, 2, 3], Protocol = Protocol.Rdp }],
        Hosts = [Host("DB-01", "192.0.2.11", Databases) with { Id = Db }],
    };

    public static Host Host(string name, string address, Guid? group = null) => new() { Id = Guid.NewGuid(), Name = name, Address = address, Group = group };
}

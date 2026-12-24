using System.Diagnostics;
using System.Security.Cryptography;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class CoreTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fastremote").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    /// <summary>Stands in for Windows: opens only with the same purpose.</summary>
    private sealed class FakeProtection : IProtection
    {
        public byte[] Protect(byte[] data, string purpose) => [.. SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(purpose)), .. data];
        public byte[] Open(byte[] secret, string purpose) =>
            secret.AsSpan(0, 32).SequenceEqual(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(purpose))) ? secret[32..] : throw new CryptographicException();
    }

    private static readonly Guid Production = Guid.NewGuid(), Databases = Guid.NewGuid(), Windows = Guid.NewGuid();

    private static Inventory Sample() => new()
    {
        Groups =
        [
            new() { Id = Production, Name = "正式環境", Place = Place.Production, Account = Windows },
            new() { Id = Databases, Name = "資料庫", Parent = Production },
        ],
        Accounts = [new() { Id = Windows, Name = "維運", User = "admin", Secret = [1, 2, 3], Protocol = Protocol.Rdp }],
        Hosts =
        [
            new() { Id = Guid.NewGuid(), Name = "報表 DB-old", Address = "192.0.2.10", Group = Databases },
            new() { Id = Guid.NewGuid(), Name = "DB-01", Address = "192.0.2.11", Group = Databases, Note = "月底備份" },
            new() { Id = Guid.NewGuid(), Name = "跳板", Address = "db.example.test", Group = Databases, Protocol = Protocol.Ssh },
            new() { Id = Guid.NewGuid(), Name = "列印", Address = "192.0.2.30" },
        ],
        Servers = [new("192.0.2.40", 22, "ssh-ed25519", "abc")],
    };

    [Theory]
    [InlineData("db", "DB-01,報表 DB-old,跳板")]
    [InlineData("ＤＢ　01", "DB-01")]
    [InlineData("正式 月底", "DB-01")]
    [InlineData("192.0.2.3", "列印")]
    [InlineData("沒有這台", "")]
    public void Finds_hosts_and_puts_the_best_first(string text, string expected) =>
        Assert.Equal(expected, string.Join(",", new Search(Sample()).Find(text).Select(h => h.Name)));

    [Fact]
    public void Finds_within_two_milliseconds_among_a_thousand_hosts()
    {
        var hosts = Enumerable.Range(0, 1000).Select(i => new Host { Id = Guid.NewGuid(), Name = $"主機 {i}", Address = $"10.0.{i / 250}.{i % 250}", Group = Databases, Note = "某個相當長的備註文字" });
        var search = new Search(Sample() with { Hosts = [.. hosts] });
        for (var i = 0; i < 200; i++) search.Find("資料 99");
        var times = new List<double>();
        for (var i = 0; i < 101; i++)
        {
            var clock = Stopwatch.StartNew();
            search.Find("資料 99");
            times.Add(clock.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        Assert.True(times[50] < 2, $"{times[50]} ms");
    }

    [Fact]
    public void Takes_the_account_and_the_color_from_the_groups_around_a_host()
    {
        var all = Sample();
        Assert.Equal("維運", all.AccountOf(all.Hosts[1])?.Name);
        Assert.Equal(Place.Production, all.PlaceOf(all.Hosts[1]));
        Assert.Equal("正式環境 / 資料庫", all.PathOf(all.Hosts[1]));
        Assert.Null(all.AccountOf(all.Hosts[3]));
    }

    [Fact]
    public void Never_offers_a_windows_account_to_an_ssh_server() => Assert.Null(Sample().AccountOf(Sample().Hosts[2]));

    [Fact]
    public void Groups_in_a_circle_do_not_hang()
    {
        var all = Sample();
        all = all with { Groups = [all.Groups[0] with { Parent = Databases }, all.Groups[1]] };
        Assert.Equal(2, all.GroupsOf(all.Hosts[0]).Count());
    }

    [Fact]
    public void Keeps_the_hosts_and_the_accounts()
    {
        var store = new Store(_folder, new FakeProtection());
        store.Save(Sample());
        var (back, trust) = store.Load();
        Assert.Equal(Trust.Intact, trust);
        Assert.Equal(Sample().Hosts.Select(h => h.Name), back.Hosts.Select(h => h.Name));
        Assert.Equal([1, 2, 3], back.Accounts[0].Secret!);
        Assert.Single(back.Servers);
    }

    [Fact]
    public void Uses_no_password_from_a_file_that_somebody_else_changed()
    {
        var store = new Store(_folder, new FakeProtection());
        store.Save(Sample());
        var path = Path.Combine(_folder, "hosts.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("192.0.2.11", "203.0.113.66"));
        var (back, trust) = store.Load();
        Assert.Equal(Trust.Changed, trust);
        Assert.Null(back.Accounts[0].Secret);
        Assert.Empty(back.Servers);
        Assert.Equal(4, back.Hosts.Count);
        Assert.True(back.Doubted);
        Assert.All(back.Hosts, h => Assert.Null(h.Allowed));
        Assert.All(back.Hosts, h => Assert.Null(h.KeyFile));

        // Writing it again does not make the changed address one that a password may go to.
        store.Save(back with { Accounts = [.. back.Accounts.Select(a => a with { Secret = [9] })] });
        var (again, _) = store.Load();
        Assert.True(again.Doubted);
        Assert.All(again.Hosts, h => Assert.False(again.MaySendPassword(h)));
    }

    [Fact]
    public void A_password_that_was_removed_does_not_stay_in_the_backup()
    {
        var store = new Store(_folder, new FakeProtection());
        store.Save(Sample());
        store.Save(Sample() with { Accounts = [] }, forget: true);
        var (main, backup) = (File.ReadAllBytes(Path.Combine(_folder, "hosts.json")), File.ReadAllBytes(Path.Combine(_folder, "hosts.backup.json")));
        Assert.Equal(main, backup);
    }

    [Fact]
    public void Falls_back_to_the_backup_when_the_file_is_broken()
    {
        var store = new Store(_folder, new FakeProtection());
        store.Save(Sample());
        store.Save(Sample() with { Hosts = [] });
        File.WriteAllText(Path.Combine(_folder, "hosts.json"), "{ \"hosts\": [ { \"na");
        var (back, trust) = store.Load();
        Assert.Equal(4, back.Hosts.Count);
        Assert.Equal(Trust.Intact, trust);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{\"hosts\":null}")]
    [InlineData("{\"hosts\":[null]}")]
    [InlineData("{\"accounts\":[{\"id\":\"00000000-0000-0000-0000-000000000000\",\"name\":null,\"user\":\"x\"}]}")]
    public void Refuses_a_file_with_holes(string text)
    {
        File.WriteAllText(Path.Combine(_folder, "hosts.json"), text);
        Assert.Throws<InvalidDataException>(() => new Store(_folder, new FakeProtection()).Load());
    }

    [Fact]
    public void ATypedPasswordThatIsKeptGoesToNoOtherHostWithoutAQuestion()
    {
        var old = new Account { Id = Guid.NewGuid(), Name = "a", User = "a", Secret = [1], Protocol = Protocol.Rdp };
        var other = old with { Id = Guid.NewGuid() };
        var group = new Group { Id = Guid.NewGuid(), Name = "g", Account = old.Id };
        Host Make(string address, Guid? account, Guid? inGroup = null) => new() { Id = Guid.NewGuid(), Name = address, Address = address, Protocol = Protocol.Rdp, Account = account, Group = inGroup };
        Host typed = Make("typed", old.Id), own = Make("own", old.Id), grouped = Make("grouped", null, group.Id), elsewhere = Make("elsewhere", other.Id), moved = Make("moved", other.Id);
        var before = new Inventory { Accounts = [old, other], Groups = [group], Hosts = [typed, own, grouped, elsewhere, moved] };
        before = before with { Hosts = [.. before.Hosts.Select(h => h with { Allowed = before.AllowanceFor(h) })] };
        // It was allowed for the account before it got another one, and can get it back.
        before = before with { Hosts = [.. before.Hosts.Select(h => h.Id == moved.Id ? h with { Allowed = before.AllowanceFor(h with { Account = old.Id }) } : h)] };

        var after = before.WithTypedPassword(old with { Secret = [2] }, typed.Id);

        Host Of(Host host) => after.Hosts.Single(h => h.Id == host.Id);
        Assert.Equal(new byte[] { 2 }, after.Accounts.Single(a => a.Id == old.Id).Secret);
        Assert.True(after.MaySendPassword(Of(typed)));
        Assert.All(new[] { own, grouped, moved }, h => Assert.Null(Of(h).Allowed));
        Assert.True(after.MaySendPassword(Of(elsewhere)));

        // A new account is given to the host, and a host that is gone gets nothing.
        var fresh = old with { Id = Guid.NewGuid() };
        var added = before.WithTypedPassword(fresh, grouped.Id);
        var given = added.Hosts.Single(h => h.Id == grouped.Id);
        Assert.Equal(fresh.Id, given.Account);
        Assert.True(added.MaySendPassword(given));
        Assert.Same(before, before.WithTypedPassword(fresh, Guid.NewGuid()));
    }

    [Fact]
    public void Windows_opens_a_password_only_for_its_own_account()
    {
        if (!OperatingSystem.IsWindows()) return;
        var secret = Secrets.Protect("密碼 p@ss", "one");
        Assert.Equal("密碼 p@ss", System.Text.Encoding.UTF8.GetString(Secrets.Open(secret, "one")));
        Assert.ThrowsAny<Exception>(() => OperatingSystem.IsWindows() ? Secrets.Open(secret, "two") : []);
        Assert.DoesNotContain("p@ss", System.Text.Encoding.Unicode.GetString(secret));
    }
}

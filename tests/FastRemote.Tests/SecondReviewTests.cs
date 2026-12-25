using System.Security.Cryptography;
using System.Text;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

/// <summary>The findings of the second review of 1.0.</summary>
public sealed class SecondReviewTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fastremote").FullName;
    public void Dispose() => Directory.Delete(_folder, true);
    private Store Store() => new(_folder, new FakeProtection()) { Wait = _ => { } };
    private string At(string name) => Path.Combine(_folder, name);
    private static Import.Result Read(string name, string text) => Import.Add(new Inventory(), name, Encoding.UTF8.GetBytes(text), new DateOnly(2026, 1, 2));

    // N1. Nothing of a value is kept beyond its first 1024 characters: here that is all unseen, so what follows is gone.
    private static readonly string Unseen = new('\u200b', 1100);

    private static string Rdg(string server, string credentials = "", string extra = "") =>
        $"<RDCMan><file><properties><name>f</name></properties>{extra}<server><properties>{server}</properties>{credentials}</server></file></RDCMan>";

    [Theory]
    [InlineData("name")]
    [InlineData("displayName")]
    [InlineData("comment")]
    [InlineData("userName")]
    public void ALongValueOfRdcManIsCutWhereItIsRead(string field)
    {
        var value = Unseen + (field == "name" ? "b.test" : "late");
        var server = field == "name" ? $"<name>{value}</name>" : field == "userName" ? "<name>a.test</name>" : $"<name>a.test</name><{field}>{value}</{field}>";
        var credentials = field == "userName" ? $"<logonCredentials inherit=\"None\"><userName>{value}</userName></logonCredentials>" : "";
        var result = Read("a.rdg", Rdg(server, credentials));
        if (field == "name") { Assert.Equal((0, 1), (result.Added, result.Unreadable)); return; }
        var host = Assert.Single(result.Inventory.Hosts);
        Assert.Equal(("a.test", "", null), (host.Name, host.Note, result.Inventory.AccountOf(host)));
    }

    [Fact]
    public void ALongProfileNameOfRdcManIsCutWhereItIsRead()
    {
        var name = new string('p', 1024);
        var profiles = $"<credentialsProfiles><credentialsProfile><profileName>{name}one</profileName><userName>ops</userName></credentialsProfile></credentialsProfiles>";
        var result = Read("a.rdg", Rdg("<name>a.test</name>", $"<logonCredentials inherit=\"None\"><profileName>{name}two</profileName></logonCredentials>", profiles));
        Assert.Equal("ops", result.Inventory.AccountOf(Assert.Single(result.Inventory.Hosts))?.User);
    }

    [Theory]
    [InlineData("Name")]
    [InlineData("Descr")]
    [InlineData("Username")]
    public void ALongValueOfMRemoteNgIsCutWhereItIsRead(string field)
    {
        var result = Read("a.xml", $"<Connections><Node Type=\"Connection\" Hostname=\"a.test\" Protocol=\"RDP\" {field}=\"{Unseen}late\"/></Connections>");
        var host = Assert.Single(result.Inventory.Hosts);
        Assert.Equal(("a.test", "", null), (host.Name, host.Note, result.Inventory.AccountOf(host)));
    }

    // N3
    [Fact]
    public void AnApprovalThatDoesNotFitIsGoneAsSoonAsTheListIsLoaded()
    {
        Store().Save(new Inventory());
        var (now, then) = ("00000000-0000-0000-0000-00000000000a", "00000000-0000-0000-0000-00000000000b");
        var body = Encoding.UTF8.GetBytes($$"""{"hosts":[{"id":"00000000-0000-0000-0000-000000000001","name":"a","address":"192.0.2.1","note":"","account":"{{now}}","allowed":"Rdp 192.0.2.1 3389 {{then}}"}],"groups":[],"accounts":[{"id":"{{now}}","name":"n","user":"n","domain":""},{"id":"{{then}}","name":"t","user":"t","domain":""}],"servers":[]}""");
        var key = new FakeProtection().Open(File.ReadAllBytes(At("file.key")), "FastRemote file key");
        File.WriteAllBytes(At("hosts.json"), [.. "FastRemote 1 "u8, .. Encoding.ASCII.GetBytes(Convert.ToHexString(HMACSHA256.HashData(key, body))), (byte)'\n', .. body]);
        var (list, trust) = Store().Load();
        Assert.Equal(Trust.Intact, trust);
        Assert.Null(list.Hosts[0].Allowed);
    }

    // M1
    [Theory]
    [InlineData("hosts.broken-20260102-000000000-000.json")]
    [InlineData("hosts.v1.json")]
    public void AnOldFileThatCannotBeLookedAtIsNotCalledClean(string name)
    {
        Store().Save(Sample.Inventory());
        File.WriteAllText(At(name), "{\"secret\":\"AQID\"}");
        using var held = new FileStream(At(name), FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.False(Store().Save(Sample.Inventory()));
    }

    // L6
    [Theory]
    [InlineData("a;=1+1")]
    [InlineData("a; =1")]
    [InlineData("a,-1")]
    [InlineData("a\t@x")]
    [InlineData("a;\"=1")]
    [InlineData("a;'=1")]
    [InlineData("a;;＝1;+2,\t-3")]
    public void NoPartAfterASeparatorStartsAFormulaAndTheTableComesBack(string note)
    {
        var all = new Inventory { Hosts = [Sample.Host("a", "a.test") with { Note = note, Tags = ["=x", "y,+z"] }] };
        var bytes = Export.Csv(all);
        foreach (var part in Encoding.UTF8.GetString(bytes).TrimStart('\ufeff').Split([',', ';', '\t', '\r', '\n']))
        {
            var start = part.TrimStart(' ', '"');
            Assert.False(start.Length > 0 && "=+-@＝＋－＠".Contains(start[0]), part);
        }
        var back = Assert.Single(Import.Add(new Inventory(), "a.csv", bytes).Inventory.Hosts);
        Assert.Equal(note.Replace('\t', ' '), back.Note);
        Assert.Equal(all.Hosts[0].Tags, back.Tags);
    }

    [Theory]
    [InlineData("a.rdg", "<RDCMan><file><server><properties><name>a.test</name></properties></server></file></RDCMan>")]
    [InlineData("a.xml", "<Connections><Node Name=\"a\" Type=\"Connection\" Hostname=\"a.test\" Protocol=\"RDP\"/></Connections>")]
    [InlineData("a.csv", "address\na.test\n")]
    [InlineData("a.rdp", "full address:s:a.test")]
    public void AnImportCanBeCancelled(string name, string text)
    {
        var gone = new CancellationToken(true);
        Assert.Throws<OperationCanceledException>(() => Import.Add(new Inventory(), name, Encoding.UTF8.GetBytes(text), cancel: gone));
        Assert.Equal(1, Import.Add(new Inventory(), name, Encoding.UTF8.GetBytes(text), cancel: CancellationToken.None).Added);
    }

    // N2
    private static Import.Result Result(int added = 0, int known = 0, int unreadable = 0, ImportProblem problem = ImportProblem.None, int over = 0) =>
        new(new Inventory(), added, known, unreadable, problem, over);

    [Fact]
    public void SuccessIsOnlyToldWhenTheListWasSaved()
    {
        Assert.Equal("匯入了 3 台主機", Import.Report([("a.csv", Result(3))], saved: true).Title);
        var (title, text) = Import.Report([("a.csv", Result(3))], saved: false);
        Assert.Equal("沒有匯入任何主機", title);
        Assert.Contains("沒有儲存", text);
    }

    [Fact]
    public void EveryProblemAndTheFullListHaveTheirOwnWords()
    {
        var texts = Enum.GetValues<ImportProblem>().Where(p => p != ImportProblem.None)
            .Select(p => Import.Report([("x.rdg", Result(unreadable: 1, problem: p))], true)).ToArray();
        Assert.All(texts, t => Assert.Equal("沒有匯入任何主機", t.Title));
        Assert.All(texts, t => Assert.Contains("「x.rdg」沒有匯入：", t.Text));
        Assert.All(texts, t => Assert.DoesNotContain("讀不出位址", t.Text));
        Assert.All(texts, t => Assert.DoesNotContain("原因不明", t.Text));
        Assert.Equal(texts.Length, texts.Select(t => t.Text).Distinct().Count());
        var full = Import.Report([("a.csv", Result(1, over: 7))], true).Text;
        Assert.Contains("另外 7 台沒有匯入", full);
        Assert.DoesNotContain("讀不出", full);
    }

    // N5
    [Fact]
    public void RemovingAGroupNeverTurnsASharingOn()
    {
        var off = new HostOptions { Clipboard = false, Drives = "", Printers = false, SerialPorts = false, SmartCards = false };
        var top = new Group { Id = Guid.NewGuid(), Name = "top", Options = new() { Clipboard = true, Drives = "CDE", Printers = true, SerialPorts = true, SmartCards = true } };
        var quiet = new Group { Id = Guid.NewGuid(), Name = "quiet", Parent = top.Id, Options = off };
        var inner = new Group { Id = Guid.NewGuid(), Name = "inner", Parent = quiet.Id };
        var before = new Inventory
        {
            Groups = [top, quiet, inner],
            Hosts = [Sample.Host("a", "a.test", quiet.Id), Sample.Host("b", "b.test", inner.Id), Sample.Host("c", "c.test", quiet.Id) with { Options = new() { Printers = true, Scaling = 150 } }],
        };
        static object Shares(Inventory all, Host host)
        {
            var s = all.SettingsOf(host);
            return (s.Clipboard.Value, s.Drives.Value, s.Printers.Value, s.SerialPorts.Value, s.SmartCards.Value);
        }
        var after = before.WithoutGroup(quiet.Id);
        Assert.Equal(["top", "inner"], after.Groups.Select(g => g.Name));
        Assert.All(before.Hosts.Zip(after.Hosts), p => Assert.Equal(Shares(before, p.First), Shares(after, p.Second)));

        var undo = new Undo();
        undo.Remember(before, after);
        var back = undo.Back(after);
        Assert.Equal(before.Hosts, back.Hosts);
        Assert.Equal(before.Groups.OrderBy(g => g.Name), back.Groups.OrderBy(g => g.Name));
    }

    [Fact]
    public void FewerDrivesThanAboveStayWhenTheGroupGoes()
    {
        var some = new Group { Id = Guid.NewGuid(), Name = "some", Options = new() { Drives = "C" } };
        var all = new Inventory { Defaults = new() { Drives = "CD" }, Groups = [some], Hosts = [Sample.Host("a", "a.test", some.Id)] };
        var after = all.WithoutGroup(some.Id);
        Assert.Equal("C", after.SettingsOf(after.Hosts[0]).Drives.Value);
    }

    // What HostBook.Change does with the password that was typed in a tab: WithTypedPassword, then WithoutStaleApprovals.
    [Theory]
    [InlineData("its own account")]
    [InlineData("a new account")]
    [InlineData("the account of its group")]
    public void TheHostThatWasTypedForStaysAllowedAndNoOther(string how)
    {
        var old = new Account { Id = Guid.NewGuid(), Name = "a", User = "a", Secret = [1], Protocol = Protocol.Rdp };
        var group = new Group { Id = Guid.NewGuid(), Name = "g", Account = old.Id };
        var typed = Sample.Host("typed", "typed.test", how == "the account of its group" ? group.Id : null) with { Account = how == "the account of its group" ? null : old.Id };
        var others = new[] { Sample.Host("own", "own.test") with { Account = old.Id }, Sample.Host("grouped", "grouped.test", group.Id) with { Account = null } };
        var before = new Inventory { Accounts = [old], Groups = [group], Hosts = [typed with { Protocol = Protocol.Rdp }, .. others.Select(h => h with { Protocol = Protocol.Rdp })] };
        before = before with { Hosts = [.. before.Hosts.Select(h => h with { Allowed = before.AllowanceFor(h) })] };
        Assert.All(before.Hosts, h => Assert.True(before.MaySendPassword(h)));
        var account = how == "a new account" ? old with { Id = Guid.NewGuid(), Secret = [2] } : old with { Secret = [2] };

        var after = before.WithTypedPassword(account, typed.Id).WithoutStaleApprovals();

        Assert.True(after.MaySendPassword(after.Hosts[0]));
        if (how != "a new account") Assert.All(after.Hosts.Skip(1), h => Assert.Null(h.Allowed));
        else Assert.All(after.Hosts.Skip(1), h => Assert.Equal(old.Id, after.AccountOf(h)!.Id));
        // And it is still so after the list has been saved and loaded.
        Store().Save(after);
        var back = Store().Load().Inventory;
        Assert.True(back.MaySendPassword(back.Hosts[0]));
    }

    // How logonCredentials points at a profile: "Custom" of this place means what is typed here, a global one is not in
    // the file, and any other name means the profile, whatever user name is still beside it.
    [Theory]
    [InlineData("ops", "File", "of-profile")]
    [InlineData("Custom", "Local", "typed")]
    [InlineData("ops", "Global", "typed")]
    public void AProfileReferenceOfRdcManIsReadByItsNameAndScope(string name, string scope, string expected)
    {
        var profiles = $"<credentialsProfiles><credentialsProfile><profileName scope=\"Local\">{name}</profileName><userName>of-profile</userName></credentialsProfile></credentialsProfiles>";
        var result = Read("a.rdg", Rdg("<name>a.test</name>",
            $"<logonCredentials inherit=\"None\"><profileName scope=\"{scope}\">{name}</profileName><userName>typed</userName></logonCredentials>", profiles));
        Assert.Equal(expected, result.Inventory.AccountOf(Assert.Single(result.Inventory.Hosts))?.User);
    }

    // A table is not cut where it is read; there the cleaning looks at only so much of a text.
    [Fact]
    public void OnlySoMuchOfAVeryLongTextIsLookedAt() =>
        Assert.Equal("a.test", Assert.Single(Read("a.csv", $"name,address\n{new string('\u200b', 1700)}late,a.test\n").Inventory.Hosts).Name);
}

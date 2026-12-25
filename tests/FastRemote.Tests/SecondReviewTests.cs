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
        var body = Encoding.UTF8.GetBytes($$"""{"hosts":[{"id":"00000000-0000-0000-0000-000000000001","name":"a","address":"192.0.2.1","note":"","account":"{{now}}","allowed":"Rdp 9:192.0.2.1 3389 1:t 0: {{then}}"}],"groups":[],"accounts":[{"id":"{{now}}","name":"n","user":"n","domain":""},{"id":"{{then}}","name":"t","user":"t","domain":""}],"servers":[]}""");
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

    // N1. An import that is under way ends at its next step, whatever it is reading then.
    [Theory]
    [InlineData("a.rdg", "<RDCMan><file><server><properties><name>a.test</name></properties></server><server><properties><name>b.test</name></properties></server></file></RDCMan>")]
    [InlineData("a.xml", "<Connections><Node Type=\"Connection\" Hostname=\"a.test\" Protocol=\"RDP\"/><Node Type=\"Connection\" Hostname=\"b.test\" Protocol=\"RDP\"/></Connections>")]
    [InlineData("a.csv", "address\na.test\nb.test\n")]
    public void AnImportThatIsUnderWayEndsAtItsNextStep(string name, string text)
    {
        var file = Encoding.UTF8.GetBytes(text);
        var steps = 0;
        try
        {
            Import.BeforeCheck = () => steps++;
            Assert.Equal(2, Import.Add(new Inventory(), name, file).Added);
            // Cancelled in turn before each step, the first one through the last.
            for (var at = 1; at <= steps; at++)
            {
                using var cancel = new CancellationTokenSource();
                var (stop, seen) = (at, 0);
                Import.BeforeCheck = () => { if (++seen == stop) cancel.Cancel(); };
                Assert.Throws<OperationCanceledException>(() => Import.Add(new Inventory(), name, file, cancel: cancel.Token));
                Assert.Equal(stop, seen);
            }
        }
        finally { Import.BeforeCheck = null; }
        // At least the start, each entry while it is read and each one while it is added.
        Assert.True(steps >= 5, $"{steps} steps");
    }

    // N1. A folder can hand a very long value to every entry in it. It is cut once, so the time does not grow with it.
    [Fact]
    public void ALongValueHandedToEveryEntryTakesNoLongTime()
    {
        var file = new StringBuilder("<Connections><Node Type=\"Container\" Name=\"f\" Protocol=\"RDP\" Username=\"").Append('u', 4_000_000).Append("\">");
        for (var i = 0; i < 5000; i++) file.Append($"<Node Type=\"Connection\" Name=\"h{i}\" Hostname=\"h{i}.test\" InheritProtocol=\"true\" InheritUsername=\"true\" Domain=\"d\"/>");
        var bytes = Encoding.UTF8.GetBytes(file.Append("</Node></Connections>").ToString());
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(5000, Import.Add(new Inventory(), "a.xml", bytes).Added);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");
    }

    // N3. Neither an import of the same host nor of one that was deleted brings an approval.
    [Fact]
    public void AnImportBringsNoApproval()
    {
        var account = new Account { Id = Guid.NewGuid(), Name = "a", User = "a", Secret = [1], Protocol = Protocol.Rdp };
        var kept = Sample.Host("kept", "kept.test") with { Account = account.Id, Protocol = Protocol.Rdp };
        var deleted = Sample.Host("gone", "gone.test") with { Account = account.Id, Protocol = Protocol.Rdp };
        var all = new Inventory { Accounts = [account], Hosts = [kept, deleted] };
        all = all with { Hosts = [.. all.Hosts.Select(h => h with { Allowed = all.AllowanceFor(h) })] };
        var without = all with { Hosts = [all.Hosts[0]] };
        var after = Import.Add(without, "a.csv", "address,user\nkept.test,a\ngone.test,a\n"u8.ToArray()).Inventory;
        Assert.Equal(without.Hosts[0], after.Hosts[0]);
        var imported = after.Hosts.Single(h => h.Address == "gone.test");
        Assert.Null(imported.Allowed);
        Assert.False(after.MaySendPassword(imported));
    }

    // N3. A host that comes back by undo comes without its approval, although it would still fit.
    [Fact]
    public void ADeletedHostComesBackByUndoWithoutItsApproval()
    {
        var account = new Account { Id = Guid.NewGuid(), Name = "a", User = "a", Secret = [1], Protocol = Protocol.Rdp };
        var all = new Inventory { Accounts = [account], Hosts = [Sample.Host("a", "a.test") with { Account = account.Id, Protocol = Protocol.Rdp }] };
        all = all with { Hosts = [all.Hosts[0] with { Allowed = all.AllowanceFor(all.Hosts[0]) }] };
        var undo = new Undo();
        var gone = all with { Hosts = [] };
        undo.Remember(all, gone);
        var back = undo.Back(gone);
        Assert.Null(Assert.Single(back.Hosts).Allowed);
    }

    // N3. Taking back a change of a group leaves no approval for where the group led in between.
    [Fact]
    public void AnUndoLeavesNoApprovalThatDoesNotFit()
    {
        Account Of(string user) => new() { Id = Guid.NewGuid(), Name = user, User = user, Secret = [1], Protocol = Protocol.Rdp };
        var (first, second) = (Of("a"), Of("b"));
        var group = new Group { Id = Guid.NewGuid(), Name = "g", Account = first.Id };
        var before = new Inventory { Accounts = [first, second], Groups = [group], Hosts = [Sample.Host("h", "h.test", group.Id) with { Account = null, Protocol = Protocol.Rdp }] };
        var after = before with { Groups = [group with { Account = second.Id }] };
        var undo = new Undo();
        undo.Remember(before, after);
        var approved = after with { Hosts = [after.Hosts[0] with { Allowed = after.AllowanceFor(after.Hosts[0]) }] };
        Assert.Null(undo.Back(approved).Hosts[0].Allowed);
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

    // N4. The question about a saved password names the protocol, the address and the port.
    [Theory]
    [InlineData(Protocol.Rdp, "a.test", 0, "RDP", "3389")]
    [InlineData(Protocol.Ssh, "a.test", 2222, "SSH", "2222")]
    [InlineData(Protocol.Vnc, "2001:db8::1", 0, "VNC", "5900")]
    public void TheQuestionNamesProtocolAddressAndPort(Protocol protocol, string address, int port, string named, string shown)
    {
        var account = new Account { Id = Guid.NewGuid(), Name = "n", User = "u", Secret = [1], Protocol = protocol };
        var all = new Inventory { Accounts = [account], Hosts = [Sample.Host("a", address) with { Account = account.Id, Protocol = protocol, Port = port }] };
        var text = all.PasswordQuestion(all.Hosts[0]);
        Assert.Contains($"連線方式：{named}\n位址：{address}\n連接埠：{shown}\n", text);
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

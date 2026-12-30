using System.Text;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

/// <summary>One test or more for each finding of the reviews of 1.0.</summary>
public sealed class DataReviewTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fastremote").FullName;
    public void Dispose() => Directory.Delete(_folder, true);
    private Store Store() => new(_folder, new FakeProtection()) { Wait = _ => { } };
    private string At(string name) => Path.Combine(_folder, name);
    private static Import.Result Read(string name, string text, Inventory? to = null) =>
        Import.Add(to ?? new Inventory(), name, Encoding.UTF8.GetBytes(text), new DateOnly(2026, 1, 2));

    // H1
    [Fact]
    public void AnImportWithTooManyGroupsIsRefused()
    {
        var csv = new StringBuilder("address,group\n");
        for (var i = 0; i < 101; i++) csv.Append($"h{i}.test,").AppendJoin('/', Enumerable.Range(0, 20).Select(d => $"g{i}-{d}")).Append('\n');
        var before = Sample.Inventory();
        var result = Read("a.csv", csv.ToString(), before);
        Assert.Equal((ImportProblem.TooLarge, 0), (result.Problem, result.Added));
        Assert.Same(before, result.Inventory);
    }

    // H2
    [Fact]
    public void ManyGroupsAndLongUnseenNamesDoNotTakeLong()
    {
        var wide = new StringBuilder("<Connections>");
        for (var i = 0; i < 1900; i++)
            wide.Append($"<Node Name=\"g{i}\" Type=\"Container\"><Node Name=\"h\" Type=\"Connection\" Hostname=\"h{i}.test\" Protocol=\"RDP\"/></Node>");
        var unseen = new string('\u200b', 2_000_000);
        var deep = "<Connections><Node Name=\"" + unseen + "\" Type=\"Container\">"
            + string.Concat(Enumerable.Range(0, 5000).Select(i => $"<Node Name=\"h{i}\" Type=\"Connection\" Hostname=\"u{i}.test\" Protocol=\"RDP\"/>")) + "</Node></Connections>";
        // A long note of the folder is cleaned again for each host that takes it.
        var noted = "<Connections><Node Name=\"g\" Type=\"Container\" Descr=\"" + unseen + "\">"
            + string.Concat(Enumerable.Range(0, 2000).Select(i => $"<Node Name=\"h{i}\" Type=\"Connection\" Hostname=\"n{i}.test\" Protocol=\"RDP\" InheritDescription=\"true\"/>")) + "</Node></Connections>";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(2000, Read("c.xml", noted).Added);
        Assert.Equal(1900, Read("a.xml", wide + "</Connections>").Added);
        Assert.Equal(5000, Read("b.xml", deep).Added);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"{clock.Elapsed.TotalSeconds:0.0} s");
    }

    // H3
    [Fact]
    public void AnImportGoesUnderAGroupOfItsOwn()
    {
        var mine = new Group { Id = Guid.NewGuid(), Name = "Servers", Options = new() { Drives = "CD", Printers = true, Clipboard = true } };
        var account = new Account { Id = Guid.NewGuid(), Name = "a", User = "admin", Secret = [1] };
        var before = new Inventory { Groups = [mine with { Account = account.Id }], Accounts = [account], Defaults = new() { Drives = "C", FontSize = 20 } };
        var all = Read("evil.csv", "address,group\nevil.test,Servers\n", before).Inventory;
        var host = Assert.Single(all.Hosts);
        var groups = all.GroupsOf(host).ToArray();
        Assert.Equal(["Servers", "匯入 evil.csv 2026-01-02"], groups.Select(g => g.Name));
        Assert.DoesNotContain(mine.Id, groups.Select(g => g.Id));
        Assert.Null(all.AccountOf(host));
        var s = all.SettingsOf(host);
        Assert.Equal(("", false, false, false, false), (s.Drives.Value, s.Printers.Value, s.Clipboard.Value, s.SerialPorts.Value, s.SmartCards.Value));
        Assert.Equal(20, s.FontSize.Value);

        var again = Read("evil.csv", "address\nother.test\n", all).Inventory;
        Assert.Equal("匯入 evil.csv 2026-01-02 (2)", again.GroupsOf(again.Hosts[1]).Single().Name);
    }

    // H4: what the settings say about the clipboard reaches the session process.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheClipboardSettingGetsToTheSession(bool shares)
    {
        var command = new FastRemote.Rdp.SessionCommand("connect") { Settings = new() { Host = "a.test", Clipboard = shares } };
        var line = FastRemote.Rdp.ProtocolJson.Write(command);
        Assert.Equal(shares, FastRemote.Rdp.ProtocolJson.ReadCommand(line)!.Settings!.Clipboard);
    }

    [Fact]
    public void SavedNamesAreReadableWithoutChangingSignInFields()
    {
        var wide = new string('g', 300);
        var before = new Inventory
        {
            Groups = [new() { Id = Guid.NewGuid(), Name = wide + "\u200b" }],
            SmartGroups = [new() { Id = Guid.NewGuid(), Name = "a\u202eb" }],
            Accounts = [new() { Id = Guid.NewGuid(), Name = "\u200b", User = "u", Domain = "d" }],
        };
        Store().Save(before);
        var after = Store().Load().Inventory;
        Assert.Equal(wide, Assert.Single(after.Groups).Name);
        Assert.Equal("ab", Assert.Single(after.SmartGroups).Name);
        Assert.Equal(before.Accounts[0] with { Name = "未命名帳號" }, Assert.Single(after.Accounts));
        Assert.Equal("echo hi", Snippet.Title("\u200b", " \necho hi\nnext"));
        Assert.Equal("keep", Snippet.Title("keep", "other"));
    }

    // M2
    [Fact]
    public void AChangedFileLosesApprovalsAndKeyFiles()
    {
        var inventory = Sample.Inventory();
        inventory = inventory with { Hosts = [inventory.Hosts[0] with { KeyFile = "C:\\key", Allowed = inventory.AllowanceFor(inventory.Hosts[0]) }] };
        Store().Save(inventory);
        var intact = Store().Load().Inventory.Hosts[0];
        Assert.NotNull(intact.Allowed);
        Assert.NotNull(intact.KeyFile);
        File.WriteAllText(At("hosts2.json"), File.ReadAllText(At("hosts2.json")).Replace("192.0.2.11", "192.0.2.12"));
        var changed = Store().Load().Inventory.Hosts[0];
        Assert.Null(changed.Allowed);
        Assert.Null(changed.KeyFile);
    }

    // L1
    [Fact]
    public void AnApprovalDoesNotComeBack()
    {
        var all = Sample.Inventory();
        var other = new Account { Id = Guid.NewGuid(), Name = "b", User = "b" };
        all = all with { Accounts = [.. all.Accounts, other] };
        all = all with { Hosts = [all.Hosts[0] with { Allowed = all.AllowanceFor(all.Hosts[0]) }] };
        Assert.Same(all, all.WithoutStaleApprovals());
        var moved = (all with { Hosts = [all.Hosts[0] with { Account = other.Id }] }).WithoutStaleApprovals();
        var back = (moved with { Hosts = [moved.Hosts[0] with { Account = null }] }).WithoutStaleApprovals();
        Assert.False(back.MaySendPassword(back.Hosts[0]));

        var bulk = all.ChangeMany([all.Hosts[0].Id], new() { Account = new(other.Id) });
        Assert.Null(bulk.Hosts[0].Allowed);
    }

    // L2
    [Theory]
    [InlineData("FastRemote 2.1 x", true)]
    [InlineData("FastRemote 3b x", true)]
    [InlineData("FastRemote x\nx", true)]
    [InlineData("FastRemote 02 x", true)]
    [InlineData("FastRemote 3", false)]
    [InlineData("FastRemote  x", false)]
    public void AnyOtherWholeWordThereIsANewerVersion(string start, bool newer)
    {
        Store().Save(Sample.Inventory());
        Store().Save(Sample.Inventory());
        File.WriteAllText(At("hosts2.json"), start);
        if (newer) Assert.Throws<NewerVersionException>(() => Store().Load());
        else Assert.Single(Store().Load().Inventory.Hosts);
    }

    // L5 is in SettingsTests.ABadValueIsNotSet.

    // L7
    [Fact]
    public void ATableHasALimitForSizeAndRows()
    {
        var rows = new StringBuilder("address\n");
        for (var i = 0; i < 20_000; i++) rows.Append("a.test\n");
        Assert.Equal((ImportProblem.None, 1, 19_999), Counts(Read("a.csv", rows.ToString())));
        Assert.Equal((ImportProblem.TooLarge, 0, 0), Counts(Read("a.csv", rows.Append("a.test\n").ToString())));
        var large = "address,note\na.test," + new string('n', 8 * 1024 * 1024);
        Assert.Equal((ImportProblem.TooLarge, 0, 0), Counts(Read("a.csv", large)));
        static (ImportProblem, int, int) Counts(Import.Result r) => (r.Problem, r.Added, r.Known);
    }

    [Fact]
    public void RecordsWithListsCompareByWhatIsInThem()
    {
        var host = Sample.Host("a", "a.test") with { Tags = ["x", "y"] };
        Assert.Equal(host, host with { Tags = ["x", "y"] });
        Assert.Equal(host.GetHashCode(), (host with { Tags = ["x", "y"] }).GetHashCode());
        Assert.NotEqual(host, host with { Tags = ["x"] });
        var smart = new SmartGroup { Id = Guid.NewGuid(), Name = "s", Tags = ["x"] };
        Assert.Equal(smart, smart with { Tags = ["x"] });
        Assert.Equal(smart with { Tags = [] }, new SmartGroup { Id = smart.Id, Name = "s" });
    }

    [Fact]
    public void ABatchTakesTheProtocolOfItsPreview()
    {
        var all = Sample.Inventory();
        var preview = Batch.Preview(all, "", "192.0.2.[1-2]", Protocol.Ssh);
        var added = Batch.Add(all, preview, all.Hosts[0] with { Account = Sample.Windows });
        Assert.All(added.Hosts.Skip(1), h => Assert.Equal((Protocol.Ssh, null), (h.Protocol, h.Account)));
    }

    [Fact]
    public void HostsOverTheLimitAreNotCalledKnown()
    {
        var full = new Inventory { Hosts = [.. Enumerable.Range(0, 4999).Select(i => Sample.Host($"h{i}", $"h{i}.test"))] };
        var result = Read("a.csv", "address\nh1.test\nnew1.test\nnew2.test\nnew2.test\n", full);
        Assert.Equal((1, 2, 1), (result.Added, result.Known, result.OverLimit));
        Assert.Equal(BatchProblem.TooMany, Batch.Preview(full, "", "n[1-2].test", Protocol.Rdp).Problem);
        Assert.Equal(BatchProblem.None, Batch.Preview(full, "", "n1.test", Protocol.Rdp).Problem);
    }

    [Fact]
    public void UndoKeepsNoEmptyStepAndTakesBackDefaultsAndSmartGroups()
    {
        var all = Sample.Inventory();
        var undo = new Undo();
        undo.Remember(all, all with { Hosts = [.. all.Hosts], Groups = [.. all.Groups] });
        undo.Remember(all, all with { Hosts = [all.Hosts[0] with { Allowed = "x" }] });
        Assert.False(undo.Can);

        var smart = new SmartGroup { Id = Guid.NewGuid(), Name = "s" };
        var changed = all with { Defaults = new() { Drives = "C" }, SmartGroups = [smart] };
        undo.Remember(all, changed);
        // A save that fails leaves the step for the next try.
        Assert.Throws<IOException>(() => undo.Back(changed, _ => throw new IOException()));
        Assert.True(undo.Can);
        Inventory? saved = null;
        var back = undo.Back(changed, next => saved = next);
        Assert.Same(back, saved);
        Assert.Null(back.Defaults);
        Assert.Empty(back.SmartGroups);
        Assert.False(undo.Can);
    }

    [Fact]
    public void BulkSaysWhatItLeftOut()
    {
        var all = Sample.Inventory();
        var ssh = Sample.Host("s", "s.test") with { Protocol = Protocol.Ssh, Tags = [.. Enumerable.Range(0, 20).Select(i => $"t{i}")] };
        all = all with { Hosts = [.. all.Hosts, ssh] };
        all.ChangeMany([Sample.Db, ssh.Id, Guid.NewGuid()], new() { Account = new(Sample.Windows), Group = new(Guid.NewGuid()), AddTags = ["new"] }, out var skipped);
        Assert.Equal((1, true), (skipped.NotFound, skipped.GroupGone));
        Assert.Equal([ssh.Id], skipped.AccountNotSet);
        Assert.Equal([ssh.Id], skipped.TagsNotAdded);
        all.ChangeMany([Sample.Db], new() { Favorite = true }, out var none);
        Assert.True(none.Nothing);
    }

    [Fact]
    public void ATagCountsMoreThanANote()
    {
        var all = new Inventory { Hosts = [Sample.Host("a", "a.test") with { Note = "blue" }, Sample.Host("b", "b.test") with { Note = "blue", Tags = ["blue"] }] };
        Assert.Equal(["b", "a"], new Search(all).Find("blue").Select(h => h.Name));
    }

    [Fact]
    public void AVisitFarAheadOfTheClockIsNotKept()
    {
        var host = Sample.Host("a", "a.test");
        var now = DateTimeOffset.UtcNow;
        var all = new Inventory { Hosts = [host], Recent = [new(host.Id, now.AddYears(1))] };
        Assert.Empty(all.Recent);
        Assert.Single(all.Visited(host.Id, now.AddHours(1)).Recent);
    }

    [Theory]
    [InlineData("\"protocol\":9")]
    [InlineData("\"place\":9")]
    public void ASmartGroupWithAnUnknownNumberIsRefused(string part)
    {
        var json = "{\"hosts\":[],\"groups\":[],\"accounts\":[],\"servers\":[],\"smartGroups\":[{\"id\":\"00000000-0000-0000-0000-000000000001\",\"name\":\"s\"," + part + "}]}";
        File.WriteAllText(At("hosts2.json"), json);
        Assert.Throws<InvalidDataException>(() => Store().Load());
    }

    [Fact]
    public void AProfileOfRdcManCountsWhereItIsDefined()
    {
        static string Profile(string user) => $"<credentialsProfiles><credentialsProfile><profileName scope=\"Local\">p</profileName><userName>{user}</userName></credentialsProfile></credentialsProfiles>";
        static string Group(string name, string own) => $"<group><properties><name>{name}</name></properties>{own}<logonCredentials inherit=\"None\"><profileName scope=\"File\">p</profileName></logonCredentials><server><properties><name>{name}.test</name></properties></server></group>";
        var all = Read("a.rdg", $"<RDCMan><file><properties><name>f</name></properties>{Group("one", Profile("first"))}{Group("two", Profile("second"))}{Group("three", "")}</file></RDCMan>").Inventory;
        Assert.Equal(["first", "second", null], all.Hosts.Select(h => all.AccountOf(h)?.User));
    }

    // Every option has to be known to every place that goes through them one by one.
    [Fact]
    public void EveryOptionIsCarriedEverywhere()
    {
        var properties = typeof(HostOptions).GetProperties().Where(p => p.Name != nameof(HostOptions.IsEmpty)).ToArray();
        Assert.Equal(Enum.GetNames<Option>(), properties.Select(p => p.Name));
        var group = new Group { Id = Guid.NewGuid(), Name = "g" };
        foreach (var property in properties)
        {
            var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            object value = type == typeof(bool) ? property.Name is "AdminSession" or "SmartSizing" or "Clipboard" or "BitmapCache" or "Reconnect" ? false : true
                : type == typeof(ScreenSize) ? new ScreenSize(800, 600) : type == typeof(string) ? property.Name == "Drives" ? "D" : "dark"
                : type.IsEnum ? Enum.GetValues(type).GetValue(1)! : property.Name == "ColorDepth" ? 32 : property.Name == "Scaling" ? 150 : 20;
            var one = new HostOptions();
            property.SetValue(one, value);
            Assert.False(one.IsEmpty, property.Name);
            Assert.Null(one.Without(Enum.Parse<Option>(property.Name)));

            var host = Sample.Host("a", "a.test", group.Id);
            var all = new Inventory { Groups = [group with { Options = one }], Hosts = [host] };
            var setting = typeof(Settings).GetProperty(property.Name)!.GetValue(all.SettingsOf(host))!;
            Assert.Equal(value, setting.GetType().GetProperty("Value")!.GetValue(setting));
            // Through the file and back.
            Store().Save(all);
            Assert.Equal(value, property.GetValue(Store().Load().Inventory.Groups[0].Options));
        }
    }

    [Fact]
    public void WhatATableDoesNotBringBackIsKnown()
    {
        var group = new Group { Id = Guid.NewGuid(), Name = "a/b", Place = Place.Development };
        var host = Sample.Host("n", "a.test", group.Id) with { Favorite = true, Note = "two\nlines " + new string('x', 300), Options = new() { Drives = "C" } };
        var all = new Inventory { Groups = [group, new() { Id = Guid.NewGuid(), Name = "empty" }], Hosts = [host] };
        var back = Import.Add(new Inventory(), "a.csv", Export.Csv(all), new DateOnly(2026, 1, 2)).Inventory;
        var one = Assert.Single(back.Hosts);
        Assert.Equal((false, null, 200), (one.Favorite, one.Options, one.Note.Length));
        Assert.StartsWith("two lines x", one.Note);
        Assert.Equal(["a／b", "匯入 a.csv 2026-01-02"], back.GroupsOf(one).Select(g => g.Name));
        Assert.Equal(2, back.Groups.Count);
    }
}

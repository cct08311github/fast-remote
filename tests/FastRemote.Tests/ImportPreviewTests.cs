using System.Text;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class ImportPreviewTests
{
    private static readonly Guid Servers = Guid.NewGuid(), Ops = Guid.NewGuid();

    /// <summary>A group that shares everything and has a saved password, with one host in it.</summary>
    private static Inventory List => new()
    {
        Accounts = [new Account { Id = Ops, Name = "ops", User = "ops", Secret = [1] }],
        Groups = [new Group { Id = Servers, Name = "伺服器", Account = Ops, Options = new() { Clipboard = true, Drives = "D", Printers = true, SerialPorts = true, SmartCards = true } }],
        Hosts = [new Host { Id = Guid.NewGuid(), Name = "old", Address = "192.0.2.1", Group = Servers }],
    };

    private static HashSet<Guid> All(Preview preview) => [.. preview.Lines.Where(l => l.State == LineState.New).Select(l => l.Id)];

    private static void SharesAndHoldsNothing(Inventory list, int hosts)
    {
        var added = list.Hosts.Where(h => h.Name != "old").ToList();
        Assert.Equal(hosts, added.Count);
        Assert.All(added, h =>
        {
            var settings = list.SettingsOf(h);
            Assert.False(settings.Clipboard.Value);
            Assert.Equal("", settings.Drives.Value);
            Assert.False(settings.Printers.Value || settings.SerialPorts.Value || settings.SmartCards.Value);
            Assert.Null(h.Allowed);
            Assert.False(list.MaySendPassword(h));
        });
    }

    [Fact]
    public void Two_columns_go_into_the_chosen_group_and_say_why_a_line_is_left_out()
    {
        var now = List;
        var preview = Import.Pasted(now, "web\t192.0.2.2\nsame\t192.0.2.1\nagain\t192.0.2.2\nbad\tnot an address\n192.0.2.3\n", Protocol.Rdp, Servers);
        Assert.Equal([LineState.New, LineState.InList, LineState.Twice, LineState.Unusable, LineState.New], preview.Lines.Select(l => l.State));
        Assert.Equal(["web", "same", "again", "bad", "192.0.2.3"], preview.Lines.Select(l => l.Name));
        Assert.Equal("伺服器", preview.Lines[0].Group);
        Assert.False(preview.NewGroup);
        var saved = Import.Save(now, preview, All(preview));
        Assert.Equal((2, 0), (saved.Added, saved.Already));
        Assert.All(saved.Inventory.Hosts, h => Assert.Equal(Servers, h.Group));
        SharesAndHoldsNothing(saved.Inventory, 2);
        Assert.Equal(now.Accounts, saved.Inventory.Accounts);
        Assert.Empty(saved.Inventory.Servers);
    }

    [Fact]
    public void A_line_of_names_is_read_as_one_only_when_it_is_one()
    {
        // "server" is also a name for the column of addresses.
        Assert.Equal("server", Import.Pasted(new Inventory(), "server\t192.0.2.2", Protocol.Rdp, null).Lines.Single().Name);
        var named = Import.Pasted(new Inventory(), "位址\t名稱\t協定\t帳號\n192.0.2.2\tweb\t\troot", Protocol.Ssh, null);
        var one = Assert.Single(named.Lines);
        Assert.Equal(("web", "192.0.2.2", Protocol.Ssh, 22), (one.Name, one.Address, one.Protocol, one.Port));
        var saved = Import.Save(new Inventory(), named, All(named)).Inventory;
        var account = Assert.Single(saved.Accounts);
        Assert.Equal(("root", null as byte[]), (account.User, account.Secret));
        Assert.Equal(account.Id, saved.Hosts.Single().Account);
    }

    [Theory]
    [InlineData(Protocol.Ssh, "", @"EXAMPLE\Demo")]
    [InlineData(Protocol.Rdp, "EXAMPLE", "Demo")]
    public void ABackslashSeparatesADomainOnlyForRemoteDesktop(Protocol protocol, string domain, string user)
    {
        var empty = new Inventory();
        var preview = Import.Pasted(empty, "位址\t帳號\n192.0.2.21\tEXAMPLE\\Demo\n192.0.2.22\texample\\Demo", protocol, null);
        Assert.Equal(@"EXAMPLE\Demo", preview.Lines[0].User);
        var saved = Import.Save(empty, preview, All(preview)).Inventory;
        var first = saved.AccountOf(saved.Hosts[0])!;
        Assert.Equal((domain, user), (first.Domain, first.User));
        Assert.Equal(protocol == Protocol.Ssh ? 2 : 1, saved.Accounts.Count);
        if (protocol == Protocol.Ssh) Assert.Equal(@"example\Demo", saved.AccountOf(saved.Hosts[1])!.User);
    }

    [Fact]
    public void AManuallyEnteredSshNameComesBackWholeFromCsv()
    {
        var account = new Account { Id = Guid.NewGuid(), Name = "sample", Protocol = Protocol.Ssh, User = @"EXAMPLE\Demo" };
        var host = new Host { Id = Guid.NewGuid(), Name = "one", Address = "192.0.2.21", Protocol = Protocol.Ssh, Account = account.Id };
        var original = new Inventory { Hosts = [host], Accounts = [account] };
        var back = Import.Add(new Inventory(), "sample.csv", Export.Csv(original)).Inventory;
        var imported = back.AccountOf(Assert.Single(back.Hosts))!;
        Assert.Equal((account.User, ""), (imported.User, imported.Domain));
    }

    [Theory]
    [InlineData(Protocol.Ssh, false, "Demo")]
    [InlineData(Protocol.Ssh, true, "Demo")]
    [InlineData(Protocol.Rdp, false, "demo")]
    [InlineData(Protocol.Rdp, true, "demo")]
    public void User_name_case_in_a_new_or_existing_list_follows_the_protocol(Protocol protocol, bool existing, string second)
    {
        var first = new Account { Id = Guid.NewGuid(), Protocol = protocol, Name = "sample", User = "demo" };
        var before = new Inventory { Accounts = existing ? [first] : [] };
        var preview = Import.Pasted(before, "位址\t帳號\n192.0.2.21\tdemo\n192.0.2.22\tDemo\n192.0.2.23\tdemo", protocol, null);
        Assert.Equal(["demo", second, "demo"], preview.Lines.Select(l => l.User));
        if (existing) Assert.Equal(first.Id, preview.After.Hosts[0].Account);

        var saved = Import.Save(before, preview, All(preview)).Inventory;
        Assert.Equal(["demo", second, "demo"], saved.Hosts.Select(h => saved.AccountOf(h)!.User));
        Assert.Equal(protocol == Protocol.Ssh ? 2 : 1, saved.Accounts.Count);
        Assert.Equal(saved.Hosts[0].Account, saved.Hosts[2].Account);
        if (existing) Assert.Equal(first.Id, saved.Hosts[0].Account);
    }

    [Theory]
    [InlineData(Protocol.Ssh, "Demo")]
    [InlineData(Protocol.Rdp, "demo")]
    public void Saving_rechecks_user_name_case_if_the_list_changed_after_preview(Protocol protocol, string expected)
    {
        var before = new Inventory();
        var preview = Import.Pasted(before, "位址\t帳號\n192.0.2.21\tDemo", protocol, null);
        var added = new Account { Id = Guid.NewGuid(), Protocol = protocol, Name = "sample", User = "demo" };
        var now = before with { Accounts = [added] };
        var saved = Import.Save(now, preview, All(preview)).Inventory;
        var host = Assert.Single(saved.Hosts);
        Assert.Equal(expected, saved.AccountOf(host)!.User);
        Assert.Equal(protocol == Protocol.Rdp, host.Account == added.Id);
    }

    [Fact]
    public void A_group_column_gives_a_new_group_that_shares_nothing()
    {
        var now = List;
        var preview = Import.Pasted(now, "名稱\t位址\t群組\nweb\t192.0.2.2\t伺服器", Protocol.Rdp, Servers);
        Assert.True(preview.NewGroup);
        Assert.EndsWith(" / 伺服器", preview.Lines.Single().Group);
        var saved = Import.Save(now, preview, All(preview)).Inventory;
        SharesAndHoldsNothing(saved, 1);
        Assert.NotEqual(Servers, saved.Hosts.Last().Group);
    }

    [Fact]
    public void A_pattern_shares_nothing_and_marks_what_is_there()
    {
        var now = List;
        var (preview, problem) = Import.Patterned(now, "", "192.0.2.[1-3]", Protocol.Rdp, 0, Servers);
        Assert.Equal(BatchProblem.None, problem);
        Assert.Equal([LineState.InList, LineState.New, LineState.New], preview.Lines.Select(l => l.State));
        SharesAndHoldsNothing(Import.Save(now, preview, All(preview)).Inventory, 2);
        Assert.Equal(LineState.Twice, Import.Patterned(now, "", "host{a,a}", Protocol.Rdp, 0, null).Preview.Lines[1].State);
    }

    [Fact]
    public void A_file_is_added_line_by_line_with_only_the_groups_that_are_needed()
    {
        const string rdg = """
            <RDCMan><file><properties><name>f</name></properties>
              <group><properties><name>甲</name></properties><server><properties><name>192.0.2.2</name></properties></server></group>
              <group><properties><name>乙</name></properties><server><properties><name>192.0.2.3</name></properties></server></group>
              <server><properties><name>192.0.2.1</name></properties></server>
              <server><properties><displayName>壞</displayName><name>no address</name></properties></server>
            </file></RDCMan>
            """;
        var now = List;
        var preview = Import.Files(now, [("a.rdg", Encoding.UTF8.GetBytes(rdg)), ("b.xml", Encoding.UTF8.GetBytes("<Other/>"))]);
        Assert.Contains("b.xml", preview.Refused);
        Assert.Equal(2, preview.Lines.Count(l => l.State == LineState.New));
        Assert.Equal("壞", preview.Lines.Single(l => l.State == LineState.Unusable).Name);
        var chosen = preview.Lines.Single(l => l.Address == "192.0.2.2").Id;
        var saved = Import.Save(now, preview, new HashSet<Guid> { chosen }).Inventory;
        Assert.Equal(["192.0.2.1", "192.0.2.2"], saved.Hosts.Select(h => h.Address));
        Assert.DoesNotContain(saved.Groups, g => g.Name == "乙");
        Assert.Contains(saved.Groups, g => g.Name == "甲");
        SharesAndHoldsNothing(saved, 1);
        Assert.Same(now, Import.Save(now, preview, new HashSet<Guid>()).Inventory);
    }

    [Fact]
    public void Each_new_line_says_the_account_and_where_it_comes_from()
    {
        var lines = Import.Pasted(List, "名稱\t位址\t帳號\nown\t192.0.2.2\tCORP\\root\ngroup\t192.0.2.3\t\nssh\t192.0.2.4\t", Protocol.Rdp, Servers).Lines;
        Assert.Equal(("CORP\\root", false), (lines[0].User, lines[0].UserFromGroup));
        Assert.Equal(("ops", true), (lines[1].User, lines[1].UserFromGroup));
        // The account of the group is for RDP only.
        var ssh = Import.Pasted(List, "192.0.2.9", Protocol.Ssh, Servers).Lines.Single();
        Assert.Equal(("", false), (ssh.User, ssh.UserFromGroup));
    }

    [Fact]
    public void Too_many_groups_is_not_said_as_a_group_that_is_gone()
    {
        var full = new Inventory { Groups = [.. Enumerable.Range(0, Import.MostGroupsInAll).Select(i => new Group { Id = Guid.NewGuid(), Name = $"g{i}" })] };
        var preview = Import.Pasted(new Inventory(), "名稱\t位址\t群組\nweb\t192.0.2.2\ta", Protocol.Rdp, null);
        var saved = Import.Save(full, preview, All(preview));
        Assert.Equal(SaveProblem.TooManyGroups, saved.Problem);
        Assert.Same(full, saved.Inventory);
    }

    [Fact]
    public void The_chosen_files_have_limits()
    {
        Assert.Null(Import.TooMuch(Import.MostFiles, Import.LargestFile, Import.LargestFiles));
        string?[] why = [Import.TooMuch(Import.MostFiles + 1, 1, 1), Import.TooMuch(1, Import.LargestFile + 1, 1), Import.TooMuch(3, 1, Import.LargestFiles + 1)];
        Assert.All(why, w => Assert.NotNull(w));
        Assert.Equal(3, why.Distinct().Count());
    }

    [Fact]
    public void A_list_that_has_changed_is_looked_through_again_when_saving()
    {
        var before = List;
        var preview = Import.Pasted(before, "名稱\t位址\t帳號\nweb\t192.0.2.2\troot\nnew\t192.0.2.3\troot", Protocol.Rdp, Servers);
        var root = new Account { Id = Guid.NewGuid(), Name = "root", User = "root", Secret = [9] };
        var now = before with
        {
            Accounts = [.. before.Accounts, root],
            Hosts = [.. before.Hosts, new Host { Id = Guid.NewGuid(), Name = "old", Address = "192.0.2.2", Group = Servers }],
        };
        var saved = Import.Save(now, preview, All(preview));
        Assert.Equal((1, 1), (saved.Added, saved.Already));
        var added = saved.Inventory.Hosts.Single(h => h.Address == "192.0.2.3");
        // Never the account that has a password by now.
        Assert.Null(saved.Inventory.Accounts.Single(a => a.Id == added.Account).Secret);

        var gone = Import.Save(before with { Groups = [], Hosts = [] }, preview, All(preview));
        Assert.Equal(SaveProblem.GroupGone, gone.Problem);
        Assert.Empty(gone.Inventory.Hosts);
    }
}

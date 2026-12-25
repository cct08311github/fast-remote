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
        Assert.True(gone.GroupGone);
        Assert.Empty(gone.Inventory.Hosts);
    }
}

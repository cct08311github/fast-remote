using System.Text;
using FastRemote.Core;
using FastRemote.Terminal;
using Xunit;

namespace FastRemote.Tests;

public sealed class ImportTests
{
    private static Import.Result Csv(string text, Inventory? to = null) => Import.Add(to ?? new Inventory(), "hosts.csv", Encoding.UTF8.GetBytes(text));

    [Fact]
    public void ReadsATable()
    {
        var result = Csv("名稱,位址,協定,連接埠,群組,帳號,備註,密碼\r\n報表主機,192.0.2.1,RDP,,正式環境/報表,CORP\\ops,\"第一行\n第二行, \"\"甲\"\"\",secret\r\n批次,batch.example.test:2222,ssh,,正式環境,root,\r\n");
        Assert.Equal((2, 0, 0), (result.Added, result.Known, result.Unreadable));
        var (first, second) = (result.Inventory.Hosts[0], result.Inventory.Hosts[1]);
        Assert.Equal("正式環境 / 報表", Sample.Imported(result.Inventory, first));
        Assert.Equal(Place.Production, result.Inventory.PlaceOf(first));
        Assert.Equal(("CORP", "ops"), (result.Inventory.AccountOf(first)!.Domain, result.Inventory.AccountOf(first)!.User));
        Assert.Equal((2222, Protocol.Ssh), (second.RealPort, second.Protocol));
        // The column with passwords is not kept anywhere.
        Assert.DoesNotContain("secret", string.Concat(result.Inventory.Hosts) + string.Concat(result.Inventory.Accounts), StringComparison.Ordinal);
        Assert.All(result.Inventory.Accounts, a => Assert.Null(a.Secret));
    }

    [Fact]
    public void LeavesKnownHostsAndCountsWhatItCannotRead()
    {
        var first = Csv("name,address\na,192.0.2.1\n");
        var second = Csv("name\taddress\tport\nother\t192.0.2.1\t3389\nb\t192.0.2.2\tabc\nc\t-oProxyCommand=x\t\nd\t192.0.2.3 /admin\t\n", first.Inventory);
        Assert.Equal((0, 1, 3), (second.Added, second.Known, second.Unreadable));
        Assert.Equal("a", Assert.Single(second.Inventory.Hosts).Name);
    }

    [Fact]
    public void ReadsRdpFilesAndOldChineseText()
    {
        var rdp = Import.Add(new Inventory(), "財報.rdp", [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("full address:s:192.0.2.9:3390\r\nusername:s:ops\r\ndomain:s:CORP\r\npassword 51:b:0100")]);
        var host = Assert.Single(rdp.Inventory.Hosts);
        Assert.Equal(("財報", "192.0.2.9", 3390), (host.Name, host.Address, host.Port));
        Assert.Null(Assert.Single(rdp.Inventory.Accounts).Secret);
        var big5 = CodePagesEncodingProvider.Instance.GetEncoding(950)!.GetBytes("名稱,位址\n資料庫,192.0.2.1\n");
        Assert.Equal("資料庫", Import.Add(new Inventory(), "a.csv", big5).Inventory.Hosts[0].Name);
        Assert.Equal(1, Import.Add(new Inventory(), "a.csv", [1, 2, 3]).Unreadable);
    }

    [Fact]
    public void AnImportedHostDoesNotGetASavedPassword()
    {
        var group = new Group { Id = Guid.NewGuid(), Name = "正式環境", Account = Guid.NewGuid() };
        var inventory = new Inventory { Groups = [group], Accounts = [new() { Id = group.Account.Value, Name = "a", User = "a", Secret = [1] }] };
        var added = Csv("name,address,group\nx,192.0.2.7,正式環境\n", inventory).Inventory;
        var host = added.Hosts[0];
        // Not the group of that name which is there, and so not its account.
        Assert.Null(added.AccountOf(host));
        Assert.NotEqual(group.Id, host.Group);
        Assert.False(added.MaySendPassword(host));
        // Only once the person has moved it there.
        host = host with { Group = group.Id };
        Assert.False(added.MaySendPassword(host));
        host = host with { Allowed = added.AllowanceFor(host) };
        Assert.True(added.MaySendPassword(host));
        Assert.False(added.MaySendPassword(host with { Address = "192.0.2.8" }));
        Assert.False(added.MaySendPassword(host with { Port = 1 }));
        Assert.False((added with { Groups = [group with { Account = null }] }).MaySendPassword(host));
    }

    [Theory]
    [InlineData("server", "server", 0)]
    [InlineData("server:1", "server", 1)]
    [InlineData("[::1]:22", "::1", 22)]
    [InlineData("fe80::1", "fe80::1", 0)]
    [InlineData("a b", null, 0)]
    [InlineData("a:b", null, 0)]
    [InlineData("a:70000", null, 0)]
    [InlineData("-x", null, 0)]
    [InlineData("a/b", null, 0)]
    [InlineData("", null, 0)]
    public void SplitsAddresses(string text, string? host, int port) => Assert.Equal(host is null ? null : (host, port), Address.Split(text));

    [Fact]
    public void PastedTextLosesHiddenCommands()
    {
        Assert.Equal("ls\rrm\t", Paste.Prepare("l\u0003s\r\nr\u009bm\t\u007f", false));
        Assert.Equal("\e[200~a[201~b\e[201~", Paste.Prepare("a\e[201~b", true));
        Assert.Equal((1, 2), (Paste.Lines("a\n"), Paste.Lines("a\r\nb")));
    }

    [Fact]
    public void KeysAreThoseOfXterm()
    {
        Assert.Equal("\e[A", Keys.Sequence(TerminalKey.Up));
        Assert.Equal("\eOA", Keys.Sequence(TerminalKey.Up, applicationArrows: true));
        Assert.Equal("\e[1;5C", Keys.Sequence(TerminalKey.Right, control: true, applicationArrows: true));
        Assert.Equal(("\eOP", "\e[15~", "\e[17~", "\e[21~", "\e[24~"), (Keys.Sequence(TerminalKey.F1), Keys.Sequence(TerminalKey.F5), Keys.Sequence(TerminalKey.F6), Keys.Sequence(TerminalKey.F10), Keys.Sequence(TerminalKey.F12)));
        Assert.Equal("\e[3;2~", Keys.Sequence(TerminalKey.Delete, shift: true));
        Assert.Equal(("\u0003", "\e", "\0"), (Keys.Control('c'), Keys.Control('['), Keys.Control(' ')));
    }

    [Theory]
    [InlineData("server\u202e01")]
    [InlineData("server\u200b01")]
    [InlineData("s\u0435rver")]
    [InlineData("2130706433")]
    [InlineData("0x7f.1")]
    [InlineData("127.1")]
    [InlineData("010.0.0.1")]
    public void Refuses_an_address_that_reads_like_another(string text) => Assert.Null(Address.Split(text));

    [Theory]
    [InlineData("db-01.example.test:3390", "db-01.example.test", 3390)]
    [InlineData("WEB_01", "WEB_01", 0)]
    [InlineData("192.0.2.11", "192.0.2.11", 0)]
    [InlineData("[2001:DB8::1]:22", "2001:db8::1", 22)]
    public void Takes_the_usual_addresses(string text, string host, int port) => Assert.Equal((host, port), Address.Split(text));
}

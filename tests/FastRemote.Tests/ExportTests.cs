using System.Text;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class ExportTests
{
    private static string Text(Inventory inventory) => Encoding.UTF8.GetString(Export.Csv(inventory));

    [Theory]
    [InlineData("=1+1")]
    [InlineData("+cmd|' /C calc'!A0")]
    [InlineData("-old")]
    [InlineData("@SUM(A1)")]
    [InlineData("＝1")]
    [InlineData("'=quoted already")]
    [InlineData("''-twice")]
    [InlineData("'plain")]
    [InlineData("a \"b\", c; d")]
    [InlineData("normal")]
    public void NamesComeBackAsTheyWere(string name)
    {
        var all = new Inventory { Hosts = [Sample.Host(name, "a.test") with { Note = name }] };
        var text = Text(all);
        var back = Import.Add(new Inventory(), "a.csv", Export.Csv(all)).Inventory.Hosts.Single();
        Assert.Equal((name, name), (back.Name, back.Note));
        var cell = text.Split("\r\n")[1];
        if (name.TrimStart('\'')[0] is '=' or '+' or '-' or '@' or '＝') Assert.StartsWith("\"'", cell);
        else Assert.StartsWith("\"" + name.Replace("\"", "\"\""), cell);
    }

    [Theory]
    [InlineData("  =1")]
    [InlineData("\t=1")]
    [InlineData("\r=1")]
    [InlineData("\n@1")]
    [InlineData("\u3000+1")]
    public void MarksACellAfterSpacesToo(string note)
    {
        var all = new Inventory { Hosts = [Sample.Host("a", "a.test") with { Note = note }] };
        // After a line end or a tab inside the cell the part that follows is marked too.
        var marked = note[0] is '\t' or '\r' or '\n' ? $"{note[0]}'{note[1..]}" : note;
        Assert.Contains("\"'" + marked, Text(all));
    }

    [Fact]
    public void GivesAwayNoSecretAndComesBackWhole()
    {
        var all = Sample.Inventory();
        var account = all.Accounts[0] with { Name = "ACCOUNT-NAME", Domain = "CORP", Secret = Encoding.UTF8.GetBytes("SECRET-BYTES") };
        all = all with
        {
            Accounts = [account],
            Servers = [new("192.0.2.40", 22, "ssh-ed25519", "FINGERPRINT")],
            Groups = [all.Groups[0], all.Groups[1] with { Name = "a/b\\c" }],
            Hosts =
            [
                all.Hosts[0] with { Tags = ["sql", "=night"], KeyFile = "KEYFILE" },
                Sample.Host("six", "2001:db8::5") with { Protocol = Protocol.Ssh, Port = 2200 },
            ],
        };
        all = all with { Hosts = [all.Hosts[0] with { Allowed = all.AllowanceFor(all.Hosts[0]) }, all.Hosts[1]] };
        var bytes = Export.Csv(all);
        Assert.Equal(Encoding.UTF8.Preamble.ToArray(), bytes[..3]);
        var text = Text(all);
        foreach (var secret in new[] { "SECRET", Convert.ToBase64String(account.Secret!), "ACCOUNT-NAME", "FINGERPRINT", "KEYFILE", "Rdp 192.0.2.11" })
            Assert.DoesNotContain(secret, text);

        var back = Import.Add(new Inventory(), "a.csv", bytes);
        Assert.Equal((2, 0, 0), (back.Added, back.Known, back.Unreadable));
        var (first, second) = (back.Inventory.Hosts[0], back.Inventory.Hosts[1]);
        Assert.Equal("正式環境 / a／b＼c", Sample.Imported(back.Inventory, first));
        Assert.Equal(["sql", "=night"], first.Tags);
        Assert.Equal(("CORP", "admin"), (back.Inventory.AccountOf(first)!.Domain, back.Inventory.AccountOf(first)!.User));
        Assert.Equal((Protocol.Ssh, "2001:db8::5", 2200), (second.Protocol, second.Address, second.Port));
        Assert.Null(back.Inventory.AccountOf(second));
        Assert.All(back.Inventory.Hosts, h => Assert.Null(h.Allowed));
        Assert.Single(Encoding.UTF8.GetString(Export.Csv(all, [all.Hosts[1]])).Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1));
    }
}

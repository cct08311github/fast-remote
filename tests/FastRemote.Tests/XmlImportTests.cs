using System.Text;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class XmlImportTests
{
    private static Import.Result Read(string name, string text, Inventory? to = null) => Import.Add(to ?? new Inventory(), name, Encoding.UTF8.GetBytes(text));

    private const string Rdg = """
        <?xml version="1.0" encoding="utf-8"?>
        <RDCMan programVersion="2.7" schemaVersion="3">
          <file>
            <credentialsProfiles>
              <credentialsProfile inherit="None"><profileName scope="Local">ops</profileName><userName>opsuser</userName><password>HIDDEN-1</password><domain>CORP</domain></credentialsProfile>
            </credentialsProfiles>
            <properties><expanded>True</expanded><name>Servers</name></properties>
            <logonCredentials inherit="None"><profileName scope="Local">Custom</profileName><userName>admin</userName><password>HIDDEN-2</password><domain>.</domain></logonCredentials>
            <connectionSettings inherit="None"><port>3390</port></connectionSettings>
            <group>
              <properties><name>正式</name></properties>
              <group>
                <properties><name>DB/SQL</name></properties>
                <logonCredentials inherit="None"><profileName scope="File">ops</profileName></logonCredentials>
                <server>
                  <properties><displayName>DB1</displayName><name>192.0.2.1</name><comment>first&#10;second</comment></properties>
                </server>
                <smartGroup><properties><name>not a group</name></properties><ruleGroup operator="All" /></smartGroup>
              </group>
              <server>
                <properties><displayName>Ev&#x202E;il</displayName><name>192.0.2.2</name></properties>
                <logonCredentials inherit="FromParent" />
                <connectionSettings inherit="None"><port>3391</port></connectionSettings>
              </server>
            </group>
            <server><properties><name>not an address</name></properties></server>
          </file>
          <connected /><favorites><server>Servers\DB1</server></favorites><recentlyUsed><server><name>192.0.2.200</name></server></recentlyUsed>
        </RDCMan>
        """;

    [Fact]
    public void ReadsRdcMan()
    {
        var result = Read("list.rdg", Rdg);
        Assert.Equal((ImportProblem.None, 2, 0, 1), (result.Problem, result.Added, result.Known, result.Unreadable));
        var all = result.Inventory;
        var (first, second) = (all.Hosts[0], all.Hosts[1]);
        Assert.Equal(("DB1", 3390, "first second"), (first.Name, first.Port, first.Note));
        Assert.Equal("Servers / 正式 / DB/SQL", Sample.Imported(all, first));
        Assert.Equal(("CORP", "opsuser"), (all.AccountOf(first)!.Domain, all.AccountOf(first)!.User));
        Assert.Equal(("Evil", 3391), (second.Name, second.Port));
        Assert.Equal("Servers / 正式", Sample.Imported(all, second));
        Assert.Equal((".", "admin"), (all.AccountOf(second)!.Domain, all.AccountOf(second)!.User));
        Assert.All(all.Accounts, a => Assert.Null(a.Secret));
        Assert.DoesNotContain("HIDDEN", string.Concat(all.Hosts) + string.Concat(all.Accounts) + string.Concat(all.Groups));
    }

    [Fact]
    public void ReadsTheOldFormOfRdcMan()
    {
        var result = Read("old.rdg", """
            <RDCMan schemaVersion="1"><version>2.2</version><file><properties><name>f</name></properties>
              <group><properties><name>g</name></properties>
                <server><name>192.0.2.5</name><displayName>five</displayName><comment>c</comment><logonCredentials inherit="None"><userName>u</userName><password>p</password></logonCredentials></server>
              </group></file></RDCMan>
            """);
        var host = Assert.Single(result.Inventory.Hosts);
        Assert.Equal(("five", "192.0.2.5", "c", "f / g"), (host.Name, host.Address, host.Note, Sample.Imported(result.Inventory, host)));
        Assert.Equal("u", result.Inventory.AccountOf(host)!.User);
    }

    private const string MRemote = """
        <?xml version="1.0" encoding="utf-8"?>
        <mrng:Connections xmlns:mrng="http://mremoteng.org" Name="Connections" FullFileEncryption="false" Protected="HIDDEN-0" ConfVersion="2.6">
          <Node Name="Prod" Type="Container" Username="admin" Password="HIDDEN-1" Domain="CORP" Port="3389" Protocol="RDP" Descr="folder">
            <Node Name="Linux" Type="Container" Username="root" Password="HIDDEN-2" Port="2222" Protocol="SSH2" InheritDomain="false">
              <Node Name="web" Type="Connection" Hostname="web.test" Port="22" Protocol="RDP" InheritUsername="True" InheritPort="True" InheritProtocol="True" Password="HIDDEN-3" />
            </Node>
            <Node Name="win" Type="Connection" Hostname="192.0.2.8" Port="3389" Protocol="RDP" InheritUsername="true" InheritDomain="True" InheritDescription="True" Password="HIDDEN-4"></Node>
            <Node Name="screen" Type="Connection" Hostname="192.0.2.9" Port="5901" Protocol="VNC" />
            <Node Name="old" Type="Connection" Hostname="192.0.2.10" Protocol="SSH1" Port="22" />
            <Node Name="tel" Type="Connection" Hostname="192.0.2.11" Protocol="Telnet" Port="23" />
            <Node Name="bad" Type="Connection" Hostname="192.0.2.12" Protocol="RDP" Port="abc" />
          </Node>
        </mrng:Connections>
        """;

    [Fact]
    public void ReadsMRemoteNg()
    {
        var result = Read("confCons.xml", MRemote);
        Assert.Equal((ImportProblem.None, 3, 0, 3), (result.Problem, result.Added, result.Known, result.Unreadable));
        var all = result.Inventory;
        var (web, win, screen) = (all.Hosts[0], all.Hosts[1], all.Hosts[2]);
        Assert.Equal((Protocol.Ssh, 2222, "Prod / Linux"), (web.Protocol, web.Port, Sample.Imported(all, web)));
        Assert.Equal("root", all.AccountOf(web)!.User);
        Assert.Equal(("CORP", "admin", "folder"), (all.AccountOf(win)!.Domain, all.AccountOf(win)!.User, win.Note));
        Assert.Equal((Protocol.Vnc, 5901), (screen.Protocol, screen.Port));
        Assert.All(all.Accounts, a => Assert.Null(a.Secret));
        Assert.DoesNotContain("HIDDEN", string.Concat(all.Hosts) + string.Concat(all.Accounts) + string.Concat(all.Groups));
    }

    [Theory]
    [InlineData("<!DOCTYPE x [<!ENTITY a \"aaaaaaaaaa\"><!ENTITY b \"&a;&a;&a;&a;&a;&a;&a;&a;\">]><Connections><Node Name=\"&b;\" Hostname=\"a.test\" Protocol=\"RDP\"/></Connections>", ImportProblem.Broken)]
    [InlineData("<!DOCTYPE RDCMan SYSTEM \"http://example.test/x.dtd\"><RDCMan/>", ImportProblem.Broken)]
    [InlineData("<?xml version=\"1.0\"?><!DOCTYPE Connections [<!ENTITY x SYSTEM \"file:///etc/hosts\">]><Connections><Node Name=\"&x;\"/></Connections>", ImportProblem.Broken)]
    [InlineData("<Connections><Node Name=\"a\" Type=\"Connection\" Hostname=\"a.test\" Protocol=\"RDP\"/>", ImportProblem.Broken)]
    [InlineData("<Connections><Node Name=\"&#1;\"/></Connections>", ImportProblem.Broken)]
    [InlineData("<?xml version=\"1.0\" encoding=\"big5\"?><Connections/>", ImportProblem.Broken)]
    [InlineData("not xml", ImportProblem.Broken)]
    [InlineData("", ImportProblem.Broken)]
    [InlineData("<html/>", ImportProblem.NotRecognized)]
    [InlineData("<Connections FullFileEncryption=\"True\">QUJD</Connections>", ImportProblem.Encrypted)]
    public void TakesNothingFromAFileThatIsWrong(string text, ImportProblem expected)
    {
        var before = Sample.Inventory();
        var result = Read("x.xml", text, before);
        Assert.Equal((expected, 0, 1), (result.Problem, result.Added, result.Unreadable));
        Assert.Same(before, result.Inventory);
    }

    private static string Nested(string root, string open, string close, int depth, string middle) =>
        $"<{root}>{string.Concat(Enumerable.Repeat(open, depth))}{middle}{string.Concat(Enumerable.Repeat(close, depth))}</{root}>";

    [Fact]
    public void HasALimitForGroupsInGroups()
    {
        const string connection = "<Node Name=\"a\" Type=\"Connection\" Hostname=\"a.test\" Protocol=\"RDP\"/>";
        string Folders(int depth) => Nested("Connections", "<Node Name=\"g\" Type=\"Container\">", "</Node>", depth, connection);
        var result = Read("a.xml", Folders(20));
        // Twenty of the file and the one of the import.
        Assert.Equal((1, 21), (result.Added, result.Inventory.GroupsOf(result.Inventory.Hosts[0]).Count()));
        Assert.Equal(ImportProblem.TooDeep, Read("a.xml", Folders(21)).Problem);
        Assert.Equal(ImportProblem.TooDeep, Read("a.xml", Folders(100_000)).Problem);

        // The file is the outermost group of RDCMan.
        string Groups(int depth) => Nested("RDCMan", "", "", 0, "<file>" + string.Concat(Enumerable.Repeat("<group><properties><name>g</name></properties>", depth))
            + "<server><properties><name>a.test</name></properties></server>" + string.Concat(Enumerable.Repeat("</group>", depth)) + "</file>");
        Assert.Equal(1, Read("a.rdg", Groups(19)).Added);
        Assert.Equal(ImportProblem.TooDeep, Read("a.rdg", Groups(20)).Problem);
        // Any element counts for the depth, known or not.
        Assert.Equal(ImportProblem.NotRecognized, Read("a.rdg", Nested("x", "<y>", "</y>", 100, "")).Problem);
        Assert.Equal(ImportProblem.TooDeep, Read("a.rdg", Nested("RDCMan", "<y>", "</y>", 65, "")).Problem);
        Assert.Equal(ImportProblem.None, Read("a.rdg", Nested("RDCMan", "<y>", "</y>", 64, "")).Problem);
    }

    [Fact]
    public void HasALimitForHostsAndCharacters()
    {
        string Many(int n) => "<Connections>" + string.Concat(Enumerable.Range(0, n).Select(i => $"<Node Name=\"h{i}\" Type=\"Connection\" Hostname=\"h{i}.test\" Protocol=\"RDP\"/>")) + "</Connections>";
        Assert.Equal(5000, Read("a.xml", Many(5000)).Added);
        Assert.Equal(ImportProblem.TooLarge, Read("a.xml", Many(5001)).Problem);
        var servers = string.Concat(Enumerable.Range(0, 5001).Select(i => $"<server><properties><name>h{i}.test</name></properties></server>"));
        Assert.Equal(ImportProblem.TooLarge, Read("a.rdg", $"<RDCMan><file>{servers}</file></RDCMan>").Problem);
        Assert.Equal(ImportProblem.Broken, Read("a.xml", $"<Connections><!--{new string('x', 33 * 1024 * 1024)}--></Connections>").Problem);
    }

    [Fact]
    public void ReadsUtf16AndLeavesKnownHosts()
    {
        var first = Read("a.rdg", Rdg);
        var again = Import.Add(first.Inventory, "a.rdg", [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(Rdg.Replace("utf-8", "utf-16"))]);
        Assert.Equal((0, 2), (again.Added, again.Known));
    }

    [Fact]
    public void NeverFailsOtherThanWithACode()
    {
        var bytes = Encoding.UTF8.GetBytes(Rdg);
        for (var length = 0; length < bytes.Length; length++) Import.Add(new Inventory(), "a.rdg", bytes[..length]);
        var random = new Random(1);
        for (var i = 0; i < 3000; i++)
        {
            var copy = Encoding.UTF8.GetBytes(i % 2 == 0 ? Rdg : MRemote);
            for (var n = 0; n < 1 + i % 5; n++) copy[random.Next(copy.Length)] = (byte)"<>/\"&=a \0"[random.Next(9)];
            Import.Add(new Inventory(), "a.xml", copy);
        }
    }
}

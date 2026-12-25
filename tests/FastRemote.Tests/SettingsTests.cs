using System.Text;
using System.Text.Json;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class SettingsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fastremote").FullName;
    public void Dispose() => Directory.Delete(_folder, true);
    private Store Store() => new(_folder, new FakeProtection());

    private static Inventory With(HostOptions? defaults, HostOptions? outer, HostOptions? inner, HostOptions? host)
    {
        var all = Sample.Inventory();
        return all with
        {
            Defaults = defaults, Groups = [all.Groups[0] with { Options = outer }, all.Groups[1] with { Options = inner }],
            Hosts = [all.Hosts[0] with { Options = host }],
        };
    }

    [Fact]
    public void HasTheBuiltInDefaults()
    {
        var s = new Inventory().SettingsOf(Sample.Host("a", "a.test"));
        Assert.Equal((true, ScreenMode.FollowWindow, true, 16, Sound.Off, WindowsKeys.ThisComputer, true),
            (s.AdminSession.Value, s.Screen.Value, s.SmartSizing.Value, s.ColorDepth.Value, s.Sound.Value, s.WindowsKeys.Value, s.Clipboard.Value));
        Assert.Equal(("", false, false, false), (s.Drives.Value, s.Printers.Value, s.SerialPorts.Value, s.SmartCards.Value));
        Assert.Equal((false, false, false, false, true), (s.Wallpaper.Value, s.Themes.Value, s.DragContents.Value, s.MenuAnimation.Value, s.BitmapCache.Value));
        Assert.Equal((null, true, 14, "default"), (s.Scaling.Value, s.Reconnect.Value, s.FontSize.Value, s.ColorScheme.Value));
        Assert.Equal(Layer.BuiltIn, s.Sound.Layer);
    }

    [Fact]
    public void TheNearestLayerWinsAndSaysWhoItIs()
    {
        var all = With(
            new() { Sound = Sound.Here, ColorDepth = 32, Printers = true, Themes = true },
            new() { Sound = Sound.There, ColorDepth = 24, Printers = false },
            new() { Sound = Sound.Off, ColorDepth = 16 },
            new() { Sound = Sound.Here });
        var s = all.SettingsOf(all.Hosts[0]);
        Assert.Equal((Sound.Here, Layer.Host, null), (s.Sound.Value, s.Sound.Layer, s.Sound.Group?.Name));
        Assert.Equal((16, Layer.Group, "資料庫"), (s.ColorDepth.Value, s.ColorDepth.Layer, s.ColorDepth.Group?.Name));
        // Off in a group is a value like any other.
        Assert.Equal((false, Layer.Group, "正式環境"), (s.Printers.Value, s.Printers.Layer, s.Printers.Group?.Name));
        Assert.Equal((true, Layer.Defaults, null), (s.Themes.Value, s.Themes.Layer, s.Themes.Group?.Name));
        Assert.Equal(Layer.BuiltIn, s.Wallpaper.Layer);
    }

    [Fact]
    public void GroupsInACircleDoNotHang()
    {
        var all = With(null, new() { Sound = Sound.Here }, null, null);
        all = all with { Groups = [all.Groups[0] with { Parent = Sample.Databases }, all.Groups[1]] };
        Assert.Equal(Sound.Here, all.SettingsOf(all.Hosts[0]).Sound.Value);
        Assert.Equal(Sound.Here, all.WithDefaultsFrom(all.Hosts[0]).Defaults!.Sound);
    }

    [Fact]
    public void ABadValueIsNotSet()
    {
        Assert.True(new HostOptions
        {
            Scaling = 99, FontSize = 73, ColorDepth = 15, Size = new ScreenSize(199, 1000), Sound = (Sound)7, Screen = (ScreenMode)7,
            WindowsKeys = (WindowsKeys)(-1), ColorScheme = "\u202e\u0001",
        }.IsEmpty);
        Assert.Null(new HostOptions { Size = new ScreenSize(1000, 8193) }.Size);
        Assert.Equal((500, 6, 200, 8192), (new HostOptions { Scaling = 500 }.Scaling, new HostOptions { FontSize = 6 }.FontSize,
            new HostOptions { Size = new(200, 8192) }.Size!.Width, new HostOptions { Size = new(200, 8192) }.Size!.Height));
        Assert.Equal("CDE", new HostOptions { Drives = "cDe" }.Drives);
        // What is not such a list of letters shares no drive, also not the ones of the layer above.
        foreach (var unknown in new[] { "none", "off", "all", "C:", "C:*", "C,D", "DC", "CC", "磁碟" })
            Assert.Equal("", new HostOptions { Drives = unknown }.Drives);
        // No drive at all is something to say, and so is "as the screen".
        Assert.Equal("", new HostOptions { Drives = "" }.Drives);
        var all = With(new() { Scaling = 200, Drives = "D" }, null, null, new() { Scaling = 0, Drives = "" });
        var s = all.SettingsOf(all.Hosts[0]);
        Assert.Equal((null, Layer.Host), (s.Scaling.Value, s.Scaling.Layer));
        Assert.Equal(("", Layer.Host), (s.Drives.Value, s.Drives.Layer));
    }

    [Fact]
    public void ReadsBadValuesAndUnknownWordsFromAFile()
    {
        var json = """
        {"defaults":{"sound":"Loud","screen":17,"windowsKeys":{"a":[1,2]},"colorDepth":8,"fontSize":1000,"drives":"all of them","size":{"width":5},"unknownOption":true,"scaling":150},
         "hosts":[{"id":"00000000-0000-0000-0000-000000000001","name":"a","address":"a.test","note":"","options":null,"tags":null}],"groups":[],"accounts":[],"servers":[],"recent":null,"smartGroups":null}
        """;
        File.WriteAllText(Path.Combine(_folder, "hosts2.json"), json);
        var back = Store().Load().Inventory;
        Assert.Equal(new HostOptions { Scaling = 150, Clipboard = false, Drives = "" }, back.Defaults);
        Assert.Empty(back.Hosts[0].Tags);
        Assert.Empty(back.Recent);
        Assert.Empty(back.SmartGroups);
    }

    /// <summary>A whole file that loads, with one part put in the place of the empty list or nothing.</summary>
    private void WriteWith(string part, string value)
    {
        var parts = new Dictionary<string, string> { ["hosts"] = "[]", ["groups"] = "[]", ["accounts"] = "[]", ["servers"] = "[]", [part] = value };
        File.WriteAllText(Path.Combine(_folder, "hosts2.json"), "{" + string.Join(",", parts.Select(p => $"\"{p.Key}\":{p.Value}")) + "}");
    }

    private const string Id = "\"id\":\"00000000-0000-0000-0000-000000000001\"";

    [Theory]
    [InlineData("hosts", "[{ID,\"name\":\"a\",\"address\":\"a.test\",\"note\":\"\",\"protocol\":\"VALUE\"}]", "Ssh", "Telnet")]
    [InlineData("hosts", "[{ID,\"name\":\"a\",\"address\":\"a.test\",\"note\":\"\",\"protocol\":VALUE}]", "1", "99")]
    [InlineData("groups", "[{ID,\"name\":\"a\",\"place\":VALUE}]", "1", "99")]
    [InlineData("accounts", "[{ID,\"name\":\"a\",\"user\":\"u\",\"domain\":\"\",\"protocol\":VALUE}]", "1", "99")]
    [InlineData("smartGroups", "[VALUE]", "{ID,\"name\":\"a\"}", "null")]
    [InlineData("smartGroups", "[{ID,\"name\":VALUE}]", "\"a\"", "null")]
    [InlineData("smartGroups", "[{ID,\"name\":\"a\",\"protocol\":\"VALUE\"}]", "Vnc", "Telnet")]
    [InlineData("defaults", "{\"clipboard\":VALUE}", "true", "\"yes\"")]
    public void RefusesAFileItCannotTrustTheShapeOf(string part, string shape, string good, string bad)
    {
        WriteWith(part, shape.Replace("ID", Id).Replace("VALUE", good.Replace("ID", Id)));
        Store().Load();
        WriteWith(part, shape.Replace("ID", Id).Replace("VALUE", bad));
        Assert.Throws<InvalidDataException>(() => Store().Load());
    }

    [Fact]
    public void KeepsOptionsInTheFile()
    {
        var mine = new HostOptions
        {
            AdminSession = false, Screen = ScreenMode.Fixed, Size = new(1280, 720), SmartSizing = false, ColorDepth = 32, Sound = Sound.Here,
            WindowsKeys = WindowsKeys.FullScreenOnly, Clipboard = false, Drives = "D", Printers = true, SerialPorts = true, SmartCards = false,
            Wallpaper = true, Themes = true, DragContents = true, MenuAnimation = true, BitmapCache = false, Scaling = 0, Reconnect = false,
            FontSize = 20, ColorScheme = "Solar",
        };
        Store().Save(With(mine, mine, null, mine));
        var (back, trust) = Store().Load();
        Assert.Equal(Trust.Intact, trust);
        Assert.Equal((mine, mine, mine), (back.Defaults, back.Groups[0].Options, back.Hosts[0].Options));
        Assert.Null(back.Groups[1].Options);
    }

    [Fact]
    public void AChangedFileCannotSwitchOnSharing()
    {
        var on = new HostOptions { AdminSession = true, Clipboard = true, Drives = "CD", Printers = true, SerialPorts = true, SmartCards = true, Sound = Sound.There };
        Store().Save(With(on, on, on, on));
        var path = Path.Combine(_folder, "hosts2.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("192.0.2.11", "192.0.2.66"));
        var (back, trust) = Store().Load();
        Assert.Equal(Trust.Changed, trust);
        var s = back.SettingsOf(back.Hosts[0]);
        Assert.Equal((false, "", false, false, false), (s.Clipboard.Value, s.Drives.Value, s.Printers.Value, s.SerialPorts.Value, s.SmartCards.Value));
        Assert.Equal((true, Sound.There), (s.AdminSession.Value, s.Sound.Value));
        foreach (var layer in new[] { back.Defaults!, back.Groups[0].Options!, back.Groups[1].Options!, back.Hosts[0].Options! })
        {
            Assert.NotEqual(true, layer.Clipboard);
            Assert.Equal((null, null, null, null), (layer.Drives, layer.Printers, layer.SerialPorts, layer.SmartCards));
            Assert.Equal((true, Sound.There), (layer.AdminSession, layer.Sound));
        }
        // It stays so when the program writes it again.
        Store().Save(back);
        Assert.False(Store().Load().Inventory.SettingsOf(back.Hosts[0]).Clipboard.Value);
    }

    [Fact]
    public void AChangedFileThatOnlyDropsAnOffStillHasTheClipboardOff()
    {
        Store().Save(With(null, null, null, new() { Clipboard = false }));
        var path = Path.Combine(_folder, "hosts2.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"clipboard\": false", "\"x\": 0"));
        var (back, trust) = Store().Load();
        Assert.Equal(Trust.Changed, trust);
        Assert.False(back.SettingsOf(back.Hosts[0]).Clipboard.Value);
    }

    [Fact]
    public void ClearsOneOptionOfALayer()
    {
        var two = new HostOptions { Sound = Sound.Here, Printers = true };
        Assert.Equal(new HostOptions { Printers = true }, two.Without(Option.Sound));
        Assert.Null(two.Without(Option.Sound)!.Without(Option.Printers));
        // Every option has its way back.
        var all = new HostOptions
        {
            AdminSession = false, Screen = ScreenMode.Fixed, Size = new(1280, 720), SmartSizing = false, ColorDepth = 32, Sound = Sound.Here,
            WindowsKeys = WindowsKeys.RemoteComputer, Clipboard = false, Drives = "D", Printers = true, SerialPorts = true, SmartCards = true,
            Wallpaper = true, Themes = true, DragContents = true, MenuAnimation = true, BitmapCache = false, Scaling = 100, Reconnect = false,
            FontSize = 20, ColorScheme = "x",
        };
        HostOptions? left = all;
        foreach (var option in Enum.GetValues<Option>()) left = left!.Without(option);
        Assert.Null(left);
        Assert.Equal(Enum.GetValues<Option>().Length, typeof(Settings).GetProperties().Length);
    }

    [Fact]
    public void KeepsWhatCountsForAHostAsTheDefaults()
    {
        var all = With(new() { Themes = true, Sound = Sound.There }, new() { Sound = Sound.Here, ColorDepth = 24 }, new() { Drives = "D" }, new() { ColorDepth = 32 });
        var next = all.WithDefaultsFrom(all.Hosts[0]);
        // What nobody has said stays unsaid.
        Assert.Equal(new HostOptions { Themes = true, Sound = Sound.Here, ColorDepth = 32, Drives = "D" }, next.Defaults);
        var other = next.SettingsOf(Sample.Host("b", "b.test"));
        Assert.Equal((Sound.Here, Layer.Defaults), (other.Sound.Value, other.Sound.Layer));
        Assert.Null(new Inventory().WithDefaultsFrom(Sample.Host("b", "b.test")).Defaults);
    }

    [Fact]
    public void AnImportTakesNoSharing()
    {
        var rdp = Import.Add(new Inventory(), "a.rdp", Encoding.UTF8.GetBytes("full address:s:a.test\r\nredirectclipboard:i:1\r\nredirectdrives:i:1\r\ndrivestoredirect:s:*\r\nredirectprinters:i:1"));
        var rdg = Import.Add(new Inventory(), "a.rdg", Encoding.UTF8.GetBytes(
            "<RDCMan><file><properties><name>f</name></properties><localResources inherit=\"None\"><redirectDrives>True</redirectDrives><redirectClipboard>True</redirectClipboard></localResources><server><properties><name>a.test</name></properties></server></file></RDCMan>"));
        foreach (var result in new[] { rdp, rdg })
        {
            Assert.Null(Assert.Single(result.Inventory.Hosts).Options);
            // Only the group of the import says something, and it says that nothing is shared.
            Assert.Equal(new HostOptions { Clipboard = false, Drives = "", Printers = false, SerialPorts = false, SmartCards = false }, Assert.Single(result.Inventory.Groups, g => g.Options is not null).Options);
            Assert.Null(result.Inventory.Defaults);
        }
    }

    [Fact]
    public void AChangedCopyLeavesTheOptionsItWasMadeFrom()
    {
        var one = new HostOptions { Sound = Sound.Here, Drives = "c" };
        var two = one with { Sound = Sound.There };
        Assert.Equal((Sound.Here, Sound.There, "C"), (one.Sound, two.Sound, two.Drives));
        Assert.Equal(one, two with { Sound = Sound.Here });
        Assert.Equal(one.GetHashCode(), (two with { Sound = Sound.Here }).GetHashCode());
        Assert.NotEqual(one, two);
    }
}

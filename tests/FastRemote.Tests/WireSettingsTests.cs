using System.Text;
using FastRemote.Core;
using FastRemote.Rdp;
using Xunit;

namespace FastRemote.Tests;

/// <summary>What the connection process gets of the settings, and what it refuses.</summary>
public sealed class WireSettingsTests
{
    private static ConnectionSettings Plain => new() { Host = "192.0.2.7" };

    private static ConnectionSettings Wire(HostOptions? own)
    {
        var inventory = new Inventory();
        return Plain.With(inventory.SettingsInside(null, own));
    }

    private static ConnectionSettings Through(ConnectionSettings settings)
    {
        var pipe = new MemoryStream();
        CommandPipe.Write(pipe, new SessionCommand("connect") { Settings = settings }, (_, _) => []);
        pipe.Position = 0;
        return CommandPipe.Read(pipe)!.Settings!;
    }

    [Fact]
    public void WithNothingSetTheConnectionIsThatOf012()
    {
        var wire = Through(Wire(null));
        Assert.Equal((true, false, false, false), (wire.Clipboard, wire.Printers, wire.SerialPorts, wire.SmartCards));
        Assert.Equal((Sound.Here, 32, false, false, 0, 0),
            (wire.Sound!.Value, wire.ColorDepth!.Value, wire.AdminSession!.Value, wire.SmartSizing!.Value, wire.PerformanceFlags!.Value, wire.Scaling!.Value));
        Assert.Equal((null, null), (wire.FixedWidth, wire.FixedHeight));
        Assert.Null(wire.Refusal());
        Assert.Equal("", new Inventory().SettingsInside(null, null).Drives.Value);
        Assert.Equal("", wire.Drives);
    }

    public static TheoryData<HostOptions> NotAsIn012 => new()
    {
        new HostOptions() { AdminSession = true }, new HostOptions() { ColorDepth = 16 }, new HostOptions() { Sound = Sound.Off }, new HostOptions() { SmartSizing = true },
        new HostOptions() { Wallpaper = false }, new HostOptions() { Themes = false }, new HostOptions() { DragContents = false }, new HostOptions() { MenuAnimation = false },
        new HostOptions() { Screen = ScreenMode.Fixed }, new HostOptions() { Scaling = 150 }, new HostOptions() { Clipboard = false }, new HostOptions() { Printers = true },
        new HostOptions() { SerialPorts = true }, new HostOptions() { SmartCards = true }, new HostOptions() { Drives = "CZ" },
    };

    // The reverse check: each of these is seen on the wire.
    [Theory]
    [MemberData(nameof(NotAsIn012))]
    public void WhatIsSetIsNotAsIn012(HostOptions own) => Assert.NotEqual(Wire(null), Wire(own));

    // Also the values that are the default of their type, which are left out of the line.
    [Fact]
    public void EveryValueArrives()
    {
        var sent = Wire(new()
        {
            Clipboard = false, Printers = true, SerialPorts = true, SmartCards = true, Drives = "DE", Sound = Sound.Here,
            ColorDepth = 32, AdminSession = false, SmartSizing = false, Wallpaper = true, Themes = true, DragContents = true, MenuAnimation = true,
            Screen = ScreenMode.Fixed, Size = new(1600, 900), Scaling = 150,
        });
        Assert.Equal((0, 1600, 900, 150), (sent.PerformanceFlags!.Value, sent.FixedWidth!.Value, sent.FixedHeight!.Value, sent.Scaling!.Value));
        Assert.Equal(sent, Through(sent) with { PasswordLength = null });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("00112233445566778899AABBCCDDEEFF00112233445566778899AABBCCDDEEFF")]
    public void TheCertificateToFindRecordedArrives(string? certificate) =>
        Assert.Equal(certificate, Through((Plain with { Certificate = certificate }).With(new Inventory().SettingsInside(null, null))).Certificate);

    // A size that is set counts only when the screen is fixed.
    [Fact]
    public void ASizeAloneDoesNotFixTheScreen() => Assert.Null(Wire(new() { Size = new(1600, 900) }).FixedWidth);

    [Theory]
    [InlineData(HostOptions.SmallestSide, HostOptions.LargestSide)]
    [InlineData(1920, 1080)]
    public void WhatCanBeIsTaken(int width, int height)
    {
        foreach (var depth in new[] { 16, 24, 32 })
            Assert.Null((Plain with { FixedWidth = width, FixedHeight = height, ColorDepth = depth, Scaling = 500, Sound = Sound.Off, PerformanceFlags = 15, Port = 65535 }).Refusal());
        Assert.Null(Plain.Refusal());
    }

    public static TheoryData<string, ConnectionSettings> CannotBe => new()
    {
        { "Host", Plain with { Host = "" } },
        { "Drives", Plain with { Drives = "*" } },
        { "Drives", Plain with { Drives = "D:" } },
        { "Drives", Plain with { Drives = "ACB" } },
        { "Drives", Plain with { Drives = "dc" } },
        { "Drives", Plain with { Drives = "CDDD" } },
        { "Port", Plain with { Port = 0 } },
        { "Port", Plain with { Port = 65536 } },
        { "Sound", Plain with { Sound = (Sound)3 } },
        { "Sound", Plain with { Sound = (Sound)(-1) } },
        { "ColorDepth", Plain with { ColorDepth = 8 } },
        { "ColorDepth", Plain with { ColorDepth = 0 } },
        { "PerformanceFlags", Plain with { PerformanceFlags = 16 } },
        { "PerformanceFlags", Plain with { PerformanceFlags = -1 } },
        { "FixedWidth", Plain with { FixedWidth = 1920 } },
        { "FixedWidth", Plain with { FixedHeight = 1080 } },
        { "FixedWidth", Plain with { FixedWidth = 199, FixedHeight = 1080 } },
        { "FixedHeight", Plain with { FixedWidth = 1920, FixedHeight = 8193 } },
        { "Scaling", Plain with { Scaling = 99 } },
        { "Scaling", Plain with { Scaling = 501 } },
    };

    [Theory]
    [MemberData(nameof(CannotBe))]
    public void WhatCannotBeIsRefusedByName(string name, ConnectionSettings settings)
    {
        Assert.Equal(name, settings.Refusal());
        // Also after the pipe, which is where it comes from.
        Assert.Equal(name, Through(settings).Refusal());
    }

    // The numbers go to the control as they are.
    [Fact]
    public void TheNumbersAreThoseOfTheControl()
    {
        Assert.Equal((0, 1, 2), ((int)Sound.Here, (int)Sound.There, (int)Sound.Off));
    }

    [Fact]
    public void AFixedSizeAndScalingDoNotFollowTheWindow()
    {
        Assert.Equal(new DesktopSize(1000, 700, 125), Plain.Desktop(1001, 700, 125));
        Assert.Equal(new DesktopSize(1600, 900, 150), (Plain with { FixedWidth = 1600, FixedHeight = 900, Scaling = 150 }).Desktop(1001, 700, 125));
        Assert.Equal(new DesktopSize(1000, 700, 125), (Plain with { Scaling = 0 }).Desktop(1000, 700, 125));
    }
}

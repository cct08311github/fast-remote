using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class ConnectionOptionsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fastremote").FullName;
    public void Dispose() => Directory.Delete(_folder, true);
    private Store Store() => new(_folder, new FakeProtection());

    private static Inventory All()
    {
        var all = Sample.Inventory();
        return all with
        {
            Defaults = new() { Wallpaper = true },
            Groups = [all.Groups[0] with { Options = new() { Sound = Sound.Here } }, all.Groups[1]],
            Hosts = [all.Hosts[0] with { Allowed = all.AllowanceFor(all.Hosts[0]) }],
            Servers = [new KnownServer("192.0.2.11", 3389, CertificateRule.Kind, "made-up")],
        };
    }

    private static string From<T>(Setting<T> setting) => SettingText.Source(setting.Layer, setting.Group);

    [Fact]
    public void EachValueSaysWhereItComesFrom()
    {
        var all = All();
        var host = all.SettingsInside(all.Hosts[0].Group, new() { Themes = true });
        Assert.Equal(("在這裡設定", "沿用：群組「正式環境」", "沿用：預設值", "沿用：預設值"),
            (From(host.Themes), From(host.Sound), From(host.Wallpaper), From(host.Printers)));

        // For a group, what it says itself is "here", and its own group is above.
        var group = all.SettingsInside(all.Groups[1].Parent, new() { Sound = Sound.Off });
        Assert.Equal(("在這裡設定", Sound.Off), (From(group.Sound), group.Sound.Value));
        Assert.Equal("沿用：群組「正式環境」", From(all.SettingsInside(all.Groups[1].Parent, null).Sound));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SetHereAndBackToInheritingSurvivesSaving(bool isGroup)
    {
        var all = All();
        var id = isGroup ? Sample.Databases : Sample.Db;
        Inventory Apply(Inventory now, params OptionEdit[] edits) => isGroup ? now.WithGroupOptions(id, edits) : now.WithHostOptions(id, edits);
        HostOptions? Own(Inventory now) => isGroup ? now.Groups.First(g => g.Id == id).Options : now.Hosts[0].Options;

        var set = Apply(all, o => o with { Sound = Sound.There }, o => o with { Printers = true });
        Store().Save(set);
        var back = Store().Load().Inventory;
        Assert.Equal(new HostOptions { Sound = Sound.There, Printers = true }, Own(back));
        Assert.Equal((Sound.There, true), (back.SettingsOf(back.Hosts[0]).Sound.Value, back.SettingsOf(back.Hosts[0]).Printers.Value));

        var taken = Apply(back, o => o.Without(Option.Sound) ?? new(), o => o.Without(Option.Printers) ?? new());
        Store().Save(taken);
        back = Store().Load().Inventory;
        Assert.Null(Own(back));
        var settings = back.SettingsOf(back.Hosts[0]);
        Assert.Equal((Sound.Here, false, "沿用：群組「正式環境」"), (settings.Sound.Value, settings.Printers.Value, From(settings.Sound)));
    }

    // Approvals, passwords and certificate records are not the business of the settings.
    [Fact]
    public void ChangingOptionsTouchesNothingElse()
    {
        var all = All();
        var next = all.WithHostOptions(Sample.Db, [o => o with { Clipboard = false, Printers = true }]).WithoutStaleApprovals();
        Assert.Equal(all.Hosts[0], next.Hosts[0] with { Options = null });
        Assert.NotNull(next.Hosts[0].Allowed);
        Assert.Equal(all.Accounts, next.Accounts);
        Assert.Equal(all.Servers, next.Servers);
    }

    [Fact]
    public void WhatWasWrittenMeanwhileStays()
    {
        var all = All();
        // Another window writes an option while the window of the settings is open.
        var meanwhile = all.WithHostOptions(Sample.Db, [o => o with { ColorDepth = 32 }]);
        var saved = meanwhile.WithHostOptions(Sample.Db, [o => o with { Themes = true }]);
        Assert.Equal(new HostOptions { ColorDepth = 32, Themes = true }, saved.Hosts[0].Options);
    }

    [Fact]
    public void NothingToChangeIsTheSameInventory()
    {
        var all = All();
        Assert.Same(all, all.WithHostOptions(Guid.NewGuid(), [o => o with { Themes = true }]));
        Assert.Same(all, all.WithGroupOptions(Guid.NewGuid(), [o => o with { Themes = true }]));
        Assert.Same(all, all.WithHostOptions(Sample.Db, []));
        Assert.Same(all, all.WithGroupOptions(Sample.Production, [o => o with { Sound = Sound.Here }]));
        Assert.NotSame(all, all.WithGroupOptions(Sample.Production, [o => o with { Sound = Sound.Off }]));
    }

    // Sharing switched off while the password card was open must not go out; the tab still has the host as it was.
    [Fact]
    public void AnAttemptIsSentWithTheOptionsAndGroupOfTheList()
    {
        var all = All().WithHostOptions(Sample.Db, [o => o with { Printers = true }]);
        var attempt = all.Hosts[0];
        Assert.True(all.SettingsToSend(attempt).Printers.Value);

        var off = all.WithHostOptions(Sample.Db, [o => o with { Printers = false, Clipboard = false }]);
        var sent = off.SettingsToSend(attempt);
        Assert.Equal((false, false), (sent.Printers.Value, sent.Clipboard.Value));

        var moved = all with { Hosts = [attempt with { Group = null, Options = null }] };
        Assert.Equal((Sound.Here, false, Layer.BuiltIn), (moved.SettingsToSend(attempt).Sound.Value, moved.SettingsToSend(attempt).Printers.Value, moved.SettingsToSend(attempt).Sound.Layer));
    }

    [Fact]
    public void AHostThatIsGoneSharesNothing()
    {
        var all = All().WithHostOptions(Sample.Db, [o => o with { Printers = true, SerialPorts = true, SmartCards = true, Drives = "C" }]);
        var sent = (all with { Hosts = [] }).SettingsToSend(all.Hosts[0]);
        Assert.Equal((false, false, false, false, ""), (sent.Clipboard.Value, sent.Printers.Value, sent.SerialPorts.Value, sent.SmartCards.Value, sent.Drives.Value));
    }

    [Theory]
    [InlineData(false, false, false, false, "分享：無　　磁碟分享：關")]
    [InlineData(true, false, false, false, "分享：剪貼簿　　磁碟分享：關")]
    [InlineData(false, true, true, true, "分享：印表機、序列埠、智慧卡　　磁碟分享：關")]
    public void TheStatusNamesWhatIsShared(bool clipboard, bool printers, bool ports, bool cards, string text) =>
        Assert.Equal(text, SettingText.Sharing(clipboard, printers, ports, cards));
}

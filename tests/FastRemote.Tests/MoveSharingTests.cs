using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class MoveSharingTests
{
    private static readonly HostOptions SharesNothing = new() { Clipboard = false, Drives = "", Printers = false, SerialPorts = false, SmartCards = false };
    private static readonly HostOptions SharesAll = new() { Clipboard = true, Drives = "CD", Printers = true, SerialPorts = true, SmartCards = true };

    private static readonly Group Imported = new() { Id = Guid.NewGuid(), Name = "匯入", Options = SharesNothing };
    private static readonly Group Sharing = new() { Id = Guid.NewGuid(), Name = "分享", Options = SharesAll };
    private static readonly Group Twin = new() { Id = Guid.NewGuid(), Name = "一樣", Options = SharesAll };

    private static Inventory In(Group? group, HostOptions? own = null) => new()
    {
        Groups = [Imported, Sharing, Twin],
        Hosts = [Sample.Host("a", "a.test", group?.Id) with { Options = own }],
    };

    private static Inventory Move(Inventory before, Group? to) => before with { Hosts = [before.Hosts[0] with { Group = to?.Id }] };

    private static (bool, string, bool, bool, bool) Shared(Inventory all)
    {
        var s = all.SettingsOf(all.Hosts[0]);
        return (s.Clipboard.Value, s.Drives.Value, s.Printers.Value, s.SerialPorts.Value, s.SmartCards.Value);
    }

    [Fact]
    public void OutOfTheImportGroupNothingIsSwitchedOn()
    {
        var before = In(Imported);
        // Without the guard the move would share: by the built-in default, and more in a group that says so.
        Assert.True(Shared(Move(before, null)).Item1);
        Assert.Equal((true, "CD", true, true, true), Shared(Move(before, Sharing)));
        foreach (var to in new[] { null, Sharing })
            Assert.Equal((false, "", false, false, false), Shared(Move(before, to).WithoutNewSharing(before)));
    }

    [Fact]
    public void IntoASharingGroupOnlyWhatWasSharedStays()
    {
        var before = In(null);
        var after = Move(before, Sharing).WithoutNewSharing(before);
        Assert.Equal((true, "", false, false, false), Shared(after));
        // The clipboard was shared already, so nothing is written about it.
        Assert.Null(after.Hosts[0].Options!.Clipboard);
    }

    [Fact]
    public void AMoveThatAddsNothingChangesNothing()
    {
        foreach (var (from, to) in new[] { (Sharing, Twin), (Sharing, Imported) })
        {
            var before = In(from);
            var moved = Move(before, to);
            Assert.Same(moved, moved.WithoutNewSharing(before));
        }
        // Nor does a change that moves nothing.
        var still = In(Imported);
        var opened = still with { Groups = [Imported with { Options = SharesAll }, Sharing, Twin] };
        Assert.Same(opened, opened.WithoutNewSharing(still));
    }

    [Fact]
    public void WhatTheHostSaysItselfStays()
    {
        var before = In(Imported, new() { Printers = true });
        var after = Move(before, Sharing).WithoutNewSharing(before);
        Assert.Equal((false, "", true, false, false), Shared(after));
    }

    [Fact]
    public void FewerDrivesStayFewer()
    {
        var one = new Group { Id = Guid.NewGuid(), Name = "one", Options = SharesAll with { Drives = "C" } };
        var before = In(one) with { Groups = [one, Sharing] };
        Assert.Equal("C", Shared(Move(before, Sharing).WithoutNewSharing(before)).Item2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MovingAGroupDoesNotSwitchOnEither(bool toTop)
    {
        var inner = new Group { Id = Guid.NewGuid(), Name = "inner", Parent = Imported.Id };
        var before = In(inner) with { Groups = [Imported, Sharing, inner] };
        var moved = before with { Groups = [Imported, Sharing, inner with { Parent = toTop ? null : Sharing.Id }] };
        Assert.True(Shared(moved).Item1);
        var after = moved.WithoutNewSharing(before);
        Assert.Equal((false, "", false, false, false), Shared(after));
        // Written at the group, so that it holds for all inside it.
        Assert.Null(after.Hosts[0].Options);
        Assert.False(after.Groups[2].Options!.Clipboard);
    }
}

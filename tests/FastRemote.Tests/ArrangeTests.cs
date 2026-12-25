using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class ArrangeTests
{
    private static readonly Guid Outer = Guid.NewGuid(), Inner = Guid.NewGuid(), Other = Guid.NewGuid(), Web = Guid.NewGuid(), First = Guid.NewGuid(), Second = Guid.NewGuid();

    private static Inventory List
    {
        get
        {
            var list = new Inventory
            {
                Accounts = [new Account { Id = First, Name = "a", User = "a", Secret = [1] }, new Account { Id = Second, Name = "b", User = "b", Secret = [1] }],
                Groups = [new Group { Id = Outer, Name = "outer", Account = First }, new Group { Id = Inner, Name = "inner", Parent = Outer }, new Group { Id = Other, Name = "other", Account = Second }],
                Hosts = [new Host { Id = Web, Name = "web", Address = "192.0.2.1", Group = Inner }],
            };
            return list with { Hosts = [list.Hosts[0] with { Allowed = list.AllowanceFor(list.Hosts[0]) }] };
        }
    }

    [Fact]
    public void A_group_never_goes_into_itself_or_into_its_own()
    {
        var list = List;
        Assert.False(list.MayMoveGroup(Outer, Outer));
        Assert.False(list.MayMoveGroup(Outer, Inner));
        Assert.False(list.MayMoveGroup(Outer, Guid.NewGuid()));
        Assert.True(list.MayMoveGroup(Inner, null));
        Assert.Same(list, list.Moved([], [Outer], Inner));
        Assert.Same(list, list.Moved([Web], [], Inner));
        Assert.Same(list, list.Moved([Web], [Inner], Guid.NewGuid()));
    }

    [Fact]
    public void A_move_to_another_account_carries_no_approval_over()
    {
        var list = List;
        Assert.True(list.MaySendPassword(list.Hosts[0]));
        foreach (var moved in new[] { list.Moved([Web], [], Other), list.Moved([], [Inner], Other) })
        {
            Assert.Null(moved.Hosts[0].Allowed);
            Assert.False(moved.MaySendPassword(moved.Hosts[0]));
        }
        Assert.Equal(Other, list.Moved([], [Inner], Other).Groups.Single(g => g.Id == Inner).Parent);
    }

    private static readonly HostOptions All = new() { Clipboard = true, Drives = "DE", Printers = true, SerialPorts = true, SmartCards = true };
    private static readonly HostOptions None = new() { Clipboard = false, Drives = "", Printers = false, SerialPorts = false, SmartCards = false };

    /// <summary>"outer" shares everything, "other" nothing; a move there and back again through the undo.</summary>
    private static (Inventory Before, Inventory After, Undo Undo) Step()
    {
        var before = List;
        before = before with { Groups = [before.Groups[0] with { Options = All }, before.Groups[1], before.Groups[2] with { Options = None }] };
        var moved = before.Moved([Web], [], Other);
        var after = moved.WithoutNewSharing(before);
        var undo = new Undo();
        undo.Remember(before, after, "move");
        return (before, after, undo);
    }

    private static string Drives(Inventory list) => list.SettingsOf(list.Hosts[0]).Drives.Value;

    [Fact]
    public void Undoing_a_move_gives_back_the_sharing_from_before_and_no_approval()
    {
        var (before, after, undo) = Step();
        Assert.Equal("", Drives(after));
        var back = undo.Peek(after).TakenBack(before, after, after, out var held);
        Assert.Equal(0, held);
        Assert.Equal("DE", Drives(back));
        Assert.True(back.SettingsOf(back.Hosts[0]).Clipboard.Value);
        Assert.Null(back.Hosts[0].Allowed);
        Assert.True(undo.Can);
    }

    [Fact]
    public void Undoing_switches_on_nothing_that_was_switched_off_since()
    {
        var (before, after, undo) = Step();
        // Changed since on the host itself, on the group it came from, and in the defaults.
        var host = after with { Hosts = [after.Hosts[0] with { Options = None with { Drives = "E" } }] };
        var group = after with { Groups = [after.Groups[0] with { Options = None with { Drives = "E" } }, after.Groups[1], after.Groups[2]] };
        foreach (var (now, drives) in new[] { (host, "E"), (group, "E") })
        {
            var back = undo.Peek(now).TakenBack(before, after, now, out var held);
            Assert.True(held > 0);
            Assert.Equal(drives, Drives(back));
            var settings = back.SettingsOf(back.Hosts[0]);
            Assert.False(settings.Clipboard.Value || settings.Printers.Value || settings.SerialPorts.Value || settings.SmartCards.Value);
        }
        var usual = after with { Defaults = None };
        Assert.Equal(None, undo.Peek(usual).TakenBack(before, after, usual, out _).Defaults);
    }

    [Fact]
    public void Undoing_a_move_does_not_take_on_a_default_switched_on_since()
    {
        var before = List with { Defaults = None };
        before = before with { Groups = [before.Groups[0], before.Groups[1], before.Groups[2] with { Options = None }] };
        var after = before.Moved([Web], [], Other).WithoutNewSharing(before);
        var undo = new Undo();
        undo.Remember(before, after);
        var now = after with { Defaults = All };
        var back = undo.Peek(now).TakenBack(before, after, now, out var held);
        Assert.True(held > 0);
        var settings = back.SettingsOf(back.Hosts[0]);
        Assert.False(settings.Clipboard.Value || settings.Printers.Value || settings.SerialPorts.Value || settings.SmartCards.Value);
        Assert.Equal("", settings.Drives.Value);
    }

    [Fact]
    public void A_removed_host_comes_back_without_approval_and_without_what_was_switched_off_since()
    {
        var before = List with { Defaults = new() { Printers = true } };
        var after = before.WithoutHosts([Web]);
        var undo = new Undo();
        undo.Remember(before, after);
        var now = after with { Groups = [after.Groups[0] with { Options = new() { Printers = false } }, after.Groups[1], after.Groups[2]] };
        var back = undo.Peek(now).TakenBack(before, after, now, out _);
        Assert.False(back.SettingsOf(back.Hosts[0]).Printers.Value);
        Assert.Null(back.Hosts[0].Allowed);
    }

    [Fact]
    public void Removing_hosts_that_are_not_there_changes_nothing()
    {
        var list = List;
        Assert.Same(list, list.WithoutHosts([Guid.NewGuid()]));
        Assert.Empty(list.WithoutHosts([Web]).Hosts);
    }
}

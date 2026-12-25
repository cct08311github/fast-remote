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
            var back = undo.Peek(now).TakenBack(before, after, now, out _);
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

    /// <summary>The step, then what the person does, then the undo with its second guard.</summary>
    private static Inventory Undone(Inventory before, Func<Inventory, Inventory> step, Func<Inventory, Inventory> since, out UndoLoss lost)
    {
        var after = step(before).WithoutNewSharing(before);
        var undo = new Undo();
        undo.Remember(before, after);
        var now = since(after);
        return undo.Peek(now, out lost).TakenBack(before, after, now, out _);
    }

    private static Inventory Change(Inventory list, Guid id, Func<Host, Host> change) => list with { Hosts = [.. list.Hosts.Select(h => h.Id == id ? change(h) : h)] };

    private static Inventory ChangeGroup(Inventory list, Guid id, Func<Group, Group> change) => list with { Groups = [.. list.Groups.Select(g => g.Id == id ? change(g) : g)] };

    [Fact]
    public void Sharing_switched_off_after_a_move_stays_off_on_the_host_and_on_the_group()
    {
        // "outer" shares, "other" does not: the move itself writes nothing, and the person then says no themselves.
        var before = List with { };
        before = ChangeGroup(ChangeGroup(before, Outer, g => g with { Options = All }), Other, g => g with { Options = new() { Clipboard = false } });
        var host = Undone(before, i => i.Moved([Web], [], Other), i => Change(i, Web, h => h with { Options = new() { Clipboard = false } }), out _);
        Assert.False(host.SettingsOf(host.Hosts[0]).Clipboard.Value);

        var group = Undone(before, i => i.Moved([], [Inner], Other), i => ChangeGroup(i, Inner, g => g with { Options = new() { Clipboard = false } }), out _);
        Assert.False(group.SettingsInside(Inner, null).Clipboard.Value);
    }

    [Fact]
    public void Later_edits_stay_when_a_small_step_is_taken_back()
    {
        var before = List;
        var account = new Account { Id = Guid.NewGuid(), Name = "a", User = "u" };
        before = Change(before with { Accounts = [.. before.Accounts, account] }, Web, h => h with { KeyFile = "k", Account = account.Id });
        before = ChangeGroup(before, Outer, g => g with { Place = Place.Production });
        var rule = new SmartGroup { Id = Guid.NewGuid(), Name = "r", Text = "w" };
        var back = Undone(before, i => Change(i, Web, h => h with { Favorite = true }),
            i => ChangeGroup(Change(i, Web, h => h with { KeyFile = null, Address = "192.0.2.99", Port = 2222, Account = null }), Outer, g => g with { Place = Place.None }) with { SmartGroups = [rule] },
            out var lost);
        var web = back.Hosts.Single(h => h.Id == Web);
        Assert.False(web.Favorite);
        Assert.Null(web.KeyFile);
        Assert.Equal("192.0.2.99", web.Address);
        Assert.Equal(2222, web.Port);
        Assert.Null(web.Account);
        Assert.Equal(Place.None, back.Groups.Single(g => g.Id == Outer).Place);
        Assert.Equal(rule, Assert.Single(back.SmartGroups));
        Assert.Equal(default, lost);
    }

    [Fact]
    public void What_cannot_be_put_back_is_counted()
    {
        var back = Undone(List, i => i.WithoutHosts([Web]), i => i with { Groups = [.. i.Groups.Where(g => g.Id == Other)] }, out var lost);
        Assert.Null(Assert.Single(back.Hosts, h => h.Id == Web).Group);
        Assert.Null(back.Hosts.Single(h => h.Id == Web).Allowed);
        Assert.Equal((1, 1), (lost.ToTop, lost.Unapproved));
    }

    [Fact]
    public void Taking_a_move_back_makes_no_group_inside_itself()
    {
        // Inner leaves outer; outer is then put into inner; the undo would put inner back into outer.
        var back = Undone(List, i => i.Moved([], [Inner], null), i => ChangeGroup(i, Outer, g => g with { Parent = Inner }), out var lost);
        Assert.Null(back.Groups.Single(g => g.Id == Inner).Parent);
        Assert.Equal(Inner, back.Groups.Single(g => g.Id == Outer).Parent);
        Assert.True(lost.ToTop > 0);
    }

    public static TheoryData<Type> Merged => [typeof(Host), typeof(Group), typeof(SmartGroup), typeof(HostOptions)];

    /// <summary>A property that the merge does not list is left as it is now, which this sees.</summary>
    [Theory]
    [MemberData(nameof(Merged))]
    public void The_undo_covers_every_property(Type type)
    {
        foreach (var property in type.GetProperties().Where(p => p.SetMethod?.IsPublic == true && p.Name is not ("Id" or "Allowed")))
        {
            object host = new Host { Id = Web, Name = "n", Address = "192.0.2.1" }, group = new Group { Id = Outer, Name = "n" },
                rule = new SmartGroup { Id = Inner, Name = "n" }, options = new HostOptions();
            var target = type == typeof(Host) ? host : type == typeof(Group) ? group : type == typeof(SmartGroup) ? rule : options;
            var old = property.GetValue(target);
            property.SetValue(target, property.Name == nameof(HostOptions.Scaling) ? 150 : Other_(property.PropertyType));
            var set = property.GetValue(target);
            Assert.NotEqual(old, set);

            Inventory With(bool changed)
            {
                object Fresh() => type == typeof(Host) ? new Host { Id = Web, Name = "n", Address = "192.0.2.1" }
                    : type == typeof(Group) ? new Group { Id = Outer, Name = "n" } : type == typeof(SmartGroup) ? new SmartGroup { Id = Inner, Name = "n" } : new HostOptions();
                var item = Fresh();
                if (changed) property.SetValue(item, set);
                // A group or account that a property leads to has to be there.
                return new Inventory
                {
                    Accounts = [new Account { Id = Other, Name = "a", User = "u" }],
                    Groups = [new Group { Id = Other, Name = "o" }, item as Group ?? (Group)new Group { Id = Outer, Name = "n" }],
                    Hosts = item is Host h ? [h] : [],
                    SmartGroups = item is SmartGroup s ? [s] : [],
                    Defaults = item as HostOptions,
                };
            }

            var undo = new Undo();
            var (before, after) = (With(false), With(true));
            undo.Remember(before, after);
            var back = undo.Peek(after);
            object? merged = type == typeof(Host) ? back.Hosts[0] : type == typeof(Group) ? back.Groups.Single(g => g.Id == Outer)
                : type == typeof(SmartGroup) ? back.SmartGroups[0] : back.Defaults ?? new HostOptions();
            var got = property.GetValue(merged);
            Assert.True(Equals(old, got) || old is IEnumerable<string> a && got is IEnumerable<string> b && a.SequenceEqual(b), $"{type.Name}.{property.Name} is not taken back.");
        }
    }

    /// <summary>A value that is not the default. A property of a new kind fails here until it is listed.</summary>
    private static object Other_(Type type)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        if (t == typeof(string)) return "D";
        if (t == typeof(bool)) return true;
        if (t == typeof(int)) return 16;
        if (t == typeof(Guid)) return Other;
        if (t == typeof(ScreenSize)) return new ScreenSize(800, 600);
        if (t == typeof(HostOptions)) return new HostOptions { Clipboard = true };
        if (t == typeof(IReadOnlyList<string>)) return new[] { "t" };
        Assert.True(t.IsEnum, $"No value for {t.Name}.");
        return Enum.GetValues(t).GetValue(1)!;
    }

    [Fact]
    public void Removing_hosts_that_are_not_there_changes_nothing()
    {
        var list = List;
        Assert.Same(list, list.WithoutHosts([Guid.NewGuid()]));
        Assert.Empty(list.WithoutHosts([Web]).Hosts);
    }
}

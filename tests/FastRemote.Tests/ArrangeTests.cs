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
        Assert.Empty(held);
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
        Assert.NotEmpty(held);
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

    private static readonly HostOptions ClipboardOnly = None with { Clipboard = true }, PrintersOnly = None with { Printers = true };

    private static bool SharesSomething(Inventory list)
    {
        var s = list.SettingsOf(list.Hosts[0]);
        return s.Clipboard.Value || s.Printers.Value || s.SerialPorts.Value || s.SmartCards.Value || s.Drives.Value.Length > 0;
    }

    // The step switched the sharing off, and since then something else was switched on: a third state.
    [Fact]
    public void Undoing_shares_only_what_was_shared_before_and_is_now_on_a_host()
    {
        var before = Change(List, Web, h => h with { Options = ClipboardOnly });
        var after = Change(before, Web, h => h with { Options = None });
        var undo = new Undo();
        undo.Remember(before, after);
        var now = Change(after, Web, h => h with { Options = PrintersOnly });
        var back = undo.Peek(now).TakenBack(before, after, now, out var held);
        Assert.False(SharesSomething(back));
        Assert.Equal(["web"], held);
    }

    [Fact]
    public void Undoing_shares_only_what_was_shared_before_and_is_now_on_a_group()
    {
        var before = ChangeGroup(List, Inner, g => g with { Options = ClipboardOnly });
        var after = ChangeGroup(before, Inner, g => g with { Options = None });
        var undo = new Undo();
        undo.Remember(before, after);
        var now = ChangeGroup(after, Inner, g => g with { Options = PrintersOnly });
        var back = undo.Peek(now).TakenBack(before, after, now, out var held);
        Assert.False(SharesSomething(back));
        Assert.Equal(None, back.Groups.Single(g => g.Id == Inner).Options);
        Assert.Equal(["inner"], held);
    }

    // The same place for a saved password, written another way: the approval still goes.
    [Theory]
    [InlineData("WEB.test", 0)]
    [InlineData("web.test", 3389)]
    public void Undoing_a_change_of_how_the_place_is_written_keeps_no_approval(string address, int port)
    {
        var before = Change(List, Web, h => h with { Address = "web.test" });
        before = Change(before, Web, h => h with { Allowed = before.AllowanceFor(h) });
        var back = Undone(before, list => Change(list, Web, h => h with { Address = address, Port = port }), list => list, out var lost);
        Assert.Equal(("web.test", 0), (back.Hosts[0].Address, back.Hosts[0].Port));
        Assert.Null(back.Hosts[0].Allowed);
        Assert.Equal(1, lost.Unapproved);
    }

    /// <summary>The step, then what the person does, then the undo with its second guard.</summary>
    private static Inventory Undone(Inventory before, Func<Inventory, Inventory> step, Func<Inventory, Inventory> since, out UndoLoss lost)
    {
        var after = step(before).WithoutNewSharing(before);
        var undo = new Undo();
        undo.Remember(before, after);
        var now = since(after).WithoutStaleApprovals();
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void What_was_made_since_shares_no_more_when_its_group_goes_back(bool inSubgroup)
    {
        // "outer" shares, "other" does not; "inner" moves from the first to the second, and then gets something new.
        var before = ChangeGroup(ChangeGroup(List, Outer, g => g with { Options = All }), Other, g => g with { Options = None });
        before = Change(before, Web, h => h with { Group = null });
        var (sub, added) = (Guid.NewGuid(), Guid.NewGuid());
        var after = before.Moved([], [Inner], Other).WithoutNewSharing(before);
        var undo = new Undo();
        undo.Remember(before, after);
        var now = after with
        {
            Groups = inSubgroup ? [.. after.Groups, new Group { Id = sub, Name = "sub", Parent = Inner }] : after.Groups,
            Hosts = [.. after.Hosts, new Host { Id = added, Name = "new", Address = "192.0.2.8", Group = inSubgroup ? sub : Inner }],
        };
        var back = undo.Peek(now).TakenBack(before, after, now, out var held);
        var settings = back.SettingsOf(back.Hosts.Single(h => h.Id == added));
        Assert.False(settings.Clipboard.Value);
        Assert.Equal("", settings.Drives.Value);
        Assert.Contains(inSubgroup ? "sub" : "new", held);
    }

    [Fact]
    public void An_approval_that_ends_with_the_account_is_counted()
    {
        var (one, two) = (new Account { Id = Guid.NewGuid(), Name = "1", User = "a" }, new Account { Id = Guid.NewGuid(), Name = "2", User = "b" });
        var before = Change(List with { Accounts = [one, two] }, Web, h => h with { Account = one.Id });
        var after = Change(before, Web, h => h with { Account = two.Id });
        var undo = new Undo();
        undo.Remember(before, after);
        var now = Change(after, Web, h => h with { Allowed = after.AllowanceFor(h) });
        Assert.Null(undo.Peek(now, out var lost).Hosts.Single(h => h.Id == Web).Allowed);
        Assert.Equal(1, lost.Unapproved);
    }

    [Fact]
    public void No_undo_shares_or_allows_more_than_there_was()
    {
        var random = new Random(20261225);
        T Any<T>(IReadOnlyList<T> of) => of[random.Next(of.Count)];
        HostOptions? Options() => random.Next(3) == 0 ? null : new HostOptions
        {
            Clipboard = Any<bool?>([null, true, false]), Printers = Any<bool?>([null, true, false]), SerialPorts = Any<bool?>([null, true, false]),
            SmartCards = Any<bool?>([null, true, false]), Drives = Any<string?>([null, "", "C", "D", "CD"]),
        };
        Guid? GroupIn(Inventory list) => random.Next(4) == 0 || list.Groups.Count == 0 ? null : Any(list.Groups).Id;
        var account = new Account { Id = Guid.NewGuid(), Name = "a", User = "u" };
        // The group that the step moved, or moved into: later edits add there more often than elsewhere.
        Guid? moved = null;
        Guid? Where(Inventory list) => moved is { } m && random.Next(2) == 0 && list.Groups.Any(g => g.Id == m) ? m : GroupIn(list);
        Host NewHost(Inventory list) => new() { Id = Guid.NewGuid(), Name = "h", Address = "192.0.2.1", Group = Where(list), Options = Options(), Account = random.Next(2) == 0 ? account.Id : null };

        Inventory Edit(Inventory list)
        {
            var kind = random.Next(9);
            if (kind == 0) return list with { Hosts = [.. list.Hosts, NewHost(list)] };
            if (kind == 1) return list with { Groups = [.. list.Groups, new Group { Id = Guid.NewGuid(), Name = "g", Parent = Where(list), Options = Options() }] };
            if (kind == 2) return list with { Defaults = Options() };
            if (kind == 3 && list.Groups.Count > 0) return ChangeGroup(list, Any(list.Groups).Id, g => g with { Options = Options() });
            if (kind == 4 && list.Groups.Count > 0) return list.WithoutGroup(Any(list.Groups).Id).WithoutNewSharing(list);
            if (kind == 5 && list.Groups.Count > 0)
            {
                var moving = Any(list.Groups).Id;
                var into = GroupIn(list);
                if (!list.MayMoveGroup(moving, into)) return list;
                moved = moving;
                return list.Moved([], [moving], into).WithoutNewSharing(list);
            }
            if (list.Hosts.Count == 0) return list;
            var id = Any(list.Hosts).Id;
            if (kind == 6) return list.WithoutHosts([id]);
            if (kind == 7) return Change(list, id, h => h with { Options = Options() });
            var to = GroupIn(list);
            moved = to;
            return list.Moved([id], [], to).WithoutNewSharing(list);
        }

        static bool[] Flags(Settings s) => [s.Clipboard.Value, s.Printers.Value, s.SerialPorts.Value, s.SmartCards.Value];
        Inventory Allow(Inventory list) => list with { Hosts = [.. list.Hosts.Select(h => random.Next(2) == 0 ? h with { Allowed = list.AllowanceFor(h) } : h)] };

        for (var round = 0; round < 3000; round++)
        {
            moved = null;
            var before = new Inventory { Accounts = [account], Defaults = Options() };
            for (var i = random.Next(2, 9); i > 0; i--) before = before with { Groups = before.Groups.Count < 3 ? [.. before.Groups, new Group { Id = Guid.NewGuid(), Name = "g", Parent = GroupIn(before), Options = Options() }] : before.Groups, Hosts = [.. before.Hosts, NewHost(before)] };
            before = Allow(before);
            var after = Edit(before).WithoutStaleApprovals();
            var undo = new Undo();
            undo.Remember(before, after);
            if (!undo.Can) continue;
            var now = after;
            for (var i = random.Next(4); i > 0; i--) now = Edit(now).WithoutStaleApprovals();
            now = Allow(now);
            var back = undo.Peek(now).TakenBack(before, after, now, out _);
            foreach (var host in back.Hosts)
            {
                var old = before.Hosts.FirstOrDefault(h => h.Id == host.Id);
                var present = now.Hosts.FirstOrDefault(h => h.Id == host.Id);
                NoMore(back.SettingsOf(host), old is null ? null : before.SettingsOf(old), present is null ? null : now.SettingsOf(present));
                if (present is not null) StaysOff(host.Options, after.Hosts.FirstOrDefault(h => h.Id == host.Id)?.Options, present.Options);
                Assert.True(host.Allowed is null || host.Allowed == present?.Allowed, $"Round {round} allows more.");
            }
            static Settings Inside(Inventory list, Group g) => list.SettingsInside(g.Parent, g.Options);
            foreach (var group in back.Groups)
            {
                var old = before.Groups.FirstOrDefault(g => g.Id == group.Id);
                var present = now.Groups.FirstOrDefault(g => g.Id == group.Id);
                NoMore(Inside(back, group), old is null ? null : Inside(before, old), present is null ? null : Inside(now, present));
                if (present is not null) StaysOff(group.Options, after.Groups.FirstOrDefault(g => g.Id == group.Id)?.Options, present.Options);
            }

            void NoMore(Settings result, Settings? was, Settings? present)
            {
                var allowed = new[] { was, present }.OfType<Settings>().ToArray();
                for (var i = 0; i < 4; i++) Assert.True(!Flags(result)[i] || allowed.Any(s => Flags(s)[i]), $"Round {round} shares more.");
                Assert.All(result.Drives.Value, d => Assert.True(allowed.Any(s => s.Drives.Value.Contains(d)), $"Round {round} shares drive {d}."));
            }

            // Set to off by the person since the step.
            void StaysOff(HostOptions? result, HostOptions? then, HostOptions? present)
            {
                bool Off(Func<HostOptions, bool?> of) => (present is null ? null : of(present)) == false && (then is null ? null : of(then)) != false;
                foreach (var of in new Func<HostOptions, bool?>[] { o => o.Clipboard, o => o.Printers, o => o.SerialPorts, o => o.SmartCards })
                    if (Off(of)) Assert.True(result is not null && of(result) == false, $"Round {round} does not stay off.");
                if (present?.Drives == "" && then?.Drives != "") Assert.Equal("", result?.Drives);
            }
        }
    }

    [Fact]
    public void Removing_hosts_that_are_not_there_changes_nothing()
    {
        var list = List;
        Assert.Same(list, list.WithoutHosts([Guid.NewGuid()]));
        Assert.Empty(list.WithoutHosts([Web]).Hosts);
    }
}

using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

/// <summary>Many hosts at once, taking it back, and where a password may go after that.</summary>
public sealed class BulkTests
{
    private static readonly Guid Other = Guid.NewGuid(), Linux = Guid.NewGuid(), Lab = Guid.NewGuid();

    private static Inventory Two()
    {
        var all = Sample.Inventory();
        all = all with
        {
            Accounts = [.. all.Accounts, new() { Id = Other, Name = "other", User = "o", Secret = [4] }, new() { Id = Linux, Name = "l", User = "root", Protocol = Protocol.Ssh }],
            Groups = [.. all.Groups, new() { Id = Lab, Name = "lab", Account = Other }],
            Hosts = [all.Hosts[0], Sample.Host("shell", "shell.test") with { Protocol = Protocol.Ssh }, Sample.Host("untouched", "u.test")],
        };
        return all with { Hosts = [.. all.Hosts.Select(h => h with { Allowed = all.AllowanceFor(h) })] };
    }

    private static Guid[] FirstTwo(Inventory all) => [all.Hosts[0].Id, all.Hosts[1].Id];

    [Fact]
    public void ChangesOnlyWhatWasChosen()
    {
        var all = Two();
        all = all with { Hosts = [all.Hosts[0] with { Tags = ["keep", "Drop"], Note = "n", Options = new() { Printers = true, Sound = Sound.Here } }, all.Hosts[1], all.Hosts[2]] };
        var next = all.ChangeMany(FirstTwo(all), new() { AddTags = ["new", "KEEP"], RemoveTags = ["drop"], Set = new() { ColorDepth = 32 }, Inherit = [Option.Sound], Favorite = true });
        Assert.Equal(["keep", "new"], next.Hosts[0].Tags);
        Assert.Equal(new HostOptions { Printers = true, ColorDepth = 32 }, next.Hosts[0].Options);
        Assert.Equal(("n", true, Sample.Databases, all.Hosts[0].Account), (next.Hosts[0].Note, next.Hosts[0].Favorite, next.Hosts[0].Group, next.Hosts[0].Account));
        Assert.Same(all.Hosts[2], next.Hosts[2]);
        Assert.Null(next.ChangeMany(FirstTwo(all), new() { Inherit = [Option.ColorDepth] }).Hosts[1].Options);
        Assert.Equal("x y", next.ChangeMany(FirstTwo(all), new() { Note = "x\ny\u202e" }).Hosts[0].Note);
    }

    [Fact]
    public void AnotherAccountOrGroupIsNotApproved()
    {
        var all = Two();
        Assert.True(all.MaySendPassword(all.Hosts[0]));

        var account = all.ChangeMany(FirstTwo(all), new() { Account = new(Other) });
        Assert.Equal(Other, account.Hosts[0].Account);
        Assert.False(account.MaySendPassword(account.Hosts[0]));
        // An account for Windows does not go to an SSH server.
        Assert.Null(account.Hosts[1].Account);

        var moved = all.ChangeMany(FirstTwo(all), new() { Group = new(Lab) });
        Assert.Equal(Other, moved.AccountOf(moved.Hosts[0])!.Id);
        Assert.False(moved.MaySendPassword(moved.Hosts[0]));
        var none = all.ChangeMany(FirstTwo(all), new() { Group = new(null) });
        Assert.False(none.MaySendPassword(none.Hosts[0]));
        // Back where the person had said yes, they are asked again.
        var back = moved.ChangeMany(FirstTwo(all), new() { Group = new(Sample.Databases) });
        Assert.Null(back.Hosts[0].Allowed);

        var unknown = all.ChangeMany(FirstTwo(all), new() { Group = new(Guid.NewGuid()), Account = new(Guid.NewGuid()) });
        Assert.Equal((all.Hosts[0].Group, all.Hosts[0].Account), (unknown.Hosts[0].Group, unknown.Hosts[0].Account));
    }

    [Fact]
    public void ALocalAccountIsApprovedOneHostAtATime()
    {
        var local = new Account { Id = Guid.NewGuid(), Name = "local", User = "administrator", Domain = ".", Secret = [1] };
        var all = new Inventory { Accounts = [local], Hosts = [Sample.Host("a", "192.0.2.1") with { Account = local.Id }, Sample.Host("b", "192.0.2.2") with { Account = local.Id }] };
        all = all with { Hosts = [all.Hosts[0] with { Allowed = all.AllowanceFor(all.Hosts[0]) }, all.Hosts[1]] };
        Assert.True(all.MaySendPassword(all.Hosts[0]));
        Assert.False(all.MaySendPassword(all.Hosts[1]));
        // The yes for one host is no yes for another that carries it.
        Assert.False(all.MaySendPassword(all.Hosts[1] with { Allowed = all.Hosts[0].Allowed }));
        Assert.False(all.MaySendPassword(all.Hosts[0] with { Address = "192.0.2.3" }));
        Assert.False(all.MaySendPassword(all.Hosts[0] with { Port = 3390 }));
        var added = Batch.Add(all, Batch.Preview(all, "", "192.0.2.[5-6]", Protocol.Rdp), all.Hosts[0]);
        Assert.All(added.Hosts.Skip(2), h => Assert.False(added.MaySendPassword(h)));
        var imported = Import.Add(all, "a.csv", "address,user\nc.test,.\\administrator\n"u8.ToArray()).Inventory;
        // An import does not use an account with a saved password.
        Assert.NotEqual(local.Id, imported.AccountOf(imported.Hosts[2])!.Id);
    }

    [Fact]
    public void TakesBackADeletionWithoutItsApproval()
    {
        var all = Two();
        var gone = all with { Hosts = [all.Hosts[2]] };
        var undo = new Undo();
        Assert.False(undo.Can);
        undo.Remember(all, gone);
        var back = undo.Back(gone);
        Assert.Equal(["DB-01", "shell", "untouched"], back.Hosts.Select(h => h.Name));
        Assert.Null(back.Hosts[0].Allowed);
        Assert.False(back.MaySendPassword(back.Hosts[0]));
        Assert.Equal(all.Hosts[2].Allowed, back.Hosts[2].Allowed);
        Assert.False(undo.Can);
        Assert.Same(back, undo.Back(back));
    }

    [Fact]
    public void NeverBringsBackAnAccountAPasswordOrAServer()
    {
        var all = Two() with { Servers = [new("192.0.2.40", 22, "ssh-ed25519", "abc")] };
        all = all with { Hosts = [all.Hosts[0] with { Account = Sample.Windows }, all.Hosts[1], all.Hosts[2]] };
        var gone = all with { Hosts = [all.Hosts[2]], Groups = [all.Groups[0] with { Account = null }, all.Groups[1], all.Groups[2]] };
        var undo = new Undo();
        undo.Remember(all, gone);
        // Since the deletion: the account is removed, another password is typed, the accepted server is dropped.
        var later = gone with { Accounts = [all.Accounts[1] with { Secret = [8] }], Servers = [] };
        var back = undo.Back(later);
        Assert.Same(later.Accounts, back.Accounts);
        Assert.Same(later.Servers, back.Servers);
        Assert.Null(back.Hosts[0].Account);
        Assert.Null(back.Groups[0].Account);
        Assert.Null(back.AccountOf(back.Hosts[0]));
    }

    [Fact]
    public void TakesBackAChangeAndKeepsWhatCameAfter()
    {
        var all = Two();
        var changed = all.ChangeMany(FirstTwo(all), new() { Group = new(Lab), AddTags = ["moved"] });
        var undo = new Undo();
        undo.Remember(all, changed);
        // After it: an approval, a new host and an edit of one of the two.
        var later = changed with
        {
            Hosts =
            [
                changed.Hosts[0] with { Allowed = changed.AllowanceFor(changed.Hosts[0]) },
                changed.Hosts[1] with { Note = "edited since" }, changed.Hosts[2], Sample.Host("newer", "n.test"),
            ],
        };
        var back = undo.Back(later);
        Assert.Equal(["DB-01", "shell", "untouched", "newer"], back.Hosts.Select(h => h.Name));
        Assert.Equal(Sample.Databases, back.Hosts[0].Group);
        Assert.Empty(back.Hosts[0].Tags);
        // The yes was for the other account, and does not count for the old one.
        Assert.Null(back.Hosts[0].Allowed);
        Assert.False(back.MaySendPassword(back.Hosts[0]));
        Assert.Equal((Lab, "edited since"), (back.Hosts[1].Group, back.Hosts[1].Note));
    }

    [Fact]
    public void TakesBackARemovedGroupAndSeveralSteps()
    {
        var all = Two();
        var gone = all with
        {
            Groups = [.. all.Groups.Where(g => g.Id != Sample.Production).Select(g => g.Parent == Sample.Production ? g with { Parent = null } : g)],
        };
        var fewer = gone with { Hosts = [.. gone.Hosts.Skip(1)] };
        var undo = new Undo();
        undo.Remember(all, gone);
        undo.Remember(gone, fewer);
        var back = undo.Back(undo.Back(fewer));
        Assert.Equal("正式環境 / 資料庫", back.PathOf(back.Hosts[0]));
        Assert.Equal(Place.Production, back.PlaceOf(back.Hosts[0]));
    }

    [Fact]
    public void UndoLeavesNoCircleAndNoLooseEnds()
    {
        var all = Two();
        // Lab goes into Databases; that is taken back after Databases was put into Lab.
        var before = all with { Groups = [all.Groups[0], all.Groups[1], all.Groups[2] with { Parent = Sample.Databases }] };
        var after = all;
        var undo = new Undo();
        undo.Remember(before, after);
        var later = after with { Groups = [after.Groups[0], after.Groups[1] with { Parent = Lab }, after.Groups[2]] };
        var back = undo.Back(later);
        foreach (var group in back.Groups)
        {
            var seen = new HashSet<Guid>();
            for (Group? next = group; next is not null; next = back.Groups.FirstOrDefault(g => g.Id == next.Parent)) Assert.True(seen.Add(next.Id), "a circle");
        }
        // A group that was added and is taken back hands what is in it to the group around it.
        var added = Guid.NewGuid();
        var with = all with { Groups = [.. all.Groups, new() { Id = added, Name = "added", Parent = Lab }] };
        undo.Remember(all, with);
        var used = with with { Hosts = [with.Hosts[0] with { Group = added }, with.Hosts[1], with.Hosts[2]] };
        Assert.Equal(Lab, undo.Back(used).Hosts[0].Group);
    }

    [Fact]
    public void RemembersOnlyTheLastFew()
    {
        var undo = new Undo();
        var now = new Inventory();
        for (var i = 0; i < 25; i++)
        {
            var next = now with { Hosts = [.. now.Hosts, Sample.Host($"h{i}", $"h{i}.test")] };
            undo.Remember(now, next);
            now = next;
        }
        var steps = 0;
        for (; undo.Can; steps++) now = undo.Back(now);
        Assert.Equal((10, 15), (steps, now.Hosts.Count));
    }
}

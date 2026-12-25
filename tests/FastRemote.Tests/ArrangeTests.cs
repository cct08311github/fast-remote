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

    [Fact]
    public void Removing_hosts_that_are_not_there_changes_nothing()
    {
        var list = List;
        Assert.Same(list, list.WithoutHosts([Guid.NewGuid()]));
        Assert.Empty(list.WithoutHosts([Web]).Hosts);
    }
}

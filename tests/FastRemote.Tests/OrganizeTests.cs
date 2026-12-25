using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

/// <summary>Tags, recent hosts, search, and groups that fill themselves.</summary>
public sealed class OrganizeTests
{
    [Fact]
    public void KeepsTagsShortAndOnce()
    {
        var host = Sample.Host("a", "a.test") with { Tags = [" web ", "WEB", "", null!, "a;b", "x\u202ey", "line\r\nend", new string('長', 40)] };
        Assert.Equal(["web", "a b", "xy", "line  end", new string('長', Tags.Longest)], host.Tags);
        Assert.Equal(Tags.Most, (host with { Tags = [.. Enumerable.Range(0, 100).Select(i => $"t{i}")] }).Tags.Count);
        // A pair of characters is not cut in half.
        Assert.Equal(new string('a', 31), Tags.Cleaned([new string('a', 31) + "😀"])[0]);
        Assert.Empty((host with { Tags = [] }).Tags);
    }

    [Fact]
    public void KeepsTheRecentHostsNewestFirst()
    {
        var hosts = Enumerable.Range(0, 60).Select(i => Sample.Host($"h{i}", $"h{i}.test")).ToArray();
        var all = new Inventory { Hosts = hosts };
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 60; i++) all = all.Visited(hosts[i].Id, start.AddMinutes(i));
        all = all.Visited(hosts[30].Id, start.AddHours(2));
        Assert.Equal(Inventory.MostRecent, all.Recent.Count);
        Assert.Equal(("h30", "h59", "h58"), (all.RecentHosts()[0].Host.Name, all.RecentHosts()[1].Host.Name, all.RecentHosts()[2].Host.Name));
        Assert.Single(all.Recent, v => v.Host == hosts[30].Id);
        Assert.Same(all, all.Visited(Guid.NewGuid(), start));
        var without = all with { Hosts = [.. hosts.Where(h => h.Name != "h59")] };
        Assert.DoesNotContain(without.RecentHosts(), r => r.Host.Name == "h59");
        Assert.DoesNotContain(without.Visited(hosts[1].Id, start.AddHours(3)).Recent, v => v.Host == hosts[59].Id);
        // From a file: out of order, twice, with a hole.
        var odd = new Inventory { Recent = [new(hosts[0].Id, start), null!, new(hosts[1].Id, start.AddDays(1)), new(hosts[0].Id, start.AddDays(2))] };
        Assert.Equal([hosts[0].Id, hosts[1].Id], odd.Recent.Select(v => v.Host));
    }

    [Fact]
    public void SearchFindsTagsAndKeepsTheOldOrder()
    {
        Host[] hosts =
        [
            Sample.Host("zeta", "192.0.2.1") with { Note = "old billing" },
            Sample.Host("billing-1", "192.0.2.2"),
            Sample.Host("alpha", "192.0.2.3") with { Tags = ["Billing"] },
            Sample.Host("my billing", "192.0.2.4"),
            Sample.Host("beta", "billing.test") with { Tags = ["billing"] },
        ];
        var found = new Search(new Inventory { Hosts = hosts }).Find("billing").Select(h => h.Name).ToList();
        Assert.Equal(["billing-1", "my billing", "beta", "alpha", "zeta"], found);
        var before = new Search(new Inventory { Hosts = [.. hosts.Select(h => h with { Tags = [] })] }).Find("billing").Select(h => h.Name).ToList();
        Assert.Equal(before, found.Where(before.Contains));
    }

    [Fact]
    public void GroupsThatFillThemselvesNeedEveryCondition()
    {
        var all = Sample.Inventory();
        all = all with
        {
            Hosts =
            [
                all.Hosts[0] with { Tags = ["sql", "night"], Favorite = true },
                Sample.Host("web", "web.test", Sample.Production) with { Tags = ["sql"], Protocol = Protocol.Ssh },
                Sample.Host("lab", "192.0.2.99") with { Tags = ["night"] },
            ],
        };
        string Of(SmartGroup filter) => string.Join(",", all.Matching(filter).Select(h => h.Name));
        var any = new SmartGroup { Id = Guid.NewGuid(), Name = "x" };
        Assert.Equal("DB-01,web,lab", Of(any));
        Assert.Equal("DB-01", Of(any with { Tags = ["SQL", "Night"] }));
        Assert.Equal("web", Of(any with { Protocol = Protocol.Ssh }));
        Assert.Equal("DB-01,web", Of(any with { Place = Place.Production }));
        Assert.Equal("lab", Of(any with { Place = Place.None }));
        Assert.Equal("web", Of(any with { Text = "ＷＥＢ．test" }));
        Assert.Equal("lab", Of(any with { Text = "2.99" }));
        Assert.Equal("DB-01,web", Of(any with { Group = Sample.Production }));
        Assert.Equal("", Of(any with { Group = Guid.NewGuid() }));
        Assert.Equal("web,lab", Of(any with { Favorite = false }));
        Assert.Equal("", Of(any with { Protocol = (Protocol)9 }));
        Assert.Equal("", Of(any with { Tags = ["sql"], Favorite = true, Protocol = Protocol.Ssh }));
        // Text is text, not a pattern.
        Assert.Equal("", Of(any with { Text = ".*" }));
        all = all with { Groups = [all.Groups[0] with { Parent = Sample.Databases }, all.Groups[1]] };
        Assert.Equal("DB-01,web", Of(any with { Group = Sample.Databases }));
    }
}

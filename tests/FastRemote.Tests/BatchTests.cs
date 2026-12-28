using System.Diagnostics;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class BatchTests
{
    [Theory]
    [InlineData("server[01-03]", "server01,server02,server03")]
    [InlineData("s[9-11]", "s9,s10,s11")]
    [InlineData("s[008-010]", "s008,s009,s010")]
    [InlineData("web{a,b}.test", "weba.test,webb.test")]
    [InlineData("web{,2}", "web,web2")]
    [InlineData("{a,b}[1-2]x", "a1x,a2x,b1x,b2x")]
    [InlineData("[5-5]", "5")]
    [InlineData("plain", "plain")]
    [InlineData("[fe80::1]", "[fe80::1]")]
    [InlineData("[2001:db8::2]:22", "[2001:db8::2]:22")]
    public void Expands(string pattern, string expected)
    {
        var (results, problem) = Batch.Expand(pattern);
        Assert.Equal((BatchProblem.None, expected), (problem, string.Join(",", results)));
    }

    [Theory]
    [InlineData("a[1-999999999]", BatchProblem.TooMany)]
    [InlineData("a[0-500]", BatchProblem.TooMany)]
    [InlineData("a[1-23][1-23]", BatchProblem.TooMany)]
    [InlineData("[1-400][1-400][1-400][1-400][1-400][1-400][1-400][1-400]", BatchProblem.TooMany)]
    [InlineData("a[1-99999999999999999999]", BatchProblem.BadRange)]
    [InlineData("a[5-1]", BatchProblem.Backwards)]
    [InlineData("a[1-]", BatchProblem.BadRange)]
    [InlineData("a[-1-3]", BatchProblem.BadRange)]
    [InlineData("a[x]", BatchProblem.BadRange)]
    [InlineData("a[١-٣]", BatchProblem.BadRange)]
    [InlineData("a[1-3", BatchProblem.Unclosed)]
    [InlineData("a1-3]", BatchProblem.Unclosed)]
    [InlineData("a{x,y", BatchProblem.Unclosed)]
    [InlineData("a}", BatchProblem.Unclosed)]
    [InlineData("a{x,{y}}", BatchProblem.Nested)]
    [InlineData("a{x,[1-2]}", BatchProblem.Nested)]
    [InlineData("a[[1-2]]", BatchProblem.Nested)]
    public void SaysWhyNot(string pattern, BatchProblem expected)
    {
        var (results, problem) = Batch.Expand(pattern);
        Assert.Equal(expected, problem);
        Assert.Empty(results);
    }

    [Fact]
    public void CountsBeforeItBuilds()
    {
        var clock = Stopwatch.StartNew();
        var (many, endless) = (string.Concat(Enumerable.Repeat("{a,b}", 190)), new string('a', 100_000));
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(BatchProblem.TooMany, Batch.Expand(many).Problem);
        Assert.Equal(BatchProblem.TooMany, Batch.Expand("x[1-999999999]").Problem);
        Assert.Equal(BatchProblem.TooLong, Batch.Expand(endless).Problem);
        var used = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(used < 200_000, $"{used} bytes, {clock.Elapsed.TotalMilliseconds} ms");
        Assert.Equal(Batch.Most, Batch.Expand("a[1-500]").Results.Count);
    }

    [Fact]
    public void ShowsNamesAndAddressesInStep()
    {
        var there = new Inventory { Hosts = [Sample.Host("old", "192.0.2.2"), Sample.Host("ssh", "192.0.2.3") with { Protocol = Protocol.Ssh }] };
        var preview = Batch.Preview(there, "DB-[01-03]", "192.0.2.[1-3]", Protocol.Rdp);
        Assert.Equal([("DB-01", "192.0.2.1", false), ("DB-02", "192.0.2.2", true), ("DB-03", "192.0.2.3", false)], preview.Hosts.Select(h => (h.Name, h.Address, h.AlreadyThere)));
        var named = Batch.Preview(there, "", "a{,}.test:3390", Protocol.Rdp);
        Assert.Equal([("a.test", 3390, false), ("a.test", 3390, true)], named.Hosts.Select(h => (h.Name, h.Port, h.AlreadyThere)));
        // The usual port written out is the same host.
        Assert.True(Batch.Preview(there, "", "192.0.2.2:3389", Protocol.Rdp).Hosts[0].AlreadyThere);
        Assert.False(Batch.Preview(there, "", "192.0.2.2", Protocol.Rdp, 3390).Hosts[0].AlreadyThere);
        Assert.Equal("fe80::1", Batch.Preview(there, "", "[fe80::1]", Protocol.Ssh).Hosts[0].Address);
    }

    [Theory]
    [InlineData("a[1-2]", "h[1-3].test", 0, BatchProblem.CountsDiffer)]
    [InlineData("a", "h[1-3].test", 0, BatchProblem.CountsDiffer)]
    [InlineData("a[1-3]", "h.test", 0, BatchProblem.CountsDiffer)]
    [InlineData("a", "", 0, BatchProblem.Empty)]
    [InlineData("", "a b", 0, BatchProblem.BadAddress)]
    [InlineData("", "192.0.2.[250-260]", 0, BatchProblem.BadAddress)]
    [InlineData("", "192.0.2.[001-002]", 0, BatchProblem.BadAddress)]
    [InlineData("", "h{\u202e,a}.test", 0, BatchProblem.BadAddress)]
    [InlineData("", "h.test", 70000, BatchProblem.BadPort)]
    [InlineData("a[", "h.test", 0, BatchProblem.Unclosed)]
    public void RefusesAWholeBatch(string names, string addresses, int port, BatchProblem expected)
    {
        var preview = Batch.Preview(new Inventory(), names, addresses, Protocol.Rdp, port);
        Assert.Equal(expected, preview.Problem);
        Assert.Empty(preview.Hosts);
    }

    [Fact]
    public void AddsWhatIsNewWithoutApproval()
    {
        var all = Sample.Inventory();
        var preview = Batch.Preview(all, "n[1-3]", "192.0.2.[11-13]", Protocol.Rdp);
        var like = Sample.Host("", "", Sample.Databases) with { Tags = ["new"], Allowed = "Rdp 192.0.2.12 3389 x" };
        var next = Batch.Add(all, preview, like);
        Assert.Equal(["DB-01", "n2", "n3"], next.Hosts.Select(h => h.Name));
        Assert.All(next.Hosts.Skip(1), h => { Assert.Null(h.Allowed); Assert.False(next.MaySendPassword(h)); Assert.Equal(["new"], h.Tags); });
        Assert.Equal(next.Hosts.Count, next.Hosts.Select(h => h.Id).Distinct().Count());
        Assert.Same(next, Batch.Add(next, preview, like));
        var names = Batch.Preview(new Inventory(), "a{\u202e,\u0007}b{x,y}", "h[1-4].test", Protocol.Rdp);
        Assert.Equal(["abx", "aby", "abx", "aby"], names.Hosts.Select(h => h.Name));
    }
}

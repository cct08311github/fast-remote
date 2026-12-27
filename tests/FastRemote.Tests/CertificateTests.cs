using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class CertificateTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fastremote").FullName;
    public void Dispose() => Directory.Delete(_folder, true);
    private const string A = "AA11", B = "BB22";

    [Theory]
    [InlineData(null, A, true, CertificateAnswer.Go)]
    [InlineData(null, A, false, CertificateAnswer.AskFirst)]
    [InlineData(A, A, false, CertificateAnswer.Go)]
    [InlineData("aa11", A, false, CertificateAnswer.Go)]
    [InlineData(A, B, false, CertificateAnswer.AskChanged)]
    // A trusted chain does not replace a record.
    [InlineData(A, B, true, CertificateAnswer.AskChanged)]
    [InlineData("", A, true, CertificateAnswer.AskChanged)]
    public void Decision(string? recorded, string shown, bool isValid, CertificateAnswer expected) =>
        Assert.Equal(expected, CertificateRule.Decide(recorded, shown, isValid));

    private static byte[] Confirm(byte type, uint value) => [3, 0, 0, 19, 14, 0xD0, 0, 0, 0, 0, 0, type, 0, 8, 0, (byte)value, 0, 0, 0];

    [Theory]
    [InlineData(2, 2, Negotiation.CredSsp)]
    [InlineData(2, 0, Negotiation.NoTls)]
    [InlineData(2, 1, Negotiation.NoCredSsp)]
    [InlineData(2, 8, Negotiation.NotRdp)]
    [InlineData(3, 2, Negotiation.NoTls)]
    [InlineData(3, 3, Negotiation.NoTls)]
    [InlineData(3, 5, Negotiation.NoCredSsp)]
    [InlineData(9, 2, Negotiation.NotRdp)]
    public void Answers(byte type, uint value, Negotiation expected)
    {
        var all = Confirm(type, value);
        Assert.Equal(expected, CertificateRule.Read(all));
        // However the bytes are split, nothing is decided before the last one.
        for (var i = 0; i < all.Length; i++) Assert.Equal(Negotiation.Incomplete, CertificateRule.Read(all.AsSpan(0, i)));
        // And nothing may follow.
        Assert.Equal(Negotiation.NotRdp, CertificateRule.Read([.. all, 0]));
    }

    [Fact]
    public void OtherAnswers()
    {
        Assert.Equal(Negotiation.NoTls, CertificateRule.Read([3, 0, 0, 11, 6, 0xD0, 0, 0, 0, 0, 0]));
        Assert.Equal(Negotiation.NotRdp, CertificateRule.Read([3, 0, 0, 11, 6, 0xD0, 0, 0, 0, 0, 0, 0]));
        Assert.Equal(Negotiation.NotRdp, CertificateRule.Read("HTTP/1.1 400"u8));
        Assert.Equal(Negotiation.NotRdp, CertificateRule.Read([22, 3, 3]));
        // Too long, too short, and a length that no confirm has, decided from the header alone.
        foreach (var length in (byte[])[0, 4, 12, 20, 255]) Assert.Equal(Negotiation.NotRdp, CertificateRule.Read([3, 0, 0, length]));
        Assert.Equal(Negotiation.NotRdp, CertificateRule.Read([3, 0, 255, 255]));
        var other = Confirm(2, 2);
        other[5] = 0xE0;
        Assert.Equal(Negotiation.NotRdp, CertificateRule.Read(other));
        var random = new Random(24);
        for (var i = 0; i < 5000; i++)
        {
            var bytes = new byte[random.Next(30)];
            random.NextBytes(bytes);
            Assert.NotEqual(Negotiation.CredSsp, CertificateRule.Read(bytes));
        }
    }

    private static Host At(string address, int port = 0) => Sample.Host("H", address) with { Port = port };
    private static Inventory With(Host host) => new Inventory { Hosts = [host] }.WithCertificate(host.Address, host.RealPort, A);

    [Fact]
    public void RecordBelongsToAddressAndPort()
    {
        var host = At("server.test");
        var list = With(host);
        Assert.Equal(A, list.CertificateAt("SERVER.test", 3389));
        Assert.Null(list.CertificateAt("server.test", 3390));
        Assert.Null(list.CertificateAt("other.test", 3389));
        Assert.Equal(B, list.WithCertificate("server.test", 3389, B).CertificateAt("server.test", 3389));
        Assert.Single(list.WithCertificate("server.test", 3389, B).Servers);
        Assert.Equal("", (list with { Servers = [.. list.Servers, list.Servers[0] with { Fingerprint = B }] }).CertificateAt("server.test", 3389));
        Assert.Same(list, list.WithoutStaleApprovals());
    }

    [Fact]
    public void RecordGoesWithThePlace()
    {
        var host = At("server.test");
        var list = With(host);
        foreach (var hosts in (Host[][])
        [
            [], [host with { Address = "other.test" }], [host with { Port = 3390 }], [host with { Protocol = Protocol.Ssh }],
        ])
        {
            var next = (list with { Hosts = hosts }).WithoutStaleApprovals();
            Assert.Empty(next.Servers);
            // Back again, it is not there any more.
            Assert.Null((next with { Hosts = [host] }).WithoutStaleApprovals().CertificateAt("server.test", 3389));
        }
        // A copy with another address gets nothing.
        var copied = (list with { Hosts = [host, host with { Id = Guid.NewGuid(), Address = "copy.test" }] }).WithoutStaleApprovals();
        Assert.Null(copied.CertificateAt("copy.test", 3389));
        Assert.Equal(A, copied.CertificateAt("server.test", 3389));
    }

    [Fact]
    public void WhatTheControlHasToForget()
    {
        var host = At("server.test");
        var list = With(host);
        Assert.Empty(list.CertificatesGoneSince(list));
        Assert.Equal([("server.test", A)], list.WithCertificate("server.test", 3389, B).CertificatesGoneSince(list));
        Assert.Equal([("server.test", A)], (list with { Hosts = [] }).WithoutStaleApprovals().CertificatesGoneSince(list));
        // Another port of the name still has it, and the control has one value for the name.
        var two = (list with { Hosts = [host, At("server.test", 3390)] }).WithCertificate("SERVER.test", 3390, A);
        Assert.Empty((two with { Hosts = [two.Hosts[1]] }).WithoutStaleApprovals().CertificatesGoneSince(two));
    }

    [Fact]
    public void SshDoesNotSeeIt()
    {
        var list = With(At("server.test", 22));
        var key = new KnownServer("server.test", 22, "ssh-ed25519", "x");
        Assert.Equal(ServerState.New, list.StateOf(key));
        var both = list.WithServer(key);
        Assert.Equal(ServerState.Known, both.StateOf(key));
        Assert.False(both.HasTwoServers("server.test", 22));
        Assert.Equal(A, both.WithoutServers("server.test", 22).CertificateAt("server.test", 22));
    }

    [Fact]
    public void KeptInTheSignedList()
    {
        var store = new Store(_folder, new FakeProtection());
        store.Load();
        store.Save(With(At("server.test")));
        var (read, trust) = new Store(_folder, new FakeProtection()).Load();
        Assert.Equal(Trust.Intact, trust);
        Assert.Equal(A, read.CertificateAt("server.test", 3389));
        // Changed by somebody else: the record is not used.
        var path = store.FilePath;
        File.WriteAllText(path, File.ReadAllText(path).Replace(A, B));
        var (changed, doubt) = new Store(_folder, new FakeProtection()).Load();
        Assert.Equal(Trust.Changed, doubt);
        Assert.Null(changed.CertificateAt("server.test", 3389));
    }

    [Fact]
    public void AfterAnUndoOnlyTheRecordsOfPlacesThatAHostStillLeadsToStay()
    {
        var kept = new Host { Id = Guid.NewGuid(), Name = "a", Address = "a.test", Protocol = Protocol.Rdp };
        var added = new Host { Id = Guid.NewGuid(), Name = "b", Address = "b.test", Protocol = Protocol.Rdp };
        var before = new Inventory { Hosts = [kept] };
        var after = before with { Hosts = [kept, added] };
        var undo = new Undo();
        undo.Remember(before, after);
        var back = undo.Back(after.WithCertificate("a.test", 3389, A).WithCertificate("b.test", 3389, B));
        Assert.Equal(A, back.CertificateAt("a.test", 3389));
        Assert.Null(back.CertificateAt("b.test", 3389));
    }
}

public sealed class RecordedCertificateTests
{
    private static readonly byte[] Stored = [.. Enumerable.Range(0xA0, 32).Select(i => (byte)i)];
    private static readonly string Expected = Convert.ToHexString(Stored);

    [Fact]
    public void TheSameThirtyTwoBytesAreEqual()
    {
        Assert.True(RecordedCertificate.Is(Stored, Expected));
        Assert.True(RecordedCertificate.Is(Stored, Expected.ToLowerInvariant()));
    }

    [Fact]
    public void AnyOtherStoredValueIsNotEqual()
    {
        byte[] changed = [.. Stored];
        changed[31] ^= 1;
        Assert.All([[], Stored[..31], [.. Stored, 0], changed], value => Assert.False(RecordedCertificate.Is(value, Expected)));
    }

    [Fact]
    public void AMalformedExpectedTextIsNeverEqual()
    {
        string[] texts = ["", Expected[..62], Expected[..63], Expected + "00", Expected[..63] + "g", " " + Expected[1..], new string('z', 64)];
        Assert.All(texts, text => Assert.False(RecordedCertificate.Is(Stored, text)));
        Assert.False(RecordedCertificate.Is(Stored.AsSpan(0, 31), Expected[..62]));
    }
}

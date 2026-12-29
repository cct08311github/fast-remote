using System.Net;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class IsolationRuleTests
{
    [Theory]
    [InlineData("S:(ML;OICI;NWNR;;;ME)", true, false, true)]
    [InlineData("S:AI(ML;OICIID;NRNW;;;HI)", true, false, true)]
    [InlineData("S:(ML;;NWNR;;;ME)", true, false, false)]
    [InlineData("S:(ML;OICIIO;NWNR;;;ME)", true, false, false)]
    [InlineData("S:AI(ML;ID;NWNR;;;ME)", false, false, true)]
    [InlineData("S:(ML;;NW;;;ME)", false, false, false)]
    [InlineData("S:(ML;;NWNR;;;LW)", false, false, false)]
    [InlineData("S:(ML;;NWNR;;;S-1-16-8448)", false, false, true)]
    [InlineData("S:(ML;;NWNR;;;ME)", false, true, false)]
    [InlineData("S:(ML;;NWNRNX;;;ME)", false, true, true)]
    [InlineData("S:", false, false, false)]
    [InlineData("", false, false, false)]
    [InlineData(null, false, false, false)]
    public void Only_a_label_that_refuses_low_processes_counts(string? label, bool isFolder, bool isProcess, bool protects) =>
        Assert.Equal(protects, LabelRule.Protects(label, isFolder, isProcess));

    [Theory]
    [InlineData(null, true)]
    [InlineData("S:(ML;;NW;;;LW)", true)]
    [InlineData("S:(ML;;NW;;;ME)", true)]
    [InlineData("S:(ML;;NW;;;HI)", false)]
    [InlineData("S:(ML;;NWNR;;;SI)", false)]
    public void A_higher_label_is_never_replaced(string? label, bool may) => Assert.Equal(may, LabelRule.MayReplace(label, LabelRule.Medium));

    [Fact]
    public void What_is_set_is_what_counts_as_protected()
    {
        foreach (var (folder, process) in new[] { (true, false), (false, false), (false, true) })
            foreach (var level in new[] { LabelRule.Medium, LabelRule.High })
                Assert.True(LabelRule.Protects(LabelRule.Sddl(folder, process, level), folder, process));
    }

    [Fact]
    public void The_person_is_told_only_when_something_is_not_protected()
    {
        Assert.Null(LabelRule.Notice(true, true));
        Assert.Equal(LabelRule.Unprotected, LabelRule.Notice(false, true));
        Assert.Equal(LabelRule.ProcessUnprotected, LabelRule.Notice(true, false));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.9.8.7", true)]
    [InlineData("::1", true)]
    [InlineData("[::1]", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("LocalHost.", true)]
    [InlineData("desk.localhost", true)]
    [InlineData("Made-PC", true)]
    [InlineData("made-pc.corp.test", true)]
    [InlineData("192.0.2.5", true)]
    [InlineData("fe80::5", true)]
    [InlineData("192.0.2.6", false)]
    [InlineData("made-pc.other.test", false)]
    [InlineData("made-pc2", false)]
    [InlineData("", false)]
    public void This_computer_is_known_by_its_addresses_and_names(string address, bool isIt) =>
        Assert.Equal(isIt, ThisComputer.Is(address, ["MADE-PC", ""], "corp.test", [IPAddress.Parse("192.0.2.5"), IPAddress.Parse("fe80::5%3")]));

    [Theory]
    [InlineData(1, 0, false)]
    [InlineData(2, 0, false)]
    [InlineData(3, 0, false)]
    [InlineData(2308, 1, false)]
    [InlineData(2308, 2, false)]
    [InlineData(2308, 11, false)]
    [InlineData(2308, 12, false)]
    [InlineData(2055, 0, false)]
    [InlineData(2055, 7, false)]
    [InlineData(2308, 7, true)]
    [InlineData(2308, 0, true)]
    [InlineData(3, 6, true)]
    public void Only_unexpected_disconnects_go_in_the_error_log(int code, int extended, bool expected)
    {
        var reason = RdpReasons.Explain(code, extended, wasIn: true, saved: true);
        Assert.Equal(expected, RdpReasons.ShouldLog(code, extended, reason.WrongPassword));
    }

    [Fact]
    public void The_failure_on_this_computer_is_explained_and_no_other_is()
    {
        var (title, text, wrongPassword) = RdpReasons.Explain(2308, 7, wasIn: false, saved: true, isThisComputer: true);
        Assert.Equal(("無法連到這台電腦", false), (title, wrongPassword));
        Assert.Contains("權限", text);
        Assert.Equal(title, RdpReasons.Explain(2308, 7, wasIn: true, saved: true, isThisComputer: true).Title);
        Assert.Equal("主機拒絕了這條連線", RdpReasons.Explain(2308, 7, wasIn: false, saved: true).Title);
        Assert.Equal("已由管理員中斷", RdpReasons.Explain(2308, 2, wasIn: true, saved: true, isThisComputer: true).Title);
        Assert.NotEqual(title, RdpReasons.Explain(2308, 0, wasIn: false, saved: true, isThisComputer: true).Title);
        Assert.NotEqual(title, RdpReasons.Explain(264, 7, wasIn: false, saved: true, isThisComputer: true).Title);
    }

    [Theory]
    [InlineData(260, false, true, true, true)]
    [InlineData(516, false, true, true, true)]
    [InlineData(520, false, true, true, true)]
    [InlineData(516, false, true, false, false)]
    [InlineData(516, false, false, true, false)]
    [InlineData(516, true, true, true, false)]
    [InlineData(264, false, true, true, false)]
    [InlineData(2308, false, true, true, false)]
    public void NoConnectionToAnOwnAddressFromAContainer(int code, bool wasIn, bool isContained, bool isThisComputer, bool expected)
    {
        var asked = false;
        Assert.Equal(expected, LoopbackRule.IsOwnUnreached(code, wasIn, isContained, () => { asked = true; return isThisComputer; }));
        // The computer is only asked about when everything else fits.
        Assert.Equal(!wasIn && isContained && code is 260 or 516 or 520, asked);
    }

}

using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class FrameRuleTests
{
    [Theory]
    [InlineData(false, FrameActivation.AsBefore)]
    [InlineData(true, FrameActivation.Wait)]
    public void An_activation_alone_never_chooses(bool isAnotherTab, FrameActivation expected) =>
        Assert.Equal(expected, FrameRule.OnActivation(isAnotherTab));

    [Fact]
    public void A_held_keyboard_stays_held_however_long_until_the_person_chooses()
    {
        var rule = new KeyboardRule();
        Assert.True(rule.MayGive(false, false));
        rule.Hold();
        // Neither time nor an activation releases it.
        Assert.False(rule.MayGive(false, false));
        Assert.False(rule.MayOpen(false, false));
        Assert.False(rule.MayTakeOnActivation(long.MaxValue));
        rule.Release();
        Assert.True(rule.MayGive(false, false));
        Assert.True(rule.MayTakeOnActivation(long.MaxValue));
    }

    [Theory]
    [InlineData(5, false, true, true)]
    // A connection in the picture of any window of the program is not a prompt.
    [InlineData(5, true, true, false)]
    [InlineData(5, false, false, false)]
    [InlineData(0, false, true, false)]
    public void A_prompt_is_a_window_of_a_connection_outside_all_of_ours(int root, bool isFrame, bool isConnection, bool isAway) =>
        Assert.Equal(isAway, FrameRule.IsAway(root, isFrame, isConnection));
}

using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class FrameRuleTests
{
    [Theory]
    [InlineData(false, false, FrameActivation.AsBefore)]
    [InlineData(false, true, FrameActivation.AsBefore)]
    [InlineData(true, false, FrameActivation.Wait)]
    [InlineData(true, true, FrameActivation.Refused)]
    public void An_activation_alone_never_chooses_and_changes_nothing_while_something_is_asked(bool isAnotherTab, bool isAsking, FrameActivation expected) =>
        Assert.Equal(expected, FrameRule.OnActivation(isAnotherTab, isAsking));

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

    [Fact]
    public void While_something_is_asked_no_connection_is_given_the_keyboard()
    {
        var rule = new KeyboardRule();
        Assert.False(rule.MayGive(false, false, isAsking: true));
        Assert.True(rule.MayGive(false, false, isAsking: false));
        Assert.False(rule.MayOpen(false, false, isAsking: true));
        Assert.True(rule.MayOpen(false, false, isAsking: false));
    }

    [Theory]
    [InlineData(false, false, true, true)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, true, false)]
    [InlineData(false, false, false, false)]
    public void A_press_ends_the_hold_only_for_the_tab_in_front_with_nothing_asked(bool isSearchOpen, bool isAsking, bool isInFront, bool is_) =>
        Assert.Equal(is_, KeyboardRule.IsPressBack(isSearchOpen, isAsking, isInFront));

    [Theory]
    [InlineData(5, false, true, true)]
    // A connection in the picture of any window of the program is not a prompt.
    [InlineData(5, true, true, false)]
    [InlineData(5, false, false, false)]
    [InlineData(0, false, true, false)]
    public void A_prompt_is_a_window_of_a_connection_outside_all_of_ours(int root, bool isFrame, bool isConnection, bool isAway) =>
        Assert.Equal(isAway, FrameRule.IsAway(root, isFrame, isConnection));
}

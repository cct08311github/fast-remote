using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class FrameRuleTests
{
    [Theory]
    [InlineData(false, false, FrameActivation.AsBefore)]
    [InlineData(false, true, FrameActivation.AsBefore)]
    [InlineData(true, true, FrameActivation.Choose)]
    [InlineData(true, false, FrameActivation.Wait)]
    public void Only_a_press_on_its_picture_chooses_the_tab_of_another_window(bool isAnotherTab, bool isPress, FrameActivation expected) =>
        Assert.Equal(expected, FrameRule.OnActivation(isAnotherTab, isPress));

    [Theory]
    [InlineData(5, false, true, true)]
    // A connection in the picture of any window of the program is not a prompt.
    [InlineData(5, true, true, false)]
    [InlineData(5, false, false, false)]
    [InlineData(0, false, true, false)]
    public void A_prompt_is_a_window_of_a_connection_outside_all_of_ours(int root, bool isFrame, bool isConnection, bool isAway) =>
        Assert.Equal(isAway, FrameRule.IsAway(root, isFrame, isConnection));
}

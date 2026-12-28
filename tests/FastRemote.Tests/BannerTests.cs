using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class BannerTests
{
    [Theory]
    [InlineData(null, null, null, null, null)]
    [InlineData(null, null, null, "open", "open")]
    [InlineData(null, null, "old", "open", "old\nopen")]
    [InlineData(null, "changed", "old", "open", "changed\nold\nopen")]
    [InlineData(null, "changed", null, null, "changed")]
    [InlineData("broken", "changed", "old", "open", "broken\nopen")]
    public void The_worst_comes_first_and_what_is_not_protected_is_added(string? problem, string? doubted, string? notice, string? exposed, string? shown) =>
        Assert.Equal(shown, BannerRule.Text(problem, doubted, notice, exposed));
}

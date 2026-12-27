using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class BadEndTests
{
    [Theory]
    [InlineData(BadEnd.Stopped, true)]
    [InlineData(BadEnd.Misbehaved, true)]
    [InlineData(BadEnd.NoRoom, true)]
    [InlineData(BadEnd.Unseen, true)]
    [InlineData(null, false)]
    [InlineData("已連線", false)]
    [InlineData("沒有連線", false)]
    public void OnlyTheFourBadEndsAreOne(string? detail, bool isBad) => Assert.Equal(isBad, BadEnd.Is(detail));
}

using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class QuestionTests
{
    [Theory]
    [InlineData(true, false, false, false, true)]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, true, false, false, false)]
    [InlineData(true, false, true, false, false)]
    [InlineData(true, false, false, true, false)]
    public void AQuestionOpensOnlyForTheTabInFrontWithNothingElseOpen(bool front, bool search, bool window, bool prompt, bool may) =>
        Assert.Equal(may, QuestionRule.MayAsk(front, search, window, prompt));

    [Theory]
    [InlineData(0, true)]
    [InlineData(599, true)]
    [InlineData(600, false)]
    public void AYesDoesNotCountInTheFirstMoment(long since, bool tooSoon) => Assert.Equal(tooSoon, QuestionRule.IsTooSoon(since));
}

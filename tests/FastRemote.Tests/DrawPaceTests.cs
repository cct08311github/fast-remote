using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class DrawPaceTests
{
    [Theory]
    [InlineData(0, 16.6667)]
    [InlineData(3, 16.6667)]
    [InlineData(8, 16.6667)]
    [InlineData(10, 20)]
    [InlineData(200, 400)]
    [InlineData(250, 500)]
    [InlineData(5000, 500)]
    public void After_a_drawing_there_is_at_least_as_much_time_without_one(double took, double after)
    {
        var began = TimeSpan.FromSeconds(7);
        Assert.Equal(after, (DrawPace.Next(began, TimeSpan.FromMilliseconds(took)) - began).TotalMilliseconds, 0.001);
    }

    [Fact]
    public void After_a_quiet_time_the_next_drawing_is_at_once() =>
        Assert.True(DrawPace.Next(TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(40)) < TimeSpan.FromSeconds(2));
}

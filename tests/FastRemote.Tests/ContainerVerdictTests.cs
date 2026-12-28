using FastRemote.WindowsCheck;
using Xunit;

namespace FastRemote.Tests;

/// <summary>What the Windows checks decide about containers, from what they read.</summary>
public sealed class ContainerVerdictTests
{
    private const string Name = "fastremote.test.loopback.3";

    [Fact]
    public void The_line_of_the_program_is_read()
    {
        Assert.Equal((Name, 35, 1234), ContainerVerdict.Made($"container {Name} made in 35 ms for process 1234"));
        Assert.Null(ContainerVerdict.Made("fact container made in 35 ms"));
        Assert.Null(ContainerVerdict.Made($"container {Name} made in soon ms for process 1234"));
        Assert.Null(ContainerVerdict.Made($"container {Name} made in 35 ms for process 1234 and more"));
    }

    [Theory]
    [InlineData(new[] { 7 }, 7.0)]
    [InlineData(new[] { 9, 1, 5 }, 5.0)]
    [InlineData(new[] { 1000, 10, 30, 20 }, 25.0)]
    public void The_median_is_the_middle(int[] values, double median) => Assert.Equal(median, ContainerVerdict.Median(values));

    [Theory]
    [InlineData(new[] { 200, 200, 1000 }, true)]
    [InlineData(new[] { 201, 201, 201 }, false)]
    [InlineData(new[] { 10, 10, 1001 }, false)]
    [InlineData(new int[0], false)]
    public void The_limits_of_the_time(int[] values, bool good) => Assert.Equal(good, ContainerVerdict.IsInTime(values));

    [Fact]
    public void Only_a_token_of_exactly_this_container_passes()
    {
        string[] two = ["S-1-15-3-3", "S-1-15-3-1"];
        Assert.Null(ContainerVerdict.Wrong(true, "S-1-15-2-1-2", two, 0x1000, "S-1-15-2-1-2"));
        Assert.NotNull(ContainerVerdict.Wrong(false, "S-1-15-2-1-2", two, 0x1000, "S-1-15-2-1-2"));
        Assert.NotNull(ContainerVerdict.Wrong(true, "S-1-15-2-1-3", two, 0x1000, "S-1-15-2-1-2"));
        Assert.NotNull(ContainerVerdict.Wrong(true, null, two, 0x1000, "S-1-15-2-1-2"));
        Assert.NotNull(ContainerVerdict.Wrong(true, "S-1-15-2-1-2", ["S-1-15-3-1"], 0x1000, "S-1-15-2-1-2"));
        Assert.NotNull(ContainerVerdict.Wrong(true, "S-1-15-2-1-2", ["S-1-15-3-1", "S-1-15-3-1"], 0x1000, "S-1-15-2-1-2"));
        Assert.NotNull(ContainerVerdict.Wrong(true, "S-1-15-2-1-2", [.. two, "S-1-15-3-2"], 0x1000, "S-1-15-2-1-2"));
        Assert.NotNull(ContainerVerdict.Wrong(true, "S-1-15-2-1-2", two, 0x2000, "S-1-15-2-1-2"));
    }
}

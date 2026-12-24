using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class DesktopSizeTests
{
    [Theory]
    [InlineData(100, 100, 200, 200)]
    [InlineData(1027, 733, 1026, 733)]
    [InlineData(201, 9000, 200, 8192)]
    [InlineData(9001, 199, 8192, 200)]
    public void A_size_is_one_that_a_server_takes(int width, int height, int fitWidth, int fitHeight) =>
        Assert.Equal(new DesktopSize(fitWidth, fitHeight, 100), DesktopSize.Fit(width, height));

    [Theory]
    [InlineData(0, 100, 100)]
    [InlineData(100, 100, 100)]
    [InlineData(125, 125, 100)]
    [InlineData(150, 150, 140)]
    [InlineData(175, 175, 140)]
    [InlineData(200, 200, 180)]
    [InlineData(600, 500, 180)]
    public void Scaling_is_within_what_Windows_knows(int asked, int scale, int device)
    {
        var size = DesktopSize.Fit(800, 600, asked);
        Assert.Equal((scale, device), (size.Scale, size.DeviceScale));
    }

    private static readonly DesktopSize Small = DesktopSize.Fit(200, 200), Large = DesktopSize.Fit(1026, 733);

    private static Resizes Connected(DesktopSize size)
    {
        var resizes = new Resizes();
        resizes.Connecting(size);
        return resizes;
    }

    private static int Asks(Resizes resizes, DesktopSize window) => Enumerable.Range(0, 20).Count(_ => resizes.Next(window) is not null);

    [Fact]
    public void The_right_size_is_not_asked_for() => Assert.Null(Connected(Large).Next(Large));

    [Fact]
    public void Another_size_is_asked_for_a_few_times_when_nothing_comes_back() => Assert.Equal(Resizes.Tries, Asks(Connected(Small), Large));

    [Fact]
    public void After_the_answer_nothing_more_is_asked()
    {
        var resizes = Connected(Small);
        Assert.Equal(Large, resizes.Next(Large));
        resizes.Changed(Large.Width, Large.Height);
        Assert.Equal(0, Asks(resizes, Large));
    }

    [Fact]
    public void A_server_that_limits_the_size_is_not_asked_again()
    {
        var resizes = Connected(Small);
        Assert.NotNull(resizes.Next(Large));
        resizes.Changed(800, 600);
        Assert.Equal(0, Asks(resizes, Large));
    }

    [Fact]
    public void A_late_report_of_the_size_at_the_start_is_no_answer()
    {
        var resizes = Connected(Small);
        Assert.Equal(Large, resizes.Next(Large));
        resizes.Changed(Small.Width, Small.Height);
        Assert.Equal(Large, resizes.Next(Large));
    }

    [Fact]
    public void A_server_that_always_reports_the_old_size_is_asked_a_few_times_only()
    {
        var resizes = Connected(Small);
        var asked = Enumerable.Range(0, 20).Count(_ =>
        {
            var next = resizes.Next(Large);
            resizes.Changed(Small.Width, Small.Height);
            return next is not null;
        });
        Assert.Equal(Resizes.Tries, asked);
    }

    [Fact]
    public void A_new_size_of_the_window_is_asked_for_again()
    {
        var resizes = Connected(Small);
        Asks(resizes, Large);
        var other = DesktopSize.Fit(900, 600);
        Assert.Equal(other, resizes.Next(other));
        resizes.Changed(other.Width, other.Height);
        Assert.Equal(Large, resizes.Next(Large));
    }

    [Fact]
    public void An_answer_that_comes_late_does_not_keep_the_old_size()
    {
        var resizes = Connected(Small);
        Assert.NotNull(resizes.Next(Large));
        // The window goes back before the server has answered.
        Assert.Null(resizes.Next(Small));
        resizes.Changed(Large.Width, Large.Height);
        Assert.Equal(Small, resizes.Next(Small));
    }

    [Fact]
    public void Another_scaling_alone_is_asked_for()
    {
        var resizes = Connected(Large);
        var scaled = Large with { Scale = 150 };
        Assert.Equal(scaled, resizes.Next(scaled));
        // No report comes for it.
        resizes.Accepted();
        Assert.Null(resizes.Next(scaled));
        // And back again, on the first screen.
        Assert.Equal(Large, resizes.Next(Large));
        resizes.Accepted();
        Assert.Null(resizes.Next(Large));
    }

    [Fact]
    public void A_new_size_is_not_done_before_its_report()
    {
        var resizes = Connected(Small);
        Assert.Equal(Large, resizes.Next(Large));
        resizes.Accepted();
        Assert.Equal(Large, resizes.Next(Large));
    }

    [Fact]
    public void A_report_of_a_new_size_takes_the_scaling_with_it()
    {
        var resizes = Connected(Small);
        var scaled = Large with { Scale = 150 };
        Assert.Equal(scaled, resizes.Next(scaled));
        resizes.Changed(scaled.Width, scaled.Height);
        Assert.Null(resizes.Next(scaled));
        Assert.Equal(Large, resizes.Next(Large));
    }

    [Fact]
    public void A_report_of_an_earlier_request_is_no_answer()
    {
        var resizes = Connected(Small);
        var later = DesktopSize.Fit(900, 600);
        Assert.Equal(Large, resizes.Next(Large));
        Assert.Equal(later, resizes.Next(later));
        resizes.Changed(Large.Width, Large.Height);
        Assert.Equal(Resizes.Tries - 1, Asks(resizes, later));
    }

    [Fact]
    public void A_limit_after_the_report_of_an_earlier_request_is_an_answer()
    {
        var resizes = Connected(Small);
        var later = DesktopSize.Fit(900, 600);
        resizes.Next(Large);
        resizes.Next(later);
        resizes.Changed(Large.Width, Large.Height);
        resizes.Changed(800, 600);
        Assert.Equal(0, Asks(resizes, later));
    }

    [Fact]
    public void A_new_connection_starts_over()
    {
        var resizes = Connected(Small);
        Asks(resizes, Large);
        resizes.Connecting(Small);
        Assert.Equal(Resizes.Tries, Asks(resizes, Large));
    }
}

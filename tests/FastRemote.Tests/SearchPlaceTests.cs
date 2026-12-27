using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public class SearchPlaceTests
{
    private static readonly PlaceBox Work = new(0, 0, 1024, 728);
    private static readonly PlaceBox Prompt = new(200, 200, 620, 420);

    private static PlaceBox At(int left, int top, int height = 137) => new(left, top, left + 660, top + height);

    [Fact]
    public void ASearchOnNoPromptStays()
    {
        Assert.Null(SearchPlace.Away(At(182, 420), [Prompt], Work));
        Assert.Null(SearchPlace.Away(At(182, 63), [Prompt], Work));
        Assert.Null(SearchPlace.Away(At(182, 161), [], Work));
    }

    [Fact]
    public void ItGoesToTheNearestFreePlace()
    {
        Assert.Equal((182, 63), SearchPlace.Away(At(182, 161), [Prompt], Work));
        Assert.Equal((182, 420), SearchPlace.Away(At(182, 350), [Prompt], Work));
    }

    [Fact]
    public void WithoutRoomItStays() => Assert.Null(SearchPlace.Away(At(182, 161, 447), [Prompt], Work));

    [Fact]
    public void SeveralPromptsAreAllLeftFree()
    {
        PlaceBox[] prompts = [Prompt, new(200, 430, 620, 600)];
        Assert.Equal((182, 63), SearchPlace.Away(At(182, 300), prompts, Work));
    }

    [Fact]
    public void AMonitorWithNegativeCoordinates()
    {
        PlaceBox work = new(-1920, -200, 0, 840), prompt = new(-1700, 0, -1280, 220);
        Assert.Equal((-1800, 220), SearchPlace.Away(At(-1800, 120), [prompt], work));
    }

    [Fact]
    public void ThePlaceIsInsideTheWorkingArea() => Assert.Equal((364, 420), SearchPlace.Away(At(500, 390), [new(100, 100, 700, 420)], Work));
}

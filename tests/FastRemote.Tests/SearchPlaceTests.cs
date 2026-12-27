using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public class SearchPlaceTests
{
    private static readonly PlaceBox Work = new(0, 0, 1024, 728);
    private static readonly PlaceBox Prompt = new(200, 200, 620, 420);

    private static PlaceBox At(int left, int top, int height = 137) => new(left, top, left + 660, top + height);

    // A pointer that is far from everything.
    private static readonly (int, int) Far = (5000, 5000);

    [Fact]
    public void ASearchOnNoPromptStays()
    {
        Assert.Null(SearchPlace.Away(At(182, 420), [Prompt], Work, Far));
        Assert.Null(SearchPlace.Away(At(182, 63), [Prompt], Work, Far));
        Assert.Null(SearchPlace.Away(At(182, 161), [], Work, Far));
    }

    [Fact]
    public void ItGoesToTheNearestFreePlace()
    {
        Assert.Equal((182, 63), SearchPlace.Away(At(182, 161), [Prompt], Work, Far));
        Assert.Equal((182, 420), SearchPlace.Away(At(182, 350), [Prompt], Work, Far));
    }

    [Fact]
    public void WithoutRoomItStays() => Assert.Null(SearchPlace.Away(At(182, 161, 447), [Prompt], Work, Far));

    [Fact]
    public void ItDoesNotGoUnderThePointer() => Assert.Equal((182, 420), SearchPlace.Away(At(182, 161), [Prompt], Work, (500, 30)));

    [Fact]
    public void ItGoesBesideThePointer() => Assert.Equal((182, 55), SearchPlace.Away(At(182, 300), [new(200, 350, 620, 600)], Work, (500, 240)));

    [Fact]
    public void WithTheOnlyFreePlaceUnderThePointerItStays()
    {
        Assert.Equal((182, 420), SearchPlace.Away(At(182, 161, 250), [Prompt], Work, Far));
        Assert.Null(SearchPlace.Away(At(182, 161, 250), [Prompt], Work, (500, 700)));
    }

    [Fact]
    public void ThePointerAloneMovesNothing() => Assert.Null(SearchPlace.Away(At(182, 420), [Prompt], Work, (500, 400)));

    [Fact]
    public void SeveralPromptsAreAllLeftFree()
    {
        PlaceBox[] prompts = [Prompt, new(200, 430, 620, 600)];
        Assert.Equal((182, 63), SearchPlace.Away(At(182, 300), prompts, Work, Far));
    }

    [Fact]
    public void AMonitorWithNegativeCoordinates()
    {
        PlaceBox work = new(-1920, -200, 0, 840), prompt = new(-1700, 0, -1280, 220);
        Assert.Equal((-1800, 220), SearchPlace.Away(At(-1800, 120), [prompt], work, Far));
    }

    [Fact]
    public void ThePlaceIsInsideTheWorkingArea() => Assert.Equal((364, 420), SearchPlace.Away(At(500, 390), [new(100, 100, 700, 420)], Work, Far));
}

using FastRemote.Core;
using Xunit;
using Box = FastRemote.Core.PaneAreas.PaneBox;

namespace FastRemote.Tests;

public sealed class PanesTests
{
    private sealed class Tab(string name)
    {
        public override string ToString() => name;
    }

    private sealed record Equal(int Value);

    private readonly Dictionary<char, Tab> _tabs = "ABCDEFG".ToDictionary(name => name, name => new Tab(name.ToString()));

    private Tab A => _tabs['A'];
    private Tab B => _tabs['B'];
    private Tab C => _tabs['C'];
    private Tab D => _tabs['D'];
    private Tab E => _tabs['E'];

    // Added one after the other without a split: the last is in front, the order of use is backwards.
    private Panes<Tab> With(string names)
    {
        var panes = new Panes<Tab>();
        foreach (var name in names) panes.Add(_tabs[name]);
        return panes;
    }

    // Places in index order, "-" for an empty one, "*" after the one in front.
    private static string Show(Panes<Tab> panes) =>
        string.Join(' ', panes.Places.Select((tab, place) => (tab?.ToString() ?? "-") + (place == panes.Front ? "*" : "")));

    private static void Is(Panes<Tab> panes, PaneLayout layout, string places)
    {
        Assert.Equal(layout, panes.Layout);
        Assert.Equal(places, Show(panes));
    }

    // Four places with A B C D, each where it is named; the front is chosen after.
    private Panes<Tab> FourFull()
    {
        var panes = With("DCBA");
        panes.Arrange(PaneLayout.Four);
        Is(panes, PaneLayout.Four, "A* B C D");
        return panes;
    }

    [Fact]
    public void StartsWithOneEmptyPlace()
    {
        var panes = new Panes<Tab>();
        Is(panes, PaneLayout.One, "-*");
        Assert.Null(panes.InFront);
        Assert.False(panes.IsSplit);
        Assert.False(panes.MaySplit);
        Assert.Equal(0, panes.Count);
        Assert.Equal(-1, panes.PlaceOf(A));
    }

    [Fact]
    public void ANewTabWithoutASplitTakesThePlaceAndIsInFront()
    {
        var panes = With("AB");
        Is(panes, PaneLayout.One, "B*");
        Assert.Same(B, panes.InFront);
        Assert.Equal(2, panes.Count);
        Assert.True(panes.MaySplit);
        Assert.Equal(-1, panes.PlaceOf(A));
        Assert.Equal(0, panes.PlaceOf(B));
    }

    [Fact]
    public void ANewTabTakesTheFirstEmptyPlaceBeforeThatInFront()
    {
        var panes = With("AB");
        panes.Arrange(PaneLayout.Four);
        Is(panes, PaneLayout.Four, "B* A - -");
        panes.Add(C);
        Is(panes, PaneLayout.Four, "B A C* -");
        Assert.True(panes.IsSplit);
    }

    [Fact]
    public void ANewTabTakesThePlaceInFrontWhenNoneIsEmpty()
    {
        var panes = With("AB");
        panes.Arrange(PaneLayout.Columns);
        panes.Select(A);
        panes.Add(C);
        Is(panes, PaneLayout.Columns, "B C*");
        Assert.Equal(-1, panes.PlaceOf(A));
    }

    [Fact]
    public void AddingAKnownTabSelectsIt()
    {
        var panes = With("ABC");
        panes.Add(A);
        Is(panes, PaneLayout.One, "A*");
        Assert.Equal(3, panes.Count);
    }

    [Fact]
    public void SelectingAPlacedTabBringsItsPlaceToTheFront()
    {
        var panes = With("AB");
        panes.Arrange(PaneLayout.Columns);
        panes.Select(A);
        Is(panes, PaneLayout.Columns, "B A*");
    }

    [Fact]
    public void SelectingAnUnplacedTabPutsItInThePlaceInFront()
    {
        var panes = With("ABC");
        panes.Arrange(PaneLayout.Columns);
        panes.Select(A);
        Is(panes, PaneLayout.Columns, "A* B");
        Assert.Equal(-1, panes.PlaceOf(C));
    }

    [Fact]
    public void SelectingOrPuttingAnUnknownTabIsAnError()
    {
        var panes = With("AB");
        Assert.Throws<ArgumentException>(() => panes.Select(C));
        Assert.Throws<ArgumentException>(() => panes.Put(C, PaneSide.Right));
        Is(panes, PaneLayout.One, "B*");
    }

    [Fact]
    public void TabsAreToldApartByReferenceOnly()
    {
        var panes = new Panes<Equal>();
        var (first, second) = (new Equal(1), new Equal(1));
        panes.Add(first);
        panes.Add(second);
        Assert.Equal(2, panes.Count);
        Assert.Equal(-1, panes.PlaceOf(first));
        Assert.Throws<ArgumentException>(() => panes.Select(new Equal(1)));
    }

    [Fact]
    public void RemovingAnUnknownTabDoesNothing()
    {
        var panes = With("AB");
        panes.Remove(C);
        Is(panes, PaneLayout.One, "B*");
        Assert.Equal(2, panes.Count);
    }

    [Fact]
    public void WithoutASplitTheTabUsedLastFollows()
    {
        var panes = With("ABC");
        panes.Select(A);
        panes.Remove(A);
        Is(panes, PaneLayout.One, "C*");
    }

    [Fact]
    public void WithoutASplitTheNamedTabFollowsWhenItIsKnown()
    {
        var panes = With("ABC");
        panes.Remove(C, A);
        Is(panes, PaneLayout.One, "A*");
        panes.Remove(A, D);
        Is(panes, PaneLayout.One, "B*");
    }

    [Fact]
    public void TheRemovedTabCannotFollowItself()
    {
        var panes = With("ABC");
        panes.Remove(C, C);
        Is(panes, PaneLayout.One, "B*");
    }

    [Fact]
    public void RemovingAnUnplacedTabLeavesThePlaces()
    {
        var panes = With("ABC");
        panes.Arrange(PaneLayout.Columns);
        panes.Remove(A, B);
        Is(panes, PaneLayout.Columns, "C* B");
        panes = With("AB");
        panes.Remove(A, A);
        Is(panes, PaneLayout.One, "B*");
    }

    [Fact]
    public void TheEmptiedPlaceInFrontTakesTheTabUsedLastThatIsInNone()
    {
        var panes = With("ABCD");
        panes.Arrange(PaneLayout.Columns);
        panes.Select(A);
        panes.Select(D);
        // A was used after B, so it is the one that returns, whatever is named.
        Is(panes, PaneLayout.Columns, "D* C");
        panes.Remove(D, B);
        Is(panes, PaneLayout.Columns, "A* C");
    }

    [Fact]
    public void AnotherEmptiedPlaceIsFilledAndTheFrontStays()
    {
        var panes = With("ABC");
        panes.Arrange(PaneLayout.Columns);
        Is(panes, PaneLayout.Columns, "C* B");
        panes.Remove(B);
        Is(panes, PaneLayout.Columns, "C* A");
    }

    [Fact]
    public void AnEmptyFrontPlaceGivesTheFrontToThePlacedTabUsedLast()
    {
        var panes = FourFull();
        panes.Select(C);
        panes.Select(B);
        panes.Remove(B);
        Is(panes, PaneLayout.Four, "A - C* D");
    }

    [Fact]
    public void OnlyOneTabLeftEndsTheSplit()
    {
        foreach (var layout in new[] { PaneLayout.Columns, PaneLayout.Rows, PaneLayout.Four })
        {
            var panes = With("AB");
            panes.Arrange(layout);
            panes.Remove(B);
            Is(panes, PaneLayout.One, "A*");
            panes.Remove(A);
            Is(panes, PaneLayout.One, "-*");
        }

        var other = With("AB");
        other.Arrange(PaneLayout.Columns);
        other.Remove(A);
        Is(other, PaneLayout.One, "B*");
    }

    [Theory]
    [InlineData(PaneLayout.Columns)]
    [InlineData(PaneLayout.Rows)]
    [InlineData(PaneLayout.Four)]
    public void ASplitWithOneTabChangesNothing(PaneLayout layout)
    {
        var panes = With("A");
        panes.Arrange(layout);
        Is(panes, PaneLayout.One, "A*");
        panes.Put(A, PaneSide.Right);
        panes.Put(A, PaneSide.Below);
        Is(panes, PaneLayout.One, "A*");
        var none = new Panes<Tab>();
        none.Arrange(layout);
        Is(none, PaneLayout.One, "-*");
    }

    [Fact]
    public void RowsBecomingFourKeepTheLowerOneBelow()
    {
        var panes = With("AB");
        panes.Arrange(PaneLayout.Rows);
        panes.Select(A);
        panes.Arrange(PaneLayout.Four);
        Is(panes, PaneLayout.Four, "B - A* -");
    }

    [Fact]
    public void ColumnsAndRowsKeepTheirPlaces()
    {
        var panes = With("AB");
        panes.Arrange(PaneLayout.Columns);
        panes.Select(A);
        panes.Arrange(PaneLayout.Rows);
        Is(panes, PaneLayout.Rows, "B A*");
        panes.Arrange(PaneLayout.Columns);
        Is(panes, PaneLayout.Columns, "B A*");
    }

    [Theory]
    [InlineData('A', PaneLayout.Columns, "A* B")]
    [InlineData('B', PaneLayout.Columns, "A B*")]
    [InlineData('C', PaneLayout.Columns, "A C*")]
    [InlineData('D', PaneLayout.Rows, "A D*")]
    public void FourBecomingTwoKeepsTheFirstTwoAndTheFrontOne(char front, PaneLayout layout, string places)
    {
        var panes = FourFull();
        panes.Select(_tabs[front]);
        panes.Arrange(layout);
        Is(panes, layout, places);
    }

    [Fact]
    public void FourWithGapsBecomingTwoTakesThePlacedOnes()
    {
        var panes = With("AB");
        panes.Arrange(PaneLayout.Rows);
        panes.Arrange(PaneLayout.Four);
        panes.Arrange(PaneLayout.Columns);
        Is(panes, PaneLayout.Columns, "B* A");
    }

    // Every change of layout with 2 to 5 tabs and every tab in front, against the rules written once more.
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void EveryChangeOfLayoutKeepsItsRules(int count)
    {
        var layouts = Enum.GetValues<PaneLayout>();
        foreach (var from in layouts)
        foreach (var to in layouts)
        {
            for (var chosen = 0; chosen < count; chosen++)
            {
                var panes = With("ABCDE"[..count]);
                panes.Arrange(from);
                panes.Select(_tabs["ABCDE"[chosen]]);
                var before = panes.Places;
                var front = panes.InFront;

                panes.Arrange(to);

                Assert.Equal(to, panes.Layout);
                Assert.Same(front, panes.InFront);
                Assert.Equal(to switch { PaneLayout.One => 1, PaneLayout.Four => 4, _ => 2 }, panes.Places.Count);
                Assert.Equal(Math.Min(count, panes.Places.Count), panes.Places.OfType<Tab>().Distinct().Count());
                if (from == to) Assert.Equal(before, panes.Places);
                else if (from == PaneLayout.One) Assert.Equal(0, panes.Front);
                else if (to == PaneLayout.Four)
                {
                    Assert.Same(before[0], panes.Places[0]);
                    Assert.Same(before[1], panes.Places[from == PaneLayout.Rows ? 2 : 1]);
                }
                else if (from != PaneLayout.Four && to != PaneLayout.One) Assert.Equal(before, panes.Places);
                else if (from == PaneLayout.Four && to != PaneLayout.One)
                {
                    var placed = before.OfType<Tab>().Take(2).ToArray();
                    if (!placed.Contains(front)) placed[1] = front!;
                    Assert.Equal(placed, panes.Places);
                }
            }
        }
    }

    [Theory]
    [InlineData(PaneLayout.One, PaneSide.Right, PaneLayout.Columns)]
    [InlineData(PaneLayout.One, PaneSide.Below, PaneLayout.Rows)]
    [InlineData(PaneLayout.Columns, PaneSide.Right, PaneLayout.Columns)]
    [InlineData(PaneLayout.Columns, PaneSide.Below, PaneLayout.Four)]
    [InlineData(PaneLayout.Rows, PaneSide.Right, PaneLayout.Four)]
    [InlineData(PaneLayout.Rows, PaneSide.Below, PaneLayout.Rows)]
    [InlineData(PaneLayout.Four, PaneSide.Right, PaneLayout.Four)]
    [InlineData(PaneLayout.Four, PaneSide.Below, PaneLayout.Four)]
    public void EachSideNamesItsLayout(PaneLayout from, PaneSide side, PaneLayout wanted)
    {
        var panes = With("AB");
        panes.Arrange(from);
        Assert.Equal(wanted, panes.LayoutFor(side));
        Assert.Equal(from, panes.Layout);
    }

    [Theory]
    [InlineData(PaneSide.Right, PaneLayout.Columns)]
    [InlineData(PaneSide.Below, PaneLayout.Rows)]
    public void PuttingTheOnlyShownTabAsideBringsTheOneUsedLastBesideIt(PaneSide side, PaneLayout layout)
    {
        var panes = With("BCA");
        panes.Put(A, side);
        Is(panes, layout, "C A*");
    }

    [Theory]
    [InlineData(PaneSide.Right, PaneLayout.Columns)]
    [InlineData(PaneSide.Below, PaneLayout.Rows)]
    public void PuttingAnotherTabAsideKeepsTheShownOne(PaneSide side, PaneLayout layout)
    {
        var panes = With("BCA");
        panes.Put(B, side);
        Is(panes, layout, "A B*");
    }

    // Four full places A B C D (and E in none): the front one, the tab put, the side, the result.
    [Theory]
    [InlineData('A', 'A', PaneSide.Right, "B A* C D")]
    [InlineData('A', 'B', PaneSide.Right, "A B* C D")]
    [InlineData('A', 'D', PaneSide.Right, "A D* C B")]
    [InlineData('A', 'E', PaneSide.Right, "A E* C D")]
    [InlineData('B', 'A', PaneSide.Right, "B A* C D")]
    [InlineData('B', 'B', PaneSide.Right, "A B* C D")]
    [InlineData('B', 'E', PaneSide.Right, "A E* C D")]
    [InlineData('C', 'A', PaneSide.Right, "D B C A*")]
    [InlineData('D', 'E', PaneSide.Right, "A B C E*")]
    [InlineData('A', 'A', PaneSide.Below, "C B A* D")]
    [InlineData('A', 'E', PaneSide.Below, "A B E* D")]
    [InlineData('B', 'A', PaneSide.Below, "D B C A*")]
    [InlineData('C', 'A', PaneSide.Below, "C B A* D")]
    [InlineData('D', 'E', PaneSide.Below, "A B C E*")]
    public void PutInFourSwapsOrReplaces(char front, char put, PaneSide side, string places)
    {
        var panes = With("EDCBA");
        panes.Arrange(PaneLayout.Four);
        Is(panes, PaneLayout.Four, "A* B C D");
        panes.Select(_tabs[front]);
        panes.Put(_tabs[put], side);
        Is(panes, PaneLayout.Four, places);
    }

    [Theory]
    [InlineData('A', 'A', "B A*")]
    [InlineData('A', 'B', "A B*")]
    [InlineData('A', 'C', "A C*")]
    [InlineData('B', 'A', "B A*")]
    [InlineData('B', 'C', "A C*")]
    public void PutToTheRightInColumnsSwapsOrReplaces(char front, char put, string places)
    {
        var panes = With("CBA");
        panes.Arrange(PaneLayout.Columns);
        panes.Select(_tabs[front]);
        panes.Put(_tabs[put], PaneSide.Right);
        Is(panes, PaneLayout.Columns, places);
    }

    [Theory]
    [InlineData('A', 'A', "B A*")]
    [InlineData('A', 'C', "A C*")]
    [InlineData('B', 'C', "A C*")]
    public void PutBelowInRowsSwapsOrReplaces(char front, char put, string places)
    {
        var panes = With("CBA");
        panes.Arrange(PaneLayout.Rows);
        panes.Select(_tabs[front]);
        panes.Put(_tabs[put], PaneSide.Below);
        Is(panes, PaneLayout.Rows, places);
    }

    // From two places A B into four: the front place is the one after the change.
    [Theory]
    [InlineData(PaneLayout.Columns, 'A', 'B', "A - B* -")]
    [InlineData(PaneLayout.Columns, 'A', 'A', "- B A* -")]
    [InlineData(PaneLayout.Columns, 'B', 'A', "- B - A*")]
    [InlineData(PaneLayout.Columns, 'B', 'B', "A - - B*")]
    [InlineData(PaneLayout.Rows, 'A', 'B', "A B* - -")]
    [InlineData(PaneLayout.Rows, 'A', 'A', "- A* B -")]
    [InlineData(PaneLayout.Rows, 'B', 'A', "- - B A*")]
    [InlineData(PaneLayout.Rows, 'B', 'B', "A - - B*")]
    public void PutMakesFourFromTwoAndFillsOnlyAfterwards(PaneLayout from, char front, char put, string places)
    {
        var panes = With("BA");
        panes.Arrange(from);
        panes.Select(_tabs[front]);
        panes.Put(_tabs[put], from == PaneLayout.Columns ? PaneSide.Below : PaneSide.Right);
        Is(panes, PaneLayout.Four, places);
    }

    [Fact]
    public void PutFillsWhatIsLeftEmptyWithTabsUsedLast()
    {
        var panes = With("DCBA");
        panes.Arrange(PaneLayout.Columns);
        panes.Put(A, PaneSide.Below);
        // A moved down; B stayed; the two empty places take C and then D.
        Is(panes, PaneLayout.Four, "C B A* D");
    }

    [Fact]
    public void BesideFindsTheNeighbor()
    {
        var panes = FourFull();
        Assert.Same(B, panes.Beside(PaneStep.Right));
        Assert.Same(C, panes.Beside(PaneStep.Down));
        Assert.Null(panes.Beside(PaneStep.Left));
        Assert.Null(panes.Beside(PaneStep.Up));
        panes.Select(D);
        Assert.Same(C, panes.Beside(PaneStep.Left));
        Assert.Same(B, panes.Beside(PaneStep.Up));
        Assert.Null(panes.Beside(PaneStep.Right));
        Assert.Null(panes.Beside(PaneStep.Down));
    }

    [Theory]
    [InlineData(PaneLayout.Columns, PaneStep.Right, PaneStep.Down, PaneStep.Left)]
    [InlineData(PaneLayout.Rows, PaneStep.Down, PaneStep.Right, PaneStep.Up)]
    public void BesideInTwoGoesOneWayOnly(PaneLayout layout, PaneStep there, PaneStep never, PaneStep back)
    {
        var panes = With("BA");
        panes.Arrange(layout);
        Assert.Same(B, panes.Beside(there));
        Assert.Null(panes.Beside(never));
        Assert.Null(panes.Beside(back));
        panes.Select(B);
        Assert.Same(A, panes.Beside(back));
        Assert.Null(panes.Beside(there));
    }

    [Fact]
    public void BesideIsNothingWithoutASplitOrForAnEmptyPlace()
    {
        var panes = With("AB");
        foreach (var step in Enum.GetValues<PaneStep>()) Assert.Null(panes.Beside(step));
        panes.Arrange(PaneLayout.Four);
        Assert.Null(panes.Beside(PaneStep.Down));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void RandomSequencesNeverBreakTheRules(int seed)
    {
        var random = new Random(seed);
        var panes = new Panes<Tab>();
        var tabs = _tabs.Values.ToArray();
        var known = new HashSet<Tab>();
        for (var step = 0; step < 5000; step++)
        {
            var tab = tabs[random.Next(tabs.Length)];
            var front = panes.InFront;
            switch (random.Next(5))
            {
                case 0:
                    panes.Add(tab);
                    known.Add(tab);
                    Assert.Same(tab, panes.InFront);
                    break;
                case 1 when known.Contains(tab):
                    panes.Select(tab);
                    Assert.Same(tab, panes.InFront);
                    break;
                case 2:
                    panes.Remove(tab, random.Next(2) == 0 ? null : tabs[random.Next(tabs.Length)]);
                    known.Remove(tab);
                    break;
                case 3:
                    var layout = (PaneLayout)random.Next(4);
                    var was = panes.Layout;
                    panes.Arrange(layout);
                    Assert.Equal(known.Count > 1 ? layout : was, panes.Layout);
                    Assert.Same(front, panes.InFront);
                    break;
                case 4 when known.Contains(tab):
                    panes.Put(tab, (PaneSide)random.Next(2));
                    Assert.Same(tab, panes.InFront);
                    break;
            }

            var placed = panes.Places.OfType<Tab>().ToList();
            Assert.Equal(known.Count, panes.Count);
            Assert.Equal(placed.Count, placed.Distinct().Count());
            Assert.All(placed, one => Assert.Contains(one, known));
            Assert.Equal(known.Count > 0, panes.InFront is not null);
            if (placed.Count < panes.Places.Count) Assert.Equal(known.Count, placed.Count);
            if (known.Count < 2) Assert.Equal(PaneLayout.One, panes.Layout);
            Assert.Equal(panes.Layout switch { PaneLayout.One => 1, PaneLayout.Four => 4, _ => 2 }, panes.Places.Count);
        }
    }

    [Theory]
    [InlineData(PaneLayout.Columns, 486, 140)]
    [InlineData(PaneLayout.Rows, 240, 286)]
    [InlineData(PaneLayout.Four, 486, 286)]
    public void ASplitFitsAtItsLimitAndNotOneBelow(PaneLayout layout, double width, double height)
    {
        Assert.True(PaneAreas.Fits(layout, width, height));
        Assert.False(PaneAreas.Fits(layout, width - 1, height));
        Assert.False(PaneAreas.Fits(layout, width, height - 1));
    }

    [Fact]
    public void OnePlaceAlwaysFits() => Assert.True(PaneAreas.Fits(PaneLayout.One, 0, 0));

    [Theory]
    [InlineData(0.3, 1006, 240, 0.3)]
    [InlineData(0, 1006, 240, 0.24)]
    [InlineData(1, 1006, 240, 0.76)]
    [InlineData(0.9, 300, 240, 0.5)]
    [InlineData(0.9, 0, 240, 0.5)]
    [InlineData(double.NaN, 1006, 240, 0.5)]
    [InlineData(double.PositiveInfinity, 1006, 240, 0.5)]
    [InlineData(0.3, double.NaN, 240, 0.5)]
    [InlineData(0.3, 1006, double.PositiveInfinity, 0.5)]
    public void AShareLeavesBothTheirLeastSize(double share, double length, double least, double wanted) =>
        Assert.Equal(wanted, PaneAreas.Share(share, length, least), 9);

    [Fact]
    public void BoxesAreInIndexOrder()
    {
        Assert.Equal([new Box(0, 0, 1006, 606)], PaneAreas.Places(PaneLayout.One, 1006, 606, 0.3, 0.3));
        Assert.Equal([new Box(0, 0, 300, 606), new Box(306, 0, 700, 606)], PaneAreas.Places(PaneLayout.Columns, 1006, 606, 0.3, 0.5));
        Assert.Equal([new Box(0, 0, 1006, 180), new Box(0, 186, 1006, 420)], PaneAreas.Places(PaneLayout.Rows, 1006, 606, 0.5, 0.3));
        Assert.Equal(
            [new Box(0, 0, 300, 180), new Box(306, 0, 700, 180), new Box(0, 186, 300, 420), new Box(306, 186, 700, 420)],
            PaneAreas.Places(PaneLayout.Four, 1006, 606, 0.3, 0.3));
    }

    [Fact]
    public void TheLinesAreTheGaps()
    {
        Assert.Equal((null, null), PaneAreas.Lines(PaneLayout.One, 1006, 606, 0.3, 0.3));
        Assert.Equal((new Box(300, 0, 6, 606), null), PaneAreas.Lines(PaneLayout.Columns, 1006, 606, 0.3, 0.3));
        Assert.Equal((null, new Box(0, 180, 1006, 6)), PaneAreas.Lines(PaneLayout.Rows, 1006, 606, 0.3, 0.3));
        Assert.Equal((new Box(300, 0, 6, 606), new Box(0, 180, 1006, 6)), PaneAreas.Lines(PaneLayout.Four, 1006, 606, 0.3, 0.3));
    }

    [Theory]
    [InlineData(486, 286)]
    [InlineData(486.7, 286.7)]
    [InlineData(500.7, 300.3)]
    [InlineData(1003.5, 701.5)]
    public void BoxesAndGapsCoverTheAreaAndKeepTheLeastSizes(double width, double height)
    {
        double[] shares = [0, 0.5, 1, double.NaN];
        foreach (var layout in Enum.GetValues<PaneLayout>())
        foreach (var across in shares)
        foreach (var down in shares)
        {
            var boxes = PaneAreas.Places(layout, width, height, across, down);
            var (upright, level) = PaneAreas.Lines(layout, width, height, across, down);
            Assert.All(boxes, box =>
            {
                Assert.True(box.Width >= PaneAreas.LeastWidth && box.Height >= PaneAreas.LeastHeight, $"{layout} {box}");
                Assert.Equal(Math.Round(box.Left), box.Left);
                Assert.Equal(Math.Round(box.Top), box.Top);
                Assert.True(box.Left + box.Width <= width + 1e-9 && box.Top + box.Height <= height + 1e-9);
            });

            // Places and lines together have the size of the area; the two lines cross once.
            var covered = boxes.Sum(Size) + (upright is { } u ? Size(u) : 0) + (level is { } l ? Size(l) : 0)
                - (upright is { } x && level is { } y ? x.Width * y.Height : 0);
            Assert.Equal(width * height, covered, 6);
            Box[] parts = [.. boxes, .. new[] { upright, level }.OfType<Box>()];
            for (var first = 0; first < parts.Length; first++)
            for (var second = first + 1; second < parts.Length; second++)
            {
                if (parts[first] == upright && parts[second] == level) continue;
                Assert.False(Overlap(parts[first], parts[second]), $"{layout} {parts[first]} {parts[second]}");
            }
        }

        static double Size(Box box) => box.Width * box.Height;
        static bool Overlap(Box a, Box b) =>
            Math.Min(a.Left + a.Width, b.Left + b.Width) - Math.Max(a.Left, b.Left) > 1e-9
            && Math.Min(a.Top + a.Height, b.Top + b.Height) - Math.Max(a.Top, b.Top) > 1e-9;
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0.7, 3)]
    [InlineData(100, 50)]
    [InlineData(-5, double.NaN)]
    public void NothingIsNegativeInATinyArea(double width, double height)
    {
        foreach (var layout in Enum.GetValues<PaneLayout>())
        {
            var (upright, level) = PaneAreas.Lines(layout, width, height, 0.5, 0.5);
            Box[] parts = [.. PaneAreas.Places(layout, width, height, 0.5, 0.5), .. new[] { upright, level }.OfType<Box>()];
            Assert.All(parts, box => Assert.True(box.Left >= 0 && box.Top >= 0 && box.Width >= 0 && box.Height >= 0, $"{layout} {box}"));
        }
    }

    [Theory]
    [InlineData(503, 1006, 0.5)]
    [InlineData(303, 1006, 0.3)]
    [InlineData(-50, 1006, 0)]
    [InlineData(2000, 1006, 1)]
    [InlineData(3, 6, 0.5)]
    [InlineData(double.NaN, 1006, 0.5)]
    public void ADraggedLineGivesTheShareAtItsMiddle(double position, double length, double wanted) =>
        Assert.Equal(wanted, PaneAreas.ShareAt(position, length), 9);
}

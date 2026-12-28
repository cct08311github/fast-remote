using System.Diagnostics;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class CommandResultsTests
{
    private static CommandResult Result(string output, int? exit = 0, string error = "", CommandEnd end = CommandEnd.Finished, string why = "") =>
        new(new(end, exit, Output: output, Error: error, Duration: TimeSpan.FromSeconds(Random.Shared.Next(100))), why);

    [Fact]
    public void EqualResultsAreOneGroupAndFailedOnesComeFirstThenTheBiggest()
    {
        var groups = CommandResults.Group(
        [
            Result("new\n"), Result("a \r\nb\r\n\r\n"), Result("a\nb"), Result("a\nb\n", 2), Result("a\nb\t"), Result("", null, end: CommandEnd.NotRun, why: "沒有執行"),
        ]);
        Assert.Equal([[3], [5], [1, 2, 4], [0]], groups.Select(g => g.Members.ToArray()));
        Assert.Equal([1, 2, 4], CommandResults.Biggest(groups).Members);
    }

    [Fact]
    public void ErrorOutputTheEndAndTheReasonTellResultsApart()
    {
        var groups = CommandResults.Group(
        [
            Result("a"), Result("a", error: "warning"), Result("a", end: CommandEnd.TimedOut, exit: null), Result("a", end: CommandEnd.Stopped, exit: null),
            Result("", null, end: CommandEnd.NotRun, why: "x"), Result("", null, end: CommandEnd.NotRun, why: "y"), Result(" a"),
        ]);
        Assert.Equal(7, groups.Count);
    }

    [Fact]
    public void TheDifferenceNamesTheLinesThatOnlyOneHas()
    {
        var found = CommandResults.Difference(Result("one\ntwo\nthree\nfour"), Result("one\nthree \nfive\nfour", error: "oops"))!;
        Assert.Equal([new(false, "two"), new(true, "five"), new(true, "［錯誤輸出］oops")], found);
        Assert.Empty(CommandResults.Difference(Result("a\n"), Result("a", exit: 1))!);
        Assert.Equal([new(true, "a")], CommandResults.Difference(Result(""), Result("a"))!);
    }

    [Fact]
    public void TextsOfTwoThousandLinesAreComparedQuicklyAndLongerOnesNotAtAll()
    {
        var a = Result(string.Join('\n', Enumerable.Range(0, 2000).Select(i => $"line {i}")));
        var b = Result(string.Join('\n', Enumerable.Range(0, 2000).Select(i => $"line {i * 7 % 2000}")));
        // The first run also makes the code ready.
        CommandResults.Difference(a, b);
        // The best of five, so that other work of the computer does not count.
        var best = Enumerable.Range(0, 5).Min(_ =>
        {
            var clock = Stopwatch.StartNew();
            Assert.NotEmpty(CommandResults.Difference(a, b)!);
            return clock.ElapsedMilliseconds;
        });
        Assert.True(best < 200, $"{best} ms");
        Assert.Null(CommandResults.Difference(a, Result(new string('\n', 2000) + "x")));
    }

    [Theory]
    [InlineData("plain 中文 text\nnext\ttab", "plain 中文 text\nnext\ttab")]
    [InlineData("\e[1;31mred\e[0m \e[38;5;208mo\e[m", "red o")]
    [InlineData("\e[2J\e]0;title\a", "␛[2J␛]0;title␇")]
    [InlineData("a\r\nb\rc\0\u007f", "a\nb␍c␀␡")]
    [InlineData("x\u202egnp.exe\u2066y\u200b", "x⟨U+202E⟩gnp.exe⟨U+2066⟩y⟨U+200B⟩")]
    [InlineData("a\u009b31mb\u2028c", "a⟨U+009B⟩31mb⟨U+2028⟩c")]
    [InlineData("end \e[31", "end ␛[31")]
    public void OutputOfAServerIsShownWithoutAnythingThatActs(string from, string shown) => Assert.Equal(shown, CommandText.Shown(from));

    [Theory]
    // Cut before it is made safe, and again after it has grown by that.
    [InlineData("ab😀", 3, "ab")]
    [InlineData("\u200B😀", 9, "⟨U+200B⟩")]
    [InlineData("ab😀", 4, "ab😀")]
    public void ALineIsNeverCutInsideACharacterPair(string text, int most, string line) => Assert.Equal(line, CommandText.Line(text, most));

    // Not data of a theory: an attribute cannot hold half a character.
    [Fact]
    public void HalfACharacterPairBecomesTheReplacementSign() => Assert.Equal("half \ufffd 😀", CommandText.Shown("half \ud800 😀"));

    [Fact]
    public void WhatCannotBeSeenInACommandIsNoticed()
    {
        Assert.False(Snippet.HasUnseen("echo 一\r\n\techo 2\n"));
        Assert.True(Snippet.HasUnseen("echo \u202ea"));
        Assert.True(Snippet.HasUnseen("ls\u001b"));
        Assert.True(Snippet.HasUnseen("ls\u200b -l"));
    }
}

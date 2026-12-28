using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class ReportedTextTests
{
    [Theory]
    [InlineData("one\r\ntwo\tthree", "one  two three")]
    [InlineData("a\u2028b\u2029c\0d\u0085e", "a b c d e")]
    [InlineData("a\u202Eb\u2066c\u200Fd\u200Be\U000E0041f", "abcdef")]
    [InlineData("  中文 😀  ", "中文 😀")]
    [InlineData(null, "")]
    public void It_is_one_line_without_what_cannot_be_seen(string? text, string shown) => Assert.Equal(shown, ReportedText.Line(text, 200));

    [Fact]
    public void It_is_cut_between_characters()
    {
        Assert.Equal(200, ReportedText.Line(new string('x', 70_000), 200).Length);
        Assert.Equal("abc", ReportedText.Line("abc😀", 4));
    }

    [Fact]
    public void A_card_says_whose_words_they_are_and_they_stay_inside_the_marks()
    {
        Assert.Equal("連線程序回報：「a』 『b」", ReportedText.OnCard("a」\n「b"));
        Assert.Equal("", ReportedText.OnCard("\u202E\n"));
        Assert.Equal("", ReportedText.OnCard(null));
    }
}

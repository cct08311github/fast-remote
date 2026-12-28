using System.Globalization;
using System.Text;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

/// <summary>That no name of a server becomes anything but one harmless part of a path on this computer.</summary>
public sealed class FileNameTests
{
    [Theory]
    [InlineData("report.txt", "report.txt")]
    [InlineData("報告 (final).txt", "報告 (final).txt")]
    [InlineData("a<b>c:d\"e/f\\g|h?i*j", "a_b_c_d_e_f_g_h_i_j")]
    [InlineData("../x", ".._x")]
    [InlineData("..\\x", ".._x")]
    [InlineData("C:\\x", "C__x")]
    [InlineData("x:ads", "x_ads")]
    [InlineData("a\0b\nc\u007f", "a_b_c_")]
    [InlineData("gpj\u202Eexe.txt", "gpj_exe.txt")]
    [InlineData("a\u200Bb\uFEFF", "a_b_")]
    [InlineData("a.. ", "a___")]
    [InlineData("...", "___")]
    [InlineData("CON", "_CON")]
    [InlineData("con.txt", "_con.txt")]
    [InlineData("Aux .tar.gz", "_Aux .tar.gz")]
    [InlineData("nul.", "nul_")] // No longer a device once the dot is gone.
    [InlineData("COM0", "_COM0")]
    [InlineData("com¹.log", "_com¹.log")]
    [InlineData("LPT³", "_LPT³")]
    [InlineData("conin$", "_conin$")]
    [InlineData("CONOUT$.x", "_CONOUT$.x")]
    [InlineData("CONSOLE", "CONSOLE")]
    public void ANameIsMadeSafeForWindows(string name, string safe) => Assert.Equal(safe, FileNames.Local(name));

    // Not in the list above: an attribute cannot carry half of a character pair.
    [Fact]
    public void HalfOfACharacterPairIsReplaced() => Assert.Equal("a_b_", FileNames.Local("a\uD800b\uDC00"));

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    public void WhatIsNoNameIsRefused(string name) => Assert.Null(FileNames.Local(name));

    [Fact]
    public void ALongNameIsCutBeforeItsExtensionAndNeverInsideACharacter()
    {
        Assert.Equal(new string('a', 196) + ".txt", FileNames.Local(new string('a', 300) + ".txt"));
        var cut = FileNames.Local(string.Concat(Enumerable.Repeat("😀", 150)) + ".txt")!;
        Assert.True(cut.Length <= 200);
        Assert.EndsWith("😀.txt", cut);
        Assert.False(FileNames.HasLoneSurrogate(cut));
        Assert.Equal(200, FileNames.Local("x." + new string('e', 400))!.Length);
    }

    [Fact]
    public void WhateverTheNameIsTheResultIsOneSafePartAndStaysAsItIs()
    {
        string[] pieces = ["a", "B", ".", " ", "/", "\\", ":", "*", "?", "<", "\0", "\u202E", "\u200D", "\uD800", "\uDC00", "😀", "中", "CON", "com1", "nul", "$", "¹", "_", "\t"];
        var random = new Random(1);
        for (var round = 0; round < 20_000; round++)
        {
            var name = string.Concat(Enumerable.Range(0, random.Next(1, round % 50 == 0 ? 200 : 10)).Select(_ => pieces[random.Next(pieces.Length)]));
            if (FileNames.Local(name) is not { } safe)
            {
                Assert.True(name is "." or "..", name);
                continue;
            }
            Assert.Equal(safe, safe.Split('/', '\\')[^1]);
            Assert.DoesNotContain(safe, letter => letter is ':' or '*' or '?' or '"' or '<' or '>' or '|');
            Assert.DoesNotContain(safe.EnumerateRunes(), rune => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format);
            Assert.False(FileNames.HasLoneSurrogate(safe));
            Assert.InRange(safe.Length, 1, 200);
            Assert.False(safe is "." or ".." || safe.EndsWith('.') || safe.EndsWith(' '), safe);
            var stem = safe.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            Assert.False(stem is "CON" or "NUL" or "COM1", safe);
            Assert.Equal(safe, FileNames.Local(safe));
            // The second of two names that fall together is as safe as the first.
            var other = FileNames.Free(safe, taken => taken == safe);
            Assert.Equal(other, FileNames.Local(other));
        }
    }

    [Fact]
    public void ANameOnTheScreenCannotPassForAnother()
    {
        Assert.Equal("gpj\uFFFDexe.", FileNames.Shown("gpj\u202Eexe."));
        Assert.Equal("a\uFFFDb\uFFFD中😀", FileNames.Shown("a\nb\u200B中😀"));
    }

    [Theory]
    [InlineData("x", "/a/x", true)]
    [InlineData("x", "/a/../x", false)] // Sent as "../x".
    [InlineData("b", "/a/c/b", false)] // Sent as "c/b".
    [InlineData("", "/a/", false)]
    [InlineData("..", "/a/..", false)]
    [InlineData(".", "/a/.", false)]
    [InlineData("a\0b", "/a/a\0b", false)]
    public void OnlyWhatCanBeInAFolderIsTakenFromItsListing(string name, string path, bool entry) =>
        Assert.Equal(entry, RemotePath.IsEntry("/a", name, path));

    [Fact]
    public void APathThatWouldReachSomethingElseIsNotSaid()
    {
        Assert.True(RemotePath.IsSayable("/a/中 b"));
        foreach (var path in new[] { "a", "", "/a\0/b", "/a\uFFFD", "/a\uD800" }) Assert.False(RemotePath.IsSayable(path));
        foreach (var name in new[] { "", ".", "..", "a/b", "a\0", "a\uFFFD" }) Assert.False(RemotePath.IsName(name));
    }

    [Fact]
    public void LineAndParagraphSeparatorsAreReplaced()
    {
        Assert.Equal("a_b_c", FileNames.Local("a\u2028b\u2029c"));
        Assert.Equal("a\uFFFDb\uFFFDc", FileNames.Shown("a\u2028b\u2029c"));
    }

    [Theory]
    [InlineData("e", 250)]
    [InlineData("中", 100)]
    [InlineData("e", 196)] // No room by UTF-16 units alone.
    public void AFreeNameStaysWithinTheLimitsWhateverTheExtensionIs(string letter, int length)
    {
        var name = "a." + string.Concat(Enumerable.Repeat(letter, length));
        var taken = new HashSet<string> { name };
        for (var round = 0; round < 12; round++)
        {
            var next = FileNames.Free(name, taken.Contains);
            Assert.True(taken.Add(next));
            Assert.True(next.Length <= FileNames.MostUnits, $"{next.Length} units");
            Assert.True(Encoding.UTF8.GetByteCount(next) <= 255, $"{Encoding.UTF8.GetByteCount(next)} bytes");
            Assert.StartsWith("a.", next);
            Assert.EndsWith($" ({round + 2})", next);
        }
    }

    [Theory]
    [InlineData("a.", true)]
    [InlineData("a ", true)]
    [InlineData("..", true)]
    [InlineData("a", false)]
    [InlineData(" a", false)]
    [InlineData(".a", false)]
    [InlineData("", false)]
    public void ANameThatWindowsWouldShortenIsNoticed(string name, bool loses) => Assert.Equal(loses, FileNames.LosesItsEnd(name));

    [Fact]
    public void AFreeNameIsNumbered()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "A.txt", "a (2).txt", ".rc", "x" };
        Assert.Equal("new", FileNames.Free("new", taken.Contains));
        Assert.Equal("a (3).txt", FileNames.Free("a.txt", taken.Contains));
        Assert.Equal(".rc (2)", FileNames.Free(".rc", taken.Contains));
        var exact = new HashSet<string>(StringComparer.Ordinal) { "A.txt" };
        Assert.Equal("a.txt", FileNames.Free("a.txt", exact.Contains));
        var wide = new string('中', 84) + ".txt";
        var next = FileNames.Free(wide, name => name == wide);
        Assert.True(Encoding.UTF8.GetByteCount(next) <= 255);
        Assert.EndsWith(" (2).txt", next);
    }
}

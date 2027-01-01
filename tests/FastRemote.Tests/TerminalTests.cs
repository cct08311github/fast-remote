using System.Text;
using FastRemote.Terminal;
using Xunit;

namespace FastRemote.Tests;

public sealed class TerminalTests
{
    private readonly StringBuilder _answers = new();

    private (Screen Screen, Parser Parser) New(int columns = 20, int rows = 5)
    {
        var screen = new Screen(columns, rows, text => _answers.Append(text));
        return (screen, new Parser(screen));
    }

    private Screen Show(string text, int columns = 20, int rows = 5)
    {
        var (screen, parser) = New(columns, rows);
        parser.Take(Encoding.UTF8.GetBytes(text));
        return screen;
    }

    private static string Text(Screen screen, int row)
    {
        var text = new StringBuilder();
        foreach (var cell in screen.Line(row)) if (cell.Text != Cell.Tail) text.Append(char.ConvertFromUtf32(cell.Text));
        return text.ToString().TrimEnd();
    }

    private static string All(Screen screen) => string.Join("|", Enumerable.Range(0, screen.Rows).Select(r => Text(screen, r)));

    [Theory]
    [InlineData("one\r\ntwo", "one|two|||")]
    [InlineData("abcdef\e[3D\e[K", "abc||||")]
    [InlineData("abcdef\e[1;3H\e[2P", "abef||||")]
    [InlineData("abcdef\e[1;3H\e[2@", "ab  cdef||||")]
    [InlineData("1\r\n2\r\n3\e[2;1H\e[L", "1||2|3|")]
    [InlineData("1\r\n2\r\n3\e[2;1H\e[M", "1|3|||")]
    [InlineData("1\r\n2\r\n3\r\n4\r\n5\e[2;4r\e[4;1H\nX", "1|3|4|X|5")]
    [InlineData("1\r\n2\e[H\eM0", "0|1|2||")]
    [InlineData("12345678901234567890X", "12345678901234567890|X|||")]
    [InlineData("a\tb\r\e[2Ic", "a       b       c||||")]
    [InlineData("\e(0lqk\e(B-", "┌─┐-||||")]
    [InlineData("main\e[?1049hother\e[?1049l!", "main!||||")]
    [InlineData("x\e[3b", "xxxx||||")]
    [InlineData("a\e]52;c;ZXZpbA==\ab\eP1$q\e\\c", "abc||||")]
    [InlineData("主機資料", "主機資料||||")]
    [InlineData("主機\e[1;2Hx", " x機||||")]
    [InlineData("主機\e[1;3Hx", "主x||||")]
    [InlineData("ab😀c", "ab😀c||||")]
    public void Shows_what_programs_send(string sent, string expected) => Assert.Equal(expected, All(Show(sent)));

    [Fact]
    public void A_Back_Tab_After_The_Last_Column_Cancels_The_Pending_Wrap()
    {
        foreach (var (command, expected) in new[] { ("\e[Z", "abcdefghXjkl"), ("\e[2Z", "Xbcdefghijkl") })
        {
            var screen = Show("abcdefghijkl" + command + "X", 12);
            Assert.Equal(expected, Text(screen, 0));
            Assert.Empty(Text(screen, 1));
            Assert.False(screen.IsWrapped(0));
        }
    }

    [Fact]
    public void Wide_characters_take_two_places_and_wrap_whole()
    {
        var screen = Show("主機資料庫", 5);
        Assert.Equal("主機|資料|庫||", All(screen));
        Assert.Equal((2, 2), (screen.CursorRow, screen.CursorColumn));
    }

    [Fact]
    public void Keeps_what_scrolls_away()
    {
        var screen = Show(string.Join("\r\n", Enumerable.Range(1, 30)));
        Assert.Equal(25, screen.HistoryCount);
        Assert.Equal("25", Text(screen, -1));
        Assert.Equal("1", Text(screen, -25));
    }

    [Fact]
    public void Understands_colors()
    {
        var screen = Show("\e[1;31mr\e[38;5;200mp\e[48;2;1;2;3mx\e[0mn");
        Assert.Equal(new Cell('r', Cell.Palette + 1, 0, Style.Bold), screen.Line(0)[0]);
        Assert.Equal(Cell.Palette + 200, screen.Line(0)[1].Front);
        Assert.Equal(Cell.Exact + 0x010203, screen.Line(0)[2].Back);
        Assert.Equal(new Cell('n', 0, 0, Style.None), screen.Line(0)[3]);
    }

    [Fact]
    public void A_smaller_window_keeps_the_line_with_the_cursor()
    {
        var screen = Show("1\r\n2\r\n3\r\n4\r\n5");
        screen.Resize(20, 2);
        Assert.Equal("4|5", All(screen));
        Assert.Equal(3, screen.HistoryCount);
        screen.Resize(10, 4);
        Assert.Equal("4|5||", All(screen));
    }

    [Fact]
    public void Only_sends_the_answers_that_programs_need()
    {
        Show("\e]0;evil\r\nrm -rf\a\e[21t\e[6n\e[c\eP+q544e\e\\\e]11;?\a\e[5n\e[?6n");
        Assert.Equal("\e[1;1R\e[?62;22c\e[0n", _answers.ToString());
    }

    [Fact]
    public void A_title_is_short_and_has_no_control_characters()
    {
        var screen = Show("\e]2;" + new string('t', 5000) + "\a");
        Assert.True(screen.Title.Length < 300);
        Assert.Equal("ab", Show("\e]2;a\u202Eb\a").Title);
    }

    [Fact]
    public void Bytes_can_stop_anywhere()
    {
        var bytes = Encoding.UTF8.GetBytes("\e[1;32m主機😀\e[0m \e]2;標題\a完成\e[2;3Hx");
        var (whole, all) = New();
        all.Take(bytes);
        var (screen, parser) = New();
        foreach (var b in bytes) parser.Take([b]);
        Assert.Equal(All(whole), All(screen));
        Assert.Equal("標題", screen.Title);
    }

    /// <summary>A hostile server can send anything. Nothing may crash, and the limits have to hold.</summary>
    [Fact]
    public void Survives_nonsense()
    {
        var random = new Random(20261224);
        string[] parts = ["\e[", "\e]", "\eP", "\e", ";", "?", ">", "!", "99999999999", "0", "1", "7", "38;2", "m", "H", "r", "J", "K", "L", "M", "P", "@", "X", "S", "T", "b", "h", "l", "1049", "6", "4",
            "主", "😀", "\u0301", "a", "\r", "\n", "\t", "\b", "\a", "\e\\", "\ec", "\e#8", "\e(0", "\u000E", "\eM", "\eD", "\e7", "\e8", "\eH", "g", "Z", "I", "\u009C"];
        for (var round = 0; round < 300; round++)
        {
            var (screen, parser) = New(random.Next(1, 30), random.Next(1, 10));
            for (var i = 0; i < 400; i++)
            {
                if (random.Next(20) == 0)
                {
                    var noise = new byte[random.Next(1, 40)];
                    random.NextBytes(noise);
                    parser.Take(noise);
                }
                else parser.Take(Encoding.UTF8.GetBytes(parts[random.Next(parts.Length)]));
                if (random.Next(50) == 0) screen.Resize(random.Next(-5, 40), random.Next(-5, 12));
                Assert.InRange(screen.CursorRow, 0, screen.Rows - 1);
                Assert.InRange(screen.CursorColumn, 0, screen.Columns - 1);
                for (var row = 0; row < screen.Rows; row++) Assert.Equal(screen.Columns, screen.Line(row).Length);
            }
        }
        Assert.DoesNotContain(_answers.ToString(), c => c is '\r' or '\n');
    }

    [Fact]
    public void A_flood_of_output_stays_fast_and_small()
    {
        var (screen, parser) = New(200, 50);
        var line = Encoding.UTF8.GetBytes(new string('x', 150) + "主機資料\r\n");
        var busy = ThreadSeconds();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 50_000; i++) parser.Take(line);
        // Much less than the time that passed means that the computer was busy, not that the program got slower.
        Assert.True(clock.Elapsed.TotalSeconds < 5, $"{clock.Elapsed.TotalSeconds} s for {50_000 * line.Length / 1e6} MB, {ThreadSeconds() - busy} s of CPU time in this thread");
        Assert.InRange(screen.HistoryCount, 9_000, 11_000);
    }

    private static double ThreadSeconds()
    {
        if (OperatingSystem.IsWindows()) return GetThreadTimes(-2, out _, out _, out var kernel, out var user) == 0 ? double.NaN : (kernel + user) / 1e7;
        var time = new long[2];
        return clock_gettime(OperatingSystem.IsMacOS() ? 16 : 3, time) != 0 ? double.NaN : time[0] + time[1] / 1e9;
    }

    [System.Runtime.InteropServices.DllImport("kernel32")] private static extern int GetThreadTimes(nint thread, out long created, out long ended, out long kernel, out long user);
    [System.Runtime.InteropServices.DllImport("libc")] private static extern int clock_gettime(int clock, [System.Runtime.InteropServices.Out] long[] time);
}

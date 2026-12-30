using System.Diagnostics;
using System.Text;
using FastRemote.Terminal;
using Xunit;

namespace FastRemote.Tests;

/// <summary>Lines that go on in the next one, the search through them, and the colors and fonts of the terminal.</summary>
public sealed class TerminalFindTests(ITestOutputHelper output)
{
    private static (Screen Screen, Parser Parser) New(int columns, int rows)
    {
        var screen = new Screen(columns, rows, _ => { });
        return (screen, new Parser(screen));
    }

    private static Screen Show(string text, int columns = 5, int rows = 4)
    {
        var (screen, parser) = New(columns, rows);
        Take(parser, text);
        return screen;
    }

    private static void Take(Parser parser, string text) => parser.Take(Encoding.UTF8.GetBytes(text));

    private static string Wrapped(Screen screen) =>
        string.Concat(Enumerable.Range(-screen.HistoryCount, screen.HistoryCount + screen.Rows).Select(r => screen.IsWrapped(r) ? '1' : '0'));

    [Theory]
    [InlineData("abcde", "0000")]
    [InlineData("abcdef", "1000")]
    [InlineData("abcde\r\nf", "0000")]
    [InlineData("abcdefghijk", "1100")]
    // A wide character that does not fit goes on too.
    [InlineData("abcd主", "1000")]
    [InlineData("\e[?7labcdefg", "0000")]
    // What a shell does at the edge: a blank to get to the next line, back to its start, and clear it.
    [InlineData("abcde \r\e[Kf", "1000")]
    // Written over or cleared.
    [InlineData("abcdef\e[1;5Hx", "0000")]
    [InlineData("abcdef\e[1;3H\e[K", "0000")]
    [InlineData("abcdef\e[1;5H\e[X", "0000")]
    [InlineData("abcdef\e[1;1H\e[P", "0000")]
    [InlineData("abcdef\e[1;1H\e[@", "0000")]
    [InlineData("abcdef\e[2J", "0000")]
    [InlineData("abcdef\e[2;1H\e[Jxy", "0000")]
    [InlineData("abcdef\ec", "0000")]
    // The lines under it change places.
    [InlineData("abcdef\e[2;1H\e[L", "0000")]
    [InlineData("abcdef\e[2;1H\e[M", "0000")]
    // Pushed down together, so it still goes on.
    [InlineData("abcdef\e[H\eM", "0100")]
    public void Marks_only_a_line_that_goes_on(string sent, string expected) => Assert.Equal(expected, Wrapped(Show(sent)));

    [Fact]
    public void Keeps_the_mark_while_the_line_scrolls_away()
    {
        var screen = Show("\n\n\nabcdefg\r\n\n\n\n\n");
        Assert.Equal("abcde", new string([.. screen.Line(-screen.HistoryCount + 3).ToArray().Select(c => (char)c.Text)]));
        Assert.True(screen.IsWrapped(-screen.HistoryCount + 3));
        Assert.Equal(1, Wrapped(screen).Count(c => c == '1'));
    }

    [Fact]
    public void A_scrolling_part_does_not_leave_a_mark_that_is_none()
    {
        // The line at the end of the scrolling part goes on into the one below it, and then the part scrolls.
        var screen = Show("\e[3;1Habcdefg\e[1;3r\e[3;1H\n");
        Assert.Equal("0000", Wrapped(screen)[^4..]);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    public void A_resize_claims_no_mark(int columns)
    {
        var screen = Show("abcdefgh");
        screen.Resize(columns, 4);
        Assert.Equal("0000", Wrapped(screen));
        var back = Show("\n\n\nabcdefgh\r\n\n\n\n");
        back.Resize(columns, 4);
        Assert.All(Enumerable.Range(0, 4), r => Assert.False(back.IsWrapped(r)));
        Assert.False(back.IsWrapped(-1));
    }

    [Fact]
    public void Fewer_lines_leave_no_mark_on_the_last_one()
    {
        var screen = Show("abcdefg\e[H");
        screen.Resize(5, 1);
        screen.Resize(5, 4);
        Assert.Equal("0000", Wrapped(screen));
    }

    [Fact]
    public void A_filler_before_a_wide_character_is_no_text()
    {
        var screen = Show("abcd主");
        Assert.Equal(Cell.Filler, screen.Line(0)[4].Text);
        Assert.Equal([new FindMatch(0, 3, 1, 2)], Search(screen, "d主").Matches);
    }

    private static Find Search(Screen screen, string query)
    {
        var find = new Find(query);
        bool more;
        do
        {
            more = find.Read(screen);
            find.Look();
        }
        while (more);
        return find;
    }

    [Fact]
    public void Finds_in_both_cases_also_over_lines_that_go_on()
    {
        var screen = Show("Hello\r\nxxHELlo wOrld", 6);
        Assert.Equal([new FindMatch(0, 0, 0, 5), new FindMatch(1, 2, 2, 1)], Search(screen, "hello").Matches);
        Assert.Empty(Search(screen, "Hellox").Matches);
        Assert.Empty(Search(screen, "").Matches);
    }

    [Fact]
    public void A_wide_character_counts_two_places()
    {
        var screen = Show("a主機b\r\n資料😀庫", 10);
        Assert.Equal([new FindMatch(0, 3, 0, 6)], Search(screen, "機b").Matches);
        Assert.Equal([new FindMatch(1, 4, 1, 8)], Search(screen, "😀庫").Matches);
    }

    [Fact]
    public void Matches_do_not_overlap_and_blanks_after_the_end_are_no_text()
    {
        Assert.Equal([new FindMatch(0, 0, 0, 2), new FindMatch(0, 2, 0, 4)], Search(Show("aaaaa"), "aa").Matches);
        Assert.Empty(Search(Show("ab"), "b ").Matches);
        Assert.Single(Search(Show("a b"), "a ").Matches);
    }

    [Fact]
    public void Takes_a_query_as_plain_text()
    {
        Assert.Equal("a.*b", Find.Clean("a.*\u0001\r\nb\e"));
        Assert.Equal(200, Find.Clean(new string('x', 500)).Length);
        Assert.Single(Search(Show("a.*b", 10), "A.*B").Matches);
    }

    [Fact]
    public void Numbers_of_lines_stay_when_the_history_drops_its_oldest()
    {
        var (screen, parser) = New(20, 3);
        Take(parser, "needle 1\r\n" + string.Concat(Enumerable.Repeat("x\r\n", 6000)) + "needle 2\r\n");
        var before = Search(screen, "needle").Matches;
        Assert.Equal([0, 6001], before.Select(m => m.Row));
        Take(parser, string.Concat(Enumerable.Repeat("x\r\n", 6000)));
        Assert.Equal(1000, screen.Gone);
        Assert.Equal([before[1]], Search(screen, "needle").Matches);
        var held = screen.HistoryCount;
        Take(parser, "\e[3J");
        Assert.Equal((1000 + held, 0), (screen.Gone, screen.HistoryCount));
        Take(parser, "\ecneedle");
        Assert.Equal(screen.Gone, Assert.Single(Search(screen, "needle").Matches).Row);
    }

    [Fact]
    public void Lines_that_go_while_it_searches_are_passed_over()
    {
        var (screen, parser) = New(10, 3);
        Take(parser, string.Concat(Enumerable.Repeat("ab\r\n", 10_000)));
        var find = new Find("ab");
        var (top, end) = (screen.Gone, screen.Gone + screen.HistoryCount + screen.Rows);
        Assert.True(find.Read(screen));
        find.Look();
        Take(parser, string.Concat(Enumerable.Repeat("ab\r\n", 3000)));
        Assert.True(screen.Gone > top + Find.Piece);
        while (find.Read(screen)) find.Look();
        find.Look();
        // The first piece, then what is still there of the lines that there were at the start.
        var expected = Enumerable.Range(0, Find.Piece).Select(i => top + i)
            .Concat(Enumerable.Range(0, (int)(end - screen.Gone)).Select(i => screen.Gone + i));
        Assert.Equal(expected, find.Matches.Select(m => m.Row));
    }

    [Fact]
    public void Searches_only_the_other_screen_while_a_program_has_it()
    {
        var screen = Show("needle\r\n\n\n\n\n\n\e[?1049h\e[Hneedle", 10, 3);
        var match = Assert.Single(Search(screen, "needle").Matches);
        Assert.Equal(screen.Gone + screen.HistoryCount, match.Row);
    }

    [Fact]
    public void Starts_again_when_the_screen_changes_between_two_pieces()
    {
        var (screen, parser) = New(10, 3);
        Take(parser, string.Concat(Enumerable.Repeat("ab\r\n", 1000)));
        // To the other screen, and from there back.
        foreach (var change in (string[])["\e[?1049h\e[Hab", "\e[?1049l"])
        {
            var find = new Find("ab");
            if (change.EndsWith('l'))
            {
                Take(parser, "\e[?1049h\e[Hab");
                Assert.False(find.Read(screen));
            }
            else Assert.True(find.Read(screen));
            find.Look();
            Take(parser, change);
            bool more;
            do
            {
                more = find.Read(screen);
                find.Look();
            }
            while (more);
            Assert.Equal(Search(screen, "ab").Matches, find.Matches);
        }
    }

    [Theory]
    // The first line has left the screen and goes on at the top of it, and then all of the screen is cleared.
    [InlineData("\e[H\e[J", false)]
    [InlineData("\e[1;2H\e[J", true)]
    [InlineData("\e[2;1H\e[J", true)]
    // The other screen does not follow on the history.
    [InlineData("\e[?1049h\e[H\e[J", true)]
    public void Clearing_all_from_the_top_left_ends_the_line_in_the_history(string sent, bool goesOn)
    {
        var (screen, parser) = New(5, 3);
        Take(parser, "abcdefghijklmnopqrs");
        Assert.True(screen.IsWrapped(-1));
        Take(parser, sent);
        Assert.Equal(goesOn, screen.IsWrapped(-1));
    }

    [Fact]
    public void Text_after_clearing_all_is_not_joined_to_the_history()
    {
        var screen = Show("abcdefghijklmnopqrs\e[H\e[Jxy", 5, 3);
        Assert.False(screen.IsWrapped(-1));
        Assert.Empty(Search(screen, "exy").Matches);
        Assert.Single(Search(screen, "xy").Matches);
    }

    [Theory]
    // The cursor of the first screen is low, so that lines at its top are dropped, or high, so that none is.
    [InlineData("", false)]
    [InlineData("\e[H", true)]
    public void Lines_dropped_under_the_other_screen_stay_in_the_history(string move, bool goesOn)
    {
        var (screen, parser) = New(5, 4);
        Take(parser, "abcdefg\r\n\r\n\r\n" + move + "\e[?1049h");
        screen.Resize(5, 3);
        Take(parser, "\e[?1049l");
        Assert.Equal(goesOn ? 1 : 2, screen.HistoryCount);
        Assert.Equal(goesOn, screen.IsWrapped(-1));
        Assert.True(screen.IsWrapped(-screen.HistoryCount));
        Assert.Single(Search(screen, "abcdefg").Matches);
    }

    [Fact]
    public void The_right_edge_comes_back_unless_the_line_was_edited()
    {
        var (screen, parser) = New(12, 4);
        Take(parser, "a中tail\r\nb中tail\r\nc中tail");
        screen.Resize(2, 4);
        Assert.Empty(Search(screen, "tail").Matches);
        Assert.Equal(' ', screen.Line(0)[1].Text);
        Take(parser, "\e[2;1Hq\e[3;1H\e[K");
        screen.Resize(1, 4);
        screen.Resize(4, 4);
        screen.Resize(12, 4);
        Assert.Single(Search(screen, "a中tail").Matches);
        Assert.Single(Search(screen, "tail").Matches);
        Assert.Equal('q', screen.Line(1)[0].Text);
        Assert.Empty(Search(screen, "c中").Matches);
    }

    [Theory]
    [InlineData(12, false)]
    [InlineData(6, false)]
    [InlineData(6, true)]
    [InlineData(12, true)]
    public void An_untouched_line_keeps_the_insertion_point(int columns, bool other)
    {
        var (screen, parser) = New(columns, 3);
        Take(parser, "abcdef");
        screen.Resize(3, 3);
        Assert.Equal(2, screen.CursorColumn);
        if (other) Take(parser, "\e[?1049h");
        screen.Resize(4, 3);
        if (other) Take(parser, "\e[?1049l");
        screen.Resize(12, 3);
        Assert.Equal(6, screen.CursorColumn);
        Take(parser, "g");
        Assert.Single(Search(screen, "abcdefg").Matches);
    }

    [Theory]
    [InlineData("\r", 0)]
    [InlineData("\n", 2)]
    [InlineData("\e[K", 2)]
    [InlineData("\e[2G", 1)]
    public void Moving_or_editing_while_narrow_retires_the_original_column(string change, int column)
    {
        var (screen, parser) = New(12, 3);
        Take(parser, "abcdef");
        screen.Resize(3, 3);
        Take(parser, change);
        screen.Resize(12, 3);
        Assert.Equal(column, screen.CursorColumn);
    }

    [Fact]
    public void History_is_searchable_only_while_in_view_including_both_cells_of_a_wide_character()
    {
        var (screen, parser) = New(12, 2);
        Take(parser, "ab中secret\r\n");
        screen.Resize(3, 2);
        Take(parser, "\r\n");
        Assert.Equal(1, screen.HistoryCount);
        Assert.Equal(2, screen.Line(-1).Length);
        Assert.Single(Search(screen, "ab").Matches);
        Assert.Empty(Search(screen, "中").Matches);
        Assert.Empty(Search(screen, "secret").Matches);
        screen.Resize(4, 2);
        Assert.Single(Search(screen, "中").Matches);
        Assert.Empty(Search(screen, "secret").Matches);
        screen.Resize(12, 2);
        Assert.Single(Search(screen, "ab中secret").Matches);
    }

    [Fact]
    public void The_main_screen_keeps_the_width_and_the_output_above_it()
    {
        var (screen, parser) = New(12, 4);
        Take(parser, "one-right\r\ntwo-right\r\nthree-right\r\nfour-right\e[?1049hother");
        screen.Resize(3, 3);
        screen.Resize(2, 2);
        screen.Resize(12, 4);
        Take(parser, "\e[?1049l");
        Assert.Equal(2, screen.HistoryCount);
        Assert.Equal(4, Search(screen, "-right").Matches.Count);
        Assert.Empty(Search(screen, "other").Matches);
    }

    [Fact]
    public void Erasing_from_the_start_of_a_row_ends_the_previous_one()
    {
        var screen = Show("abcdef\e[2;1H\e[Jxy");
        Assert.False(screen.IsWrapped(0));
        Assert.Empty(Search(screen, "exy").Matches);
        Assert.Single(Search(screen, "xy").Matches);
    }

    [Theory]
    [InlineData(true, "abcd x")]
    [InlineData(false, "bcd x")]
    public void A_filler_moved_into_the_middle_counts_as_a_space(bool widen, string expected)
    {
        var (screen, parser) = New(5, 3);
        Take(parser, "abcd主");
        if (widen) screen.Resize(6, 3);
        Take(parser, widen ? "\e[1;6Hx" : "\e[H\e[P\e[1;5Hx");
        Assert.Single(Search(screen, expected).Matches);
        Assert.Empty(Search(screen, "dx").Matches);
    }

    [Fact]
    public void Keeps_the_newest_ten_thousand()
    {
        var screen = Show(string.Concat(Enumerable.Repeat("a", 25_000)), 100, 10);
        var find = Search(screen, "a");
        Assert.True(find.More);
        Assert.Equal(Find.MostMatches, find.Matches.Count);
        Assert.Equal(new FindMatch(249, 99, 249, 100), find.Matches[^1]);
        Assert.False(Search(Show("aaa"), "a").More);
    }

    /// <summary>The same as <see cref="Find"/>, the slow and plain way: whole lines, one place after the other.</summary>
    private static List<FindMatch> Plain(Screen screen, string query)
    {
        var all = new List<FindMatch>();
        var text = new StringBuilder();
        var places = new List<(long Row, int Column, int Width)>();
        var first = screen.OtherScreen ? 0 : -screen.HistoryCount;
        for (var row = first; row < screen.Rows; row++)
        {
            var line = screen.Line(row).ToArray();
            var length = line.Length;
            if (!screen.IsWrapped(row)) while (length > 0 && line[length - 1].Text is ' ' or Cell.Filler) length--;
            for (var x = 0; x < length; x++)
            {
                if (line[x].Text is <= 0 or Cell.Filler || !Rune.IsValid(line[x].Text)) continue;
                foreach (var c in char.ConvertFromUtf32(line[x].Text))
                {
                    text.Append(c);
                    places.Add((screen.Gone + screen.HistoryCount + row, x, x + 1 < line.Length && line[x + 1].Text == Cell.Tail ? 2 : 1));
                }
            }
            if (screen.IsWrapped(row) && row < screen.Rows - 1) continue;
            var whole = text.ToString();
            for (var at = 0; at + query.Length <= whole.Length;)
            {
                if (!whole.Substring(at, query.Length).Equals(query, StringComparison.OrdinalIgnoreCase)) { at++; continue; }
                var (start, end) = (places[at], places[at + query.Length - 1]);
                all.Add(new(start.Row, start.Column, end.Row, end.Column + end.Width));
                at += query.Length;
            }
            text.Clear();
            places.Clear();
        }
        return all.Count > Find.MostMatches ? all[^Find.MostMatches..] : all;
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, true)]
    [InlineData(5, true)]
    [InlineData(6, true)]
    public void Finds_in_anything_a_server_sends_what_the_slow_way_finds(int seed, bool mostlyText)
    {
        var random = new Random(seed);
        string[] parts = ["a", "A", "b", "主", "😀", " ", "\r", "\n", "\b", "\t", "\e[", "\e", "2J", "3J", "K", "L", "M", "P", "@", "H", "r", "?1049h", "?1049l", "1;3", "5", ";", "c", "X", "S", "T"];
        string[] queries = ["a", "ab", "aA b", "主a", "😀", "a a", "bbbbbbbbbbbbbbbbbbbbbbbb"];
        var (screen, parser) = New(7, 5);
        for (var round = 0; round < 60; round++)
        {
            var bytes = new byte[random.Next(1, 3000)];
            if (mostlyText || round % 2 == 0)
            {
                var sent = new StringBuilder();
                while (sent.Length < bytes.Length) sent.Append(parts[random.Next(random.Next(20) == 0 ? parts.Length : 10)]);
                bytes = Encoding.UTF8.GetBytes(sent.ToString());
            }
            else random.NextBytes(bytes);
            parser.Take(bytes);
            if (round % 17 == 16) screen.Resize(random.Next(1, 40), random.Next(1, 12));
            foreach (var query in queries) Assert.Equal(Plain(screen, query), Search(screen, query).Matches);
        }
    }

    [Theory]
    [InlineData("a", "a")]
    [InlineData("abcdefgh ", "defg")]
    [InlineData("主機資料", "資料主")]
    [InlineData("a", "aaaaaaaaab")]
    public void A_piece_of_a_search_is_short_also_with_the_most_text(string line, string query)
    {
        var (screen, parser) = New(1000, 50);
        Take(parser, string.Concat(Enumerable.Repeat(line, 11_000 * 1000 / line.Sum(c => c > 0x2000 ? 2 : 1))));
        Assert.True(screen.HistoryCount >= 10_000);
        var times = new List<double>();
        for (var run = 0; run < 2; run++)
        {
            times.Clear();
            var find = new Find(query);
            bool more;
            do
            {
                var clock = Stopwatch.StartNew();
                more = find.Read(screen);
                find.Look();
                times.Add(clock.Elapsed.TotalMilliseconds);
                // What one piece takes, whatever the clock of a busy computer says.
                var (lines, cells, characters) = find.LastPiece;
                Assert.InRange(lines, 0, Find.Piece);
                Assert.InRange(cells, 0, Find.MostCells + screen.Columns - 1);
                // Two for a character pair, a mark for every line end, and the end of the piece before.
                Assert.InRange(characters, 0, 2 * (Find.MostCells + screen.Columns) + Find.Piece + Find.LongestQuery);
            }
            while (more);
        }
        times.Sort();
        output.WriteLine($"{query}: {times.Count} pieces, middle {times[times.Count / 2]:0.00} ms, longest {times[^1]:0.00} ms, all {times.Sum():0} ms");
        Assert.True(times[times.Count / 2] < 20, $"{times[times.Count / 2]:0.00} ms");
    }

    private static double Contrast(uint a, uint b)
    {
        static double Light(uint color)
        {
            static double Part(uint value) => value / 255.0 is var v && v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
            return 0.2126 * Part(color >> 16 & 255) + 0.7152 * Part(color >> 8 & 255) + 0.0722 * Part(color & 255);
        }
        var (x, y) = (Light(a) + 0.05, Light(b) + 0.05);
        return x > y ? x / y : y / x;
    }

    [Fact]
    public void Every_scheme_can_be_read()
    {
        Assert.Equal(["default", "light", "contrast", "warm"], ColorScheme.All.Select(s => s.Name));
        foreach (var scheme in ColorScheme.All)
        {
            Assert.Equal(16, scheme.Colors.Count);
            Assert.True(Contrast(scheme.Front, scheme.Back) >= 7, scheme.Name);
            Assert.True(Contrast(scheme.Cursor, scheme.Back) >= 7, scheme.Name);
            foreach (var i in (int[])[1, 2, 3, 4, 5, 6, 9, 10, 11, 12, 13, 14])
                Assert.True(Contrast(scheme.Colors[i], scheme.Back) >= 3, $"{scheme.Name} {i}: {Contrast(scheme.Colors[i], scheme.Back):0.00}");
        }
    }

    private static Cell Painted(uint front, uint back, Style style = Style.None) => new('x', front, back, style);

    /// <summary>Every color a scheme gives: the usual one, then the sixteen.</summary>
    private static IEnumerable<uint> OfTheScheme => Enumerable.Range(0, 16).Select(i => Cell.Palette + (uint)i).Prepend(0u);

    [Fact]
    public void Any_two_colors_of_a_scheme_can_be_read_together()
    {
        foreach (var scheme in ColorScheme.All)
            foreach (var front in OfTheScheme)
                foreach (var back in OfTheScheme)
                    foreach (var style in (Style[])[Style.None, Style.Bold, Style.Inverse, Style.Bold | Style.Inverse])
                    {
                        var (drawn, behind) = scheme.ColorsOf(Painted(front, back, style));
                        // What the program asked for, before any rule.
                        var index = front == 0 ? -1 : (int)(front - Cell.Palette);
                        var text = index < 0 ? scheme.Front : scheme.Colors[(style & Style.Bold) != 0 && index < 8 ? index + 8 : index];
                        var paper = back == 0 ? scheme.Back : scheme.Colors[(int)(back - Cell.Palette)];
                        if ((style & Style.Inverse) != 0) (text, paper) = (paper, text);
                        var at = $"{scheme.Name} {front:X} on {back:X} {style}";
                        Assert.True(behind == paper, at);
                        if (text == paper || Contrast(text, paper) >= 3) Assert.True(drawn == text, at);
                        else Assert.True(Contrast(drawn, behind) >= 3, at);
                    }
    }

    [Fact]
    public void Text_hidden_in_its_own_color_stays_hidden_and_faint_text_stays_faint()
    {
        var light = ColorScheme.Named("light");
        Assert.Equal((light.Colors[1], light.Colors[1]), light.ColorsOf(Painted(Cell.Palette + 1, Cell.Palette + 1)));
        var (plain, back) = light.ColorsOf(Painted(Cell.Palette + 7, Cell.Palette + 1));
        Assert.NotEqual(light.Colors[7], plain);
        var (faint, _) = light.ColorsOf(Painted(Cell.Palette + 7, Cell.Palette + 1, Style.Faint));
        Assert.True(Contrast(faint, back) < Contrast(plain, back));
    }

    [Fact]
    public void Colors_of_the_servers_own_are_drawn_as_asked()
    {
        var light = ColorScheme.Named("light");
        // Nearly the same pairs, which the rule would change if it looked at them.
        Assert.Equal((0xFAFBFDu, light.Back), light.ColorsOf(Painted(Cell.Exact + 0xFAFBFD, 0)));
        Assert.Equal((light.Colors[1], 0xC62829u), light.ColorsOf(Painted(Cell.Palette + 1, Cell.Exact + 0xC62829)));
        Assert.Equal((0xFFFFFFu, light.Back), light.ColorsOf(Painted(Cell.Palette + 231, 0)));
        Assert.Equal((light.Front, 0x262626u), light.ColorsOf(Painted(0, Cell.Palette + 235)));
        Assert.Equal((0x080808u, 0x000000u), light.ColorsOf(Painted(Cell.Palette + 232, Cell.Palette + 16)));
    }

    [Fact]
    public void A_copy_with_other_colors_works_out_its_own_and_equality_is_of_the_colors()
    {
        var usual = ColorScheme.Default;
        var fresh = new ColorScheme(usual.Name, usual.Label, usual.Front, usual.Back, usual.Cursor, usual.Selection, usual.Colors);
        var cell = Painted(Cell.Palette + 7, 0);
        Assert.Equal(usual.Colors[7], usual.ColorsOf(cell).Front);
        Assert.Equal(usual, fresh);
        Assert.Equal(usual.GetHashCode(), fresh.GetHashCode());
        // Light grey text cannot be read on white.
        var (front, back) = (usual with { Back = 0xFFFFFF }).ColorsOf(cell);
        Assert.Equal(0xFFFFFFu, back);
        Assert.True(Contrast(front, back) >= 3, $"{front:X}");
        Assert.NotEqual(usual, usual with { Back = 0xFFFFFF });
    }

    [Fact]
    public void An_unknown_scheme_is_the_usual_one()
    {
        Assert.Same(ColorScheme.Default, ColorScheme.Named("Solar"));
        Assert.Same(ColorScheme.Default, ColorScheme.Named(null));
        Assert.Equal("淺色", ColorScheme.Named("light").Label);
        Assert.Equal((0xD7DEE5u, 0x12181Eu, 0xE0605Au), (ColorScheme.Default.Front, ColorScheme.Default.Back, ColorScheme.Default.Colors[1]));
    }

    [Theory]
    [InlineData("Consolas", "Consolas")]
    [InlineData("細明體", "細明體")]
    [InlineData("Comic Sans MS", null)]
    [InlineData("auto", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("file:///x#Consolas", null)]
    [InlineData("Consolas, Evil", null)]
    [InlineData("avares://x/Consolas", null)]
    public void Only_a_known_and_installed_font_counts(string? name, string? expected)
    {
        Assert.Equal(expected, TerminalFonts.Allowed(name, _ => true));
        Assert.Null(TerminalFonts.Allowed(name, _ => false));
    }
}

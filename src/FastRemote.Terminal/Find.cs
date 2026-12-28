using System.Text;

namespace FastRemote.Terminal;

/// <summary>
/// One place where the text was found: the line and column where it starts and where it ends, the column after the last one.
/// Lines are numbered from the first one that the terminal ever had, see <see cref="Screen.Gone"/>.
/// </summary>
public readonly record struct FindMatch(long Row, int Column, long EndRow, int EndColumn);

/// <summary>
/// One search for a plain text through the screen and what has scrolled away, or through the other screen alone while a
/// program has that one. A server can fill thousands of long lines, so it goes in pieces: <see cref="Read"/> copies a few
/// lines while the screen is held, and <see cref="Look"/> searches them without holding anything.
/// </summary>
public sealed class Find(string query)
{
    public const int LongestQuery = 200, MostMatches = 10_000, Piece = 256;
    // Also a limit of one piece, so that lines of the longest kind do not make it take long.
    internal const int MostCells = 64 * 1024;

    /// <summary>Where one character of <see cref="_text"/> is.</summary>
    private readonly record struct Place(long Row, int Column, int Width);

    private readonly string _query = Clean(query);
    // The lines of one piece, after the end of the piece before. A line end that is in no query keeps lines apart.
    private readonly StringBuilder _text = new();
    private readonly List<Place> _places = [];
    private readonly Queue<FindMatch> _matches = new();
    private char[] _buffer = [];
    private long _next, _end = -1;
    private bool _other;

    /// <summary>For the tests: what the last <see cref="Read"/> copied and the last <see cref="Look"/> searched.</summary>
    internal (int Lines, int Cells, int Characters) LastPiece { get; private set; }

    /// <summary>The newest of what was found, the oldest first.</summary>
    public IReadOnlyList<FindMatch> Matches => [.. _matches];
    /// <summary>There are more than <see cref="MostMatches"/>, and the oldest are left out.</summary>
    public bool More { get; private set; }

    /// <summary>What can be looked for: no control characters, and not endlessly long.</summary>
    public static string Clean(string query)
    {
        var result = new StringBuilder();
        foreach (var rune in query.AsSpan(0, Math.Min(query.Length, LongestQuery * 8)).EnumerateRunes())
        {
            if (Rune.IsControl(rune)) continue;
            if (result.Length + rune.Utf16SequenceLength > LongestQuery) break;
            result.Append(rune.ToString());
        }
        return result.ToString();
    }

    /// <summary>
    /// Copies the next lines. The screen must not change during this. False when these were the last ones. What the screen
    /// gets after the first piece is left to the next search. When a program has taken or left the other screen since the
    /// last piece, what was found is dropped and the search starts again.
    /// </summary>
    public bool Read(Screen screen)
    {
        if (_query.Length == 0) return false;
        var bottom = screen.Gone + screen.HistoryCount + screen.Rows;
        var top = screen.OtherScreen ? bottom - screen.Rows : screen.Gone;
        // The numbers of the lines of one screen say nothing about the other one.
        if (_end >= 0 && screen.OtherScreen != _other)
        {
            _text.Clear();
            _places.Clear();
            _matches.Clear();
            (More, _end) = (false, -1);
        }
        if (_end < 0) (_next, _end, _other) = (top, bottom, screen.OtherScreen);
        // Lines that have gone in the meantime do not join what was read before them to what comes now.
        if (_next < top)
        {
            _next = top;
            Break();
        }
        var until = Math.Min(Math.Min(_end, bottom), _next + Piece);
        Span<char> pair = stackalloc char[2];
        var (from, cells) = (_next, 0);
        for (; _next < until && cells < MostCells; _next++)
        {
            var at = (int)(_next - screen.Gone - screen.HistoryCount);
            var line = screen.Line(at);
            var goesOn = screen.IsWrapped(at);
            var length = line.Length;
            cells += length;
            // The blanks after the end of a line are no text of it.
            if (!goesOn) while (length > 0 && line[length - 1].Text is ' ' or Cell.Filler) length--;
            for (var x = 0; x < length; x++)
            {
                var character = line[x].Text;
                if (character is <= 0 or Cell.Filler || !Rune.IsValid(character)) continue;
                var place = new Place(_next, x, x + 1 < line.Length && line[x + 1].Text == Cell.Tail ? 2 : 1);
                if (character <= 0xFFFF) Add((char)character, place);
                else
                {
                    new Rune(character).EncodeToUtf16(pair);
                    Add(pair[0], place);
                    Add(pair[1], place);
                }
            }
            if (!goesOn) Break();
        }
        LastPiece = ((int)(_next - from), cells, 0);
        return _next < Math.Min(_end, bottom);
    }

    private void Add(char character, Place place)
    {
        _text.Append(character);
        _places.Add(place);
    }

    private void Break() => Add('\n', default);

    /// <summary>Searches what <see cref="Read"/> copied.</summary>
    public void Look()
    {
        if (_query.Length == 0 || _text.Length == 0) return;
        LastPiece = LastPiece with { Characters = _text.Length };
        if (_buffer.Length < _text.Length) _buffer = new char[_text.Length * 2];
        _text.CopyTo(0, _buffer, _text.Length);
        var text = _buffer.AsSpan(0, _text.Length);
        var from = 0;
        while (text[from..].IndexOf(_query, StringComparison.OrdinalIgnoreCase) is >= 0 and var found)
        {
            var start = from + found;
            from = start + _query.Length;
            var (first, last) = (_places[start], _places[from - 1]);
            _matches.Enqueue(new(first.Row, first.Column, last.Row, last.Column + last.Width));
            if (_matches.Count <= MostMatches) continue;
            _matches.Dequeue();
            More = true;
        }
        // A match can start at the end of this piece and end in the next one, but not inside of the last match.
        var keep = Math.Max(from, text.Length - _query.Length + 1);
        keep = Math.Max(keep, text.LastIndexOf('\n') + 1);
        _text.Remove(0, keep);
        _places.RemoveRange(0, keep);
    }
}

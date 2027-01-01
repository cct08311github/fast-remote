namespace FastRemote.Terminal;

/// <summary>
/// The text of a terminal: what is on the screen and what has scrolled away. It understands what programs for xterm send.
/// A server can send anything, so everything here has a limit, and nothing it sends can read the clipboard, open a link, or
/// make this terminal type something that the server chose.
/// </summary>
public sealed class Screen
{
    public const int LargestSide = 1000;
    private const int MostHistory = 10_000;

    private readonly Action<string> _answer;
    private readonly List<Cell[]> _history = [];
    // At most one original per visible line of either screen. Editing or clearing that line retires the copy.
    private Dictionary<Cell[], Cell[]> _wide = [];
    private Cell[][] _rows;
    private Cell[][]? _mainRows;
    private readonly bool[] _tabs = new bool[LargestSide];
    private Saved _saved, _mainSaved;
    private Cell _pen = Cell.Empty;
    private int _first, _last;
    private bool _wrapNext, _mainWrapNext, _origin, _insert, _wrap = true;
    private bool _graphicsG0, _graphicsG1, _useG1;
    private int _lastCharacter;

    // Other: saved while the other screen was shown.
    private record struct Saved(int Row, int Column, Cell Pen, bool Origin, bool G0, bool G1, bool UseG1, bool Other);

    /// <param name="columns">Width in characters.</param>
    /// <param name="rows">Height in lines.</param>
    /// <param name="answer">Sends the few answers that programs expect, such as where the cursor is.</param>
    public Screen(int columns, int rows, Action<string> answer)
    {
        _answer = answer;
        (Columns, Rows) = (Side(columns), Side(rows));
        _rows = Blank(Rows);
        _last = Rows - 1;
        ResetTabs();
        _saved = _mainSaved = Here();
    }

    public int Columns { get; private set; }
    public int Rows { get; private set; }
    public int CursorRow { get; private set; }
    // Keep the original column across a temporary cut until the row is changed or the cursor moves.
    private int _column;
    public int CursorColumn { get => Math.Min(_column, Columns - 1); private set => _column = value; }
    private int BeforeCut => _column >= Columns && _wide.ContainsKey(_rows[CursorRow]) ? _column : CursorColumn;
    public bool CursorVisible { get; private set; } = true;
    public string Title { get; private set; } = "";
    public int HistoryCount => _history.Count;
    /// <summary>
    /// How many lines have been removed from the history so far. This plus the place in the history is a number of a line
    /// that stays the same while older lines go.
    /// </summary>
    public long Gone { get; private set; }
    public bool OtherScreen => _mainRows is not null;
    /// <summary>The arrow keys send other codes in programs such as vim.</summary>
    public bool ApplicationArrows { get; private set; }
    public bool BracketedPaste { get; private set; }
    /// <summary>0 no mouse, 1000 clicks, 1002 clicks and dragging, 1003 every move.</summary>
    public int Mouse { get; private set; }
    public bool MouseLongForm { get; private set; }

    /// <summary>A line of the screen, or one from the history with a number below 0. -1 is the newest.</summary>
    public ReadOnlySpan<Cell> Line(int row)
    {
        if (row >= 0) return _rows[row];
        // Drawing, selection and search see the same columns without losing the wider original.
        var line = _history[_history.Count + row];
        if (line.Length <= Columns) return line;
        return line.AsSpan(0, line[Columns].Text == Cell.Tail ? Columns - 1 : Columns);
    }

    /// <summary>Whether the text of this line goes on in the next one, numbered as <see cref="Line"/>.</summary>
    public bool IsWrapped(int row) => Line(row) is [.., var last] && (last.Style & Style.Wrapped) != 0;

    private static void Unwrap(Cell[] row)
    {
        row[^1].Style &= ~Style.Wrapped;
        if (row[^1].Text == Cell.Filler) row[^1].Text = ' ';
    }

    /// <summary>For when the line <paramref name="row"/> gets other text: the one before no longer goes on in it.</summary>
    private void Sever(int row)
    {
        if (row > 0) Unwrap(_rows[row - 1]);
        // The other screen does not follow on the history.
        else if (_mainRows is null && _history.Count > 0) Unwrap(_history[^1]);
    }

    private static int Side(int size) => Math.Clamp(size, 1, LargestSide);
    private Cell Background => Cell.Empty with { Back = _pen.Back };

    private Cell[] BlankRow()
    {
        var row = new Cell[Columns];
        row.AsSpan().Fill(Background);
        return row;
    }

    /// <summary>In place, because a server can ask for this in two bytes, as often as it likes.</summary>
    private void Clear(int from, int to)
    {
        for (; from < to; from++)
        {
            _wide.Remove(_rows[from]);
            _rows[from].AsSpan().Fill(Background);
        }
    }

    private Cell[][] Blank(int rows)
    {
        var all = new Cell[rows][];
        for (var i = 0; i < rows; i++) all[i] = BlankRow();
        return all;
    }

    private void ResetTabs()
    {
        Array.Clear(_tabs);
        for (var i = 8; i < _tabs.Length; i += 8) _tabs[i] = true;
    }

    public void Resize(int columns, int rows)
    {
        (columns, rows) = (Side(columns), Side(rows));
        if (columns == Columns && rows == Rows) return;
        var column = BeforeCut;
        // Lines go to the history from the top, but only as many as needed to keep the cursor on the screen.
        var gone = Math.Max(0, CursorRow - (rows - 1));
        if (_mainRows is null) for (var i = 0; i < gone; i++) Remember(_rows[i]);
        var dropped = _mainRows is null ? 0 : Math.Max(0, _mainSaved.Row - (rows - 1));
        if (_mainRows is not null) for (var i = 0; i < dropped; i++) Remember(_mainRows[i]);
        // What the last line of the history went on in is cut or widened.
        if (columns != Columns && _history.Count > 0) Unwrap(_history[^1]);
        Columns = columns;
        var previous = _wide;
        _wide = [];
        _rows = Fit(_rows, gone, rows, previous);
        if (_mainRows is not null)
        {
            _mainRows = Fit(_mainRows, dropped, rows, previous);
            // What was saved there names the same line still, also for the next change of size.
            _mainSaved.Row = Math.Max(0, _mainSaved.Row - dropped);
            if (!_saved.Other) _saved.Row = Math.Max(0, _saved.Row - dropped);
        }
        Rows = rows;
        (_first, _last) = (0, rows - 1);
        CursorRow = Math.Clamp(CursorRow - gone, 0, rows - 1);
        RestoreColumn(column, _wrapNext);
    }

    private void RestoreColumn(int column, bool pending)
    {
        _wrapNext = pending;
        // At the right edge the next character belongs after the last one, if there is room now.
        if (_wrapNext && _wrap && column < Columns - 1)
        {
            column++;
            _wrapNext = false;
        }
        CursorColumn = column;
    }

    private Cell[][] Fit(Cell[][] from, int skip, int rows, Dictionary<Cell[], Cell[]> previous)
    {
        var all = new Cell[rows][];
        for (var i = 0; i < rows; i++)
        {
            if (i + skip >= from.Length) { all[i] = new Cell[Columns]; all[i].AsSpan().Fill(Cell.Empty); continue; }
            var current = from[i + skip];
            var old = previous.GetValueOrDefault(current, current);
            if (old.Length != Columns) Unwrap(old);
            all[i] = new Cell[Columns];
            all[i].AsSpan().Fill(Cell.Empty);
            old.AsSpan(0, Math.Min(old.Length, Columns)).CopyTo(all[i]);
            if (Columns < old.Length && old[Columns].Text == Cell.Tail) all[i][Columns - 1] = Cell.Empty;
            // A line that is cut or widened does not go on in the next one as before, and nor does the new last one.
            if (Columns < old.Length) _wide.Add(all[i], old);
            if (old.Length != Columns) Unwrap(all[i]);
            if (i + skip == from.Length - 1 || i == rows - 1) Unwrap(all[i]);
        }
        return all;
    }

    private void Remember(Cell[] row)
    {
        // Removing a thousand at a time keeps a flood of output fast.
        if (_history.Count >= MostHistory + 1000)
        {
            _history.RemoveRange(0, 1000);
            Gone += 1000;
        }
        _history.Add(_wide.Remove(row, out var original) ? original : row);
    }

    // Writing

    internal void Put(int character)
    {
        if ((_useG1 ? _graphicsG1 : _graphicsG0) && character is >= 0x60 and <= 0x7E) character = LineDrawing[character - 0x60];
        var width = CharacterWidth.Of(character);
        // Marks on a character are left out, so a server cannot pile up any number of them in one place.
        if (width == 0) return;
        _lastCharacter = character;
        if (_wrapNext || width == 2 && CursorColumn == Columns - 1)
        {
            if (_wrap) Wrap(width);
            else if (width == 2) return;
            _wrapNext = false;
        }
        var row = _rows[CursorRow];
        if (width > Columns) return;
        if (_insert) Shift(row, CursorColumn, width);
        Clean(row, CursorColumn, CursorColumn + width);
        row[CursorColumn] = _pen with { Text = character };
        if (width == 2) row[CursorColumn + 1] = _pen with { Text = Cell.Tail };
        if (CursorColumn + width >= Columns) { CursorColumn = Columns - 1; _wrapNext = true; }
        else CursorColumn += width;
    }

    /// <summary>Goes on to the next line because this one is full, and marks that it does.</summary>
    private void Wrap(int width)
    {
        var full = _rows[CursorRow];
        // Not below the scrolling part at the bottom of the screen, where the text goes on in the same line.
        var goesOn = width <= Columns && (CursorRow == _last || CursorRow < Rows - 1);
        // A wide character that does not fit leaves a blank behind, which is no space of the text.
        _wide.Remove(full);
        var filler = goesOn && !_wrapNext && full[^1].Text == ' ';
        CursorColumn = 0;
        LineFeed();
        if (filler) full[^1].Text = Cell.Filler;
        if (goesOn) full[^1].Style |= Style.Wrapped;
    }

    /// <summary>Half of a wide character that is about to be overwritten does not stay behind.</summary>
    private void Clean(Cell[] row, int from, int to)
    {
        if (_wide.Count != 0) _wide.Remove(row);
        if (from < row.Length && row[from].Text == Cell.Tail && from > 0) row[from - 1] = row[from - 1] with { Text = ' ' };
        if (to < row.Length && row[to].Text == Cell.Tail) row[to] = row[to] with { Text = ' ' };
    }

    private void Shift(Cell[] row, int at, int by)
    {
        by = Math.Min(by, Columns - at);
        Clean(row, at, at);
        row.AsSpan(at, Columns - at - by).CopyTo(row.AsSpan(at + by));
        row.AsSpan(at, by).Fill(Background);
        if (row[^1].Text != Cell.Tail && row[^1].Text >= 0 && CharacterWidth.Of(row[^1].Text) == 2) row[^1] = Background;
    }

    internal void LineFeed()
    {
        _column = CursorColumn;
        _wrapNext = false;
        if (CursorRow == _last) ScrollUp(1);
        else if (CursorRow < Rows - 1) CursorRow++;
    }

    internal void CarriageReturn() => (CursorColumn, _wrapNext) = (0, false);

    internal void Backspace()
    {
        CursorColumn = Math.Max(0, CursorColumn - 1);
        _wrapNext = false;
    }

    internal void Tab(int count = 1)
    {
        _column = CursorColumn;
        for (; count > 0 && CursorColumn < Columns - 1; count--)
            do CursorColumn++;
            while (CursorColumn < Columns - 1 && !_tabs[CursorColumn]);
    }

    internal void TabBack(int count)
    {
        _wrapNext = false;
        for (; count > 0 && CursorColumn > 0; count--)
            do CursorColumn--;
            while (CursorColumn > 0 && !_tabs[CursorColumn]);
    }

    internal void ShiftOut(bool other) => _useG1 = other;

    private void ScrollUp(int count) => ScrollUp(_first, count, _first == 0 && _mainRows is null);

    private void ScrollUp(int from, int count, bool remember)
    {
        for (count = Math.Min(count, _last - from + 1); count > 0; count--)
        {
            // The line at the bottom is followed by an empty one from now on.
            Unwrap(_rows[_last]);
            if (!remember) Sever(from);
            var gone = _rows[from];
            Array.Copy(_rows, from + 1, _rows, from, _last - from);
            if (remember) { Remember(gone); _rows[_last] = BlankRow(); }
            else { _rows[_last] = gone; Clear(_last, _last + 1); }
        }
    }

    private void ScrollDown(int from, int count)
    {
        for (count = Math.Min(count, _last - from + 1); count > 0; count--)
        {
            var gone = _rows[_last];
            Array.Copy(_rows, from, _rows, from + 1, _last - from);
            _rows[from] = gone;
            Clear(from, from + 1);
            Sever(from);
            // The line that is at the bottom now went on in one that has left.
            Unwrap(_rows[_last]);
        }
    }

    // Escape sequences

    internal void Escape(char between, char final)
    {
        switch (between, final)
        {
            case ('\0', '7'): _saved = Here(); break;
            case ('\0', '8'): Go(_saved); break;
            case ('\0', 'D'): LineFeed(); break;
            case ('\0', 'E'): CarriageReturn(); LineFeed(); break;
            case ('\0', 'H'): _tabs[CursorColumn] = true; break;
            case ('\0', 'M'):
                _column = CursorColumn;
                if (CursorRow == _first) ScrollDown(_first, 1);
                else if (CursorRow > 0) CursorRow--;
                _wrapNext = false;
                break;
            case ('\0', 'c'): Reset(); break;
            case ('(', _): _graphicsG0 = final == '0'; break;
            case (')', _): _graphicsG1 = final == '0'; break;
            case ('#', '8'):
                Sever(0);
                foreach (var row in _rows)
                {
                    _wide.Remove(row);
                    row.AsSpan().Fill(Cell.Empty with { Text = 'E' });
                }
                (CursorRow, CursorColumn, _wrapNext) = (0, 0, false);
                break;
        }
    }

    private void Reset()
    {
        if (_mainRows is not null) UseOther(false);
        _pen = Cell.Empty;
        Sever(0);
        Clear(0, Rows);
        (_first, _last, CursorRow, CursorColumn) = (0, Rows - 1, 0, 0);
        (_wrapNext, _origin, _insert, _wrap, CursorVisible) = (false, false, false, true, true);
        (_graphicsG0, _graphicsG1, _useG1) = (false, false, false);
        (ApplicationArrows, BracketedPaste, Mouse, MouseLongForm) = (false, false, 0, false);
        ResetTabs();
        _saved = _mainSaved = Here();
    }

    private Saved Here() => new(CursorRow, BeforeCut, _pen, _origin, _graphicsG0, _graphicsG1, _useG1, _mainRows is not null);

    private void Go(Saved to)
    {
        (CursorRow, CursorColumn, _pen, _origin, _graphicsG0, _graphicsG1, _useG1) =
            (Math.Min(to.Row, Rows - 1), to.Column, to.Pen, to.Origin, to.G0, to.G1, to.UseG1);
        _wrapNext = false;
    }

    private void MoveTo(int row, int column)
    {
        var (top, bottom) = _origin ? (_first, _last) : (0, Rows - 1);
        CursorRow = Math.Clamp(row + (_origin ? _first : 0), top, bottom);
        CursorColumn = Math.Clamp(column, 0, Columns - 1);
        _wrapNext = false;
    }

    private void MoveBy(int rows, int columns)
    {
        // The edges of the scrolling part stop the cursor, but only when it is inside of them.
        if (rows < 0) CursorRow = Math.Max(CursorRow + rows, CursorRow >= _first ? _first : 0);
        if (rows > 0) CursorRow = Math.Min(CursorRow + rows, CursorRow <= _last ? _last : Rows - 1);
        CursorColumn = Math.Clamp(CursorColumn + columns, 0, Columns - 1);
        _wrapNext = false;
    }

    /// <summary>A sequence that starts with ESC [. <paramref name="mark"/> is the ? or &gt; before the numbers, if any.</summary>
    internal void Control(char mark, ReadOnlySpan<int> numbers, char between, char final)
    {
        var first = numbers.Length > 0 ? numbers[0] : 0;
        var second = numbers.Length > 1 ? numbers[1] : 0;
        var count = Math.Clamp(first, 1, LargestSide * 2);
        if (mark == '?')
        {
            if (final is 'h' or 'l') foreach (var number in numbers) Mode(number, final == 'h');
            return;
        }
        if (mark == '>')
        {
            if (final == 'c' && first == 0) _answer("\e[>0;10;1c");
            return;
        }
        if (between == '!') { if (final == 'p') SoftReset(); return; }
        if (mark != '\0' || between != '\0') return;

        var row = _rows[CursorRow];
        switch (final)
        {
            case '@': Shift(row, CursorColumn, count); _wrapNext = false; break;
            case 'A': MoveBy(-count, 0); break;
            case 'B' or 'e': MoveBy(count, 0); break;
            case 'C' or 'a': MoveBy(0, count); break;
            case 'D': MoveBy(0, -count); break;
            case 'E': MoveBy(count, 0); CursorColumn = 0; break;
            case 'F': MoveBy(-count, 0); CursorColumn = 0; break;
            case 'G' or '`': CursorColumn = Math.Clamp(first - 1, 0, Columns - 1); _wrapNext = false; break;
            case 'H' or 'f': MoveTo(first - 1, second - 1); break;
            case 'I': Tab(count); break;
            case 'Z': TabBack(count); break;
            case 'd': MoveTo(first - 1, CursorColumn); break;
            case 'J':
                if (first is 0)
                {
                    if (CursorColumn == 0) Sever(CursorRow);
                    Erase(row, CursorColumn, Columns);
                    Clear(CursorRow + 1, Rows);
                }
                else if (first is 1) { Sever(0); Clear(0, CursorRow); Erase(row, 0, CursorColumn + 1); }
                else if (first is 2) { Sever(0); Clear(0, Rows); }
                else if (first is 3)
                {
                    Gone += _history.Count;
                    _history.Clear();
                }
                _wrapNext = false;
                break;
            case 'K':
                if (first is 0) Erase(row, CursorColumn, Columns);
                else if (first is 1) Erase(row, 0, CursorColumn + 1);
                else if (first is 2) Erase(row, 0, Columns);
                _wrapNext = false;
                break;
            case 'L' when CursorRow >= _first && CursorRow <= _last: ScrollDown(CursorRow, count); CarriageReturn(); break;
            case 'M' when CursorRow >= _first && CursorRow <= _last: ScrollUp(CursorRow, count, false); CarriageReturn(); break;
            case 'P':
                count = Math.Min(count, Columns - CursorColumn);
                Clean(row, CursorColumn, CursorColumn + count);
                Unwrap(row);
                row.AsSpan(CursorColumn + count).CopyTo(row.AsSpan(CursorColumn));
                row.AsSpan(Columns - count).Fill(Background);
                _wrapNext = false;
                break;
            case 'S': _column = CursorColumn; ScrollUp(count); break;
            case 'T' when numbers.Length <= 1: _column = CursorColumn; ScrollDown(_first, count); break;
            case 'X': Erase(row, CursorColumn, Math.Min(Columns, CursorColumn + count)); _wrapNext = false; break;
            case 'b': for (; count > 0 && _lastCharacter != 0; count--) Put(_lastCharacter); break;
            case 'c' when first == 0: _answer("\e[?62;22c"); break;
            case 'g': if (first == 0) _tabs[CursorColumn] = false; else if (first == 3) Array.Clear(_tabs); break;
            case 'h' or 'l': if (first == 4) _insert = final == 'h'; break;
            case 'm': Paint(numbers); break;
            case 'n':
                if (first == 5) _answer("\e[0n");
                else if (first == 6) _answer($"\e[{CursorRow + 1 - (_origin ? _first : 0)};{CursorColumn + 1}R");
                break;
            case 'r':
                var (top, bottom) = (Math.Max(first, 1) - 1, second == 0 ? Rows - 1 : Math.Min(second, Rows) - 1);
                if (top >= bottom) break;
                (_first, _last) = (top, bottom);
                MoveTo(0, 0);
                break;
            case 's': _saved = Here(); break;
            case 'u': Go(_saved); break;
            // Everything else is left out on purpose. Some of it makes a terminal send back text that a server chose.
        }
    }

    private void SoftReset()
    {
        _pen = Cell.Empty;
        (_origin, _insert, _wrap, CursorVisible, ApplicationArrows, _wrapNext) = (false, false, true, true, false, false);
        (_first, _last) = (0, Rows - 1);
        (_graphicsG0, _graphicsG1, _useG1) = (false, false, false);
    }

    private void Erase(Cell[] row, int from, int to)
    {
        Clean(row, from, to);
        row.AsSpan(from, to - from).Fill(Background);
    }

    private void Mode(int number, bool on)
    {
        switch (number)
        {
            case 1: ApplicationArrows = on; break;
            case 6: _origin = on; MoveTo(0, 0); break;
            case 7: _wrap = on; break;
            case 25: CursorVisible = on; break;
            case 47 or 1047: UseOther(on); break;
            case 1048: if (on) _saved = Here(); else Go(_saved); break;
            case 1049: UseOther(on); break;
            case 1000 or 1002 or 1003: Mouse = on ? number : 0; break;
            case 1006: MouseLongForm = on; break;
            case 2004: BracketedPaste = on; break;
        }
    }

    /// <summary>Programs such as vim have a screen of their own, and leave the first one as it was.</summary>
    private void UseOther(bool on)
    {
        if (on == _mainRows is not null) return;
        if (on)
        {
            _mainSaved = Here();
            (_mainWrapNext, _wrapNext) = (_wrapNext, false);
            _column = CursorColumn;
            _mainRows = _rows;
            _rows = Blank(Rows);
        }
        else
        {
            foreach (var row in _rows) _wide.Remove(row);
            _rows = _mainRows!;
            _mainRows = null;
            Go(_mainSaved);
            RestoreColumn(_mainSaved.Column, _mainWrapNext);
        }
        (_first, _last) = (0, Rows - 1);
    }

    private void Paint(ReadOnlySpan<int> numbers)
    {
        if (numbers.Length == 0) { _pen = Cell.Empty; return; }
        for (var i = 0; i < numbers.Length; i++)
        {
            var n = numbers[i];
            switch (n)
            {
                case 0: _pen = Cell.Empty; break;
                case 1: Add(Style.Bold); break;
                case 2: Add(Style.Faint); break;
                case 3: Add(Style.Italic); break;
                case 4 or 21: Add(Style.Underline); break;
                case 7: Add(Style.Inverse); break;
                case 8: Add(Style.Hidden); break;
                case 9: Add(Style.Strike); break;
                case 22: Remove(Style.Bold | Style.Faint); break;
                case 23: Remove(Style.Italic); break;
                case 24: Remove(Style.Underline); break;
                case 27: Remove(Style.Inverse); break;
                case 28: Remove(Style.Hidden); break;
                case 29: Remove(Style.Strike); break;
                case >= 30 and <= 37: _pen.Front = Cell.Palette + (uint)(n - 30); break;
                case 39: _pen.Front = 0; break;
                case >= 40 and <= 47: _pen.Back = Cell.Palette + (uint)(n - 40); break;
                case 49: _pen.Back = 0; break;
                case >= 90 and <= 97: _pen.Front = Cell.Palette + (uint)(n - 90 + 8); break;
                case >= 100 and <= 107: _pen.Back = Cell.Palette + (uint)(n - 100 + 8); break;
                case 38 or 48:
                    uint color;
                    if (i + 2 < numbers.Length && numbers[i + 1] == 5) { color = Cell.Palette + (byte)numbers[i + 2]; i += 2; }
                    else if (i + 4 < numbers.Length && numbers[i + 1] == 2)
                    {
                        color = Cell.Exact | (uint)(byte)numbers[i + 2] << 16 | (uint)(byte)numbers[i + 3] << 8 | (byte)numbers[i + 4];
                        i += 4;
                    }
                    else return;
                    if (n == 38) _pen.Front = color; else _pen.Back = color;
                    break;
            }
        }
        void Add(Style style) => _pen.Style |= style;
        void Remove(Style style) => _pen.Style &= ~style;
    }

    internal void SetTitle(string title) => Title = title;

    private static readonly char[] LineDrawing = [.. "◆▒␉␌␍␊°±␤␋┘┐┌└┼⎺⎻─⎼⎽├┤┴┬│≤≥π≠£·"];
}

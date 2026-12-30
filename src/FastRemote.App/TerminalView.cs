using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using FastRemote.Core;
using FastRemote.Terminal;
using TextScreen = FastRemote.Terminal.Screen;

namespace FastRemote.App;

/// <summary>Draws a terminal and sends what is typed. Output comes in on another thread, which holds the same lock.</summary>
internal sealed class TerminalView : Control
{
    private const int MostTexts = 8192;
    // Laid over what was found, and under black letters for the one that the person is at. Both show on every scheme.
    private static readonly IBrush Found = new ImmutableSolidColorBrush(0x66E8B12E), FoundHere = Look.Rgb(0xFF9F1C);

    private readonly Dictionary<(string Text, uint Color, Style Style), FormattedText> _texts = [];
    private readonly Dictionary<uint, IBrush> _brushes = [];
    private readonly InputMethod _input;
    private ColorScheme _scheme = ColorScheme.Default;
    private FontFamily _family = Look.Fixed;
    private Typeface _plain, _bold;
    // The size of the letters as the settings say it, and as the person has made it for this tab.
    private int _size = 14;
    private int? _zoom;
    private double _width, _height, _wheel;
    private (int Row, int Column)? _from, _to;
    private bool _selecting;
    private (long Gone, bool Other) _selectionOrigin;
    private readonly object _gate = new();
    private int _waiting, _drawWaiting, _pressed = -1;
    // When the last drawing began and how long it took. Only the thread of the window uses these.
    private TimeSpan _drawBegan = -DrawPace.Longest, _drawTook;
    private string _composing = "";

    public TextScreen Text { get; }
    /// <summary>
    /// Everything that touches the text is inside of this. The thread of the window goes first: output stops for it as soon
    /// as the piece in hand is done.
    /// </summary>
    public Hold Enter()
    {
        Interlocked.Increment(ref _waiting);
        Monitor.Enter(_gate);
        Interlocked.Decrement(ref _waiting);
        // A selection must never silently move onto other lines when the history is trimmed.
        if (_from is not null && _selectionOrigin != (Text.Gone, Text.OtherScreen))
        {
            _from = _to = null;
            _selecting = false;
        }
        // The history can have become shorter since the person scrolled back.
        if (ScrolledBack > 0) ScrolledBack = Math.Min(ScrolledBack, Text.OtherScreen ? 0 : Text.HistoryCount);
        return new Hold(_gate);
    }

    public readonly ref struct Hold(object gate) { public void Dispose() => Monitor.Exit(gate); }

    /// <summary>
    /// Takes output for at most a moment and says how much of it. A server can send short commands that are a lot of work, and
    /// the window must not wait for them.
    /// </summary>
    public int Take(Parser parser, ReadOnlySpan<byte> output)
    {
        const int piece = 256;
        var wait = new SpinWait();
        while (Volatile.Read(ref _waiting) > 0) wait.SpinOnce();
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var done = 0;
        lock (_gate)
        {
            do
            {
                var next = Math.Min(piece, output.Length - done);
                parser.Take(output.Slice(done, next));
                done += next;
            }
            while (done < output.Length && Volatile.Read(ref _waiting) == 0 && System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds < 4);
        }
        return done;
    }

    /// <summary>How many lines the person has scrolled back.</summary>
    public int ScrolledBack { get; private set; }
    public Action<string>? Typed { get; set; }
    /// <summary>Asks before text with several lines goes to the server.</summary>
    public Func<string, bool, Task<bool>>? MayPaste { get; set; }
    /// <summary>Whether this is the terminal that the person types into; null means yes. In a split others can be seen beside it.</summary>
    public Func<bool>? IsInFront { get; init; }
    public event Action? SizeInTextChanged, Scrolled;
#if FASTREMOTE_CHECKS
    /// <summary>For the self-test: what an input method has not finished yet.</summary>
    public string Composing => _composing;
#endif

    public TerminalView(Action<string> answer)
    {
        Text = new TextScreen(80, 24, answer);
        Focusable = true;
        ClipToBounds = true;
        base.Cursor = new Cursor(StandardCursorType.Ibeam);
        Measure();
        _input = new InputMethod(this);
        AddHandler(TextInputMethodClientRequestedEvent, (_, e) => e.Client = _input);
    }

    /// <summary>
    /// For work that is not urgent, such as a search: it lets the thread of the window and nothing else go first, and
    /// leaves what is shown as it is.
    /// </summary>
    public Hold Behind()
    {
        var wait = new SpinWait();
        while (Volatile.Read(ref _waiting) > 0) wait.SpinOnce();
        Monitor.Enter(_gate);
        return new Hold(_gate);
    }

    /// <summary>The font, the size and the colors, from now on. Programs hear of the new size in characters.</summary>
    public void Appearance(FontFamily family, int size, ColorScheme scheme)
    {
        if (family.Equals(_family) && size == _size && scheme == _scheme) return;
        var same = family.Equals(_family) && (_zoom ?? size) == FontSize;
        (_family, _size, _scheme) = (family, size, scheme);
        // Colors alone leave the letters where they are.
        if (same) Forget();
        else Remeasure();
    }

    public int FontSize => _zoom ?? _size;
    public ColorScheme Scheme => _scheme;

    /// <summary>Larger or smaller letters for this tab only, until <see cref="ZoomBack"/>.</summary>
    public void Zoom(int steps)
    {
        var size = Math.Clamp(FontSize + steps, HostOptions.SmallestFont, HostOptions.LargestFont);
        if (size == FontSize) return;
        _zoom = size;
        Remeasure();
    }

    public void ZoomBack()
    {
        var before = FontSize;
        _zoom = null;
        if (before != FontSize) Remeasure();
    }

    private void Forget()
    {
        _texts.Clear();
        _brushes.Clear();
        Redraw();
    }

    private void Measure()
    {
        (_plain, _bold) = (new(_family), new(_family, weight: FontWeight.Bold));
        var probe = Make("MMMMMMMMMM", _scheme.Front, Style.None);
        (_width, _height) = (probe.Width / 10, Math.Ceiling(probe.Height));
    }

    private void Remeasure()
    {
        _texts.Clear();
        Measure();
        _from = _to = null;
        _selecting = false;
        Fit(Bounds.Size);
        Forget();
    }

    /// <summary>What was found, in the order of the lines, and the one that the person is at.</summary>
    public IReadOnlyList<FindMatch> Matches { get; private set; } = [];
    public FindMatch? CurrentMatch { get; private set; }

    public void Mark(IReadOnlyList<FindMatch> matches, FindMatch? current)
    {
        (Matches, CurrentMatch) = (matches, current);
        InvalidateVisual();
    }

    /// <summary>Scrolls so that the start of a match can be seen.</summary>
    public void Reveal(FindMatch match)
    {
        int history, rows;
        long line;
        using (Enter()) (history, rows, line) = (Text.OtherScreen ? 0 : Text.HistoryCount, Text.Rows, match.Row - Text.Gone - (Text.OtherScreen ? 0 : Text.HistoryCount));
        // The line of the screen that it is on now, or would be on.
        if (line + ScrolledBack < 0 || line + ScrolledBack >= rows) ScrollTo((int)Math.Clamp(rows / 2 - line, 0, history));
    }

    /// <summary>Where the first line of a match is shown, in this control.</summary>
    public Rect AreaOf(FindMatch match)
    {
        using (Enter())
        {
            var line = match.Row - Text.Gone - Text.HistoryCount + ScrolledBack;
            var end = match.EndRow == match.Row ? match.EndColumn : Text.Columns;
            return new Rect(6 + match.Column * _width, 4 + line * _height, (end - match.Column) * _width, _height);
        }
    }

    /// <summary>Can be called from any thread, as often as wanted.</summary>
    public void Redraw()
    {
        if (Interlocked.Exchange(ref _drawWaiting, 1) != 0) return;
        Dispatcher.UIThread.Post(DrawWhenDue, DispatcherPriority.Render);
    }

    /// <summary>Until then every further call of <see cref="Redraw"/> is part of this one, so the last state is drawn.</summary>
    private void DrawWhenDue()
    {
        var now = Now;
        var wait = DrawPace.Next(_drawBegan, _drawTook) - now;
        if (wait > TimeSpan.Zero)
        {
            DispatcherTimer.RunOnce(DrawWhenDue, wait, DispatcherPriority.Render);
            return;
        }
        // Also here, because the drawing itself comes later and the next call must not get in before it.
        _drawBegan = now;
        Interlocked.Exchange(ref _drawWaiting, 0);
        Scrolled?.Invoke();
        _input.Moved();
        InvalidateVisual();
    }

    private static TimeSpan Now => System.Diagnostics.Stopwatch.GetElapsedTime(0);

    public void ScrollTo(int back)
    {
        using (Enter()) back = Math.Clamp(back, 0, Text.OtherScreen ? 0 : Text.HistoryCount);
        if (back == ScrolledBack) return;
        ScrolledBack = back;
        Redraw();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        Fit(e.NewSize);
    }

    private void Fit(Size size)
    {
        // Hidden or very small windows do not change what programs see.
        if (size.Width < 60 || size.Height < 40) return;
        var (columns, rows) = ((int)((size.Width - 12) / _width), (int)((size.Height - 8) / _height));
        using (Enter())
        {
            if (columns == Text.Columns && rows == Text.Rows) return;
            Text.Resize(columns, rows);
        }
        _from = _to = null;
        SizeInTextChanged?.Invoke();
        Redraw();
    }

    // Drawing

    public override void Render(DrawingContext context)
    {
        _drawBegan = Now;
        context.FillRectangle(Brush(_scheme.Back), new Rect(Bounds.Size));
        using var _ = context.PushTransform(Matrix.CreateTranslation(6, 4));
        using (Enter())
        {
            var back = Math.Min(ScrolledBack, Text.OtherScreen ? 0 : Text.HistoryCount);
            for (var y = 0; y < Text.Rows; y++) DrawLine(context, Text.Line(y - back), y);
            DrawMatches(context, back);
            DrawSelection(context, back);
            if (back == 0) DrawCursor(context);
        }
        _drawTook = Now - _drawBegan;
    }

    private void DrawLine(DrawingContext context, ReadOnlySpan<Cell> cells, int y)
    {
        var count = Math.Min(cells.Length, Text.Columns);
        for (var x = 0; x < count;)
        {
            var cell = cells[x];
            var (front, back) = Colors(cell);
            var end = x + 1;
            while (end < count && Colors(cells[end]).Back == back) end++;
            if (back != _scheme.Back) context.FillRectangle(Brush(back), new Rect(x * _width, y * _height, (end - x) * _width, _height));
            x = end;
        }
        Span<char> text = stackalloc char[2];
        for (var x = 0; x < count;)
        {
            var cell = cells[x];
            if (cell.Text is ' ' or Cell.Tail or Cell.Filler && (cell.Style & (Style.Underline | Style.Strike)) == 0 || (cell.Style & Style.Hidden) != 0) { x++; continue; }
            var front = Colors(cell).Front;
            var style = cell.Style & (Style.Bold | Style.Italic | Style.Underline | Style.Strike);
            var end = x + 1;
            if (cell.Text is >= ' ' and <= '~')
            {
                // Letters of the usual font all have the same width, so they are drawn together.
                while (end < count && cells[end].Text is >= ' ' and <= '~' && Shown(cells[end].Style) == Shown(cell.Style) && Colors(cells[end]).Front == front) end++;
                var letters = new char[end - x];
                for (var i = x; i < end; i++) letters[i - x] = (char)cells[i].Text;
                context.DrawText(Get(new string(letters), front, style), new Point(x * _width, y * _height));
            }
            else if (cell.Text > 0 && System.Text.Rune.TryCreate(cell.Text, out var rune))
            {
                var one = Get(text[..rune.EncodeToUtf16(text)].ToString(), front, style);
                var space = (end < count && cells[end].Text == Cell.Tail ? 2 : 1) * _width;
                // A character from another font can be too wide or too low for its place.
                using (context.PushClip(new Rect(x * _width, y * _height, space, _height)))
                    context.DrawText(one, new Point(x * _width + Math.Max(0, (space - one.Width) / 2), y * _height + (_height - one.Height) / 2));
            }
            x = end;
        }
    }

    /// <summary>The style without what draws nothing.</summary>
    private static Style Shown(Style style) => style & ~Style.Wrapped;

    private void DrawMatches(DrawingContext context, int back)
    {
        if (Matches.Count == 0) return;
        var top = Text.Gone + Text.HistoryCount - back;
        // The first one that ends on the screen or below it. They do not overlap, so their ends are in order too.
        var (first, high) = (0, Matches.Count);
        while (first < high)
        {
            var middle = (first + high) / 2;
            if (Matches[middle].EndRow < top) first = middle + 1;
            else high = middle;
        }
        Span<char> text = stackalloc char[2];
        for (var i = first; i < Matches.Count && Matches[i].Row < top + Text.Rows; i++)
        {
            var match = Matches[i];
            var here = match == CurrentMatch;
            for (var row = Math.Max(match.Row, top); row <= Math.Min(match.EndRow, top + Text.Rows - 1); row++)
            {
                var y = (int)(row - top);
                var start = row == match.Row ? match.Column : 0;
                var end = Math.Min(row == match.EndRow ? match.EndColumn : Text.Columns, Text.Columns);
                if (end <= start) continue;
                context.FillRectangle(here ? FoundHere : Found, new Rect(start * _width, y * _height, (end - start) * _width, _height));
                if (!here) continue;
                var line = Text.Line(y - back);
                for (var x = start; x < Math.Min(end, line.Length); x++)
                {
                    if (line[x].Text <= ' ' || (line[x].Style & Style.Hidden) != 0 || !System.Text.Rune.TryCreate(line[x].Text, out var rune)) continue;
                    var one = Get(text[..rune.EncodeToUtf16(text)].ToString(), 0x000000, line[x].Style & (Style.Bold | Style.Italic));
                    var space = (x + 1 < line.Length && line[x + 1].Text == Cell.Tail ? 2 : 1) * _width;
                    using (context.PushClip(new Rect(x * _width, y * _height, space, _height)))
                        context.DrawText(one, new Point(x * _width + Math.Max(0, (space - one.Width) / 2), y * _height + (_height - one.Height) / 2));
                }
            }
        }
    }

    private void DrawSelection(DrawingContext context, int back)
    {
        if (Selected() is not { } area) return;
        for (var y = 0; y < Text.Rows; y++)
        {
            var row = y - back + Text.HistoryCount;
            if (row < area.From.Row || row > area.To.Row) continue;
            var start = row == area.From.Row ? area.From.Column : 0;
            var end = row == area.To.Row ? area.To.Column : Text.Columns;
            if (end > start) context.FillRectangle(new ImmutableSolidColorBrush(_scheme.Selection), new Rect(start * _width, y * _height, (end - start) * _width, _height));
        }
    }

    private void DrawCursor(DrawingContext context)
    {
        var place = new Rect(Text.CursorColumn * _width, Text.CursorRow * _height, _width, _height);
        if (_composing.Length > 0)
        {
            // What an input method has not finished yet.
            var text = Make(_composing, 0xFFFFFF, Style.Underline);
            context.FillRectangle(Brush(0x2F4A63), new Rect(place.X, place.Y, text.Width, _height));
            context.DrawText(text, new Point(place.X, place.Y + (_height - text.Height) / 2));
        }
        else if (!Text.CursorVisible) return;
        else if (!IsFocused) context.DrawRectangle(null, new Pen(Brush(_scheme.Cursor)), place.Deflate(0.5));
        else
        {
            context.FillRectangle(Brush(_scheme.Cursor), place);
            var cell = Text.Line(Text.CursorRow)[Text.CursorColumn];
            if (cell.Text > ' ' && (cell.Style & Style.Hidden) == 0 && System.Text.Rune.IsValid(cell.Text))
                context.DrawText(Get(char.ConvertFromUtf32(cell.Text), _scheme.Back, cell.Style & Style.Bold), place.TopLeft);
        }
    }

    private (uint Front, uint Back) Colors(Cell cell) => _scheme.ColorsOf(cell);

    private IBrush Brush(uint color)
    {
        if (_brushes.Count > 2048) _brushes.Clear();
        return _brushes.TryGetValue(color, out var brush) ? brush : _brushes[color] = Look.Rgb(color);
    }

    private FormattedText Get(string text, uint color, Style style)
    {
        if (_texts.TryGetValue((text, color, style), out var known)) return known;
        // A server can make any number of different lines, so old ones do not stay forever.
        if (_texts.Count > MostTexts) _texts.Clear();
        return _texts[(text, color, style)] = Make(text, color, style);
    }

    private FormattedText Make(string text, uint color, Style style)
    {
        var result = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, (style & Style.Bold) != 0 ? _bold : _plain, FontSize, Brush(color));
        if ((style & Style.Italic) != 0) result.SetFontStyle(FontStyle.Italic);
        if ((style & Style.Underline) != 0) result.SetTextDecorations(TextDecorations.Underline);
        else if ((style & Style.Strike) != 0) result.SetTextDecorations(TextDecorations.Strikethrough);
        return result;
    }

    // Keyboard

    /// <summary>Sends text as if the person had typed it.</summary>
    public void Send(string text)
    {
        ScrollTo(0);
        Typed?.Invoke(text);
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (e.Text is not { Length: > 0 } text || text.All(char.IsControl)) return;
        Send(text);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        var (shift, alt, control) = (e.KeyModifiers.HasFlag(KeyModifiers.Shift), e.KeyModifiers.HasFlag(KeyModifiers.Alt), e.KeyModifiers.HasFlag(KeyModifiers.Control));
        e.Handled = true;
        switch (e.Key)
        {
            case Key.C when control && shift: Copy(); return;
            case Key.V when control && shift: PasteFromClipboard(); return;
            case Key.Insert when shift && !control: PasteFromClipboard(); return;
            case Key.Insert when control && !shift: Copy(); return;
            case Key.PageUp when shift: ScrollTo(ScrolledBack + Text.Rows - 1); return;
            case Key.PageDown when shift: ScrollTo(ScrolledBack - Text.Rows + 1); return;
            // Ctrl and Alt together are AltGr. Ctrl+Shift+Minus stays what programs know as Ctrl+_.
            case Key.OemPlus or Key.Add when control && !alt: Zoom(1); return;
            case Key.Subtract when control && !alt: case Key.OemMinus when control && !alt && !shift: Zoom(-1); return;
            case Key.D0 or Key.NumPad0 when control && !alt && !shift: ZoomBack(); return;
        }
        TerminalKey? special = e.Key switch
        {
            Key.Up => TerminalKey.Up, Key.Down => TerminalKey.Down, Key.Left => TerminalKey.Left, Key.Right => TerminalKey.Right, Key.Home => TerminalKey.Home, Key.End => TerminalKey.End,
            Key.Insert => TerminalKey.Insert, Key.Delete => TerminalKey.Delete, Key.PageUp => TerminalKey.PageUp, Key.PageDown => TerminalKey.PageDown,
            Key.Enter => TerminalKey.Enter, Key.Back => TerminalKey.Backspace, Key.Tab when !control => TerminalKey.Tab, Key.Escape => TerminalKey.Escape,
            >= Key.F1 and <= Key.F12 => TerminalKey.F1 + (e.Key - Key.F1), _ => null,
        };
        if (special is { } key)
        {
            bool arrows;
            using (Enter()) arrows = Text.ApplicationArrows;
            Send(Keys.Sequence(key, shift, alt, control, arrows));
            return;
        }
        // Ctrl and Alt together are AltGr, which types a character.
        if (control && !alt)
        {
            char? letter = e.Key switch
            {
                >= Key.A and <= Key.Z => (char)('a' + (e.Key - Key.A)), Key.Space or Key.D2 => ' ', Key.OemOpenBrackets => '[', Key.OemPipe or Key.OemBackslash => '\\',
                Key.OemCloseBrackets => ']', Key.D6 => '^', Key.OemMinus => '_', _ => null,
            };
            if (letter is { } c && Keys.Control(c) is { } text) { Send(text); return; }
        }
        else if (alt && !control && e.KeySymbol is { Length: 1 } symbol && !char.IsControl(symbol[0])) { Send("\e" + symbol); return; }
        e.Handled = false;
    }

    protected override void OnGotFocus(FocusChangedEventArgs e) { base.OnGotFocus(e); InvalidateVisual(); }
    protected override void OnLostFocus(FocusChangedEventArgs e) { base.OnLostFocus(e); _composing = ""; InvalidateVisual(); }

    // Mouse

    private (int Row, int Column) At(Point point)
    {
        var row = Math.Clamp((int)((point.Y - 4) / _height), 0, Text.Rows - 1);
        return (row, Math.Clamp((int)Math.Round((point.X - 6) / _width), 0, Text.Columns));
    }

    /// <summary>Programs such as htop want the mouse. With Shift it still selects text.</summary>
    private bool TellMouse(int button, Point point, bool release, KeyModifiers keys)
    {
        if (IsInFront?.Invoke() == false) return false;
        using (Enter()) if (Text.Mouse == 0 || !Text.MouseLongForm || ScrolledBack > 0 || keys.HasFlag(KeyModifiers.Shift)) return false;
        var column = Math.Clamp((int)((point.X - 6) / _width), 0, Text.Columns - 1);
        Typed?.Invoke($"\e[<{button};{column + 1};{At(point).Row + 1}{(release ? 'm' : 'M')}");
        return true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        e.Handled = true;
        var point = e.GetCurrentPoint(this);
        var button = point.Properties.IsLeftButtonPressed ? 0 : point.Properties.IsMiddleButtonPressed ? 1 : 2;
        if (TellMouse(button, point.Position, false, e.KeyModifiers)) { _pressed = button; return; }
        if (button == 2)
        {
            // As in the terminal of Windows: copies when something is selected, and pastes otherwise.
            if (Selected() is not null) { Copy(); return; }
            PasteFromClipboard();
            return;
        }
        if (button != 0) return;
        using (Enter())
        {
            var (row, column) = At(point.Position);
            row += Text.HistoryCount - ScrolledBack;
            _selectionOrigin = (Text.Gone, Text.OtherScreen);
            (_from, _to) = e.ClickCount switch
            {
                2 => Word(row, column),
                >= 3 => ((row, 0), (row, Text.Columns)),
                _ => ((row, column), (row, column)),
            };
        }
        _selecting = e.ClickCount == 1;
        InvalidateVisual();
    }

    private ((int, int)?, (int, int)?) Word(int row, int column)
    {
        if (row < 0 || row - Text.HistoryCount >= Text.Rows) return (null, null);
        var line = Text.Line(row - Text.HistoryCount);
        if (line.Length == 0) return (null, null);
        static bool belongs(Cell c) => c.Text is Cell.Tail || c.Text > ' ' && c.Text is not ('"' or '\'' or '(' or ')' or '[' or ']' or '|' or ';' or ',' or '<' or '>');
        var (start, end) = (Math.Min(column, line.Length - 1), Math.Min(column, line.Length - 1));
        while (start > 0 && belongs(line[start - 1])) start--;
        while (end < line.Length && belongs(line[end])) end++;
        return ((row, start), (row, end));
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_selecting) return;
        var point = e.GetPosition(this);
        if (point.Y < 0) ScrollTo(ScrolledBack + 1);
        else if (point.Y > Bounds.Height) ScrollTo(ScrolledBack - 1);
        using (Enter())
        {
            var (row, column) = At(point);
            _to = (row + Text.HistoryCount - ScrolledBack, column);
        }
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _selecting = false;
        if (_pressed >= 0) TellMouse(_pressed, e.GetPosition(this), true, KeyModifiers.None);
        _pressed = -1;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        e.Handled = true;
        // For the size of the letters, and nothing of it reaches the program in the terminal. A touchpad sends small parts
        // of a step.
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            _wheel += e.Delta.Y;
            var steps = (int)_wheel;
            _wheel -= steps;
            if (steps != 0) Zoom(steps);
            return;
        }
        var lines = (int)Math.Round(e.Delta.Y * 3);
        if (lines == 0 || TellMouse(lines > 0 ? 64 : 65, e.GetPosition(this), false, e.KeyModifiers)) return;
        bool other, arrows;
        using (Enter()) (other, arrows) = (Text.OtherScreen, Text.ApplicationArrows);
        if (!other) { ScrollTo(ScrolledBack + lines); return; }
        // The wheel over a terminal that is not in front moves its own history and no more.
        if (IsInFront?.Invoke() == false) return;
        // Programs such as less have no history here, so the wheel moves their own text.
        Typed?.Invoke(string.Concat(Enumerable.Repeat(Keys.Sequence(lines > 0 ? TerminalKey.Up : TerminalKey.Down, applicationArrows: arrows), Math.Min(Math.Abs(lines), 30))));
    }

    // Clipboard. Only the person can start these; a server cannot.

    private ((int Row, int Column) From, (int Row, int Column) To)? Selected() =>
        _from is not { } a || _to is not { } b || a == b ? null : a.CompareTo(b) < 0 ? (a, b) : (b, a);

#if FASTREMOTE_CHECKS
    /// <summary>For the self-test: chooses whole lines of the screen.</summary>
    public void SelectLines(int first, int last)
    {
        using (Enter())
        {
            _selectionOrigin = (Text.Gone, Text.OtherScreen);
            (_from, _to) = ((Text.HistoryCount + first, 0), (Text.HistoryCount + last, Text.Columns));
        }
    }
#endif

    public void SelectNothing()
    {
        _from = _to = null;
        InvalidateVisual();
    }

    public string SelectedText()
    {
        var all = new System.Text.StringBuilder();
        using (Enter())
        {
            if (Selected() is not { } area) return "";
            for (var row = area.From.Row; row <= area.To.Row; row++)
            {
                if (row - Text.HistoryCount is var at && (at < -Text.HistoryCount || at >= Text.Rows)) continue;
                var line = Text.Line(at);
                // A line that was full goes on in the next one, so no line end belongs between them.
                var goesOn = Text.IsWrapped(at);
                var text = new System.Text.StringBuilder();
                var end = Math.Min(line.Length, row == area.To.Row ? area.To.Column : line.Length);
                for (var x = row == area.From.Row ? area.From.Column : 0; x < end; x++)
                    if (line[x].Text > 0 && line[x].Text != Cell.Filler && System.Text.Rune.IsValid(line[x].Text)) text.Append(char.ConvertFromUtf32(line[x].Text));
                if (goesOn) all.Append(text);
                else all.Append(text.ToString().TrimEnd());
                if (!goesOn && row < area.To.Row) all.Append(Environment.NewLine);
            }
        }
        return all.ToString();
    }

    private async void Copy()
    {
        var text = SelectedText();
        if (!await MarkedCopy.Put(this, text)) return;
        _from = _to = null;
        InvalidateVisual();
    }

#if FASTREMOTE_CHECKS
    // Each simulated terminal has its own input. A missing test value never falls back to the desktop.
    internal string? TestPaste { get; set; }
#endif

    private async void PasteFromClipboard()
    {
        string? text;
        try
        {
#if FASTREMOTE_CHECKS
            if (Program.IsSelfTest) text = TestPaste;
            else
#endif
                text = TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard ? await clipboard.TryGetTextAsync() : null;
        }
        catch (Exception problem) when (problem is System.Runtime.InteropServices.COMException or TimeoutException) { return; }
        if (text is not { Length: > 0 and <= 5_000_000 }) return;
        bool bracketed;
        using (Enter()) bracketed = Text.BracketedPaste;
        if (Paste.EndsALine(text) && MayPaste is { } ask && !await ask(text, bracketed)) return;
        Send(Paste.Prepare(text, bracketed));
    }

    /// <summary>Chinese and other input methods write into the terminal and show their list of words at the cursor.</summary>
    private sealed class InputMethod(TerminalView view) : TextInputMethodClient
    {
        public override Visual TextViewVisual => view;
        public override bool SupportsPreedit => true;
        public override bool SupportsSurroundingText => false;
        public override string SurroundingText => "";
        public override TextSelection Selection { get => default; set { } }

        public override Rect CursorRectangle
        {
            get
            {
                using (view.Enter()) return new Rect(6 + view.Text.CursorColumn * view._width, 4 + view.Text.CursorRow * view._height, view._width, view._height);
            }
        }

        public void Moved() => RaiseCursorRectangleChanged();

        public override void SetPreeditText(string? text)
        {
            view._composing = text ?? "";
            view.InvalidateVisual();
        }
    }
}

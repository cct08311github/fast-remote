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
    private const double Size = 14;
    private const int MostTexts = 8192;
    private static readonly uint[] Sixteen =
    [
        0x1B232B, 0xE0605A, 0x6FBF73, 0xD9B45B, 0x5E9BE0, 0xB98AE0, 0x52B8C4, 0xC9D1D9,
        0x66727E, 0xF2857F, 0x93D996, 0xF0D083, 0x8BBBF2, 0xD3AEF2, 0x82D6E0, 0xF4F7FA,
    ];
    private const uint Front = 0xD7DEE5, Back = 0x12181E;
    private static readonly IBrush Selection = new ImmutableSolidColorBrush(0x665E9BE0), Paper = Look.Rgb(Back), Mark = Look.Rgb(0xE8EDF2);

    private readonly Dictionary<(string Text, uint Color, Style Style), FormattedText> _texts = [];
    private readonly Dictionary<uint, IBrush> _brushes = [];
    private readonly Typeface _plain = new(Look.Fixed), _bold = new(Look.Fixed, weight: FontWeight.Bold);
    private readonly InputMethod _input;
    private readonly double _width, _height;
    private (int Row, int Column)? _from, _to;
    private bool _selecting;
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
    public event Action? SizeInTextChanged, Scrolled;

    public TerminalView(Action<string> answer)
    {
        Text = new TextScreen(80, 24, answer);
        Focusable = true;
        ClipToBounds = true;
        base.Cursor = new Cursor(StandardCursorType.Ibeam);
        var probe = Make("MMMMMMMMMM", Front, Style.None);
        (_width, _height) = (probe.Width / 10, Math.Ceiling(probe.Height));
        _input = new InputMethod(this);
        AddHandler(TextInputMethodClientRequestedEvent, (_, e) => e.Client = _input);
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
        // Hidden or very small windows do not change what programs see.
        if (e.NewSize.Width < 60 || e.NewSize.Height < 40) return;
        var (columns, rows) = ((int)((e.NewSize.Width - 12) / _width), (int)((e.NewSize.Height - 8) / _height));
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
        context.FillRectangle(Paper, new Rect(Bounds.Size));
        using var _ = context.PushTransform(Matrix.CreateTranslation(6, 4));
        using (Enter())
        {
            var back = Math.Min(ScrolledBack, Text.OtherScreen ? 0 : Text.HistoryCount);
            for (var y = 0; y < Text.Rows; y++) DrawLine(context, Text.Line(y - back), y);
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
            if (back != Back) context.FillRectangle(Brush(back), new Rect(x * _width, y * _height, (end - x) * _width, _height));
            x = end;
        }
        Span<char> text = stackalloc char[2];
        for (var x = 0; x < count;)
        {
            var cell = cells[x];
            if (cell.Text is ' ' or Cell.Tail && (cell.Style & (Style.Underline | Style.Strike)) == 0 || (cell.Style & Style.Hidden) != 0) { x++; continue; }
            var front = Colors(cell).Front;
            var style = cell.Style & (Style.Bold | Style.Italic | Style.Underline | Style.Strike);
            var end = x + 1;
            if (cell.Text is >= ' ' and <= '~')
            {
                // Letters of the usual font all have the same width, so they are drawn together.
                while (end < count && cells[end].Text is >= ' ' and <= '~' && cells[end].Style == cell.Style && Colors(cells[end]).Front == front) end++;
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

    private void DrawSelection(DrawingContext context, int back)
    {
        if (Selected() is not { } area) return;
        for (var y = 0; y < Text.Rows; y++)
        {
            var row = y - back + Text.HistoryCount;
            if (row < area.From.Row || row > area.To.Row) continue;
            var start = row == area.From.Row ? area.From.Column : 0;
            var end = row == area.To.Row ? area.To.Column : Text.Columns;
            if (end > start) context.FillRectangle(Selection, new Rect(start * _width, y * _height, (end - start) * _width, _height));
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
        else if (!IsFocused) context.DrawRectangle(null, new Pen(Mark), place.Deflate(0.5));
        else
        {
            context.FillRectangle(Mark, place);
            var cell = Text.Line(Text.CursorRow)[Text.CursorColumn];
            if (cell.Text > ' ' && System.Text.Rune.IsValid(cell.Text))
                context.DrawText(Get(char.ConvertFromUtf32(cell.Text), Back, cell.Style & Style.Bold), place.TopLeft);
        }
    }

    private static (uint Front, uint Back) Colors(Cell cell)
    {
        var front = cell.Front == 0 ? Front : Real(cell.Front, (cell.Style & Style.Bold) != 0);
        var back = cell.Back == 0 ? Back : Real(cell.Back, false);
        if ((cell.Style & Style.Inverse) != 0) (front, back) = (back, front);
        if ((cell.Style & Style.Faint) != 0) front = (front & 0xFEFEFE) / 2 + (back & 0xFEFEFE) / 2;
        return (front, back);
    }

    private static uint Real(uint color, bool bold)
    {
        if ((color & Cell.Exact) != 0) return color & 0xFFFFFF;
        var index = color & 0xFF;
        if (index < 16) return Sixteen[bold && index < 8 ? index + 8 : index];
        if (index >= 232) return (8 + (index - 232) * 10) * 0x010101;
        index -= 16;
        static uint level(uint n) => n == 0 ? 0 : 55 + n * 40;
        return level(index / 36) << 16 | level(index / 6 % 6) << 8 | level(index % 6);
    }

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
        var result = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, (style & Style.Bold) != 0 ? _bold : _plain, Size, Brush(color));
        if ((style & Style.Italic) != 0) result.SetFontStyle(FontStyle.Italic);
        if ((style & Style.Underline) != 0) result.SetTextDecorations(TextDecorations.Underline);
        else if ((style & Style.Strike) != 0) result.SetTextDecorations(TextDecorations.Strikethrough);
        return result;
    }

    // Keyboard

    private void Send(string text)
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
        var lines = (int)Math.Round(e.Delta.Y * 3);
        if (lines == 0 || TellMouse(lines > 0 ? 64 : 65, e.GetPosition(this), false, e.KeyModifiers)) return;
        bool other, arrows;
        using (Enter()) (other, arrows) = (Text.OtherScreen, Text.ApplicationArrows);
        if (!other) { ScrollTo(ScrolledBack + lines); return; }
        // Programs such as less have no history here, so the wheel moves their own text.
        Typed?.Invoke(string.Concat(Enumerable.Repeat(Keys.Sequence(lines > 0 ? TerminalKey.Up : TerminalKey.Down, applicationArrows: arrows), Math.Min(Math.Abs(lines), 30))));
    }

    // Clipboard. Only the person can start these; a server cannot.

    private ((int Row, int Column) From, (int Row, int Column) To)? Selected() =>
        _from is not { } a || _to is not { } b || a == b ? null : a.CompareTo(b) < 0 ? (a, b) : (b, a);

    public string SelectedText()
    {
        if (Selected() is not { } area) return "";
        var lines = new List<string>();
        using (Enter())
        {
            for (var row = area.From.Row; row <= area.To.Row; row++)
            {
                if (row - Text.HistoryCount is var at && (at < -Text.HistoryCount || at >= Text.Rows)) continue;
                var line = Text.Line(at);
                var text = new System.Text.StringBuilder();
                var end = Math.Min(line.Length, row == area.To.Row ? area.To.Column : line.Length);
                for (var x = row == area.From.Row ? area.From.Column : 0; x < end; x++)
                    if (line[x].Text > 0 && System.Text.Rune.IsValid(line[x].Text)) text.Append(char.ConvertFromUtf32(line[x].Text));
                lines.Add(text.ToString().TrimEnd());
            }
        }
        return string.Join(Environment.NewLine, lines);
    }

    private async void Copy()
    {
        var text = SelectedText();
        if (text.Length == 0 || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try { await clipboard.SetTextAsync(text); }
        catch (Exception problem) when (problem is System.Runtime.InteropServices.COMException or TimeoutException) { return; }
        _from = _to = null;
        InvalidateVisual();
    }

    private async void PasteFromClipboard()
    {
        string? text;
        try { text = TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard ? await clipboard.TryGetTextAsync() : null; }
        catch (Exception problem) when (problem is System.Runtime.InteropServices.COMException or TimeoutException) { return; }
        if (text is not { Length: > 0 and <= 5_000_000 }) return;
        bool bracketed;
        using (Enter()) bracketed = Text.BracketedPaste;
        if (Paste.Lines(text) > 1 && MayPaste is { } ask && !await ask(text, bracketed)) return;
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

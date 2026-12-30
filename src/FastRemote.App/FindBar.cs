using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FastRemote.Terminal;

namespace FastRemote.App;

/// <summary>
/// The search through a terminal, over a corner of it so that its size in characters stays: programs are disturbed by a
/// resize. The search itself runs on a thread of its own, and again after new output while the bar is open.
/// </summary>
internal sealed class FindBar : Border
{
    private const string UpIcon = "M6,12 L10,7.5 L14,12";

    private readonly TerminalView _view;
    private readonly TextBox _query = new() { Width = 220, PlaceholderText = "在輸出中尋找", MaxLength = Find.LongestQuery, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _count = Look.Text("", Look.Quiet, 12);
    private readonly DispatcherTimer _again;
    private CancellationTokenSource? _stop;
    private Task? _running;
    private volatile bool _isStale;
    private IReadOnlyList<FindMatch> _matches = [];
    private FindMatch? _current;
    private bool _more;
    private bool _resizing;
    // The query that the matches are for.
    private string _found = "";

    public FindBar(TerminalView view, Action close)
    {
        _view = view;
        MarkedCopy.Watch(_query);
        (Background, BorderBrush, BorderThickness, CornerRadius, Padding, Margin) = (Look.Card, Look.Line, new Thickness(1), new CornerRadius(8), new Thickness(6), new Thickness(8));
        (HorizontalAlignment, VerticalAlignment, IsVisible) = (HorizontalAlignment.Right, VerticalAlignment.Top, false);
        _count.MinWidth = 92;
        _count.TextAlignment = TextAlignment.Center;
        var older = Button(UpIcon, "上一個，較舊（Enter、F3）", () => Step(-1));
        var newer = Button(Look.DownIcon, "下一個，較新（Shift+Enter、Shift+F3）", () => Step(1));
        var shut = Button(Look.CloseIcon, "關閉尋找（Esc）", close);
        Child = Look.Row(4, _query, _count, older, newer, shut);
        Avalonia.Automation.AutomationProperties.SetName(_query, "在輸出中尋找");
        _query.TextChanged += (_, _) => { if (IsVisible) Start(); };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            if (e.Key == Key.Escape) close();
            else if (e.Key is Key.Enter or Key.F3 && (e.KeyModifiers & ~KeyModifiers.Shift) == 0) Step(shift ? 1 : -1);
            // Away from the box is the terminal, and what is typed next would go to the server.
            else if (e.Key != Key.Tab) return;
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        _again = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) =>
        {
            if (_isStale && _running is not { IsCompleted: false }) Start();
        });
        _again.Stop();
        _view.SizeInTextChanged += Resized;
    }

    private void Resized()
    {
        if (!IsVisible) return;
        // A narrower screen can lose text without receiving any output. Do not show or step through
        // matches of the old screen while the timer waits for the resize to settle.
        _stop?.Cancel();
        // Keep the query and position only as a starting point for Take, also across several resizes.
        (_matches, _more, _resizing) = ([], false, true);
        _count.Text = Find.Clean(_query.Text ?? "").Length == 0 ? "" : "尋找中…";
        _view.Mark([], null);
        Stale();
    }

    private static Button Button(string icon, string name, Action click)
    {
        var button = Look.IconButton(icon, name, click);
        button.Focusable = false;
        return button;
    }

    /// <param name="query">What to look for, or null to keep what was looked for last.</param>
    public void Open(string? query)
    {
        var was = IsVisible;
        IsVisible = true;
        _again.Start();
        var next = query ?? _query.Text ?? "";
        if (next != (_query.Text ?? "")) _query.Text = next;
        // A change of the text has started the search, when the bar was open already.
        else if (!was) Start();
        FocusBox();
    }

    public void FocusBox()
    {
        _query.Focus();
        _query.SelectAll();
    }

    public void Close()
    {
        IsVisible = false;
        _again.Stop();
        _stop?.Cancel();
        _resizing = false;
        (_matches, _current, _found, _more) = ([], null, "", false);
        _count.Text = "";
        _view.Mark([], null);
    }

    /// <summary>There is new text. Can be called from any thread.</summary>
    public void Stale() => _isStale = true;

    private void Start()
    {
        _stop?.Cancel();
        _isStale = false;
        var query = Find.Clean(_query.Text ?? "");
        if (query != _found) (_matches, _current, _more) = ([], null, false);
        if (query.Length == 0)
        {
            _resizing = false;
            _found = "";
            _count.Text = "";
            _view.Mark([], null);
            return;
        }
        var stop = (_stop = new CancellationTokenSource()).Token;
        var view = _view;
        _running = Task.Run(() =>
        {
            var find = new Find(query);
            bool more;
            do
            {
                if (stop.IsCancellationRequested) return;
                using (view.Behind()) more = find.Read(view.Text);
                find.Look();
                // The output waits for the screen too.
                Thread.Yield();
            }
            while (more);
            var (matches, left) = (find.Matches, find.More);
            Dispatcher.UIThread.Post(() => { if (!stop.IsCancellationRequested) Take(query, matches, left); });
        }, CancellationToken.None);
    }

    private void Take(string query, IReadOnlyList<FindMatch> matches, bool more)
    {
        _resizing = false;
        var isNew = query != _found;
        (_found, _matches, _more) = (query, matches, more);
        // The one that the person is at stays, or the one before it. A new search starts at the newest.
        _current = isNew || _current is not { } was ? Last(_ => true) : Last(m => (m.Row, m.Column).CompareTo((was.Row, was.Column)) <= 0) ?? Last(_ => true);
        Show(reveal: isNew);

        FindMatch? Last(Func<FindMatch, bool> fits)
        {
            for (var i = matches.Count - 1; i >= 0; i--)
                if (fits(matches[i])) return matches[i];
            return null;
        }
    }

    /// <summary>Goes to the match before (-1) or after (1), and around at the ends.</summary>
    public void Step(int by)
    {
        if (_resizing) return;
        Drop();
        if (_matches.Count > 0)
        {
            var at = IndexOfCurrent();
            _current = _matches[at < 0 ? _matches.Count - 1 : (at + by + _matches.Count) % _matches.Count];
        }
        Show(reveal: true);
    }

    // Lines that are gone have no matches any more.
    private void Drop()
    {
        long gone;
        using (_view.Enter()) gone = _view.Text.Gone;
        if (_matches.Count > 0 && _matches[0].Row < gone) _matches = [.. _matches.Where(m => m.Row >= gone)];
    }

    private int IndexOfCurrent()
    {
        for (var i = 0; i < _matches.Count; i++)
            if (_matches[i] == _current) return i;
        return -1;
    }

    private void Show(bool reveal)
    {
        Drop();
        var at = IndexOfCurrent();
        if (at < 0) _current = _matches.Count > 0 ? _matches[at = _matches.Count - 1] : null;
        // None so far is not none, when the search for this word has not come back.
        var none = Find.Clean(_query.Text ?? "") is { Length: > 0 } query && query != _found ? "尋找中…" : "找不到";
        _count.Text = _matches.Count == 0 ? none : $"{at + 1} / {_matches.Count}{(_more ? "+" : "")}";
        _view.Mark(_matches, _current);
        if (!reveal || _current is not { } current) return;
        _view.Reveal(current);
        // Out of the way of what it found. It can be at the top, where there is nothing above to scroll to.
        var area = _view.AreaOf(current);
        var (width, height) = (Math.Max(Bounds.Width, 400) + 16, Math.Max(Bounds.Height, 46) + 12);
        VerticalAlignment = area.Y < height && area.Right > _view.Bounds.Width - width ? VerticalAlignment.Bottom : VerticalAlignment.Top;
    }

#if FASTREMOTE_CHECKS
    /// <summary>For the self-test.</summary>
    public string Counted => _count.Text ?? "";
    public bool IsSearching => _running is { IsCompleted: false };
    public TextBox Box => _query;
#endif
}

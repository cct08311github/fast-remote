using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>What the line of a place says. The panel knows no more of a host than this.</summary>
internal readonly record struct PaneLine(Place Place, string Name, string User, bool IsFiles, bool IsWaiting);

/// <summary>
/// The contents of the tabs of the main window, one of them over the whole area or two or four beside each other. A content
/// stays a child of this panel whatever the layout, because a remote desktop is a window inside it and would be lost. The
/// frames, lines and texts of the split are made once and lie under the contents: a native window covers all in its area.
/// </summary>
internal sealed class PanesPanel : Panel
{
    private const double Border = 2, LineHeight = 24;

    private readonly PlaceChrome[] _chrome;
    private readonly Border _upright = Divider(StandardCursorType.SizeWestEast), _level = Divider(StandardCursorType.SizeNorthSouth);
    private PaneLayout _layout;
    private Tab?[] _places = [null];
    private IReadOnlyList<Tab> _tabs = [];
    private int _front;
    private double _across = 0.5, _down = 0.5;
    // The line that is being dragged, the pointer that drags it, and the tabs that were told to keep their size.
    private (Border Line, IPointer Pointer)? _drag;
    private Tab[] _held = [];
    // The pointer whose press chose a place, until it is released.
    private IPointer? _swallowed;

    public PanesPanel()
    {
        Background = Look.Panel;
        _chrome = [.. Enumerable.Range(0, 4).Select(_ => new PlaceChrome(this))];
        foreach (var chrome in _chrome) Children.Add(chrome.Frame);
        foreach (var line in (Border[])[_upright, _level])
        {
            Children.Add(line);
            line.PointerPressed += StartDrag;
            line.PointerMoved += Drag;
            line.PointerReleased += (_, _) => EndDrag(byPointer: true);
            line.PointerCaptureLost += (_, _) => EndDrag(byPointer: true);
        }

        // S4: the press that chooses a place is used up here, before anything in the content sees it, and so is its release.
        // The capture keeps both, and whatever comes between them, away from the content.
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (TabBehindFront(e.Source) is not { } tab) return;
            e.Handled = true;
            _swallowed = e.Pointer;
            e.Pointer.Capture(this);
            Chosen?.Invoke(tab);
        }, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (e.Pointer != _swallowed) return;
            e.Handled = true;
            _swallowed = null;
            e.Pointer.Capture(null);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        PointerCaptureLost += (_, e) => { if (e.Pointer == _swallowed) _swallowed = null; };
        // S3: a tab beside the one in front can be seen, so Focus() in it would work. It is refused here, whoever asks.
        AddHandler(GettingFocusEvent, (_, e) => { if (TabBehindFront(e.NewFocusedElement) is not null) e.TryCancel(); });
    }

    /// <summary>A press in the content of a tab that is not in front.</summary>
    public event Action<Tab>? Chosen;
    /// <summary>A press on the line of a place.</summary>
    public event Action<Tab>? Headed;
    public event Action<Tab>? CloseAsked;
    /// <summary>The person has finished moving a line between the places.</summary>
    public event Action? Adjusted;

    public void Add(Control content) => Children.Add(content);

    public void Remove(Control content)
    {
        EndDrag(byPointer: false);
        content.ClearValue(KeyboardNavigation.TabNavigationProperty);
        Children.Remove(content);
    }

    public bool Has(Control content) => Children.Contains(content);

    /// <param name="layout">One in full screen, whatever the split is.</param>
    /// <param name="places">The tabs in the places, as many as the layout has.</param>
    /// <param name="front">The place in front.</param>
    /// <param name="isFrontCurrent">False while the tab in front of the program is in a window of its own.</param>
    /// <param name="tabs">All tabs of the main window.</param>
    /// <param name="say">What the line of a place says about a tab.</param>
    public void Show(PaneLayout layout, IReadOnlyList<Tab?> places, int front, bool isFrontCurrent, IReadOnlyList<Tab> tabs, Func<Tab, PaneLine> say)
    {
        var isMoved = layout != _layout || front != _front || !places.SequenceEqual(_places);
        if (layout != _layout) EndDrag(byPointer: false);
        (_layout, _front, _places, _tabs) = (layout, front, [.. places], tabs);
        var inFront = _places[_front];
        foreach (var tab in tabs)
        {
            var isShown = _places.Contains(tab);
            if (tab.Content.IsVisible != isShown) tab.Content.IsVisible = isShown;
            if (tab == inFront) tab.Content.ClearValue(KeyboardNavigation.TabNavigationProperty);
            else KeyboardNavigation.SetTabNavigation(tab.Content, KeyboardNavigationMode.None);
        }

        var isSplit = layout != PaneLayout.One;
        for (var i = 0; i < _chrome.Length; i++)
        {
            var isThere = isSplit && i < _places.Length;
            _chrome[i].Frame.IsVisible = isThere;
            if (isThere) _chrome[i].Show(_places[i], _places[i] is { } tab ? say(tab) : default, i == _front && isFrontCurrent);
        }

        _upright.IsVisible = layout is PaneLayout.Columns or PaneLayout.Four;
        _level.IsVisible = layout is PaneLayout.Rows or PaneLayout.Four;
        if (isMoved) InvalidateMeasure();
    }

    private Tab? TabBehindFront(object? element)
    {
        for (var visual = element as Visual; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual.GetVisualParent() != this) continue;
            var tab = _tabs.FirstOrDefault(t => t.Content == visual);
            return tab == _places[_front] ? null : tab;
        }

        return null;
    }

    // Layout

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var (child, area) in Areas(availableSize)) child.Measure(area.Size);
        return default;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var (child, area) in Areas(finalSize)) child.Arrange(area);
        return finalSize;
    }

    private IEnumerable<(Control Child, Rect Area)> Areas(Size size)
    {
        var all = new Rect(size);
        var boxes = _layout == PaneLayout.One ? [] : PaneAreas.Places(_layout, size.Width, size.Height, _across, _down);
        var (upright, level) = PaneAreas.Lines(_layout, size.Width, size.Height, _across, _down);
        foreach (var child in Children)
        {
            var area = all;
            if (child == _upright) area = upright is { } u ? AreaOf(u) : default;
            else if (child == _level) area = level is { } l ? AreaOf(l) : default;
            else if (Array.FindIndex(_chrome, c => c.Frame == child) is >= 0 and var frame) area = frame < boxes.Count ? AreaOf(boxes[frame]) : default;
            else if (_layout != PaneLayout.One && Array.FindIndex(_places, t => t?.Content == child) is >= 0 and var place)
            {
                var box = boxes[place];
                area = new Rect(box.Left + Border, box.Top + Border + LineHeight,
                    Math.Max(0, box.Width - 2 * Border), Math.Max(0, box.Height - 2 * Border - LineHeight));
            }

            yield return (child, area);
        }

        static Rect AreaOf(PaneAreas.PaneBox box) => new(box.Left, box.Top, box.Width, box.Height);
    }

    // The lines between the places

    private static Border Divider(StandardCursorType cursor)
    {
        var line = new Border { Background = Look.Frame, Cursor = new Cursor(cursor), IsVisible = false };
        line.PointerEntered += (_, _) => line.Background = Look.Line;
        line.PointerExited += (_, _) => line.Background = Look.Frame;
        return line;
    }

    private void StartDrag(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border line || !e.GetCurrentPoint(line).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        EndDrag(byPointer: false);
        if (e.ClickCount == 2)
        {
            if (line == _upright) _across = 0.5;
            else _down = 0.5;
            InvalidateMeasure();
            Adjusted?.Invoke();
            return;
        }

        // A remote desktop is resized once, when the drag ends.
        _held = [.. _tabs];
        foreach (var tab in _held) tab.HoldSize(true);
        _drag = (line, e.Pointer);
        e.Pointer.Capture(line);
    }

    private void Drag(object? sender, PointerEventArgs e)
    {
        if (_drag is not { } drag || drag.Line != sender) return;
        var at = e.GetPosition(this);
        if (drag.Line == _upright) _across = PaneAreas.Share(PaneAreas.ShareAt(at.X, Bounds.Width), Bounds.Width, PaneAreas.LeastWidth);
        else _down = PaneAreas.Share(PaneAreas.ShareAt(at.Y, Bounds.Height), Bounds.Height, PaneAreas.LeastHeight);
        InvalidateMeasure();
    }

    /// <param name="byPointer">Ended by the pointer, so the person is done. Not when the layout or the tabs changed under the drag.</param>
    private void EndDrag(bool byPointer)
    {
        if (_drag is not { } drag) return;
        // First, so that the loss of the capture that follows finds nothing to end.
        _drag = null;
        drag.Pointer.Capture(null);
        // With the new sizes in place, so that each remote desktop takes its own once.
        UpdateLayout();
        foreach (var tab in _held) tab.HoldSize(false);
        _held = [];
        if (byPointer) Adjusted?.Invoke();
    }

    // The frame and the line of one place

    /// <summary>Made once, and only what differs is changed: a button that is made anew under the pointer loses the click.</summary>
    private sealed class PlaceChrome
    {
        private readonly Border _square = Look.Square(Place.None), _head, _tag;
        private readonly TextBlock _word = Look.Text("", size: 12, weight: FontWeight.SemiBold), _files = Look.Text("檔案", Look.Quiet, 11),
            _asks = Look.Text("需要回答", Look.Danger, 11, FontWeight.SemiBold), _name = Look.Text(""), _user = Look.Text("", Look.Quiet, 12),
            _empty = Look.Paragraph("開啟另一台主機，就會放在這裡", Look.Quiet);
        private readonly Button _close;
        private Tab? _tab, _pressed;

        public PlaceChrome(PanesPanel panel)
        {
            _close = Look.IconButton(Look.CloseIcon, "關閉", () =>
            {
                var tab = _pressed ?? _tab;
                _pressed = null;
                if (tab is not null) panel.CloseAsked?.Invoke(tab);
            });
            (_close.Height, _close.MinHeight, _close.Padding, _close.Focusable, _close.VerticalAlignment) = (20, 0, new Thickness(3, 0), false, VerticalAlignment.Center);
            // The place can get another tab between the press and the release. The one that was there at the press is meant.
            _close.AddHandler(PointerPressedEvent, (_, _) => _pressed = _tab, RoutingStrategies.Tunnel, handledEventsToo: true);
            // A press can end without a click, and a later click without a pointer must not mean the tab of that press. The button
            // raises its click before these two are heard here.
            _close.AddHandler(PointerReleasedEvent, (_, _) => _pressed = null, RoutingStrategies.Bubble, handledEventsToo: true);
            _close.PointerCaptureLost += (_, _) => _pressed = null;
            var tag = Look.Text("使用中", Brushes.White, 11);
            _tag = new Border { Background = Look.Focus, CornerRadius = new CornerRadius(3), Padding = new Thickness(4, 0), Margin = new Thickness(4, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center, Child = tag };
            _square.Margin = _word.Margin = _files.Margin = _asks.Margin = _name.Margin = new Thickness(0, 0, 5, 0);

            // The order is that of the room: what is docked first keeps it, then the name, then the user.
            var line = new DockPanel();
            foreach (var (control, dock) in new (Control, Dock)[] { (_close, Dock.Right), (_tag, Dock.Right), (_square, Dock.Left), (_word, Dock.Left), (_files, Dock.Left), (_asks, Dock.Left), (_name, Dock.Left) })
            {
                DockPanel.SetDock(control, dock);
                line.Children.Add(control);
            }

            line.Children.Add(_user);
            _head = new Border { Height = LineHeight, Padding = new Thickness(6, 0, 2, 0), Child = line };
            _head.PointerPressed += (_, e) =>
            {
                if (_tab is not { } tab) return;
                var button = e.GetCurrentPoint(_head).Properties;
                if (button.IsMiddleButtonPressed) panel.CloseAsked?.Invoke(tab);
                else if (button.IsLeftButtonPressed) panel.Headed?.Invoke(tab);
            };
            (_empty.TextAlignment, _empty.HorizontalAlignment, _empty.VerticalAlignment, _empty.Margin) = (TextAlignment.Center, HorizontalAlignment.Center, VerticalAlignment.Center, new Thickness(12));
            DockPanel.SetDock(_head, Dock.Top);
            Frame = new Border { BorderThickness = new Thickness(PanesPanel.Border), BorderBrush = Look.Line, Background = Look.Panel, IsVisible = false, Child = new DockPanel { Children = { _head, _empty } } };
        }

        public Border Frame { get; }

        public void Show(Tab? tab, PaneLine says, bool isCurrent)
        {
            _tab = tab;
            var has = tab is not null;
            _empty.IsVisible = !has;
            _square.IsVisible = _name.IsVisible = _user.IsVisible = _close.IsVisible = has;
            _word.IsVisible = has && says.Place != Place.None;
            _files.IsVisible = says.IsFiles;
            _asks.IsVisible = says.IsWaiting;
            _tag.IsVisible = isCurrent;
            Set(_square, Look.Of(says.Place));
            var word = says.Place == Place.None ? "" : Look.Name(says.Place);
            if (_word.Text != word) (_word.Text, _word.Foreground) = (word, Look.Of(says.Place));
            if (_name.Text != (says.Name ?? "")) _name.Text = says.Name ?? "";
            if (_user.Text != (says.User ?? "")) _user.Text = says.User ?? "";
            var (weight, ink) = isCurrent ? (FontWeight.SemiBold, Look.Ink) : (FontWeight.Normal, Look.Quiet);
            if (_name.FontWeight != weight) _name.FontWeight = weight;
            if (_name.Foreground != ink) _name.Foreground = ink;
            var edge = isCurrent ? Look.Focus : Look.Line;
            if (Frame.BorderBrush != edge) Frame.BorderBrush = edge;
            Set(_head, isCurrent ? Look.Selected : Look.Frame);
            var tip = $"關閉 {says.Name}";
            if (ToolTip.GetTip(_close) as string == tip) return;
            ToolTip.SetTip(_close, tip);
            Avalonia.Automation.AutomationProperties.SetName(_close, tip);
        }

        private static void Set(Border border, IBrush brush)
        {
            if (border.Background != brush) border.Background = brush;
        }
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>
/// Several tabs of the main window side by side. <see cref="Panes{T}"/> says who is where. What is typed still goes only to
/// <see cref="Current"/>: the others are closed to input as tabs that are not seen are.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>Tells the panel everything. In full screen only the tab in front is shown, and the split stays as it is.</summary>
    private void ShowPanes()
    {
        var isFull = FullScreen != FullScreenMode.Off;
        _contents.Show(isFull ? PaneLayout.One : _panes.Layout, isFull ? [_shown] : _panes.Places, isFull ? 0 : _panes.Front,
            _shown is not null && Current == _shown, [.. _tabs.Where(tab => !IsApart(tab))], LineOf);
    }

    internal PaneLine LineOf(Tab tab)
    {
        var user = tab.SignedInUser;
        if (user is null && tab.Host.Protocol == Protocol.Ssh)
        {
            var listed = Book.Now.Hosts.FirstOrDefault(h => h.Id == tab.Host.Id);
            user = tab.Typed ?? (tab.Another || listed is null ? null : Book.Now.AccountOf(listed)?.User);
        }
        return new(PlaceOf(tab), tab.Host.Name, user ?? (tab.Another ? "其他帳號" : ""), tab.IsFiles, tab.IsWaitingForAnswer);
    }

    /// <summary>A press in a place that is not in front. It chooses the tab there, as a press on its head does.</summary>
    public void ChoosePlace(Tab tab)
    {
        if (FullScreen != FullScreenMode.Off || _panes.PlaceOf(tab) < 0 || tab == _shown && tab == Current) return;
        Select(tab);
    }

    /// <summary>The layout that the person chose, when the window is large enough for it.</summary>
    public void Arrange(PaneLayout layout)
    {
        if (!Fits(layout)) return;
        _panes.Arrange(layout);
        ShowPanes();
        if (_shown is { } tab) Select(tab);
    }

    public void PutBeside(Tab tab, PaneSide side)
    {
        if (!_tabs.Contains(tab) || IsApart(tab) || !_panes.MaySplit || !Fits(_panes.LayoutFor(side))) return;
        _panes.Put(tab, side);
        Select(tab);
    }

    private bool Fits(PaneLayout layout) => PaneAreas.Fits(layout, _contents.Bounds.Width, _contents.Bounds.Height);

    private bool IsTooSmall() => _panes.IsSplit && FullScreen == FullScreenMode.Off && WindowState != WindowState.Minimized
        && _contents.Bounds is { Width: > 0, Height: > 0 } && !Fits(_panes.Layout);

    private void GoBackToOne()
    {
        // It can have its size again by now.
        if (!IsTooSmall()) return;
        _panes.Arrange(PaneLayout.One);
        ShowTabs();
    }

    /// <summary>After the person has pressed on the frame of the split, which takes the keyboard from a connection.</summary>
    private void GiveKeyboardBack()
    {
        if (Current == _shown && Current is { State: TabState.Connected } tab && FrontIsActive && !_search.IsVisible) tab.TakeKeyboard();
    }

    private void CloseFromPlace(Tab tab)
    {
        var isOther = tab != Current;
        Close(tab);
        // Closing another place leaves the keyboard where it was.
        if (isOther && !_tabs.Contains(tab)) GiveKeyboardBack();
    }

    /// <summary>Whether Ctrl+Shift and an arrow go to another place. Not out of a text box, where they select words.</summary>
    private bool IsAmongPlaces(object? frame)
    {
        if (!ReferenceEquals(frame, this) || !_panes.IsSplit || FullScreen != FullScreenMode.Off) return false;
        var focused = FocusManager?.GetFocusedElement();
        return focused is null || focused == this || focused is not TextBox && focused is Visual visual && _contents.IsVisualAncestorOf(visual);
    }

    private Button MakeSplitButton()
    {
        var button = Look.Button("分割", () => { }, "quiet");
        (button.Height, button.Focusable, button.IsVisible, button.VerticalAlignment) = (26, false, false, VerticalAlignment.Center);
        ToolTip.SetTip(button, "同時看多台");
        var menu = new MenuFlyout();
        foreach (var (name, layout) in new[] { ("單一", PaneLayout.One), ("左右", PaneLayout.Columns), ("上下", PaneLayout.Rows), ("四格", PaneLayout.Four) })
        {
            var item = new MenuItem { Header = name, ToggleType = MenuItemToggleType.Radio, GroupName = "split" };
            item.Click += (_, _) => Dispatcher.UIThread.Post(() => Arrange(layout), DispatcherPriority.Background);
            menu.Opening += (_, _) =>
            {
                var fits = Fits(layout);
                (item.IsChecked, item.IsEnabled, item.Header) = (layout == _panes.Layout, fits, fits ? name : $"{name}（視窗太小）");
            };
            menu.Items.Add(item);
        }

        button.Flyout = menu;
        return button;
    }
}

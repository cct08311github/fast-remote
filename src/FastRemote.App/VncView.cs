using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>The visible desktop. Input goes only to the selected view with permission from the frame.</summary>
internal sealed class VncView : Control
{
    private readonly Func<bool> _active;
    private readonly Action _returnHere, _blocked;
    private readonly Dictionary<Key, uint> _held = [];
    private WriteableBitmap? _image;
    private VncInput? _input;
    private bool _allowed;
    private byte _buttons;
    private int _x, _y;
    private double _wheel;
    private IPointer? _drag;

    public VncView(Func<bool> active, Action returnHere, Action blocked)
    {
        (_active, _returnHere, _blocked) = (active, returnHere, blocked);
        Focusable = true;
        ClipToBounds = true;
        Avalonia.Automation.AutomationProperties.SetName(this, "VNC 桌面");
    }

    public void Begin(VncInput input)
    {
        Clear();
        _input = input;
    }

    public void Allow(bool allowed)
    {
        _allowed = allowed;
        if (!allowed) Release();
    }

    public void Clear()
    {
        Release();
        _input = null;
        _image?.Dispose();
        _image = null;
        InvalidateVisual();
    }

    // The frame belongs to the reader. It waits for this copy before updating its buffer again.
    public void Present(VncFrame frame)
    {
        var size = new PixelSize(frame.Width, frame.Height);
        if (_image?.PixelSize != size)
        {
            Release();
            _image?.Dispose();
            _image = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        }
        using (var target = _image.Lock())
        {
            var stride = frame.Width * 4;
            if (target.Size != size || target.RowBytes < stride || !MemoryMarshal.TryGetArray(frame.Pixels, out var data))
                throw new InvalidDataException("Unexpected desktop format.");
            if (target.RowBytes == stride)
                Marshal.Copy(data.Array!, data.Offset, target.Address, data.Count);
            else
                for (var row = 0; row < size.Height; row++)
                    Marshal.Copy(data.Array!, data.Offset + stride * row, target.Address + target.RowBytes * row, stride);
        }
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Look.Desk, new Rect(Bounds.Size));
        if (_image is not { } image || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var scale = Math.Min(Bounds.Width / image.Size.Width, Bounds.Height / image.Size.Height);
        var width = image.Size.Width * scale;
        var height = image.Size.Height * scale;
        context.DrawImage(image, new Rect((Bounds.Width - width) / 2, (Bounds.Height - height) / 2, width, height));
    }

    private bool CanSend => _input is not null && _image is not null && _allowed && IsEffectivelyVisible && IsFocused && _active();

    private void Release()
    {
        var ok = true;
        if (_input is { } input)
        {
            if (_buttons != 0 && _image is { } image) ok = input.Pointer(0, _x, _y, image.PixelSize.Width, image.PixelSize.Height);
            foreach (var key in _held.Values.Reverse()) ok &= input.Key(key, false);
        }
        _held.Clear();
        _buttons = 0;
        _wheel = 0;
        var drag = _drag;
        _drag = null;
        if (drag?.Captured == this) drag.Capture(null);
        if (!ok) _blocked();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        Release();
        base.OnLostFocus(e);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        if (e.Pointer == _drag) Release();
        base.OnPointerCaptureLost(e);
    }

    private bool At(Point at)
    {
        if (!CanSend || _image is not { } image || VncFrame.At(image.PixelSize.Width, image.PixelSize.Height,
            Bounds.Width, Bounds.Height, at.X, at.Y, _buttons != 0) is not { } xy) return false;
        (_x, _y) = xy;
        return true;
    }

    private void PointTo(byte mask)
    {
        if (_input is { } input && _image is { } image && !input.Pointer(mask, _x, _y, image.PixelSize.Width, image.PixelSize.Height)) _blocked();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.Handled || !_active() || _input is null || _drag is not null && _drag != e.Pointer) return;
        _returnHere();
        Focus();
        var p = e.GetCurrentPoint(this);
        if (!At(p.Position)) return;
        var button = p.Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.LeftButtonPressed => 1, PointerUpdateKind.MiddleButtonPressed => 2,
            PointerUpdateKind.RightButtonPressed => 4, _ => 0,
        };
        if (button == 0) return;
        e.Handled = true;
        _drag = e.Pointer;
        e.Pointer.Capture(this);
        _buttons |= (byte)button;
        PointTo(_buttons);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if ((_drag is null || _drag == e.Pointer) && At(e.GetPosition(this))) PointTo(_buttons);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag != e.Pointer) return;
        e.Handled = true;
        var p = e.GetCurrentPoint(this);
        if (!At(p.Position)) { Release(); return; }
        _buttons &= (byte)((p.Properties.IsLeftButtonPressed ? 1 : 0) | (p.Properties.IsMiddleButtonPressed ? 2 : 0) | (p.Properties.IsRightButtonPressed ? 4 : 0));
        PointTo(_buttons);
        if (_buttons == 0)
        {
            _drag = null;
            e.Pointer.Capture(null);
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (e.Handled || !At(e.GetPosition(this))) return;
        e.Handled = true;
        _wheel += e.Delta.Y;
        var count = Math.Clamp((int)_wheel, -12, 12);
        _wheel -= Math.Truncate(_wheel);
        for (var i = 0; i < Math.Abs(count); i++)
        {
            PointTo((byte)(_buttons | (count > 0 ? 8 : 16)));
            PointTo(_buttons);
        }
    }

    // X11 keysyms used by RFB. A shifted Tab is still a Tab. Keep the symbol through the key-up.
    internal static uint Special(Key key) => key switch
    {
        Key.Back => 0xff08, Key.Tab => 0xff09, Key.Enter => 0xff0d, Key.Escape => 0xff1b, Key.Delete => 0xffff,
        Key.Home => 0xff50, Key.Left => 0xff51, Key.Up => 0xff52, Key.Right => 0xff53, Key.Down => 0xff54,
        Key.PageUp => 0xff55, Key.PageDown => 0xff56, Key.End => 0xff57, Key.Insert => 0xff63,
        Key.Pause => 0xff13, Key.Scroll => 0xff14, Key.PrintScreen => 0xff61, Key.Apps => 0xff67,
        Key.LeftShift => 0xffe1, Key.RightShift => 0xffe2, Key.LeftCtrl => 0xffe3, Key.RightCtrl => 0xffe4,
        Key.LeftAlt => 0xffe9, Key.RightAlt => 0xffea, Key.LWin => 0xffeb, Key.RWin => 0xffec,
        >= Key.F1 and <= Key.F24 => 0xffbe + (uint)(key - Key.F1),
        _ => 0,
    };

    internal static uint Character(Rune value) => Rune.IsControl(value) ? 0 : (uint)(value.Value <= 255 ? value.Value : 0x01000000 | value.Value);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || !CanSend) return;
        if (!_held.TryGetValue(e.Key, out var symbol))
        {
            symbol = Special(e.Key);
            var shortcut = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0;
            if (symbol == 0 && shortcut)
            {
                if (e.KeySymbol is { Length: > 0 } text && Rune.TryGetRuneAt(text, 0, out var rune)) symbol = Character(rune);
                if (symbol == 0) symbol = e.Key switch
                {
                    >= Key.A and <= Key.Z => (uint)('a' + (e.Key - Key.A)),
                    >= Key.D0 and <= Key.D9 => (uint)('0' + (e.Key - Key.D0)),
                    Key.Space => 32, _ => 0,
                };
            }
            // Let the local keyboard layout produce ordinary text, including composed characters.
            if (symbol == 0) return;
            _held[e.Key] = symbol;
        }
        e.Handled = true;
        if (!_input!.Key(symbol, true)) _blocked();
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (!_held.Remove(e.Key, out var symbol)) return;
        e.Handled = true;
        if (_input is { } input && !input.Key(symbol, false)) _blocked();
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (e.Handled || !CanSend || e.Text is not { Length: > 0 } text) return;
        e.Handled = true;
        foreach (var rune in text.EnumerateRunes())
        {
            var symbol = Character(rune);
            if (symbol == 0) continue;
            if (!_input!.Key(symbol, true) || !_input.Key(symbol, false)) { _blocked(); return; }
        }
    }
}

using System.Threading.Channels;

namespace FastRemote.Core;

/// <summary>One view writes, one worker sends in order. A reconnect gets its own queue.</summary>
public sealed class VncInput
{
    private sealed class Message(uint key = 0, bool down = false, byte buttons = 0, string? text = null)
    {
        public readonly uint Key = key;
        public readonly bool Down = down;
        public readonly byte Buttons = buttons;
        public readonly string? Text = text;
        public int X, Y, Width, Height;
    }

    private readonly Channel<Message> _queue = Channel.CreateBounded<Message>(new BoundedChannelOptions(256)
    {
        SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait,
    });

    private readonly Lock _lock = new();
    private Message? _motion;
    private byte _buttons;
    private int _textWaiting;

    // A full queue must end the session rather than lose a key-up or a mouse button.
    public bool Key(uint symbol, bool down)
    {
        if (symbol == 0) return false;
        lock (_lock) _motion = null;
        return _queue.Writer.TryWrite(new Message(key: symbol, down: down));
    }

    public bool Pointer(byte buttons, int x, int y, int width, int height)
    {
        if (x < 0 || y < 0 || x >= width || y >= height) return false;
        lock (_lock)
        {
            if (buttons == _buttons && _motion is not null && width == _motion.Width && height == _motion.Height)
            {
                (_motion.X, _motion.Y) = (x, y);
                return true;
            }
            var item = new Message(buttons: buttons) { X = x, Y = y, Width = width, Height = height };
            _motion = buttons == _buttons ? item : null;
            _buttons = buttons;
            return _queue.Writer.TryWrite(item);
        }
    }

    public bool Text(string text)
    {
        if (!VncSession.CanShare(text) || Interlocked.Exchange(ref _textWaiting, 1) != 0) return false;
        lock (_lock) _motion = null;
        if (_queue.Writer.TryWrite(new Message(text: text))) return true;
        Volatile.Write(ref _textWaiting, 0);
        return false;
    }

    public async Task Send(VncSession session, Func<bool> sharing, CancellationToken stop)
    {
        byte sentButtons = 0;
        while (await _queue.Reader.WaitToReadAsync(stop).ConfigureAwait(false))
        {
            if (!_queue.Reader.TryRead(out var item)) continue;
            stop.ThrowIfCancellationRequested();
            if (item.Key != 0)
            {
                await session.Key(item.Key, item.Down, stop).ConfigureAwait(false);
            }
            else if (item.Text is not null)
            {
                try
                {
                    if (sharing()) await session.SendText(item.Text, stop, sharing).ConfigureAwait(false);
                }
                finally { Volatile.Write(ref _textWaiting, 0); }
            }
            else
            {
                lock (_lock) if (_motion == item) _motion = null;
                sentButtons = await session.SendPointer(item.Buttons, item.X, item.Y, item.Width, item.Height,
                    sentButtons, stop).ConfigureAwait(false);
            }
        }
    }
}

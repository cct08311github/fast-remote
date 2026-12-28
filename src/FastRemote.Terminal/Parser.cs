using System.Text;

namespace FastRemote.Terminal;

/// <summary>Takes the bytes of a server apart. They can stop anywhere, also in the middle of a character.</summary>
public sealed class Parser(Screen screen)
{
    private const int MostNumbers = 32, LargestNumber = 65535, LongestTitle = 256;
    private enum State { Text, Escape, EscapeBetween, Control, ControlIgnored, Words, WordsEscape }

    private readonly Decoder _decoder = new UTF8Encoding(false, false).GetDecoder();
    private readonly char[] _characters = new char[4096 + 4];
    private readonly int[] _numbers = new int[MostNumbers];
    private readonly StringBuilder _title = new();
    private State _state;
    private int _count;
    private bool _hasNumber, _isTitle, _titleStarted;
    private char _mark, _between, _high;

    public void Take(ReadOnlySpan<byte> bytes)
    {
        while (bytes.Length > 0)
        {
            var part = bytes[..Math.Min(bytes.Length, 4096)];
            bytes = bytes[part.Length..];
            var count = _decoder.GetChars(part, _characters, false);
            foreach (var c in _characters.AsSpan(0, count)) Take(c);
        }
    }

    private void Take(char c)
    {
        if (_state is State.Words or State.WordsEscape) { TakeWords(c); return; }
        // These work even in the middle of a sequence.
        switch (c)
        {
            case '\e': (_state, _between, _high) = (State.Escape, '\0', '\0'); return;
            case '\u0018' or '\u001A': _state = State.Text; return;
            case '\b': screen.Backspace(); return;
            case '\t': screen.Tab(); return;
            case '\n' or '\v' or '\f': screen.LineFeed(); return;
            case '\r': screen.CarriageReturn(); return;
            case '\u000E': screen.ShiftOut(true); return;
            case '\u000F': screen.ShiftOut(false); return;
            case < ' ' or '\u007F': return;
        }
        switch (_state)
        {
            case State.Text: TakeText(c); break;
            case State.Escape:
                switch (c)
                {
                    case '[':
                        (_state, _count, _hasNumber, _mark, _between) = (State.Control, 0, false, '\0', '\0');
                        _numbers[0] = 0;
                        break;
                    case ']' or 'P' or 'X' or '^' or '_':
                        (_state, _isTitle, _titleStarted) = (State.Words, c == ']', false);
                        _title.Clear();
                        break;
                    case >= ' ' and <= '/': (_between, _state) = (c, State.EscapeBetween); break;
                    default: _state = State.Text; screen.Escape('\0', c); break;
                }
                break;
            case State.EscapeBetween:
                if (c is >= ' ' and <= '/') break;
                _state = State.Text;
                screen.Escape(_between, c);
                break;
            case State.Control: TakeControl(c); break;
            case State.ControlIgnored: if (c is >= '@' and <= '~') _state = State.Text; break;
        }
    }

    private void TakeText(char c)
    {
        if (char.IsHighSurrogate(c)) { _high = c; return; }
        if (char.IsLowSurrogate(c))
        {
            if (_high != '\0') screen.Put(char.ConvertToUtf32(_high, c));
            _high = '\0';
            return;
        }
        _high = '\0';
        // The second set of control characters does nothing.
        if (c is < '\u0080' or > '\u009F') screen.Put(c);
    }

    private void TakeControl(char c)
    {
        switch (c)
        {
            case >= '0' and <= '9':
                _numbers[_count] = Math.Min(_numbers[_count] * 10 + (c - '0'), LargestNumber);
                _hasNumber = true;
                break;
            case ';' or ':':
                if (_count == MostNumbers - 1) { _state = State.ControlIgnored; break; }
                _numbers[++_count] = 0;
                _hasNumber = true;
                break;
            case >= '<' and <= '?':
                if (_hasNumber || _mark != '\0') _state = State.ControlIgnored;
                else _mark = c;
                break;
            case >= ' ' and <= '/': _between = c; break;
            case >= '@' and <= '~':
                _state = State.Text;
                screen.Control(_mark, _numbers.AsSpan(0, _hasNumber ? _count + 1 : 0), _between, c);
                break;
            default: _state = State.Text; break;
        }
    }

    /// <summary>Text for the terminal itself. Only a title is used. Requests for the clipboard and links end here.</summary>
    private void TakeWords(char c)
    {
        if (_state == State.WordsEscape)
        {
            _state = State.Text;
            if (c == '\\') { EndWords(); return; }
            Take('\e');
            Take(c);
            return;
        }
        switch (c)
        {
            case '\e': _state = State.WordsEscape; return;
            case '\a' or '\u009C': _state = State.Text; EndWords(); return;
            case '\u0018' or '\u001A': _state = State.Text; return;
        }
        if (_isTitle && _title.Length < LongestTitle) _title.Append(c);
        _titleStarted = true;
    }

    private void EndWords()
    {
        if (!_isTitle || !_titleStarted) return;
        var text = _title.ToString();
        if (text.StartsWith("0;", StringComparison.Ordinal) || text.StartsWith("2;", StringComparison.Ordinal))
            screen.SetTitle(new string([.. text[2..].Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)]));
    }
}

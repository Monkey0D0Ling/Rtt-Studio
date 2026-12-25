using System.Text;

namespace RttStudio.App.Services;

/// <summary>
/// Continuous terminal text with a small, chunk-safe ANSI parser. SGR colour codes, OSC
/// titles and cursor movement are stripped; clear-screen sequences clear the visible
/// buffer. Other control characters are shown as control pictures instead of breaking
/// the layout. The parser keeps its state between chunks, so a split escape sequence
/// is handled correctly.
/// </summary>
public sealed class TerminalTextBuffer
{
    private enum ParseState { Normal, Escape, Csi, Osc, OscEscape }

    private readonly StringBuilder _text = new();
    private readonly StringBuilder _csi = new();
    private ParseState _state = ParseState.Normal;

    public int Capacity { get; set; } = 160_000;
    public string Text => _text.ToString();

    public void Clear()
    {
        _text.Clear();
        _csi.Clear();
        _state = ParseState.Normal;
    }

    /// <summary>Feeds decoded text and returns true when the terminal screen was cleared.</summary>
    public bool Feed(string chunk)
    {
        var cleared = false;
        foreach (var c in chunk)
        {
            switch (_state)
            {
                case ParseState.Normal:
                    if (c == '\x1B') _state = ParseState.Escape;
                    else if (c == '\r') { /* CRLF is normalized to a single LF; lone CR is ignored */ }
                    else if (c == '\b')
                    {
                        if (_text.Length > 0 && _text[^1] != '\n') _text.Length--;
                    }
                    else if (c == '\t') _text.Append("    ");
                    else if (c == '\n') _text.Append('\n');
                    else if (c == '\0' || c == '\x7F') { }
                    else if (char.IsControl(c)) _text.Append((char)('\u2400' + c));
                    else _text.Append(c);
                    break;

                case ParseState.Escape:
                    if (c == '[') { _state = ParseState.Csi; _csi.Clear(); }
                    else if (c == ']') _state = ParseState.Osc;
                    else if (c == 'c') { _text.Clear(); cleared = true; _state = ParseState.Normal; }
                    else _state = c == '\x1B' ? ParseState.Escape : ParseState.Normal;
                    break;

                case ParseState.Csi:
                    if (c >= 0x40 && c <= 0x7E)
                    {
                        if (c == 'J' && (_csi.ToString().Contains('2') || _csi.ToString().Contains('3')))
                        {
                            _text.Clear();
                            cleared = true;
                        }
                        _state = ParseState.Normal;
                    }
                    else if (c == '\x1B') _state = ParseState.Escape;
                    else if (_csi.Length < 48) _csi.Append(c);
                    break;

                case ParseState.Osc:
                    if (c == '\a') _state = ParseState.Normal;
                    else if (c == '\x1B') _state = ParseState.OscEscape;
                    break;

                case ParseState.OscEscape:
                    if (c == '\\') _state = ParseState.Normal;
                    else if (c != '\x1B') _state = ParseState.Osc;
                    break;
            }
        }

        if (_text.Length > Capacity)
        {
            var remove = Math.Min(_text.Length - Capacity + 20_000, _text.Length);
            var cut = remove;
            var scan = remove;
            while (scan < _text.Length && scan < remove + 200 && _text[scan] != '\n') scan++;
            if (scan < _text.Length && scan < remove + 200) cut = scan + 1;
            if (cut > 0 && cut < _text.Length && char.IsHighSurrogate(_text[cut - 1])) cut--;
            _text.Remove(0, cut);
        }
        return cleared;
    }
}

using System.Text;

namespace RttStudio.Core.Parsing;

public static class HexCodec
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, false);
    // Run inside a helper so the provider is registered before the GBK encoding is created.
    private static readonly Encoding Gbk = CreateGbk();

    private static Encoding CreateGbk()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(936, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);
    }

    public static Encoding GetTextEncoding(bool useGbk) => useGbk ? Gbk : Utf8;

    public static bool TryParseHex(string? input, out byte[] bytes, out string error)
    {
        bytes = Array.Empty<byte>();
        error = "";
        if (string.IsNullOrWhiteSpace(input))
        {
            error = "请输入要发送的十六进制字节，例如 01 02 0A";
            return false;
        }

        var normalized = input.Replace(',', ' ').Replace(';', ' ').Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        var tokens = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var result = new List<byte>();
        foreach (var rawToken in tokens)
        {
            var token = rawToken.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? rawToken[2..] : rawToken;
            if (token.Length == 0 || token.Length % 2 != 0)
            {
                error = $"“{rawToken}”不是偶数位的十六进制字节";
                return false;
            }
            for (var i = 0; i < token.Length; i += 2)
            {
                if (!byte.TryParse(token.AsSpan(i, 2), System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture, out var b))
                {
                    error = $"“{rawToken}”包含非十六进制字符";
                    return false;
                }
                result.Add(b);
            }
        }
        if (result.Count == 0)
        {
            error = "请输入要发送的十六进制字节";
            return false;
        }
        bytes = result.ToArray();
        return true;
    }

    public static string FormatHex(ReadOnlySpan<byte> bytes, int maxBytes = int.MaxValue)
    {
        var count = Math.Min(bytes.Length, maxBytes);
        if (count == 0) return "";
        var sb = new StringBuilder(count * 3);
        for (var i = 0; i < count; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(bytes[i].ToString("X2"));
        }
        if (bytes.Length > count) sb.Append(" …");
        return sb.ToString();
    }

    /// <summary>
    /// Decode bytes for display. In text mode both UTF-8 and GBK remain visible as real text.
    /// Control bytes other than tab/newline are rendered with Unicode control pictures,
    /// so a message never breaks the layout as a terminal escape sequence.
    /// </summary>
    public static string RenderText(ReadOnlySpan<byte> bytes, bool useGbk, bool trimTrailingNewLines = true)
    {
        var encoding = useGbk ? Gbk : Utf8;
        var text = encoding.GetString(bytes);
        if (trimTrailingNewLines) text = text.TrimEnd('\r', '\n');
        if (text.Length == 0) return "";

        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            switch (c)
            {
                case '\n': sb.Append('\n'); break;
                case '\r': break;
                case '\t': sb.Append("    "); break;
                default:
                    if (char.IsControl(c)) sb.Append((char)('\u2400' + c));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    public static string RenderAscii(ReadOnlySpan<byte> bytes, bool trimTrailingNewLines = true)
    {
        // The UI calls the text view "ASCII". Non-ASCII bytes are shown as '.' just like
        // a classic hex/ASCII dump, which makes binary payloads unambiguous.
        var end = bytes.Length;
        if (trimTrailingNewLines)
        {
            while (end > 0 && bytes[end - 1] is (byte)'\r' or (byte)'\n') end--;
        }
        if (end == 0) return "";
        var sb = new StringBuilder(end);
        for (var i = 0; i < end; i++)
        {
            var b = bytes[i];
            switch (b)
            {
                case (byte)'\n': sb.Append('\n'); break;
                case (byte)'\r': break;
                case (byte)'\t': sb.Append("    "); break;
                default:
                    if (b >= 0x20 && b <= 0x7E) sb.Append((char)b);
                    else sb.Append('.');
                    break;
            }
        }
        return sb.ToString();
    }

    public static string RenderBinary(ReadOnlySpan<byte> bytes, string viewMode, bool useGbk)
    {
        // "ASCII" in the UI means the decoded text view (UTF-8 / GBK selectable).
        // HEX is the byte-level representation. Both are derived from the same raw bytes.
        return viewMode == MessageViewModes.Ascii
            ? RenderText(bytes, useGbk)
            : FormatHex(bytes);
    }
}

public static class MessageViewModes
{
    public const string Ascii = "ASCII";
    public const string Hex = "HEX";
}

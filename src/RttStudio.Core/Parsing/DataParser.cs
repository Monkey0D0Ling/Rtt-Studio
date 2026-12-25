using System.Globalization;
using System.Text.RegularExpressions;

namespace RttStudio.Core.Parsing;

public sealed record ParsedValue(string Key, double Value);

public sealed class ParsedFrame
{
    public required IReadOnlyList<ParsedValue> Values { get; init; }
    public required string FormatKind { get; init; }
    public string DisplayText => string.Join("   ", Values.Select(v => $"{v.Key}={v.Value:0.###}"));
}

/// <summary>
/// Parses the documented RTT payload formats:
/// one number, comma separated numbers, whitespace separated numbers,
/// or key/value pairs using ':' or '='.
/// </summary>
public static class DataParser
{
    private static readonly Regex SeparatorWhitespace = new(@"\s*([:=])\s*", RegexOptions.Compiled);
    private static readonly char[] ListSeparators = { ' ', '\t', '\r', '\n', ',', ';' };

    public static bool TryParse(string? text, out ParsedFrame? frame, out string error)
    {
        frame = null;
        error = "";
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "内容为空";
            return false;
        }

        var line = text.Trim('\r', '\n', ' ', '\t');
        if (line.Length == 0) { error = "内容为空"; return false; }

        if (line.Contains(':') || line.Contains('='))
        {
            if (TryParseKeyValue(line, out var values))
            {
                frame = new ParsedFrame { Values = values, FormatKind = "键值对" };
                return true;
            }
            error = "键值对格式应为 key=value 或 key:value，并用空格或逗号分隔";
            return false;
        }

        var tokens = line.Split(ListSeparators, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) { error = "没有可解析的数值"; return false; }
        var numbers = new List<ParsedValue>(tokens.Length);
        for (var i = 0; i < tokens.Length; i++)
        {
            if (!TryNumber(tokens[i], out var number))
            {
                error = $"“{tokens[i]}”不是有效数值";
                return false;
            }
            var key = tokens.Length == 1 ? "value" : $"v{i + 1}";
            numbers.Add(new ParsedValue(key, number));
        }

        var hasComma = line.Contains(',');
        var hasSpace = line.Any(char.IsWhiteSpace);
        var kind = tokens.Length == 1 ? "单个数值" : hasComma ? "逗号分隔" : hasSpace ? "空格分隔" : "数值列表";
        frame = new ParsedFrame { Values = numbers, FormatKind = kind };
        return true;
    }

    private static bool TryParseKeyValue(string line, out List<ParsedValue> values)
    {
        values = new List<ParsedValue>();
        var normalized = SeparatorWhitespace.Replace(line, "$1");
        var tokens = normalized.Split(ListSeparators, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return false;

        var indexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var token in tokens)
        {
            var split = token.IndexOfAny(new[] { ':', '=' });
            if (split <= 0 || split == token.Length - 1) return false;
            var key = token[..split].Trim();
            var raw = token[(split + 1)..].Trim();
            if (!IsValidKey(key) || !TryNumber(raw, out var number)) return false;

            if (indexByKey.TryGetValue(key, out var existing))
                values[existing] = new ParsedValue(key, number);
            else
            {
                indexByKey[key] = values.Count;
                values.Add(new ParsedValue(key, number));
            }
        }
        return values.Count > 0;
    }

    private static bool IsValidKey(string key)
    {
        if (key.Length == 0) return false;
        if (!(char.IsLetter(key[0]) || key[0] == '_')) return false;
        foreach (var c in key)
        {
            if (!(char.IsLetterOrDigit(c) || c is '_' or '.' or '-' or '[' or ']')) return false;
        }
        return true;
    }

    public static bool TryNumber(string text, out double value)
    {
        return double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
               && double.IsFinite(value);
    }
}

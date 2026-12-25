using System.Globalization;
using System.Text;

namespace RttStudio.Core.Parsing;

/// <summary>
/// Normalizes the argument for J-Link's SetRTTSearchRanges command.
/// Each comma-separated pair is "startHex sizeHex"; the size is a byte count, not an end address.
/// </summary>
public static class RttSearchRangeParser
{
    public const int MaxRanges = 8;
    public const string Example = "0x20000000 0x10000, 0x20010000 0x4000";
    public const string FormatHint = "格式：起始地址 大小，多段用逗号分隔，例如 " + Example + "。";

    public static bool TryNormalize(string? text, out string normalized, out string error)
    {
        normalized = "";
        error = "";
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "请输入 RTT 控制块搜索范围。" + FormatHint;
            return false;
        }

        var segments = text.Split(',');
        if (segments.Length > MaxRanges)
        {
            error = $"RTT 控制块搜索范围最多支持 {MaxRanges} 段。";
            return false;
        }

        var builder = new StringBuilder();
        var count = 0;
        foreach (var raw in segments)
        {
            var segment = raw.Trim();
            if (segment.Length == 0)
            {
                error = "搜索范围中存在空段。" + FormatHint;
                return false;
            }

            var parts = segment.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2)
            {
                error = $"搜索范围“{segment}”需要且只能包含“起始地址 大小”两个十六进制数。" + FormatHint;
                return false;
            }
            if (!TryParseHex(parts[0], out var start) || !TryParseHex(parts[1], out var size))
            {
                error = $"搜索范围“{segment}”包含无效的十六进制数（每项最多 8 位，可带 0x 前缀）。" + FormatHint;
                return false;
            }
            if (size == 0)
            {
                error = $"搜索范围“{segment}”的大小不能为 0。";
                return false;
            }
            if ((ulong)start + size > 0x1_0000_0000UL)
            {
                error = $"搜索范围“{segment}”超出 32 位地址空间，请减小起始地址或大小。";
                return false;
            }

            if (count > 0) builder.Append(", ");
            builder.Append("0x").Append(start.ToString("X8", CultureInfo.InvariantCulture));
            builder.Append(" 0x").Append(size.ToString("X8", CultureInfo.InvariantCulture));
            count++;
        }

        normalized = builder.ToString();
        return true;
    }

    private static bool TryParseHex(string token, out uint value)
    {
        value = 0;
        var text = token.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        if (text.Length == 0 || text.Length > 8) return false;
        return uint.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
    }
}

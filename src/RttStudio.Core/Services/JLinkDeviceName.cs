using System.Text.RegularExpressions;

namespace RttStudio.Core.Services;

/// <summary>
/// J-Link uses its own device names. For STM32 MCUs these are normally the
/// base ordering code without the package/temperature suffix (T6, U6, ...).
/// </summary>
public static class JLinkDeviceName
{
    // STM32F103VET6 -> STM32F103VE, STM32F103C8T6 -> STM32F103C8, optionally
    // followed by a tape/reel suffix such as TR.
    private static readonly Regex Stm32F103OrderCode = new(
        @"^(STM32F103[A-Z][A-Z0-9])[A-Z][0-9A-Z]{1,3}$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Frequent STM32 variants outside the F103 family. Keep this list explicit:
    // not every STM32 line uses an 11-character J-Link base name (for example
    // wireless modules and the STM32MP series).
    private static readonly IReadOnlyDictionary<string, string> KnownAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["STM32F407VET6"] = "STM32F407VE",
            ["STM32F407VGT6"] = "STM32F407VG",
            ["STM32F429ZIT6"] = "STM32F429ZI",
            ["STM32F401CCU6"] = "STM32F401CC",
            ["STM32H743VIT6"] = "STM32H743VI",
            ["STM32G431CBT6"] = "STM32G431CB",
            ["STM32L476RGT6"] = "STM32L476RG"
        };

    /// <summary>Returns the J-Link device name for an STM32 ordering code.</summary>
    public static string Normalize(string? input)
    {
        var name = (input ?? "").Trim();
        if (KnownAliases.TryGetValue(name, out var alias))
            return alias;
        var match = Stm32F103OrderCode.Match(name);
        return match.Success ? match.Value[..11].ToUpperInvariant() : name;
    }
}

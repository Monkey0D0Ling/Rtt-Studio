namespace RttStudio.Core.Services;

/// <summary>A limited page of device-name matches plus the total number before limiting.</summary>
public readonly record struct DeviceSearchResult(IReadOnlyList<string> Matches, int TotalMatches);

/// <summary>
/// Case-insensitive, input-as-you-type matching for J-Link device names. Matches near the
/// beginning of a name rank first so that STM32F103 returns the F103 family before the
/// STM32F1 series parts that merely contain the same digits later in their names.
/// </summary>
public static class DeviceNameFilter
{
    public static DeviceSearchResult Find(IReadOnlyList<string> devices, string? query, int limit)
    {
        ArgumentNullException.ThrowIfNull(devices);
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));

        var term = query?.Trim() ?? "";
        if (term.Length == 0) return new DeviceSearchResult(Array.Empty<string>(), 0);

        var matches = new List<(string Name, int Index)>();
        for (var i = 0; i < devices.Count; i++)
        {
            var name = devices[i];
            var index = name.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (index >= 0) matches.Add((name, index));
        }

        var page = matches
            .OrderBy(m => m.Index)
            .ThenBy(m => m.Name.Length)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(m => m.Name)
            .ToArray();
        return new DeviceSearchResult(page, matches.Count);
    }
}

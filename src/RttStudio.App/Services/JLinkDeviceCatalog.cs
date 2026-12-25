using System.IO;
using System.Reflection;
using System.Text;
using RttStudio.Core.Services;

namespace RttStudio.App.Services;

/// <summary>
/// The searchable J-Link device-name list embedded in the executable. The names come from
/// the installed J-Link software's own ExpDevList output, so no hard-coded software version
/// or network access is needed at runtime.
/// </summary>
internal static class JLinkDeviceCatalog
{
    private const string ResourceName = "RttStudio.App.Resources.JLinkDevices.txt";

    public static IReadOnlyList<string> All { get; } = Load();

    private static IReadOnlyList<string> Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName);
        if (stream is null) return Array.Empty<string>();

        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            var name = line.Trim();
            if (name.Length > 0 && seen.Add(name)) names.Add(name);
        }
        return names;
    }

    public static DeviceSearchResult Find(string? query, int limit) =>
        DeviceNameFilter.Find(All, query, limit);
}

using System.IO;
using System.Text.Json;

namespace RttStudio.App.Services;

public sealed class AppSettings
{
    public string Device { get; set; } = "STM32F407VG";
    public string Interface { get; set; } = "SWD";
    public string SpeedKhz { get; set; } = "4000";
    public bool AutoFindControlBlock { get; set; } = true;
    public bool UseControlBlockSearchRanges { get; set; } = true;
    public string ControlBlockSearchRanges { get; set; } = "0x20000000 0x10000";
    public string FixedAddress { get; set; } = "0x20000000";
    public bool ResumeTarget { get; set; } = true;
    public string DllPath { get; set; } = "";
    public bool ReceiveHex { get; set; }
    public bool SendHex { get; set; }
    public bool UseGbk { get; set; }
    public bool DataAutoScroll { get; set; } = true;
    public bool TerminalAutoScroll { get; set; } = true;
    public bool EchoTxInTerminal { get; set; }
    public bool AutoAppendLineEnding { get; set; } = true;
    public string LineEnding { get; set; } = "CRLF";
    public int AutoSendIntervalMs { get; set; } = 1000;
    public double ChartWindowSeconds { get; set; } = 5;
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string SettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RttStudio", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), JsonOptions) ?? new AppSettings();
        }
        catch { /* corrupted settings must never block startup */ }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            var path = SettingsPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(settings, JsonOptions));
        }
        catch { /* settings persistence is best effort */ }
    }
}

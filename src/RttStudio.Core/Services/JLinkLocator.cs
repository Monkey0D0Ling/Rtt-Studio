using Microsoft.Win32;

namespace RttStudio.Core.Services;

/// <summary>Finds a 64-bit J-Link DLL without a hard-coded installation path or version.</summary>
public static class JLinkLocator
{
    public static IReadOnlyList<string> FindCandidates()
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddFile(string? file)
        {
            if (string.IsNullOrWhiteSpace(file)) return;
            try
            {
                var full = Path.GetFullPath(file.Trim().Trim('"'));
                if (File.Exists(full) && seen.Add(full)) result.Add(full);
            }
            catch { /* malformed registry/environment value */ }
        }

        void AddDirectory(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                var full = Path.GetFullPath(dir.Trim().Trim('"'));
                if (File.Exists(full) && full.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) AddFile(full);
                else if (Directory.Exists(full)) AddFile(Path.Combine(full, "JLink_x64.dll"));
            }
            catch { /* ignore */ }
        }

        // A user may place a licensed copy of the DLL beside the app for a portable setup.
        var baseDir = AppContext.BaseDirectory;
        AddFile(Path.Combine(baseDir, "native", "JLink_x64.dll"));
        AddFile(Path.Combine(baseDir, "JLink_x64.dll"));

        foreach (var variable in new[] { "JLINK_INSTALL_PATH", "JLINK_PATH", "SEGGER_JLINK_PATH" })
            AddDirectory(Environment.GetEnvironmentVariable(variable));

        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var key = hklm.OpenSubKey(@"SOFTWARE\SEGGER\J-Link");
                AddDirectory(key?.GetValue("InstallPath") as string);
            }
            catch { /* registry view unavailable */ }
        }

        var programFiles = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        };
        foreach (var root in programFiles.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            AddDirectory(Path.Combine(root, "SEGGER", "JLink"));
            AddDirectory(Path.Combine(root, "SEGGER", "JLinkARM"));
            try
            {
                var segger = Path.Combine(root, "SEGGER");
                if (Directory.Exists(segger))
                {
                    foreach (var dir in Directory.GetDirectories(segger).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                        AddDirectory(dir);
                }
            }
            catch { /* ignore */ }
        }

        return result;
    }

    public static string? FindBest(out JLinkDllProbe probe, out string[] tried)
    {
        var attempted = new List<string>();
        foreach (var candidate in FindCandidates())
        {
            attempted.Add(candidate);
            var p = JLinkNativeBackend.ProbeDll(candidate);
            if (p.IsValid && p.HasRtt)
            {
                probe = p;
                tried = attempted.ToArray();
                return candidate;
            }
        }
        probe = new JLinkDllProbe(false, false, "", "未找到可用的 64 位 J-Link DLL");
        tried = attempted.ToArray();
        return null;
    }
}

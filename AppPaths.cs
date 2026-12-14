using System;
using System.IO;

namespace GlassDock;

/// <summary>
/// Environment-safe storage paths for AeroDock:
/// prefers portable &lt;AppDir&gt;\Icons when writable, and automatically falls back
/// to %LocalAppData%\GlassDock\Icons when installed in a read-only location (e.g. Program Files).
/// </summary>
public static class AppPaths
{
    private static readonly object Sync = new();
    private static string? _iconsDirectory;

    public static string IconsDirectory
    {
        get
        {
            if (_iconsDirectory != null) return _iconsDirectory;

            lock (Sync)
            {
                if (_iconsDirectory != null) return _iconsDirectory;

                string portable = Path.Combine(AppContext.BaseDirectory, "Icons");
                if (TryEnsureWritable(portable))
                {
                    _iconsDirectory = portable;
                    return _iconsDirectory;
                }

                string local = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "GlassDock",
                    "Icons");
                try { Directory.CreateDirectory(local); } catch { }
                _iconsDirectory = local;
                return _iconsDirectory;
            }
        }
    }

    public static string LogsDirectory
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GlassDock",
                "logs");
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
    }

    public static string ResolveIconPath(string iconPath)
    {
        if (string.IsNullOrWhiteSpace(iconPath)) return "";
        if (Path.IsPathRooted(iconPath)) return iconPath;

        string baseCandidate = Path.Combine(AppContext.BaseDirectory, iconPath);
        if (File.Exists(baseCandidate)) return baseCandidate;

        string fileName = Path.GetFileName(iconPath);
        string fallbackCandidate = Path.Combine(IconsDirectory, fileName);
        if (File.Exists(fallbackCandidate)) return fallbackCandidate;

        return baseCandidate;
    }

    public static void LogCrash(string source, Exception ex)
    {
        try
        {
            string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex}\r\n";
            File.AppendAllText(Path.Combine(LogsDirectory, "crash.log"), line);
        }
        catch
        {
        }
    }

    private static bool TryEnsureWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return false;
            string probe = Path.Combine(dir, $".write-probe-{Environment.ProcessId}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

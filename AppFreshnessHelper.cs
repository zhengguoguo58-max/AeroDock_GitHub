using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace GlassDock;

/// <summary>
/// 应用快捷方式与图标新鲜度同步器：
/// 1) 当外部应用更新后（桌面或开始菜单中的 .lnk 指向了新版目录/新版 .exe），
///    自动将 AeroDock 收纳目录（Shortcuts / BoardShortcuts）里的旧 .lnk 同步为新版快捷方式，
///    彻底解决“外面已更新，但 AeroDock 里打开仍是旧版”的问题；
/// 2) 结合 .lnk 自身及其解析目标 .exe 的写入时间戳计算内容指纹，
///    自动检测原地覆盖升级与快捷方式目标变更，驱动图标缓存失效与 UI 热刷新。
/// </summary>
internal static class AppFreshnessHelper
{
    private static readonly string AppDataDir =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "GlassDock");

    private static readonly string DockShortcutsDir =
        Path.Combine(AppDataDir, "Shortcuts");

    private static readonly string BoardShortcutsDir =
        Path.Combine(AppDataDir, "BoardShortcuts");

    private static readonly Regex NumericSuffixRegex =
        new Regex(@"_\d+$", RegexOptions.Compiled);

    private sealed class ExternalShortcutEntry
    {
        public string LnkPath = "";
        public string NormalizedBaseName = "";
        public string TargetPath = "";
        public string TargetFileName = "";
        public long LnkWriteUtcTicks;
        public long TargetWriteUtcTicks;
        public bool TargetExists;
    }

    private static readonly object IndexLock = new();
    private static List<ExternalShortcutEntry>? _cachedExternalIndex;
    private static long _cachedExternalIndexTicks;
    private static readonly long IndexTtlTicks = TimeSpan.FromSeconds(5).Ticks;

    public static bool IsManagedShortcutCachePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        if (!string.Equals(Path.GetExtension(path), ".lnk", StringComparison.OrdinalIgnoreCase))
            return false;

        return IsInsideDir(path, DockShortcutsDir) || IsInsideDir(path, BoardShortcutsDir);
    }

    /// <summary>
    /// 若 path 是 AeroDock 收纳缓存中的 .lnk，检查桌面与开始菜单是否存在更新的同名或同目标 .lnk，
    /// 若存在新版则原地覆盖更新缓存 .lnk，返回 true 表示已同步更新。
    /// </summary>
    public static bool TrySyncShortcutIfOutdated(string? path, bool forceRescan = false)
    {
        try
        {
            if (!IsManagedShortcutCachePath(path) || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return false;

            string currentTarget = ShellHelper.ResolvePath(path);
            bool currentTargetExists = !string.IsNullOrWhiteSpace(currentTarget) &&
                                       (File.Exists(currentTarget) || Directory.Exists(currentTarget));
            long currentLnkTicks = SafeGetWriteTicks(path);
            long currentTargetTicks = currentTargetExists && File.Exists(currentTarget)
                ? SafeGetWriteTicks(currentTarget)
                : 0;

            string currentNormName = NormalizeShortcutBaseName(Path.GetFileNameWithoutExtension(path));
            string currentTargetExeName = !string.IsNullOrWhiteSpace(currentTarget) &&
                                          string.Equals(Path.GetExtension(currentTarget), ".exe", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileName(currentTarget)
                : "";

            List<ExternalShortcutEntry> candidates = GetExternalShortcutIndex(forceRescan);
            ExternalShortcutEntry? best = null;
            int bestScore = 0;

            foreach (ExternalShortcutEntry cand in candidates)
            {
                if (!cand.TargetExists)
                    continue;

                bool nameMatched = !string.IsNullOrEmpty(currentNormName) &&
                                   string.Equals(cand.NormalizedBaseName, currentNormName, StringComparison.OrdinalIgnoreCase);

                bool exeMatched = !string.IsNullOrEmpty(currentTargetExeName) &&
                                  !string.IsNullOrEmpty(cand.TargetFileName) &&
                                  string.Equals(cand.TargetFileName, currentTargetExeName, StringComparison.OrdinalIgnoreCase);

                if (!nameMatched && !exeMatched)
                    continue;

                bool targetChanged = !string.Equals(cand.TargetPath, currentTarget, StringComparison.OrdinalIgnoreCase);
                bool lnkIsNewer = cand.LnkWriteUtcTicks > currentLnkTicks + TimeSpan.FromSeconds(1).Ticks;
                bool targetIsNewer = cand.TargetWriteUtcTicks > currentTargetTicks + TimeSpan.FromSeconds(1).Ticks;

                // 仅在以下明确升级场景下同步：
                // 1) 当前缓存 .lnk 指向的目标已失效（旧版目录被卸载删除），而系统快捷方式指向有效目标；
                // 2) 系统快捷方式比缓存更新，且目标路径变化或目标 exe 更新；
                // 3) 名字与 exe 均匹配且目标路径已切到更新的 exe（例如 Squirrel/Electron 版本目录升级）。
                bool shouldSync =
                    (!currentTargetExists && cand.TargetExists) ||
                    (lnkIsNewer && (targetChanged || targetIsNewer)) ||
                    (nameMatched && exeMatched && targetChanged && targetIsNewer);

                if (!shouldSync)
                    continue;

                int score = (nameMatched ? 10 : 0) + (exeMatched ? 6 : 0) + (targetIsNewer ? 4 : 0) + (lnkIsNewer ? 2 : 0);
                if (score > bestScore || (score == bestScore && best != null && cand.LnkWriteUtcTicks > best.LnkWriteUtcTicks))
                {
                    best = cand;
                    bestScore = score;
                }
            }

            if (best == null)
                return false;

            File.Copy(best.LnkPath, path, overwrite: true);
            try
            {
                // 保持与外部快捷方式一致的写入时间，避免下次重复判定为过期
                File.SetLastWriteTimeUtc(path, new DateTime(best.LnkWriteUtcTicks, DateTimeKind.Utc));
            }
            catch
            {
            }

            Debug.WriteLine($"AppFreshnessHelper: 已自动同步快捷方式 {Path.GetFileName(path)} -> {best.TargetPath}");
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("AppFreshnessHelper.TrySyncShortcutIfOutdated 异常: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 计算启动路径及其真实目标（.lnk 解析后的 .exe）的综合新鲜度时间戳，用于内存/磁盘图标缓存失效判定。
    /// </summary>
    public static long GetContentStamp(string? launchPath)
    {
        if (string.IsNullOrWhiteSpace(launchPath))
            return 0;

        try
        {
            long stamp = SafeGetWriteTicks(launchPath);
            if (string.Equals(Path.GetExtension(launchPath), ".lnk", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(launchPath))
            {
                string target = ShellHelper.ResolvePath(launchPath);
                if (!string.IsNullOrWhiteSpace(target) &&
                    !string.Equals(target, launchPath, StringComparison.OrdinalIgnoreCase))
                {
                    long targetTicks = SafeGetWriteTicks(target);
                    int targetHash = StringComparer.OrdinalIgnoreCase.GetHashCode(target);
                    stamp = unchecked(stamp * 397L ^ targetTicks ^ ((long)targetHash << 17));
                }
            }
            return stamp;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// 判断磁盘缓存的 PNG 图标是否已落后于源文件或其解析目标。
    /// </summary>
    public static bool IsCachedIconStale(string? sourcePath, string? cachedIconPath)
    {
        if (string.IsNullOrWhiteSpace(cachedIconPath) || !File.Exists(cachedIconPath))
            return true;

        if (string.IsNullOrWhiteSpace(sourcePath))
            return false;

        try
        {
            long iconTicks = SafeGetWriteTicks(cachedIconPath);
            if (iconTicks <= 0)
                return true;

            long sourceTicks = SafeGetWriteTicks(sourcePath);
            if (sourceTicks > iconTicks)
                return true;

            if (string.Equals(Path.GetExtension(sourcePath), ".lnk", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(sourcePath))
            {
                string target = ShellHelper.ResolvePath(sourcePath);
                if (!string.IsNullOrWhiteSpace(target) &&
                    !string.Equals(target, sourcePath, StringComparison.OrdinalIgnoreCase))
                {
                    long targetTicks = SafeGetWriteTicks(target);
                    if (targetTicks > iconTicks)
                        return true;
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static List<ExternalShortcutEntry> GetExternalShortcutIndex(bool forceRescan)
    {
        long now = DateTime.UtcNow.Ticks;
        lock (IndexLock)
        {
            if (!forceRescan && _cachedExternalIndex != null && (now - _cachedExternalIndexTicks) < IndexTtlTicks)
                return _cachedExternalIndex;
        }

        var list = new List<ExternalShortcutEntry>(64);
        var roots = new (string Path, bool Recursive)[]
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), false),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), false),
            (Environment.GetFolderPath(Environment.SpecialFolder.Programs), true),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), true)
        };

        foreach (var (root, recursive) in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                continue;

            ScanDirectoryForShortcuts(root, recursive, list, depth: 0);
        }

        lock (IndexLock)
        {
            _cachedExternalIndex = list;
            _cachedExternalIndexTicks = DateTime.UtcNow.Ticks;
        }

        return list;
    }

    private static void ScanDirectoryForShortcuts(string dir, bool recursive, List<ExternalShortcutEntry> results, int depth)
    {
        if (depth > 4)
            return;

        try
        {
            foreach (string file in Directory.EnumerateFiles(dir, "*.lnk"))
            {
                try
                {
                    if (IsInsideDir(file, DockShortcutsDir) || IsInsideDir(file, BoardShortcutsDir))
                        continue;

                    string target = ShellHelper.ResolvePath(file);
                    bool targetExists = !string.IsNullOrWhiteSpace(target) &&
                                        (File.Exists(target) || Directory.Exists(target));

                    results.Add(new ExternalShortcutEntry
                    {
                        LnkPath = file,
                        NormalizedBaseName = NormalizeShortcutBaseName(Path.GetFileNameWithoutExtension(file)),
                        TargetPath = target ?? "",
                        TargetFileName = !string.IsNullOrWhiteSpace(target) &&
                                         string.Equals(Path.GetExtension(target), ".exe", StringComparison.OrdinalIgnoreCase)
                            ? Path.GetFileName(target)
                            : "",
                        LnkWriteUtcTicks = SafeGetWriteTicks(file),
                        TargetWriteUtcTicks = targetExists && File.Exists(target) ? SafeGetWriteTicks(target) : 0,
                        TargetExists = targetExists
                    });
                }
                catch
                {
                }
            }

            if (recursive)
            {
                foreach (string sub in Directory.EnumerateDirectories(dir))
                {
                    ScanDirectoryForShortcuts(sub, true, results, depth + 1);
                }
            }
        }
        catch
        {
        }
    }

    private static string NormalizeShortcutBaseName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "";
        string trimmed = name.Trim();
        return NumericSuffixRegex.Replace(trimmed, "").Trim();
    }

    private static long SafeGetWriteTicks(string path)
    {
        try
        {
            if (File.Exists(path))
                return File.GetLastWriteTimeUtc(path).Ticks;
            if (Directory.Exists(path))
                return Directory.GetLastWriteTimeUtc(path).Ticks;
        }
        catch
        {
        }
        return 0;
    }

    private static bool IsInsideDir(string filePath, string dirPath)
    {
        try
        {
            string fullFile = Path.GetFullPath(filePath);
            string fullDir = Path.GetFullPath(dirPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return fullFile.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}

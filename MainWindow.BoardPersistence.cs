using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace GlassDock;

public partial class MainWindow
{
    // 展板自己的轻量配置：一行一个路径

    private static readonly string BoardStorePath =
        Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.ApplicationData),
            "GlassDock",
            "LaunchBoard.txt");

    // 展板配置备份与临时写入路径（原子替换防 0 字节损坏）

    private static readonly string BoardStoreBackupPath =
        BoardStorePath + ".bak";

    private static readonly string BoardStoreTempPath =
        BoardStorePath + ".tmp";

    // 有效配置头：用来区分“用户主动清空”与“异常导致的 0 字节损坏”

    private const string BoardStoreHeader =
        "# AeroDock LaunchBoard v1";

    // 展板快捷方式副本目录：%AppData%\GlassDock\BoardShortcuts
    // 拖入 .lnk / .url 时复制一份到这里，桌面原文件不动，
    // 即使之后清理或移动桌面快捷方式，展板图标也不会丢失

    private static readonly string BoardShortcutCacheDir =
        Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.ApplicationData),
            "GlassDock",
            "BoardShortcuts");

    // 启动加载是否成功完成：加载未完成/失败时禁止 SaveBoardApps 覆写磁盘

    private bool boardLoadedSuccessfully = false;

    // 启动时暂时找不到的路径（如盘符未就绪）：先保留，不静默清空

    private readonly List<string> boardUnavailablePaths =
        new List<string>();

    // ==========================
    // 展板：快捷方式副本缓存与清理
    // ==========================

    private static bool IsPathInsideDirectory(
        string filePath,
        string dirPath)
    {
        try
        {
            string fullFile = Path.GetFullPath(filePath);
            string fullDir =
                Path.GetFullPath(dirPath)
                    .TrimEnd(
                        Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            return fullFile.StartsWith(
                fullDir,
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string PersistBoardShortcutIfNeeded(
        string file)
    {
        try
        {
            string ext = Path.GetExtension(file);

            if(!string.Equals(ext, ".lnk", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(ext, ".url", StringComparison.OrdinalIgnoreCase))
                return file;

            if(IsPathInsideDirectory(file, BoardShortcutCacheDir) ||
               IsPathInsideDirectory(file, ShortcutStoreDir))
                return file;

            if(!Directory.Exists(BoardShortcutCacheDir))
                Directory.CreateDirectory(BoardShortcutCacheDir);

            string fileName = Path.GetFileName(file);
            string baseName = Path.GetFileNameWithoutExtension(file);
            string destPath = Path.Combine(BoardShortcutCacheDir, fileName);

            int suffix = 1;
            while(File.Exists(destPath))
            {
                destPath = Path.Combine(
                    BoardShortcutCacheDir,
                    baseName + "_" + suffix + ext);
                suffix++;
            }

            File.Copy(file, destPath, false);
            return destPath;
        }
        catch(Exception ex)
        {
            Debug.WriteLine("展板快捷方式缓存失败（回退原路径）: " + ex.Message);
            return file;
        }
    }

    private void CleanupBoardShortcutCacheFile(
        string path)
    {
        try
        {
            if(string.IsNullOrWhiteSpace(path))
                return;

            if(!IsPathInsideDirectory(path, BoardShortcutCacheDir))
                return;

            foreach(string existing in boardSourcePaths)
            {
                if(string.Equals(existing, path, StringComparison.OrdinalIgnoreCase))
                    return;
            }

            if(File.Exists(path))
                File.Delete(path);
        }
        catch(Exception ex)
        {
            Debug.WriteLine("清理展板快捷方式缓存失败: " + ex.Message);
        }
    }

    // ==========================
    // 展板：本地配置
    // 一行一个原始路径（带原子写入与 .bak 自动恢复）
    // ==========================

    private void LoadBoardApps()
    {
        boardLoadedSuccessfully = false;
        boardUnavailablePaths.Clear();

        try
        {
            string? sourceFile = null;

            if(File.Exists(BoardStorePath) &&
               new FileInfo(BoardStorePath).Length > 0)
            {
                sourceFile = BoardStorePath;
            }
            else if(File.Exists(BoardStoreBackupPath) &&
                    new FileInfo(BoardStoreBackupPath).Length > 0)
            {
                sourceFile = BoardStoreBackupPath;
                Debug.WriteLine("LaunchBoard.txt 为空或缺失，已从 .bak 自动恢复");
            }

            if(sourceFile == null)
            {
                boardLoadedSuccessfully = true;
                return;
            }

            string[] lines = File.ReadAllLines(sourceFile);
            bool migrated = false;

            foreach(string line in lines)
            {
                string path = line.Trim();

                if(path.Length == 0 ||
                   path.StartsWith("#", StringComparison.Ordinal))
                    continue;

                if(!IsBoardAcceptable(path))
                {
                    bool alreadyTracked = false;
                    foreach(string tracked in boardUnavailablePaths)
                    {
                        if(string.Equals(tracked, path, StringComparison.OrdinalIgnoreCase))
                        {
                            alreadyTracked = true;
                            break;
                        }
                    }

                    if(!alreadyTracked)
                        boardUnavailablePaths.Add(path);

                    continue;
                }

                // 启动加载前自动同步展板缓存目录中被外部更新过的 .lnk 快捷方式
                AppFreshnessHelper.TrySyncShortcutIfOutdated(path);

                int beforeCount = boardSourcePaths.Count;
                CreateBoardApp(path);

                if(boardSourcePaths.Count > beforeCount &&
                   !string.Equals(
                       boardSourcePaths[boardSourcePaths.Count - 1],
                       path,
                       StringComparison.OrdinalIgnoreCase))
                {
                    migrated = true;
                }
            }

            boardLoadedSuccessfully = true;

            if(sourceFile == BoardStoreBackupPath || migrated)
                SaveBoardApps();
        }
        catch(Exception ex)
        {
            Debug.WriteLine("展板读取失败: " + ex.Message);
        }
    }

    private void SaveBoardApps()
    {
        if(!boardLoadedSuccessfully)
            return;

        try
        {
            string? directory = Path.GetDirectoryName(BoardStorePath);

            if(!string.IsNullOrEmpty(directory) &&
               !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            List<string> linesToWrite =
                new List<string>(1 + boardSourcePaths.Count + boardUnavailablePaths.Count);

            linesToWrite.Add(BoardStoreHeader);
            linesToWrite.AddRange(boardSourcePaths);
            linesToWrite.AddRange(boardUnavailablePaths);

            File.WriteAllLines(
                BoardStoreTempPath,
                linesToWrite,
                Encoding.UTF8);

            if(File.Exists(BoardStorePath) &&
               new FileInfo(BoardStorePath).Length > 0)
            {
                try
                {
                    File.Copy(BoardStorePath, BoardStoreBackupPath, true);
                }
                catch
                {
                }
            }

            File.Move(BoardStoreTempPath, BoardStorePath, true);
        }
        catch(Exception ex)
        {
            Debug.WriteLine("展板保存失败: " + ex.Message);
        }
    }
}

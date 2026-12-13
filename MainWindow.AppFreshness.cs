using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace GlassDock;

public partial class MainWindow
{
    private DispatcherTimer? appFreshnessTimer;
    private int appFreshnessScanInFlight;
    private long lastAppFreshnessTriggerTicks;
    private readonly Dictionary<string, long> appFreshnessLastStamps =
        new(StringComparer.OrdinalIgnoreCase);

    private void StartAppFreshnessSync()
    {
        if (appFreshnessTimer != null)
            return;

        Activated -= OnMainWindowActivatedForAppFreshness;
        Activated += OnMainWindowActivatedForAppFreshness;

        appFreshnessTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(60)
        };
        appFreshnessTimer.Tick += (_, _) => TriggerAppFreshnessScan(forceRescan: false);
        appFreshnessTimer.Start();

        // 启动后延迟在后台静默预热展板图标缓存并做一次新鲜度巡检，确保长时间未点九点阵也能秒开
        _ = Task.Run(async () =>
        {
            await Task.Delay(1200);
            PrewarmBoardIconsInBackground();
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => TriggerAppFreshnessScan(forceRescan: true));
        });
    }

    private void PrewarmBoardIconsInBackground()
    {
        try
        {
            List<string> paths = new();
            Dispatcher.Invoke(() =>
            {
                foreach (AppItem item in boardApps)
                {
                    if (item != null && !string.IsNullOrWhiteSpace(item.LaunchPath))
                        paths.Add(item.LaunchPath);
                }
            });

            foreach (string path in paths)
            {
                try { ShellIconProvider.Get(path); } catch { }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("展板图标后台预热异常: " + ex.Message);
        }
    }

    private void StopAppFreshnessSync()
    {
        Activated -= OnMainWindowActivatedForAppFreshness;

        if (appFreshnessTimer != null)
        {
            appFreshnessTimer.Stop();
            appFreshnessTimer = null;
        }
    }

    private void OnMainWindowActivatedForAppFreshness(object? sender, EventArgs e)
    {
        long now = DateTime.UtcNow.Ticks;
        if (now - lastAppFreshnessTriggerTicks < TimeSpan.FromSeconds(15).Ticks)
            return;

        // 延后 1.8 秒再触发后台巡检，避免与点击九点阵展开动画抢占磁盘 I/O 与线程
        lastAppFreshnessTriggerTicks = now;
        _ = Task.Run(async () =>
        {
            await Task.Delay(1800);
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => TriggerAppFreshnessScan(forceRescan: false));
        });
    }

    private void TriggerAppFreshnessScan(bool forceRescan)
    {
        if (Interlocked.CompareExchange(ref appFreshnessScanInFlight, 1, 0) != 0)
            return;

        lastAppFreshnessTriggerTicks = DateTime.UtcNow.Ticks;

        // 在 UI 线程快速快照当前 Dock 与展板项，不阻塞交互
        var dockSnapshot = new List<(AppItem Item, string LaunchPath, string IconPath)>(AppManager.Apps.Count);
        foreach (AppItem item in AppManager.Apps)
        {
            if (item != null && !string.IsNullOrWhiteSpace(item.LaunchPath))
                dockSnapshot.Add((item, item.LaunchPath, item.IconPath ?? ""));
        }

        var boardSnapshot = new List<(AppItem Item, string LaunchPath, string IconPath)>(boardApps.Count);
        foreach (AppItem item in boardApps)
        {
            if (item != null && !string.IsNullOrWhiteSpace(item.LaunchPath))
                boardSnapshot.Add((item, item.LaunchPath, item.IconPath ?? ""));
        }

        Task.Run(() =>
        {
            try
            {
                var updatedDock = new List<(AppItem Item, string NewIconPath)>();
                var updatedBoard = new List<(AppItem Item, string NewIconPath)>();

                CheckSnapshotFreshness(dockSnapshot, updatedDock, forceRescan);
                CheckSnapshotFreshness(boardSnapshot, updatedBoard, forceRescan: false);

                if (updatedDock.Count == 0 && updatedBoard.Count == 0)
                    return;

                Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    bool dockChanged = false;

                    foreach (var (item, newIconPath) in updatedDock)
                    {
                        ShellIconProvider.Invalidate(item.LaunchPath);
                        ShellIconProvider.Invalidate(item.IconPath);
                        if (!string.IsNullOrWhiteSpace(newIconPath))
                        {
                            ShellIconProvider.Invalidate(newIconPath);
                            item.IconPath = newIconPath;
                        }
                        item.NotifyIconRefreshed();
                        dockChanged = true;
                    }

                    foreach (var (item, newIconPath) in updatedBoard)
                    {
                        ShellIconProvider.Invalidate(item.LaunchPath);
                        ShellIconProvider.Invalidate(item.IconPath);
                        if (!string.IsNullOrWhiteSpace(newIconPath))
                        {
                            ShellIconProvider.Invalidate(newIconPath);
                            item.IconPath = newIconPath;
                        }
                        item.NotifyIconRefreshed();
                    }

                    if (dockChanged)
                        DockStorage.Save();
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine("AppFreshness 后台巡检异常: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref appFreshnessScanInFlight, 0);
            }
        });
    }

    private void CheckSnapshotFreshness(
        List<(AppItem Item, string LaunchPath, string IconPath)> snapshot,
        List<(AppItem Item, string NewIconPath)> updates,
        bool forceRescan)
    {
        bool first = true;
        foreach (var (item, launchPath, iconPath) in snapshot)
        {
            bool synced = AppFreshnessHelper.TrySyncShortcutIfOutdated(launchPath, forceRescan && first);
            first = false;

            long stamp = AppFreshnessHelper.GetContentStamp(launchPath);
            bool stampChanged = false;

            lock (appFreshnessLastStamps)
            {
                if (appFreshnessLastStamps.TryGetValue(launchPath, out long prevStamp))
                {
                    if (prevStamp != stamp)
                    {
                        appFreshnessLastStamps[launchPath] = stamp;
                        stampChanged = true;
                    }
                }
                else
                {
                    appFreshnessLastStamps[launchPath] = stamp;
                }
            }

            bool diskIconStale = AppFreshnessHelper.IsCachedIconStale(launchPath, iconPath);

            if (synced || stampChanged || diskIconStale)
            {
                string freshIcon = ShellHelper.ExtractIcon(launchPath);
                updates.Add((item, freshIcon));
            }
        }
    }
}

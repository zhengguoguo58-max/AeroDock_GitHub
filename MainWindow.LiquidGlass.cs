using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace GlassDock;

public partial class MainWindow
{
    private DesktopBackdropCapture? sharedBackdropCapture;
    private System.Windows.Threading.DispatcherTimer? liquidGlassRebuildTimer;
    private bool pendingRebuildClearFrame;

    private LiquidGlassEffect? dockLiquidGlassEffect;
    private ImageBrush? dockBackdropBrush;
    private bool isLiquidGlassActive;
    private bool isDockUsingLiveBackdrop;

    private LiquidGlassEffect? boardLiquidGlassEffect;
    private ImageBrush? boardBackdropBrush;
    private bool isBoardLiquidGlassActive;
    private bool isBoardUsingLiveBackdrop;

    private BitmapSource? cachedDesktopWallpaper;

    private double dockDesiredBlurPx;
    private double boardDesiredBlurPx;
    private double lastDockBlurUvY = -1;
    private double lastBoardBlurUvY = -1;

    private double lastDockAspect = -1;
    private double lastDockCornerNorm = -1;
    private double lastBoardAspect = -1;
    private double lastBoardCornerNorm = -1;

    // VSync 同步窗口拖动状态（替代 Win32 模态 DragMove，彻底消除拖动期间渲染饥饿与折射画面抖动）
    private bool isVsyncWindowDragging;
    private int vsyncDragStartCursorX;
    private int vsyncDragStartCursorY;
    private int vsyncDragStartWinX;
    private int vsyncDragStartWinY;
    private int vsyncDragLastX = int.MinValue;
    private int vsyncDragLastY = int.MinValue;

    [StructLayout(LayoutKind.Sequential)]
    private struct VsyncDragPoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VsyncDragRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out VsyncDragPoint lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", EntryPoint = "GetWindowRect")]
    private static extern bool GetWindowRectForVsyncDrag(IntPtr hWnd, out VsyncDragRect lpRect);

    private const uint SWP_NOSIZE_DRAG = 0x0001;

    private bool StartVsyncWindowDrag()
    {
        IntPtr hwnd = GetWindowHandle();
        if (hwnd == IntPtr.Zero)
            return false;

        if (!GetCursorPos(out VsyncDragPoint curPt) || !GetWindowRectForVsyncDrag(hwnd, out VsyncDragRect winRect))
            return false;

        vsyncDragStartCursorX = curPt.X;
        vsyncDragStartCursorY = curPt.Y;
        vsyncDragStartWinX = winRect.Left;
        vsyncDragStartWinY = winRect.Top;
        vsyncDragLastX = winRect.Left;
        vsyncDragLastY = winRect.Top;
        isVsyncWindowDragging = true;

        LostMouseCapture -= OnVsyncDragLostMouseCapture;
        LostMouseCapture += OnVsyncDragLostMouseCapture;
        CaptureMouse();
        return true;
    }

    private void StepVsyncWindowDrag()
    {
        if (!isVsyncWindowDragging)
            return;

        // 兜底：若物理鼠标左键已松开，立刻结束拖动，绝不卡死
        if ((GetAsyncKeyState(0x01) & 0x8000) == 0)
        {
            EndVsyncWindowDrag();
            return;
        }

        IntPtr hwnd = GetWindowHandle();
        if (hwnd == IntPtr.Zero)
        {
            EndVsyncWindowDrag();
            return;
        }

        if (!GetCursorPos(out VsyncDragPoint curPt))
            return;

        int targetScreenX = vsyncDragStartWinX + (curPt.X - vsyncDragStartCursorX);
        int targetScreenY = vsyncDragStartWinY + (curPt.Y - vsyncDragStartCursorY);

        if (targetScreenX == vsyncDragLastX && targetScreenY == vsyncDragLastY)
            return;

        Point parentOrigin = GetParentClientOrigin();
        SetWindowPos(
            hwnd,
            IntPtr.Zero,
            (int)Math.Round(targetScreenX + parentOrigin.X),
            (int)Math.Round(targetScreenY + parentOrigin.Y),
            0,
            0,
            SWP_NOSIZE_DRAG | SWP_NOZORDER | SWP_NOACTIVATE);

        vsyncDragLastX = targetScreenX;
        vsyncDragLastY = targetScreenY;
    }

    private void EndVsyncWindowDrag()
    {
        if (!isVsyncWindowDragging)
            return;

        isVsyncWindowDragging = false;
        dockDragStarted = false;
        LostMouseCapture -= OnVsyncDragLostMouseCapture;

        if (IsMouseCaptured)
            ReleaseMouseCapture();

        UpdateLiquidGlassFrame(urgentCapture: false);
    }

    private void OnVsyncDragLostMouseCapture(object sender, MouseEventArgs e)
    {
        EndVsyncWindowDrag();
    }

    private void InitializeLiquidGlass()
    {
        if (!LiquidGlassEffect.IsSupported || DockGlassBase == null)
            return;

        try
        {
            LoadDesktopWallpaperForRefraction();

            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            sharedBackdropCapture = new DesktopBackdropCapture(ownsExclusion: true, minIntervalMs: 16);
            bool liveSupported = hwnd != IntPtr.Zero && sharedBackdropCapture.TryEnableExclusion(hwnd);

            if (!liveSupported && cachedDesktopWallpaper == null)
                return;

            dockBackdropBrush = CreateBackdropImageBrush(cachedDesktopWallpaper);
            dockLiquidGlassEffect = new LiquidGlassEffect();

            if (LaunchBoardGlassBase != null)
            {
                boardBackdropBrush = CreateBackdropImageBrush(cachedDesktopWallpaper);
                boardLiquidGlassEffect = new LiquidGlassEffect();
            }

            SystemEvents.UserPreferenceChanged += OnSystemUserPreferenceChangedForLiquidGlass;
            SystemEvents.SessionSwitch += OnSystemSessionSwitchForLiquidGlass;
            SystemEvents.DisplaySettingsChanged += OnSystemDisplaySettingsChangedForLiquidGlass;
            LocationChanged += OnWindowLocationChangedForLiquidGlass;

            ApplyDockMaterial();
            ApplyLaunchBoardMaterial();
            UpdateLiquidGlassFrame(urgentCapture: true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("InitializeLiquidGlass 失败: " + ex.Message);
        }
    }

    private static ImageBrush CreateBackdropImageBrush(ImageSource? initialSource)
    {
        ImageBrush brush = new ImageBrush
        {
            ImageSource = initialSource,
            Stretch = Stretch.Fill,
            ViewboxUnits = BrushMappingMode.RelativeToBoundingBox,
            Viewbox = new Rect(0, 0, 1, 1)
        };

        RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.HighQuality);
        return brush;
    }

    private void DisposeLiquidGlass()
    {
        try
        {
            if (liquidGlassRebuildTimer != null)
            {
                liquidGlassRebuildTimer.Stop();
                liquidGlassRebuildTimer = null;
            }
        }
        catch
        {
        }

        try
        {
            LocationChanged -= OnWindowLocationChangedForLiquidGlass;
        }
        catch
        {
        }

        try
        {
            SystemEvents.UserPreferenceChanged -= OnSystemUserPreferenceChangedForLiquidGlass;
        }
        catch
        {
        }

        try
        {
            SystemEvents.SessionSwitch -= OnSystemSessionSwitchForLiquidGlass;
        }
        catch
        {
        }

        try
        {
            SystemEvents.DisplaySettingsChanged -= OnSystemDisplaySettingsChangedForLiquidGlass;
        }
        catch
        {
        }

        try
        {
            sharedBackdropCapture?.Dispose();
            sharedBackdropCapture = null;
        }
        catch
        {
        }
    }

    private void ScheduleLiquidGlassBackdropRebuild(int delayMs, bool clearCurrentFrame)
    {
        if (clearCurrentFrame)
            pendingRebuildClearFrame = true;

        if (liquidGlassRebuildTimer == null)
        {
            liquidGlassRebuildTimer = new System.Windows.Threading.DispatcherTimer();
            liquidGlassRebuildTimer.Tick += (_, _) =>
            {
                liquidGlassRebuildTimer?.Stop();
                bool shouldClear = pendingRebuildClearFrame;
                pendingRebuildClearFrame = false;

                LoadDesktopWallpaperForRefraction();
                if (sharedBackdropCapture != null)
                {
                    if (!sharedBackdropCapture.IsLiveCaptureActive)
                    {
                        IntPtr hwnd = new WindowInteropHelper(this).Handle;
                        if (hwnd != IntPtr.Zero)
                            sharedBackdropCapture.TryEnableExclusion(hwnd);
                    }
                    else
                    {
                        sharedBackdropCapture.RequestRebuild(clearCurrentFrame: shouldClear);
                    }
                }
                UpdateLiquidGlassFrame(urgentCapture: true);
            };
        }

        liquidGlassRebuildTimer.Stop();
        liquidGlassRebuildTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(50, delayMs));
        liquidGlassRebuildTimer.Start();
    }

    private void OnSystemSessionSwitchForLiquidGlass(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock ||
            e.Reason == SessionSwitchReason.ConsoleDisconnect ||
            e.Reason == SessionSwitchReason.RemoteDisconnect)
        {
            Dispatcher.BeginInvoke(() =>
            {
                liquidGlassRebuildTimer?.Stop();
                sharedBackdropCapture?.InvalidateCurrentFrame();
                sharedBackdropCapture?.Pause();
            });
            return;
        }

        if (e.Reason == SessionSwitchReason.SessionUnlock ||
            e.Reason == SessionSwitchReason.SessionLogon ||
            e.Reason == SessionSwitchReason.ConsoleConnect ||
            e.Reason == SessionSwitchReason.RemoteConnect)
        {
            Dispatcher.BeginInvoke(() =>
            {
                // 解锁瞬间仅作废旧帧并回退静态壁纸，等锁屏完全淡出后再统一重建一次捕获管线
                sharedBackdropCapture?.InvalidateCurrentFrame();
                UpdateLiquidGlassFrame(urgentCapture: false);
                ScheduleLiquidGlassBackdropRebuild(delayMs: 450, clearCurrentFrame: true);
            });
        }
    }

    private void OnSystemDisplaySettingsChangedForLiquidGlass(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ScheduleLiquidGlassBackdropRebuild(delayMs: 300, clearCurrentFrame: false);
        });
    }

    private void OnWindowLocationChangedForLiquidGlass(object? sender, EventArgs e)
    {
        if (isVsyncWindowDragging || !IsLoaded || !IsVisible || WindowState == WindowState.Minimized)
            return;

        UpdateLiquidGlassFrame(urgentCapture: false);
    }

    private void OnSystemUserPreferenceChangedForLiquidGlass(
        object sender,
        UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.Desktop)
            return;

        Dispatcher.BeginInvoke(() =>
        {
            LoadDesktopWallpaperForRefraction();

            if (!isDockUsingLiveBackdrop && dockBackdropBrush != null && cachedDesktopWallpaper != null)
                dockBackdropBrush.ImageSource = cachedDesktopWallpaper;

            if (!isBoardUsingLiveBackdrop && boardBackdropBrush != null && cachedDesktopWallpaper != null)
                boardBackdropBrush.ImageSource = cachedDesktopWallpaper;

            UpdateLiquidGlassFrame(urgentCapture: true);
        });
    }

    private void LoadDesktopWallpaperForRefraction()
    {
        try
        {
            string? path = null;

            string transcoded = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Microsoft",
                "Windows",
                "Themes",
                "TranscodedWallpaper");

            if (File.Exists(transcoded))
            {
                path = transcoded;
            }
            else
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
                string? regPath = key?.GetValue("WallPaper") as string;
                if (!string.IsNullOrWhiteSpace(regPath) && File.Exists(regPath))
                    path = regPath;
            }

            if (string.IsNullOrEmpty(path))
                return;

            byte[] fileBytes = File.ReadAllBytes(path);
            using MemoryStream ms = new MemoryStream(fileBytes);

            BitmapImage bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            cachedDesktopWallpaper = bmp;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("加载桌面壁纸用于液态折射失败: " + ex.Message);
        }
    }

    private bool SyncLiquidGlassMaterial()
    {
        bool hasAnySource =
            (sharedBackdropCapture != null && sharedBackdropCapture.IsLiveCaptureActive) ||
            cachedDesktopWallpaper != null;

        if (DockGlassBase == null ||
            dockLiquidGlassEffect == null ||
            dockBackdropBrush == null ||
            !hasAnySource)
        {
            isLiquidGlassActive = false;
            return false;
        }

        if (!isLiquidGlassActive)
        {
            DockGlassBase.Background = dockBackdropBrush;
            DockGlassBase.Effect = dockLiquidGlassEffect;
            isLiquidGlassActive = true;
        }

        double opacityNorm = Math.Clamp((dockOpacityValue - 0.1) / 0.9, 0.0, 1.0);
        double blurNorm = Math.Clamp(dockBlurValue / 100.0, 0.0, 1.0);

        // 三档预设全部开启高透高清物理透镜效果，大幅拉宽透明度与模糊度的可见调节区间：
        // - Opacity 10% -> 几乎全透隐形水晶；100% -> 浓郁深邃玻璃质感
        // - Blur 0% -> 0px 单点高清锐利；100% -> 24px 浓郁磨砂毛玻璃
        switch (dockMaterialPreset)
        {
            case DockMaterialPreset.Glossy:
                dockLiquidGlassEffect.RefractionStrength = 1.18;
                dockLiquidGlassEffect.DispersionStrength = 1.15;
                dockLiquidGlassEffect.HighlightStrength = 0.55 + opacityNorm * 0.85;
                dockLiquidGlassEffect.TintOpacity = opacityNorm * 0.42;
                dockDesiredBlurPx = blurNorm * 22.0;
                break;

            case DockMaterialPreset.Minimal:
                dockLiquidGlassEffect.RefractionStrength = 0.88;
                dockLiquidGlassEffect.DispersionStrength = 0.0;
                dockLiquidGlassEffect.HighlightStrength = 0.32 + opacityNorm * 0.55;
                dockLiquidGlassEffect.TintOpacity = opacityNorm * 0.68;
                dockDesiredBlurPx = blurNorm * 20.0;
                break;

            default: // DockMaterialPreset.Acrylic
                dockLiquidGlassEffect.RefractionStrength = 1.00;
                dockLiquidGlassEffect.DispersionStrength = 0.72;
                dockLiquidGlassEffect.HighlightStrength = 0.45 + opacityNorm * 0.72;
                dockLiquidGlassEffect.TintOpacity = opacityNorm * 0.58;
                dockDesiredBlurPx = blurNorm * 26.0;
                break;
        }

        lastDockBlurUvY = -1;
        UpdateDockLiquidGlass(urgentCapture: true);

        // 切换预设时同步更新大展板材质，确保与 Dock 风格一致
        if (isBoardLiquidGlassActive)
            SyncLaunchBoardLiquidGlassMaterial();

        return true;
    }

    private bool SyncLaunchBoardLiquidGlassMaterial()
    {
        bool hasAnySource =
            (sharedBackdropCapture != null && sharedBackdropCapture.IsLiveCaptureActive) ||
            cachedDesktopWallpaper != null;

        if (LaunchBoardGlassBase == null ||
            boardLiquidGlassEffect == null ||
            boardBackdropBrush == null ||
            !hasAnySource)
        {
            isBoardLiquidGlassActive = false;
            return false;
        }

        if (!isBoardLiquidGlassActive)
        {
            LaunchBoardGlassBase.Background = boardBackdropBrush;
            LaunchBoardGlassBase.Effect = boardLiquidGlassEffect;
            isBoardLiquidGlassActive = true;
        }

        double opacityNorm = Math.Clamp((launchBoardOpacityValue - 0.1) / 0.9, 0.0, 1.0);
        double blurNorm = Math.Clamp(launchBoardBlurValue / 100.0, 0.0, 1.0);

        switch (dockMaterialPreset)
        {
            case DockMaterialPreset.Glossy:
                boardLiquidGlassEffect.RefractionStrength = 1.12;
                boardLiquidGlassEffect.DispersionStrength = 1.05;
                boardLiquidGlassEffect.HighlightStrength = 0.50 + opacityNorm * 0.80;
                boardLiquidGlassEffect.TintOpacity = opacityNorm * 0.45;
                boardDesiredBlurPx = blurNorm * 24.0;
                break;

            case DockMaterialPreset.Minimal:
                boardLiquidGlassEffect.RefractionStrength = 0.86;
                boardLiquidGlassEffect.DispersionStrength = 0.0;
                boardLiquidGlassEffect.HighlightStrength = 0.30 + opacityNorm * 0.52;
                boardLiquidGlassEffect.TintOpacity = opacityNorm * 0.70;
                boardDesiredBlurPx = blurNorm * 22.0;
                break;

            default: // DockMaterialPreset.Acrylic
                boardLiquidGlassEffect.RefractionStrength = 0.98;
                boardLiquidGlassEffect.DispersionStrength = 0.65;
                boardLiquidGlassEffect.HighlightStrength = 0.42 + opacityNorm * 0.68;
                boardLiquidGlassEffect.TintOpacity = opacityNorm * 0.60;
                boardDesiredBlurPx = blurNorm * 28.0;
                break;
        }

        lastBoardBlurUvY = -1;
        UpdateBoardLiquidGlass(urgentCapture: true);
        return true;
    }

    private void UpdateLiquidGlassFrame()
    {
        UpdateLiquidGlassFrame(urgentCapture: false);
    }

    private void UpdateLiquidGlassFrame(bool urgentCapture)
    {
        if (!IsLoaded || !IsVisible || WindowState == WindowState.Minimized)
        {
            sharedBackdropCapture?.Pause();
            return;
        }

        if (isLiquidGlassActive)
            UpdateDockLiquidGlass(urgentCapture);

        if (isBoardLiquidGlassActive && isLaunchBoardOpen)
            UpdateBoardLiquidGlass(urgentCapture);
    }

    private void UpdateDockLiquidGlass(bool urgentCapture)
    {
        if (DockGlassBase == null ||
            dockLiquidGlassEffect == null ||
            dockBackdropBrush == null ||
            !DockGlassBase.IsVisible)
            return;

        double w = DockGlassBase.ActualWidth;
        double h = DockGlassBase.ActualHeight;
        if (w <= 4 || h <= 4)
            return;

        double aspect = w / h;
        if (Math.Abs(aspect - lastDockAspect) > 0.004)
        {
            dockLiquidGlassEffect.Aspect = aspect;
            lastDockAspect = aspect;
        }

        double cornerNorm = Math.Clamp(DockGlassBase.CornerRadius.TopLeft / h, 0.025, 0.495);
        if (Math.Abs(cornerNorm - lastDockCornerNorm) > 0.002)
        {
            dockLiquidGlassEffect.CornerRadiusNorm = cornerNorm;
            lastDockCornerNorm = cornerNorm;
        }

        if (UpdateElementLiveBackdrop(
            DockGlassBase,
            sharedBackdropCapture,
            dockBackdropBrush,
            dockLiquidGlassEffect,
            dockDesiredBlurPx,
            ref lastDockBlurUvY,
            urgentCapture))
        {
            isDockUsingLiveBackdrop = true;
            return;
        }

        isDockUsingLiveBackdrop = false;
        UpdateWallpaperFallbackBackdrop(
            DockGlassBase,
            dockBackdropBrush,
            dockLiquidGlassEffect,
            dockDesiredBlurPx,
            ref lastDockBlurUvY);
    }

    private void UpdateBoardLiquidGlass(bool urgentCapture)
    {
        if (LaunchBoardGlassBase == null ||
            boardLiquidGlassEffect == null ||
            boardBackdropBrush == null ||
            !LaunchBoardGlassBase.IsVisible)
            return;

        double w = LaunchBoardGlassBase.ActualWidth;
        double h = LaunchBoardGlassBase.ActualHeight;
        if (w <= 4 || h <= 4)
            return;

        double aspect = w / h;
        if (Math.Abs(aspect - lastBoardAspect) > 0.004)
        {
            boardLiquidGlassEffect.Aspect = aspect;
            lastBoardAspect = aspect;
        }

        double cornerNorm = Math.Clamp(LaunchBoardGlassBase.CornerRadius.TopLeft / h, 0.025, 0.495);
        if (Math.Abs(cornerNorm - lastBoardCornerNorm) > 0.002)
        {
            boardLiquidGlassEffect.CornerRadiusNorm = cornerNorm;
            lastBoardCornerNorm = cornerNorm;
        }

        if (UpdateElementLiveBackdrop(
            LaunchBoardGlassBase,
            sharedBackdropCapture,
            boardBackdropBrush,
            boardLiquidGlassEffect,
            boardDesiredBlurPx,
            ref lastBoardBlurUvY,
            urgentCapture))
        {
            isBoardUsingLiveBackdrop = true;
            return;
        }

        isBoardUsingLiveBackdrop = false;
        UpdateWallpaperFallbackBackdrop(
            LaunchBoardGlassBase,
            boardBackdropBrush,
            boardLiquidGlassEffect,
            boardDesiredBlurPx,
            ref lastBoardBlurUvY);
    }

    private bool UpdateElementLiveBackdrop(
        FrameworkElement element,
        DesktopBackdropCapture? capture,
        ImageBrush brush,
        LiquidGlassEffect effect,
        double desiredBlurPx,
        ref double lastBlurUvY,
        bool urgentCapture)
    {
        if (capture == null || !capture.IsLiveCaptureActive)
            return false;

        try
        {
            double w = element.ActualWidth;
            double h = element.ActualHeight;
            if (w <= 4 || h <= 4)
                return false;

            Point topLeftPx = element.PointToScreen(new Point(0, 0));
            Point bottomRightPx = element.PointToScreen(new Point(w, h));

            double pxW = bottomRightPx.X - topLeftPx.X;
            double pxH = bottomRightPx.Y - topLeftPx.Y;
            if (pxW < 4 || pxH < 4)
                return false;

            // 仅通知焦点中心用于跨屏切换，同屏拖动绝不移动纹理原点
            capture.RequestFocus(
                (int)Math.Round(topLeftPx.X + pxW * 0.5),
                (int)Math.Round(topLeftPx.Y + pxH * 0.5),
                urgentCapture);

            if (!capture.TryUploadLatestFrame() || !capture.HasFrame)
                return false;

            WriteableBitmap? bmp = capture.Bitmap;
            if (bmp == null)
                return false;

            if (brush.ImageSource != bmp)
            {
                brush.ImageSource = bmp;
                brush.Viewbox = new Rect(0, 0, 1, 1);
            }

            // 固定全屏坐标系下的精确亚像素 UV 映射：拖动时零原点跳变、零相位抖动
            if (capture.TryComputePanelUvRect(topLeftPx.X, topLeftPx.Y, pxW, pxH, out Point uvMin, out Point uvMax))
            {
                if (Math.Abs(effect.PanelUvMin.X - uvMin.X) > 0.00002 ||
                    Math.Abs(effect.PanelUvMin.Y - uvMin.Y) > 0.00002)
                {
                    effect.PanelUvMin = uvMin;
                }

                if (Math.Abs(effect.PanelUvMax.X - uvMax.X) > 0.00002 ||
                    Math.Abs(effect.PanelUvMax.Y - uvMax.Y) > 0.00002)
                {
                    effect.PanelUvMax = uvMax;
                }
            }

            double texH = Math.Max(1.0, capture.CurrentFrameInfo.Height);
            double blurUvY = desiredBlurPx <= 0.05 ? 0.0 : Math.Clamp(desiredBlurPx / texH, 0.0, 0.16);
            if (Math.Abs(blurUvY - lastBlurUvY) > 0.00005)
            {
                effect.BlurRadiusUvY = blurUvY;
                lastBlurUvY = blurUvY;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private void UpdateWallpaperFallbackBackdrop(
        FrameworkElement element,
        ImageBrush brush,
        LiquidGlassEffect effect,
        double desiredBlurPx,
        ref double lastBlurUvY)
    {
        if (cachedDesktopWallpaper == null)
            return;

        try
        {
            if (brush.ImageSource != cachedDesktopWallpaper)
            {
                brush.ImageSource = cachedDesktopWallpaper;
                brush.Viewbox = new Rect(0, 0, 1, 1);
            }

            double w = element.ActualWidth;
            double h = element.ActualHeight;
            if (w <= 2 || h <= 2)
                return;

            Point topLeftPx = element.PointToScreen(new Point(0, 0));
            Point bottomRightPx = element.PointToScreen(new Point(w, h));

            PresentationSource? source = PresentationSource.FromVisual(this);
            double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

            double screenW = SystemParameters.PrimaryScreenWidth * dpiX;
            double screenH = SystemParameters.PrimaryScreenHeight * dpiY;
            if (screenW <= 1 || screenH <= 1)
                return;

            double imgW = cachedDesktopWallpaper.PixelWidth;
            double imgH = cachedDesktopWallpaper.PixelHeight;
            if (imgW <= 1 || imgH <= 1)
                return;

            double scale = Math.Max(screenW / imgW, screenH / imgH);
            double scaledW = imgW * scale;
            double scaledH = imgH * scale;
            double offsetX = (screenW - scaledW) * 0.5;
            double offsetY = (screenH - scaledH) * 0.5;

            double u1 = Math.Clamp((topLeftPx.X - offsetX) / scaledW, 0.0, 0.99);
            double v1 = Math.Clamp((topLeftPx.Y - offsetY) / scaledH, 0.0, 0.99);
            double u2 = Math.Clamp((bottomRightPx.X - offsetX) / scaledW, u1 + 0.005, 1.0);
            double v2 = Math.Clamp((bottomRightPx.Y - offsetY) / scaledH, v1 + 0.005, 1.0);

            effect.PanelUvMin = new Point(u1, v1);
            effect.PanelUvMax = new Point(u2, v2);

            double blurUvY = desiredBlurPx <= 0.05 ? 0.0 : Math.Clamp(desiredBlurPx / scaledH, 0.0, 0.16);
            if (Math.Abs(blurUvY - lastBlurUvY) > 0.00005)
            {
                effect.BlurRadiusUvY = blurUvY;
                lastBlurUvY = blurUvY;
            }
        }
        catch
        {
        }
    }
}

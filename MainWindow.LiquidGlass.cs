using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace GlassDock;

public partial class MainWindow
{
    // 96px 大外扩边距：拖动窗口时 UI 线程每帧做精确亚像素 UV 重投影，彻底消除抽帧卡顿
    private const int DockCaptureMarginPx = 96;
    private const int BoardCaptureMarginPx = 64;

    private DesktopBackdropCapture? dockBackdropCapture;
    private DesktopBackdropCapture? boardBackdropCapture;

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

    private void InitializeLiquidGlass()
    {
        if (!LiquidGlassEffect.IsSupported || DockGlassBase == null)
            return;

        try
        {
            LoadDesktopWallpaperForRefraction();

            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            dockBackdropCapture = new DesktopBackdropCapture(ownsExclusion: true, minIntervalMs: 16);
            bool liveSupported = hwnd != IntPtr.Zero && dockBackdropCapture.TryEnableExclusion(hwnd);

            if (liveSupported)
            {
                boardBackdropCapture = new DesktopBackdropCapture(ownsExclusion: false, minIntervalMs: 24);
                boardBackdropCapture.TryEnableExclusion(hwnd);
            }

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
            SystemEvents.UserPreferenceChanged -= OnSystemUserPreferenceChangedForLiquidGlass;
        }
        catch
        {
        }

        try
        {
            boardBackdropCapture?.Dispose();
            boardBackdropCapture = null;
        }
        catch
        {
        }

        try
        {
            dockBackdropCapture?.Dispose();
            dockBackdropCapture = null;
        }
        catch
        {
        }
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
            (dockBackdropCapture != null && dockBackdropCapture.IsLiveCaptureActive) ||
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
            (boardBackdropCapture != null && boardBackdropCapture.IsLiveCaptureActive) ||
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
            dockBackdropCapture?.Pause();
            boardBackdropCapture?.Pause();
            return;
        }

        if (isLiquidGlassActive)
            UpdateDockLiquidGlass(urgentCapture);

        if (isBoardLiquidGlassActive && isLaunchBoardOpen)
            UpdateBoardLiquidGlass(urgentCapture);
        else
            boardBackdropCapture?.Pause();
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
            dockBackdropCapture,
            dockBackdropBrush,
            dockLiquidGlassEffect,
            DockCaptureMarginPx,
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
            boardBackdropCapture,
            boardBackdropBrush,
            boardLiquidGlassEffect,
            BoardCaptureMarginPx,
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
        int marginPx,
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

            // 非阻塞通知后台线程更新捕获区域（UI 线程零等待）
            capture.RequestRegion(
                (int)Math.Floor(topLeftPx.X),
                (int)Math.Floor(topLeftPx.Y),
                (int)Math.Ceiling(pxW),
                (int)Math.Ceiling(pxH),
                marginPx,
                urgentCapture);

            // 若后台已有新帧，立刻上传到 WriteableBitmap
            if (!capture.TryUploadLatestFrame() || !capture.HasFrame || capture.Bitmap == null)
                return false;

            if (brush.ImageSource != capture.Bitmap)
            {
                brush.ImageSource = capture.Bitmap;
                brush.Viewbox = new Rect(0, 0, 1, 1);
            }

            // 每帧 VSync 亚像素 UV 重投影：即使后台线程尚未抓完新一帧，拖动时背景依然 100% 锁死不抽帧
            if (capture.TryComputePanelUvRect(topLeftPx.X, topLeftPx.Y, pxW, pxH, out Point uvMin, out Point uvMax))
            {
                if (Math.Abs(effect.PanelUvMin.X - uvMin.X) > 0.00015 ||
                    Math.Abs(effect.PanelUvMin.Y - uvMin.Y) > 0.00015)
                {
                    effect.PanelUvMin = uvMin;
                }

                if (Math.Abs(effect.PanelUvMax.X - uvMax.X) > 0.00015 ||
                    Math.Abs(effect.PanelUvMax.Y - uvMax.Y) > 0.00015)
                {
                    effect.PanelUvMax = uvMax;
                }
            }

            // 按实际捕获纹理高度换算物理像素模糊半径（Dock 与大展板清晰度与模糊滑块完全一致）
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

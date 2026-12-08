using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace GlassDock;

public partial class MainWindow
{
    private LiquidGlassEffect? dockLiquidGlassEffect;
    private ImageBrush? dockWallpaperBackdropBrush;
    private BitmapSource? cachedDesktopWallpaper;
    private Brush? dockGlassBaseFallbackBrush;
    private bool isLiquidGlassActive;
    private readonly Stopwatch liquidGlassClock = Stopwatch.StartNew();
    private Rect lastLiquidViewbox = Rect.Empty;
    private double lastLiquidAspect = -1;

    private void InitializeLiquidGlass()
    {
        if (!LiquidGlassEffect.IsSupported || DockGlassBase == null)
            return;

        try
        {
            dockGlassBaseFallbackBrush ??= DockGlassBase.Background;

            LoadDesktopWallpaperForRefraction();

            if (cachedDesktopWallpaper == null)
                return;

            dockWallpaperBackdropBrush = new ImageBrush(cachedDesktopWallpaper)
            {
                Stretch = Stretch.Fill,
                ViewboxUnits = BrushMappingMode.RelativeToBoundingBox,
                Viewbox = new Rect(0, 0, 1, 1)
            };

            RenderOptions.SetBitmapScalingMode(
                dockWallpaperBackdropBrush,
                BitmapScalingMode.HighQuality);

            dockLiquidGlassEffect = new LiquidGlassEffect
            {
                RefractionStrength = 1.0,
                DispersionStrength = 1.0,
                HighlightStrength = 1.0
            };

            SystemEvents.UserPreferenceChanged += OnSystemUserPreferenceChangedForLiquidGlass;

            ApplyDockMaterial();
            UpdateLiquidGlassBackdropTransform();
        }
        catch (Exception ex)
        {
            Debug.WriteLine("InitializeLiquidGlass 失败: " + ex.Message);
        }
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

            if (dockWallpaperBackdropBrush != null && cachedDesktopWallpaper != null)
            {
                dockWallpaperBackdropBrush.ImageSource = cachedDesktopWallpaper;
                lastLiquidViewbox = Rect.Empty;
                UpdateLiquidGlassBackdropTransform();
            }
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
        if (DockGlassBase == null ||
            dockLiquidGlassEffect == null ||
            dockWallpaperBackdropBrush == null ||
            cachedDesktopWallpaper == null)
        {
            isLiquidGlassActive = false;
            return false;
        }

        // 极简纯色预设时关闭液态折射，保持极简纯色行为不变
        if (dockMaterialPreset == DockMaterialPreset.Minimal)
        {
            if (isLiquidGlassActive)
            {
                DockGlassBase.Effect = null;
                if (dockGlassBaseFallbackBrush != null)
                    DockGlassBase.Background = dockGlassBaseFallbackBrush;
                isLiquidGlassActive = false;
            }

            return false;
        }

        if (!isLiquidGlassActive)
        {
            DockGlassBase.Background = dockWallpaperBackdropBrush;
            DockGlassBase.Effect = dockLiquidGlassEffect;
            isLiquidGlassActive = true;
            lastLiquidViewbox = Rect.Empty;
        }

        // 用滑块和预设微调折射、色散和高光力度（不做任何均匀磨砂）
        double opacityNorm = Math.Clamp(dockOpacityValue, 0.05, 1.0);
        double blurNorm = Math.Clamp(dockBlurValue / 100.0, 0.0, 1.0);
        bool isGlossy = dockMaterialPreset == DockMaterialPreset.Glossy;

        dockLiquidGlassEffect.RefractionStrength =
            (isGlossy ? 1.15 : 0.95) + blurNorm * 0.45;

        dockLiquidGlassEffect.DispersionStrength =
            (isGlossy ? 1.15 : 0.90) + opacityNorm * 0.35;

        dockLiquidGlassEffect.HighlightStrength =
            (isGlossy ? 1.12 : 0.90) + opacityNorm * 0.28;

        UpdateLiquidGlassBackdropTransform();
        return true;
    }

    private void UpdateLiquidGlassFrame()
    {
        if (!isLiquidGlassActive || dockLiquidGlassEffect == null)
            return;

        dockLiquidGlassEffect.Time = liquidGlassClock.Elapsed.TotalSeconds;
        UpdateLiquidGlassBackdropTransform();
    }

    private void UpdateLiquidGlassBackdropTransform()
    {
        if (!isLiquidGlassActive ||
            DockGlassBase == null ||
            dockLiquidGlassEffect == null ||
            dockWallpaperBackdropBrush == null ||
            cachedDesktopWallpaper == null ||
            !IsLoaded)
            return;

        double w = DockGlassBase.ActualWidth;
        double h = DockGlassBase.ActualHeight;
        if (w <= 2 || h <= 2)
            return;

        double aspect = w / h;
        if (Math.Abs(aspect - lastLiquidAspect) > 0.005)
        {
            dockLiquidGlassEffect.Aspect = aspect;
            lastLiquidAspect = aspect;
        }

        try
        {
            // 拿 DockGlassBase 在物理屏幕上的精确像素矩形
            Point topLeftPx = DockGlassBase.PointToScreen(new Point(0, 0));
            Point bottomRightPx = DockGlassBase.PointToScreen(new Point(w, h));

            PresentationSource? source = PresentationSource.FromVisual(this);
            double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

            double screenW = SystemParameters.PrimaryScreenWidth * dpiX;
            double screenH = SystemParameters.PrimaryScreenHeight * dpiY;
            if (screenW <= 1 || screenH <= 1)
                return;

            // 将壁纸按 Windows 默认 Fill（UniformToFill 居中铺满主屏）映射到屏幕坐标
            double imgW = cachedDesktopWallpaper.PixelWidth;
            double imgH = cachedDesktopWallpaper.PixelHeight;
            if (imgW <= 1 || imgH <= 1)
                return;

            double scale = Math.Max(screenW / imgW, screenH / imgH);
            double scaledW = imgW * scale;
            double scaledH = imgH * scale;
            double offsetX = (screenW - scaledW) * 0.5;
            double offsetY = (screenH - scaledH) * 0.5;

            double u1 = (topLeftPx.X - offsetX) / scaledW;
            double v1 = (topLeftPx.Y - offsetY) / scaledH;
            double u2 = (bottomRightPx.X - offsetX) / scaledW;
            double v2 = (bottomRightPx.Y - offsetY) / scaledH;

            u1 = Math.Clamp(u1, 0.0, 0.99);
            v1 = Math.Clamp(v1, 0.0, 0.99);
            u2 = Math.Clamp(u2, u1 + 0.005, 1.0);
            v2 = Math.Clamp(v2, v1 + 0.005, 1.0);

            Rect viewbox = new Rect(u1, v1, u2 - u1, v2 - v1);

            if (lastLiquidViewbox.IsEmpty ||
                Math.Abs(viewbox.X - lastLiquidViewbox.X) > 0.0004 ||
                Math.Abs(viewbox.Y - lastLiquidViewbox.Y) > 0.0004 ||
                Math.Abs(viewbox.Width - lastLiquidViewbox.Width) > 0.0004 ||
                Math.Abs(viewbox.Height - lastLiquidViewbox.Height) > 0.0004)
            {
                dockWallpaperBackdropBrush.Viewbox = viewbox;
                lastLiquidViewbox = viewbox;
            }
        }
        catch
        {
        }
    }
}

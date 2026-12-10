using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GlassDock;

/// <summary>
/// 异步后台实时桌面背景捕获器（零 UI 线程阻塞，解决拖动抽帧）：
/// - 在独立后台线程执行 GDI BitBlt，WPF UI 线程永不等待 DWM 同步
/// - 对自身窗口启用 WDA_EXCLUDEFROMCAPTURE，捕获真实窗口后方桌面
/// - 带大边距（默认 96px）捕获，配合 UI 线程每帧精确 UV 重投影，拖动时 60/120/144Hz 绝对丝滑
/// </summary>
public sealed class DesktopBackdropCapture : IDisposable
{
    private const uint WDA_NONE = 0x00000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const int SRCCOPY = 0x00CC0020;
    private const uint DIB_RGB_COLORS = 0;
    private const int BI_RGB = 0;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    public readonly struct CapturedFrameInfo
    {
        public readonly int ScreenLeft;
        public readonly int ScreenTop;
        public readonly int Width;
        public readonly int Height;

        public CapturedFrameInfo(int left, int top, int width, int height)
        {
            ScreenLeft = left;
            ScreenTop = top;
            Width = width;
            Height = height;
        }
    }

    private readonly bool _ownsExclusion;
    private readonly int _minIntervalMs;

    private IntPtr _excludedHwnd = IntPtr.Zero;
    private volatile bool _exclusionActive;
    private volatile bool _disposed;

    // 请求目标（UI 线程写，后台线程读）
    private readonly object _requestLock = new();
    private int _reqLeft;
    private int _reqTop;
    private int _reqWidth;
    private int _reqHeight;
    private int _reqMarginPx = 96;
    private bool _hasRequest;
    private bool _active;

    // 后台线程完成的最新像素帧（后台线程写，UI 线程取走）
    private readonly object _frameLock = new();
    private byte[]? _readyPixels;
    private int _readyLeft;
    private int _readyTop;
    private int _readyW;
    private int _readyH;
    private long _readyVersion;
    private long _uploadedVersion;

    // UI 线程专用 WPF 纹理与最近一次上传的屏幕坐标
    private WriteableBitmap? _targetBitmap;
    private CapturedFrameInfo _uploadedInfo;
    private bool _hasUploadedFrame;

    private readonly AutoResetEvent _wakeEvent = new(false);
    private Thread? _workerThread;

    public bool IsLiveCaptureActive => _exclusionActive && !_disposed;
    public WriteableBitmap? Bitmap => _targetBitmap;
    public bool HasFrame => _hasUploadedFrame && _targetBitmap != null;
    public CapturedFrameInfo CurrentFrameInfo => _uploadedInfo;

    public DesktopBackdropCapture(bool ownsExclusion = true, int minIntervalMs = 16)
    {
        _ownsExclusion = ownsExclusion;
        _minIntervalMs = Math.Max(8, minIntervalMs);
    }

    public bool TryEnableExclusion(IntPtr hwnd)
    {
        if (_disposed || hwnd == IntPtr.Zero)
            return false;

        if (_exclusionActive && _excludedHwnd == hwnd)
            return true;

        try
        {
            if (Environment.OSVersion.Version.Build < 19041)
                return false;

            if (!GetWindowDisplayAffinity(hwnd, out uint current) || current != WDA_EXCLUDEFROMCAPTURE)
            {
                if (!SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE))
                    return false;

                if (!GetWindowDisplayAffinity(hwnd, out uint actual) || actual != WDA_EXCLUDEFROMCAPTURE)
                    return false;
            }

            _excludedHwnd = hwnd;
            _exclusionActive = true;
            StartWorkerIfNeeded();
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("DesktopBackdropCapture 启用排除失败: " + ex.Message);
            return false;
        }
    }

    private void StartWorkerIfNeeded()
    {
        if (_workerThread != null)
            return;

        _workerThread = new Thread(CaptureLoop)
        {
            Name = "AeroDock.BackdropCapture",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _workerThread.Start();
    }

    /// <summary>
    /// UI 线程调用：更新需要捕获的屏幕区域（非阻塞，立即返回）。
    /// </summary>
    public void RequestRegion(int screenX, int screenY, int widthPx, int heightPx, int marginPx, bool urgent = false)
    {
        if (_disposed || !_exclusionActive || widthPx < 4 || heightPx < 4)
            return;

        bool wake = urgent;
        lock (_requestLock)
        {
            if (!_hasRequest ||
                Math.Abs(screenX - _reqLeft) >= 1 ||
                Math.Abs(screenY - _reqTop) >= 1 ||
                Math.Abs(widthPx - _reqWidth) >= 1 ||
                Math.Abs(heightPx - _reqHeight) >= 1)
            {
                wake = true;
            }

            _reqLeft = screenX;
            _reqTop = screenY;
            _reqWidth = widthPx;
            _reqHeight = heightPx;
            _reqMarginPx = Math.Clamp(marginPx, 16, 160);
            _hasRequest = true;
            _active = true;
        }

        if (wake)
            _wakeEvent.Set();
    }

    public void Pause()
    {
        lock (_requestLock)
        {
            _active = false;
        }
    }

    /// <summary>
    /// UI 线程调用：若后台已产出新帧，快速拷贝到 WriteableBitmap（零 BitBlt 阻塞）。
    /// </summary>
    public bool TryUploadLatestFrame()
    {
        if (_disposed || !_exclusionActive)
            return false;

        byte[]? pixels = null;
        int left = 0, top = 0, w = 0, h = 0;
        long ver = 0;

        lock (_frameLock)
        {
            if (_readyVersion == _uploadedVersion || _readyPixels == null || _readyW < 4 || _readyH < 4)
                return _hasUploadedFrame;

            pixels = _readyPixels;
            left = _readyLeft;
            top = _readyTop;
            w = _readyW;
            h = _readyH;
            ver = _readyVersion;
        }

        try
        {
            if (_targetBitmap == null || _targetBitmap.PixelWidth != w || _targetBitmap.PixelHeight != h)
            {
                _targetBitmap = new WriteableBitmap(w, h, 96.0, 96.0, PixelFormats.Bgr32, null);
            }

            int stride = w * 4;
            _targetBitmap.WritePixels(new Int32Rect(0, 0, w, h), pixels, stride, 0);

            _uploadedInfo = new CapturedFrameInfo(left, top, w, h);
            _uploadedVersion = ver;
            _hasUploadedFrame = true;
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("DesktopBackdropCapture 上传帧失败: " + ex.Message);
            return _hasUploadedFrame;
        }
    }

    /// <summary>
    /// 计算面板当前屏幕矩形在已上传背景帧中的归一化 UV 矩形 (u0, v0, u1, v1)。
    /// 即使窗口正在高速拖动，也能在每帧 VSync 上做精确亚像素重投影，完全消除抽帧。
    /// </summary>
    public bool TryComputePanelUvRect(
        double panelLeftPx,
        double panelTopPx,
        double panelWidthPx,
        double panelHeightPx,
        out Point uvMin,
        out Point uvMax)
    {
        uvMin = new Point(0, 0);
        uvMax = new Point(1, 1);

        if (!_hasUploadedFrame || _uploadedInfo.Width < 4 || _uploadedInfo.Height < 4)
            return false;

        double invW = 1.0 / _uploadedInfo.Width;
        double invH = 1.0 / _uploadedInfo.Height;

        double u0 = (panelLeftPx - _uploadedInfo.ScreenLeft) * invW;
        double v0 = (panelTopPx - _uploadedInfo.ScreenTop) * invH;
        double u1 = (panelLeftPx + panelWidthPx - _uploadedInfo.ScreenLeft) * invW;
        double v1 = (panelTopPx + panelHeightPx - _uploadedInfo.ScreenTop) * invH;

        // 允许稍微超出 0..1，着色器采样时会 clamp 到有效纹理范围
        uvMin = new Point(Math.Clamp(u0, -0.5, 0.99), Math.Clamp(v0, -0.5, 0.99));
        uvMax = new Point(Math.Clamp(u1, uvMin.X + 0.01, 1.5), Math.Clamp(v1, uvMin.Y + 0.01, 1.5));
        return true;
    }

    private void CaptureLoop()
    {
        IntPtr memDc = IntPtr.Zero;
        IntPtr dibBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;
        IntPtr dibBits = IntPtr.Zero;
        int dibW = 0;
        int dibH = 0;
        byte[]? scratchA = null;
        byte[]? scratchB = null;
        bool useA = true;
        Stopwatch sw = Stopwatch.StartNew();

        try
        {
            while (!_disposed)
            {
                bool active;
                int rx, ry, rw, rh, margin;
                lock (_requestLock)
                {
                    active = _active && _hasRequest;
                    rx = _reqLeft;
                    ry = _reqTop;
                    rw = _reqWidth;
                    rh = _reqHeight;
                    margin = _reqMarginPx;
                }

                if (!active)
                {
                    _wakeEvent.WaitOne(120);
                    continue;
                }

                long startMs = sw.ElapsedMilliseconds;

                int vLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
                int vTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
                int vWidth = GetSystemMetrics(SM_CXVIRTUALSCREEN);
                int vHeight = GetSystemMetrics(SM_CYVIRTUALSCREEN);

                if (vWidth > 0 && vHeight > 0)
                {
                    int vRight = vLeft + vWidth;
                    int vBottom = vTop + vHeight;

                    int capLeft = Math.Max(vLeft, rx - margin);
                    int capTop = Math.Max(vTop, ry - margin);
                    int capRight = Math.Min(vRight, rx + rw + margin);
                    int capBottom = Math.Min(vBottom, ry + rh + margin);

                    int capW = Math.Clamp(capRight - capLeft, 0, 3840);
                    int capH = Math.Clamp(capBottom - capTop, 0, 2160);

                    if (capW >= 4 && capH >= 4)
                    {
                        if (EnsureWorkerBuffers(capW, capH, ref memDc, ref dibBitmap, ref oldBitmap, ref dibBits, ref dibW, ref dibH))
                        {
                            IntPtr screenDc = GetDC(IntPtr.Zero);
                            if (screenDc != IntPtr.Zero)
                            {
                                try
                                {
                                    if (BitBlt(memDc, 0, 0, capW, capH, screenDc, capLeft, capTop, SRCCOPY))
                                    {
                                        GdiFlush();
                                        int byteCount = capW * capH * 4;
                                        ref byte[]? buf = ref (useA ? ref scratchA : ref scratchB);
                                        if (buf == null || buf.Length != byteCount)
                                            buf = new byte[byteCount];

                                        Marshal.Copy(dibBits, buf, 0, byteCount);
                                        useA = !useA;

                                        lock (_frameLock)
                                        {
                                            _readyPixels = buf;
                                            _readyLeft = capLeft;
                                            _readyTop = capTop;
                                            _readyW = capW;
                                            _readyH = capH;
                                            _readyVersion++;
                                        }
                                    }
                                }
                                finally
                                {
                                    ReleaseDC(IntPtr.Zero, screenDc);
                                }
                            }
                        }
                    }
                }

                long elapsed = sw.ElapsedMilliseconds - startMs;
                int waitMs = (int)Math.Max(1, _minIntervalMs - elapsed);
                _wakeEvent.WaitOne(waitMs);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("DesktopBackdropCapture 后台线程异常: " + ex.Message);
        }
        finally
        {
            ReleaseWorkerBuffers(ref memDc, ref dibBitmap, ref oldBitmap, ref dibBits, ref dibW, ref dibH);
        }
    }

    private static bool EnsureWorkerBuffers(
        int width,
        int height,
        ref IntPtr memDc,
        ref IntPtr dibBitmap,
        ref IntPtr oldBitmap,
        ref IntPtr dibBits,
        ref int dibW,
        ref int dibH)
    {
        if (memDc != IntPtr.Zero && dibBitmap != IntPtr.Zero && dibW == width && dibH == height)
            return true;

        ReleaseWorkerBuffers(ref memDc, ref dibBitmap, ref oldBitmap, ref dibBits, ref dibW, ref dibH);

        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            return false;

        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
                return false;

            BITMAPINFO bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BI_RGB
                }
            };

            dibBitmap = CreateDIBSection(screenDc, ref bmi, DIB_RGB_COLORS, out dibBits, IntPtr.Zero, 0);
            if (dibBitmap == IntPtr.Zero || dibBits == IntPtr.Zero)
            {
                ReleaseWorkerBuffers(ref memDc, ref dibBitmap, ref oldBitmap, ref dibBits, ref dibW, ref dibH);
                return false;
            }

            oldBitmap = SelectObject(memDc, dibBitmap);
            dibW = width;
            dibH = height;
            return true;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static void ReleaseWorkerBuffers(
        ref IntPtr memDc,
        ref IntPtr dibBitmap,
        ref IntPtr oldBitmap,
        ref IntPtr dibBits,
        ref int dibW,
        ref int dibH)
    {
        if (memDc != IntPtr.Zero && oldBitmap != IntPtr.Zero)
        {
            SelectObject(memDc, oldBitmap);
            oldBitmap = IntPtr.Zero;
        }

        if (dibBitmap != IntPtr.Zero)
        {
            DeleteObject(dibBitmap);
            dibBitmap = IntPtr.Zero;
        }

        if (memDc != IntPtr.Zero)
        {
            DeleteDC(memDc);
            memDc = IntPtr.Zero;
        }

        dibBits = IntPtr.Zero;
        dibW = 0;
        dibH = 0;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _wakeEvent.Set();

        try
        {
            _workerThread?.Join(300);
        }
        catch
        {
        }

        _workerThread = null;
        _wakeEvent.Dispose();
        _targetBitmap = null;

        if (_ownsExclusion && _exclusionActive && _excludedHwnd != IntPtr.Zero)
        {
            try
            {
                SetWindowDisplayAffinity(_excludedHwnd, WDA_NONE);
            }
            catch
            {
            }
        }

        _exclusionActive = false;
        _excludedHwnd = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint pdwAffinity);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc,
        ref BITMAPINFO pbmi,
        uint usage,
        out IntPtr ppvBits,
        IntPtr hSection,
        uint offset);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(
        IntPtr hdcDest,
        int xDest,
        int yDest,
        int width,
        int height,
        IntPtr hdcSrc,
        int xSrc,
        int ySrc,
        int rop);

    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();
}

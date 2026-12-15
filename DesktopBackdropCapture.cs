using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using WinForms = System.Windows.Forms;

namespace GlassDock;

/// <summary>
/// 零内容保护冲突、零闪烁、零拖动抖动的固定全屏坐标系实时桌面背景捕获器：
/// - 绝不调用 SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)，主窗口始终保持 WDA_NONE：
///   1) NVIDIA 录屏（ShadowPlay / NVIDIA App）正常录制，不再提示“AeroDock 正在阻止录屏”
///   2) Windows 系统截屏工具（Win+Shift+S 等）正常截取 AeroDock
/// - 全局仅创建一个 DirectComposition + DWM Shared MultiWindow Visual + WGC 捕获管线；
/// - 使用“固定当前显示器全屏坐标系 (monLeft, monTop, texW, texH)”的单一共享 WriteableBitmap，
///   拖动 Dock 或打开展板时背景纹理原点永不漂移、不重裁剪，只更新 Shader 的 PanelUvMin/Max，
///   彻底消除移动窗口时 WritePixels 原点跳变与 UV 异步相位差导致的画面抖动；
/// - 仅在排除窗口列表或显示器切换时更新 DWM MultiWindow Visual，真三缓冲 + 空帧过滤 + SIMD 去重。
/// </summary>
public sealed class DesktopBackdropCapture : IDisposable
{
    private const uint WDA_NONE = 0x00000000;

    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint WS_EX_NOREDIRECTIONBITMAP = 0x00200000;

    private const int GWL_EXSTYLE = -20;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint PM_REMOVE = 0x0001;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
    private const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
    private const uint EVENT_OBJECT_DESTROY = 0x8001;
    private const uint EVENT_OBJECT_HIDE = 0x8003;
    private const int OBJID_WINDOW = 0;
    private const int CHILDID_SELF = 0;
    private const uint GA_ROOT = 2;

    private const int DWMWA_CLOAKED = 14;

    private const uint D3D_DRIVER_TYPE_HARDWARE = 1;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;
    private const uint D3D11_USAGE_STAGING = 3;
    private const uint D3D11_CPU_ACCESS_READ = 0x20000;
    private const uint D3D11_MAP_READ = 1;
    private const int DXGI_FORMAT_B8G8R8A8_UNORM = 87;

    private static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IID_ID3D10Multithread = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid IID_IDCompositionDesktopDevice = new("5f4633fe-1e08-4cb8-8c75-ce24333f5602");
    private static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628e81b-3cac-4c60-b7f4-23ce0e0c3356");
    private static readonly Guid IID_IGraphicsCaptureItem = new("79c3f95b-31f7-4ec2-a464-632ef5d30760");
    private static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1");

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
    private readonly uint _currentPid = (uint)Environment.ProcessId;

    private IntPtr _excludedHwnd = IntPtr.Zero;
    private volatile bool _captureActive;
    private volatile bool _disposed;

    // 请求焦点（仅用于检测跨屏与激活状态，不触发纹理原点重裁剪）
    private readonly object _requestLock = new();
    private int _focusCenterX;
    private int _focusCenterY;
    private bool _hasRequest;
    private bool _active;

    // 真三缓冲全屏帧交接
    private readonly object _frameLock = new();
    private byte[]? _readyPixels;
    private byte[]? _recyclePixels;
    private int _readyLeft;
    private int _readyTop;
    private int _readyW;
    private int _readyH;
    private int _readyDirtyTop;
    private int _readyDirtyHeight;
    private long _readyVersion;
    private long _uploadedVersion;
    private long _frameEpoch;
    private long _uploadedEpoch;

    // UI 线程独占：Dock 与大展板共用同一张固定全屏坐标系 WriteableBitmap
    private byte[]? _uiOwnedPixels;
    private WriteableBitmap? _targetBitmap;
    private CapturedFrameInfo _uploadedInfo;
    private bool _hasUploadedFrame;

    // 后台线程独占：Staging 纹理与 SIMD 去重快照
    private byte[]? _workerSpareBuf;
    private byte[]? _lastPublishedPixels;
    private int _lastPublishedLeft;
    private int _lastPublishedTop;
    private int _lastPublishedW;
    private int _lastPublishedH;

    private readonly AutoResetEvent _wakeEvent = new(false);
    private readonly ManualResetEventSlim _initEvent = new(false);
    private volatile bool _initSucceeded;
    private volatile bool _hasEverInitialized;
    private volatile bool _rebuildRequested;
    private Thread? _workerThread;

    public bool IsLiveCaptureActive => _captureActive && !_disposed;
    public WriteableBitmap? Bitmap => _targetBitmap;
    public bool HasFrame => _hasUploadedFrame && _targetBitmap != null && _uploadedEpoch == Volatile.Read(ref _frameEpoch);
    public CapturedFrameInfo CurrentFrameInfo => _uploadedInfo;

    public DesktopBackdropCapture(bool ownsExclusion = true, int minIntervalMs = 16)
    {
        _ownsExclusion = ownsExclusion;
        _minIntervalMs = Math.Clamp(minIntervalMs, 16, 66);
    }

    public bool TryEnableExclusion(IntPtr hwnd)
    {
        if (_disposed || hwnd == IntPtr.Zero)
            return false;

        if (_captureActive && _excludedHwnd == hwnd)
            return true;

        try
        {
            if (_ownsExclusion && GetWindowDisplayAffinity(hwnd, out uint current) && current != WDA_NONE)
            {
                SetWindowDisplayAffinity(hwnd, WDA_NONE);
            }

            if (!GraphicsCaptureSession.IsSupported())
                return false;

            _excludedHwnd = hwnd;
            _initSucceeded = false;
            _initEvent.Reset();

            StartWorkerIfNeeded();

            if (!_initEvent.Wait(2500) || !_initSucceeded)
            {
                Debug.WriteLine("DesktopBackdropCapture: SharedDesktopSceneCapture 初始化失败，回退静态壁纸。");
                _captureActive = false;
                return false;
            }

            _captureActive = true;
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("DesktopBackdropCapture 初始化失败: " + ex.Message);
            _captureActive = false;
            return false;
        }
    }

    private void StartWorkerIfNeeded()
    {
        if (_workerThread != null && _workerThread.IsAlive)
            return;

        _workerThread = new Thread(CaptureLoop)
        {
            Name = "AeroDock.SharedBackdrop",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _workerThread.SetApartmentState(ApartmentState.STA);
        _workerThread.Start();
    }

    /// <summary>
    /// UI 线程调用：告知面板当前屏幕中心（仅用于保持活跃及跨屏切换，绝不在同屏拖动时移动纹理原点）。
    /// </summary>
    public void RequestFocus(int centerX, int centerY, bool urgent = false)
    {
        if (_disposed || !_captureActive)
            return;

        if (!urgent && _active && _hasRequest &&
            Math.Abs(_focusCenterX - centerX) <= 4 &&
            Math.Abs(_focusCenterY - centerY) <= 4)
        {
            return;
        }

        bool wake = urgent;
        lock (_requestLock)
        {
            if (!_hasRequest || !_active)
                wake = true;

            _focusCenterX = centerX;
            _focusCenterY = centerY;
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
    /// 仅作废当前已缓存帧（不立刻重建），让 UI 立即回退静态壁纸，避免解锁淡出期间残留锁屏画面。
    /// </summary>
    public void InvalidateCurrentFrame()
    {
        if (_disposed)
            return;

        InvalidateFramesInternal();
    }

    /// <summary>
    /// 请求后台线程重建 DWM + WGC 捕获管线（用于开机锁屏解锁、显示器拓扑变更或捕获停帧自愈）。
    /// clearCurrentFrame 为 true 时会立刻作废旧帧，使 UI 在拿到新首帧前先回退静态壁纸，避免残留锁屏画面。
    /// </summary>
    public void RequestRebuild(bool clearCurrentFrame = false)
    {
        if (_disposed || !_captureActive)
            return;

        if (clearCurrentFrame)
            InvalidateFramesInternal();

        _rebuildRequested = true;
        _wakeEvent.Set();
    }

    private void InvalidateFramesInternal()
    {
        lock (_frameLock)
        {
            _readyPixels = null;
            _frameEpoch++;
        }
    }

    /// <summary>
    /// UI 线程调用：若后台已产出新帧，通过三缓冲原子交换取走像素并写入固定全屏 WriteableBitmap。
    /// </summary>
    public bool TryUploadLatestFrame()
    {
        if (_disposed || !_captureActive)
            return false;

        long currentEpoch = Volatile.Read(ref _frameEpoch);
        if (Volatile.Read(ref _readyVersion) == _uploadedVersion)
            return _hasUploadedFrame && _uploadedEpoch == currentEpoch;

        byte[]? pixels;
        int left, top, w, h, dirtyTop, dirtyHeight;
        long ver;
        long epoch;

        lock (_frameLock)
        {
            epoch = _frameEpoch;
            if (_readyVersion == _uploadedVersion || _readyPixels == null || _readyW < 4 || _readyH < 4)
                return _hasUploadedFrame && _uploadedEpoch == epoch;

            pixels = _readyPixels;
            _readyPixels = null;
            if (_uiOwnedPixels != null)
                _recyclePixels = _uiOwnedPixels;
            _uiOwnedPixels = pixels;

            left = _readyLeft;
            top = _readyTop;
            w = _readyW;
            h = _readyH;
            dirtyTop = _readyDirtyTop;
            dirtyHeight = _readyDirtyHeight;
            ver = _readyVersion;
        }

        try
        {
            bool fullUpload = false;
            if (_targetBitmap == null || _targetBitmap.PixelWidth != w || _targetBitmap.PixelHeight != h)
            {
                _targetBitmap = new WriteableBitmap(w, h, 96.0, 96.0, PixelFormats.Bgr32, null);
                fullUpload = true;
            }

            int stride = w * 4;
            if (fullUpload || dirtyHeight <= 0 || dirtyTop < 0 || dirtyTop + dirtyHeight > h)
            {
                _targetBitmap.WritePixels(new Int32Rect(0, 0, w, h), pixels, stride, 0);
            }
            else
            {
                _targetBitmap.WritePixels(
                    new Int32Rect(0, dirtyTop, w, dirtyHeight),
                    pixels,
                    stride,
                    dirtyTop * stride);
            }

            _uploadedInfo = new CapturedFrameInfo(left, top, w, h);
            _uploadedVersion = ver;
            _uploadedEpoch = epoch;
            _hasUploadedFrame = true;
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("DesktopBackdropCapture 上传帧失败: " + ex.Message);
            return _hasUploadedFrame && _uploadedEpoch == Volatile.Read(ref _frameEpoch);
        }
    }

    /// <summary>
    /// 计算面板当前屏幕矩形在固定全屏背景纹理中的精确归一化 UV 矩形 (u0, v0, u1, v1)。
    /// </summary>
    public bool TryComputePanelUvRect(
        double panelLeftPx,
        double panelTopPx,
        double panelWidthPx,
        double panelHeightPx,
        out System.Windows.Point uvMin,
        out System.Windows.Point uvMax)
    {
        uvMin = new System.Windows.Point(0, 0);
        uvMax = new System.Windows.Point(1, 1);

        if (!_hasUploadedFrame || _uploadedInfo.Width < 4 || _uploadedInfo.Height < 4)
            return false;

        double invW = 1.0 / _uploadedInfo.Width;
        double invH = 1.0 / _uploadedInfo.Height;

        double u0 = (panelLeftPx - _uploadedInfo.ScreenLeft) * invW;
        double v0 = (panelTopPx - _uploadedInfo.ScreenTop) * invH;
        double u1 = (panelLeftPx + panelWidthPx - _uploadedInfo.ScreenLeft) * invW;
        double v1 = (panelTopPx + panelHeightPx - _uploadedInfo.ScreenTop) * invH;

        uvMin = new System.Windows.Point(Math.Clamp(u0, -0.5, 0.995), Math.Clamp(v0, -0.5, 0.995));
        uvMax = new System.Windows.Point(Math.Clamp(u1, uvMin.X + 0.005, 1.5), Math.Clamp(v1, uvMin.Y + 0.005, 1.5));
        return true;
    }

    private void CaptureLoop()
    {
        int consecutiveFailures = 0;

        while (!_disposed)
        {
            // 若当前处于锁屏/登录安全桌面且曾初始化过，等待切回用户交互桌面再重建管线
            if (_hasEverInitialized && !IsInputDesktopActive())
            {
                _wakeEvent.WaitOne(250);
                continue;
            }

            _rebuildRequested = false;
            bool sessionOk = RunCaptureSessionOnce();

            if (_disposed)
                break;

            // 首次初始化失败（如系统不支持 WGC 或 DWM 序号不可用），直接退出并回退静态壁纸
            if (!_hasEverInitialized)
                break;

            if (sessionOk)
            {
                consecutiveFailures = 0;
                if (_rebuildRequested)
                    _wakeEvent.WaitOne(120);
            }
            else
            {
                consecutiveFailures++;
                int backoffMs = Math.Min(3000, 400 * consecutiveFailures);
                _wakeEvent.WaitOne(backoffMs);
            }
        }
    }

    private bool RunCaptureSessionOnce()
    {
        IntPtr dwmMod = IntPtr.Zero;
        IntPtr ownerHwnd = IntPtr.Zero;
        IntPtr carrierHwnd = IntPtr.Zero;
        IntPtr d3dDevice = IntPtr.Zero;
        IntPtr d3dContext = IntPtr.Zero;
        IntPtr dxgiDevice = IntPtr.Zero;
        IntPtr dcompDevice = IntPtr.Zero;
        IntPtr dcompTarget = IntPtr.Zero;
        IntPtr rootVisual = IntPtr.Zero;
        IntPtr desktopVisual = IntPtr.Zero;
        IntPtr desktopThumb = IntPtr.Zero;
        IntPtr multiWinVisual = IntPtr.Zero;
        IntPtr multiWinThumb = IntPtr.Zero;
        IntPtr winrtDeviceAbi = IntPtr.Zero;
        IntPtr stagingTex = IntPtr.Zero;
        int stagingW = 0;
        int stagingH = 0;
        IntPtr hookForeground = IntPtr.Zero;
        IntPtr hookMinimize = IntPtr.Zero;
        IntPtr hookDestroyHide = IntPtr.Zero;
        WinEventDelegate? winEventProc = null;

        IDirect3DDevice? winrtDevice = null;
        GraphicsCaptureItem? captureItem = null;
        Direct3D11CaptureFramePool? framePool = null;
        GraphicsCaptureSession? captureSession = null;

        // 每次新建/重建会话时清空去重快照，确保新首帧一定会被发布到 UI
        _lastPublishedPixels = null;

        int monLeft = 0;
        int monTop = 0;
        int monW = 1920;
        int monH = 1080;

        var excludedList = new List<IntPtr>(8);
        var lastExcludedList = new List<IntPtr>(8);
        int lastExclMonLeft = int.MinValue, lastExclMonTop = int.MinValue, lastExclMonW = 0, lastExclMonH = 0;

        Stopwatch sw = Stopwatch.StartNew();
        long lastExcludeCheckMs = -1000;
        long lastFrameMs = 0;
        bool receivedAnyFrame = false;
        bool wasDesktopLocked = !IsInputDesktopActive();
        int startupNudgeCount = 0;
        long lastNudgeMs = 0;
        bool externalRefreshImmediate = false;
        long externalRefreshMidAtMs = -1;
        long externalRefreshTailAtMs = -1;
        long lastExternalEventMs = -1000;

        try
        {
            dwmMod = LoadLibraryW("dwmapi.dll");
            if (dwmMod == IntPtr.Zero)
                throw new NotSupportedException("dwmapi.dll load failed");

            IntPtr pCreateThumbVisual = GetProcAddress(dwmMod, new IntPtr(147));
            IntPtr pCreateMultiVisual = GetProcAddress(dwmMod, new IntPtr(163));
            IntPtr pUpdateMultiVisual = GetProcAddress(dwmMod, new IntPtr(164));
            if (pCreateThumbVisual == IntPtr.Zero || pCreateMultiVisual == IntPtr.Zero || pUpdateMultiVisual == IntPtr.Zero)
                throw new NotSupportedException("DWM shared visual ordinals unavailable");

            var createSharedThumbVisual = Marshal.GetDelegateForFunctionPointer<DwmpCreateSharedThumbnailVisualDelegate>(pCreateThumbVisual);
            var createSharedMultiVisual = Marshal.GetDelegateForFunctionPointer<DwmpCreateSharedMultiWindowVisualDelegate>(pCreateMultiVisual);
            var updateSharedMultiVisual = Marshal.GetDelegateForFunctionPointer<DwmpUpdateSharedMultiWindowVisualDelegate>(pUpdateMultiVisual);

            var primaryBounds = WinForms.Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
            monLeft = primaryBounds.Left;
            monTop = primaryBounds.Top;
            monW = Math.Max(64, primaryBounds.Width);
            monH = Math.Max(64, primaryBounds.Height);

            uint[] featureLevels = new uint[] { 0xB100, 0xB000, 0xA100, 0xA000 };
            CheckHr(D3D11CreateDevice(
                IntPtr.Zero,
                D3D_DRIVER_TYPE_HARDWARE,
                IntPtr.Zero,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                featureLevels,
                (uint)featureLevels.Length,
                D3D11_SDK_VERSION,
                out d3dDevice,
                out _,
                out d3dContext));

            Guid iidMt = IID_ID3D10Multithread;
            if (Marshal.QueryInterface(d3dDevice, ref iidMt, out IntPtr mtPtr) >= 0 && mtPtr != IntPtr.Zero)
            {
                try
                {
                    IntPtr vt = Marshal.ReadIntPtr(mtPtr);
                    var setMt = Marshal.GetDelegateForFunctionPointer<SetMultithreadProtectedDelegate>(
                        Marshal.ReadIntPtr(vt, 5 * IntPtr.Size));
                    setMt(mtPtr, true);
                }
                finally
                {
                    Marshal.Release(mtPtr);
                }
            }

            Guid iidDxgi = IID_IDXGIDevice;
            CheckHr(Marshal.QueryInterface(d3dDevice, ref iidDxgi, out dxgiDevice));

            Guid iidDcomp = IID_IDCompositionDesktopDevice;
            CheckHr(DCompositionCreateDevice3(dxgiDevice, ref iidDcomp, out dcompDevice));

            IntPtr hInstance = GetModuleHandle(null);
            int vLeft = GetSystemMetrics(76);
            int vTop = GetSystemMetrics(77);
            int carrierX = vLeft - monW - 64;
            int carrierY = vTop;

            ownerHwnd = CreateWindowExW(
                0,
                "Static",
                "AeroDockSharedOwner",
                WS_POPUP,
                0, 0, 1, 1,
                IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);

            carrierHwnd = CreateWindowExW(
                WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOPMOST,
                "Static",
                "AeroDockSharedCarrier",
                WS_POPUP,
                carrierX, carrierY, monW, monH,
                ownerHwnd, IntPtr.Zero, hInstance, IntPtr.Zero);

            if (carrierHwnd == IntPtr.Zero)
                throw new InvalidOperationException("CreateWindowExW failed for Carrier");

            int one = 1;
            GCHandle wcaPin = GCHandle.Alloc(one, GCHandleType.Pinned);
            try
            {
                var wca = new WINDOWCOMPOSITIONATTRIBDATA
                {
                    Attribute = 13, // WCA_CLOAK
                    Data = wcaPin.AddrOfPinnedObject(),
                    SizeOfData = sizeof(int)
                };
                SetWindowCompositionAttribute(carrierHwnd, ref wca);
            }
            finally
            {
                wcaPin.Free();
            }

            CheckHr(createSharedMultiVisual(carrierHwnd, dcompDevice, out multiWinVisual, out multiWinThumb));
            if (multiWinVisual == IntPtr.Zero || multiWinThumb == IntPtr.Zero)
                throw new InvalidOperationException("DwmpCreateSharedMultiWindowVisual returned null");

            UpdateMultiWindowExclusionsIfChanged(
                updateSharedMultiVisual,
                multiWinThumb,
                carrierHwnd,
                ownerHwnd,
                monLeft, monTop, monW, monH,
                excludedList,
                lastExcludedList,
                ref lastExclMonLeft, ref lastExclMonTop, ref lastExclMonW, ref lastExclMonH,
                force: true);
            lastExcludeCheckMs = sw.ElapsedMilliseconds;

            TryCreateDesktopShellVisual(
                createSharedThumbVisual,
                carrierHwnd,
                dcompDevice,
                monLeft, monTop, monW, monH,
                out desktopVisual,
                out desktopThumb);

            CheckHr(DCompDesktopCreateVisual(dcompDevice, out rootVisual));
            if (desktopVisual != IntPtr.Zero)
            {
                CheckHr(DCompVisualAddVisual(rootVisual, desktopVisual, false, IntPtr.Zero));
                CheckHr(DCompVisualAddVisual(rootVisual, multiWinVisual, true, desktopVisual));
            }
            else
            {
                CheckHr(DCompVisualAddVisual(rootVisual, multiWinVisual, true, IntPtr.Zero));
            }

            CheckHr(DCompDesktopCreateTargetForHwnd(dcompDevice, carrierHwnd, false, out dcompTarget));
            CheckHr(DCompTargetSetRoot(dcompTarget, rootVisual));
            CheckHr(DCompCommit(dcompDevice));

            ShowWindow(carrierHwnd, SW_SHOWNOACTIVATE);
            PumpMessages();
            DwmFlush();

            CheckHr(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out winrtDeviceAbi));
            winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(winrtDeviceAbi);
            captureItem = CreateCaptureItemForWindow(carrierHwnd);
            if (captureItem == null)
                throw new InvalidOperationException("CreateCaptureItemForWindow returned null");

            captureItem.Closed += OnWgcItemClosed;

            var itemSize = captureItem.Size;
            int poolW = Math.Max(64, itemSize.Width);
            int poolH = Math.Max(64, itemSize.Height);

            framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                winrtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                new SizeInt32(poolW, poolH));

            framePool.FrameArrived += OnWgcFrameArrived;

            captureSession = framePool.CreateCaptureSession(captureItem);
            try { captureSession.IsCursorCaptureEnabled = false; } catch { }
            try { captureSession.IsBorderRequired = false; } catch { }
            captureSession.StartCapture();

            ShowWindow(carrierHwnd, SW_HIDE);
            SetWindowLongPtrW(carrierHwnd, GWL_EXSTYLE, new IntPtr(unchecked((int)(WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOPMOST))));
            ShowWindow(carrierHwnd, SW_SHOWNOACTIVATE);
            PumpMessages();

            // 监听外部顶层窗口关闭/隐藏/最小化/前台切换：
            // 解决关闭窗口后 DWM 对 Cloaked 离屏 SharedMultiWindowVisual 延迟推帧导致 Dock 背景卡在旧窗口最后一帧的问题
            winEventProc = (_, eventType, hwnd, idObject, idChild, _, _) =>
            {
                if (idObject != OBJID_WINDOW || idChild != CHILDID_SELF || hwnd == IntPtr.Zero)
                    return;

                if (eventType != EVENT_OBJECT_DESTROY && GetAncestor(hwnd, GA_ROOT) != hwnd)
                    return;

                long evMs = sw.ElapsedMilliseconds;
                if (evMs - lastExternalEventMs >= 40)
                    externalRefreshImmediate = true;

                externalRefreshMidAtMs = evMs + 120;
                externalRefreshTailAtMs = evMs + 320;
                lastExternalEventMs = evMs;
                try
                {
                    if (!_disposed)
                        _wakeEvent.Set();
                }
                catch (ObjectDisposedException)
                {
                }
            };

            const uint hookFlags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
            hookForeground = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, winEventProc, 0, 0, hookFlags);
            hookMinimize = SetWinEventHook(EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND, IntPtr.Zero, winEventProc, 0, 0, hookFlags);
            hookDestroyHide = SetWinEventHook(EVENT_OBJECT_DESTROY, EVENT_OBJECT_HIDE, IntPtr.Zero, winEventProc, 0, 0, hookFlags);

            _hasEverInitialized = true;
            if (!_initEvent.IsSet)
            {
                _initSucceeded = true;
                _initEvent.Set();
            }

            while (!_disposed && !_rebuildRequested)
            {
                PumpMessages();

                bool active;
                int fcx, fcy;
                lock (_requestLock)
                {
                    active = _active && _hasRequest;
                    fcx = _focusCenterX;
                    fcy = _focusCenterY;
                }

                if (!active)
                {
                    _wakeEvent.WaitOne(80);
                    continue;
                }

                long nowMs = sw.ElapsedMilliseconds;

                // 外部窗口关闭/隐藏/最小化/切换后的三段式尾帧补刷（立即 + 120ms + 320ms 动画结束）
                bool needExternalRefresh = false;
                if (externalRefreshImmediate)
                {
                    externalRefreshImmediate = false;
                    needExternalRefresh = true;
                }
                if (externalRefreshMidAtMs >= 0 && nowMs >= externalRefreshMidAtMs)
                {
                    externalRefreshMidAtMs = -1;
                    needExternalRefresh = true;
                }
                if (externalRefreshTailAtMs >= 0 && nowMs >= externalRefreshTailAtMs)
                {
                    externalRefreshTailAtMs = -1;
                    needExternalRefresh = true;
                }

                if (needExternalRefresh && !wasDesktopLocked)
                {
                    UpdateMultiWindowExclusionsIfChanged(
                        updateSharedMultiVisual,
                        multiWinThumb,
                        carrierHwnd,
                        ownerHwnd,
                        monLeft, monTop, monW, monH,
                        excludedList,
                        lastExcludedList,
                        ref lastExclMonLeft, ref lastExclMonTop, ref lastExclMonW, ref lastExclMonH,
                        force: true);
                    DCompCommit(dcompDevice);
                }

                // 跨屏时才切换显示器区域（同屏内拖动绝不改变纹理尺寸或原点）
                var monBounds = WinForms.Screen.FromPoint(new System.Drawing.Point(fcx, fcy)).Bounds;
                if (monBounds.Width >= 64 && monBounds.Height >= 64 &&
                    (monBounds.Left != monLeft || monBounds.Top != monTop || monBounds.Width != monW || monBounds.Height != monH))
                {
                    monLeft = monBounds.Left;
                    monTop = monBounds.Top;
                    monW = monBounds.Width;
                    monH = monBounds.Height;

                    int vl = GetSystemMetrics(76);
                    int vt = GetSystemMetrics(77);
                    SetWindowPos(carrierHwnd, IntPtr.Zero, vl - monW - 64, vt, monW, monH, SWP_NOZORDER | SWP_NOACTIVATE);

                    // 跨屏时同步更新底层桌面缩略图到目标显示器，避免双屏拖动时壁纸背景停留在旧屏
                    if (desktopVisual != IntPtr.Zero)
                    {
                        try { DCompVisualRemoveVisual(rootVisual, desktopVisual); } catch { }
                        Marshal.Release(desktopVisual);
                        desktopVisual = IntPtr.Zero;
                    }
                    if (desktopThumb != IntPtr.Zero)
                    {
                        try { DwmUnregisterThumbnail(desktopThumb); } catch { }
                        desktopThumb = IntPtr.Zero;
                    }
                    if (TryCreateDesktopShellVisual(
                        createSharedThumbVisual,
                        carrierHwnd,
                        dcompDevice,
                        monLeft, monTop, monW, monH,
                        out desktopVisual,
                        out desktopThumb))
                    {
                        DCompVisualAddVisual(rootVisual, desktopVisual, false, multiWinVisual);
                    }

                    UpdateMultiWindowExclusionsIfChanged(
                        updateSharedMultiVisual,
                        multiWinThumb,
                        carrierHwnd,
                        ownerHwnd,
                        monLeft, monTop, monW, monH,
                        excludedList,
                        lastExcludedList,
                        ref lastExclMonLeft, ref lastExclMonTop, ref lastExclMonW, ref lastExclMonH,
                        force: true);
                    DCompCommit(dcompDevice);
                    framePool.Recreate(
                        winrtDevice,
                        DirectXPixelFormat.B8G8R8A8UIntNormalized,
                        2,
                        new SizeInt32(monW, monH));
                    lastExcludeCheckMs = nowMs;
                }

                if (nowMs - lastExcludeCheckMs >= 500)
                {
                    // 1) 锁屏/安全桌面检测：锁屏期间绝不发布锁屏画面，解锁返回用户桌面后延迟重建管线
                    bool desktopActive = IsInputDesktopActive();
                    if (!desktopActive)
                    {
                        if (!wasDesktopLocked)
                        {
                            wasDesktopLocked = true;
                            InvalidateFramesInternal();
                        }
                        lastExcludeCheckMs = nowMs;
                        _wakeEvent.WaitOne(200);
                        continue;
                    }
                    else if (wasDesktopLocked)
                    {
                        wasDesktopLocked = false;
                        InvalidateFramesInternal();
                        _wakeEvent.WaitOne(350);
                        _rebuildRequested = true;
                        break;
                    }

                    bool needCommit = false;

                    // 2) 开机早期 explorer.exe 未就绪导致底层桌面缩略图缺失时，就绪后自动补挂
                    if (desktopVisual == IntPtr.Zero &&
                        TryCreateDesktopShellVisual(
                            createSharedThumbVisual,
                            carrierHwnd,
                            dcompDevice,
                            monLeft, monTop, monW, monH,
                            out desktopVisual,
                            out desktopThumb))
                    {
                        DCompVisualAddVisual(rootVisual, desktopVisual, false, multiWinVisual);
                        needCommit = true;
                    }

                    // 3) 常规排除列表检查
                    if (UpdateMultiWindowExclusionsIfChanged(
                        updateSharedMultiVisual,
                        multiWinThumb,
                        carrierHwnd,
                        ownerHwnd,
                        monLeft, monTop, monW, monH,
                        excludedList,
                        lastExcludedList,
                        ref lastExclMonLeft, ref lastExclMonTop, ref lastExclMonW, ref lastExclMonH,
                        force: false))
                    {
                        needCommit = true;
                    }

                    // 4) 开机/重建初期停帧自愈（处理锁屏淡出瞬间抓到旧帧后 DWM 停帧的情况）
                    if (nowMs <= 12000 && nowMs - lastFrameMs >= 2000 && nowMs - lastNudgeMs >= 2000)
                    {
                        if (startupNudgeCount < 2)
                        {
                            startupNudgeCount++;
                            lastNudgeMs = nowMs;
                            UpdateMultiWindowExclusionsIfChanged(
                                updateSharedMultiVisual,
                                multiWinThumb,
                                carrierHwnd,
                                ownerHwnd,
                                monLeft, monTop, monW, monH,
                                excludedList,
                                lastExcludedList,
                                ref lastExclMonLeft, ref lastExclMonTop, ref lastExclMonW, ref lastExclMonH,
                                force: true);
                            needCommit = true;
                        }
                        else if (!receivedAnyFrame && nowMs >= 6500)
                        {
                            _rebuildRequested = true;
                            break;
                        }
                    }

                    if (needCommit)
                        DCompCommit(dcompDevice);

                    lastExcludeCheckMs = nowMs;
                }

                Direct3D11CaptureFrame? latestFrame = null;
                while (true)
                {
                    Direct3D11CaptureFrame? next = framePool.TryGetNextFrame();
                    if (next == null)
                        break;
                    latestFrame?.Dispose();
                    latestFrame = next;
                }

                if (latestFrame != null)
                {
                    using (latestFrame)
                    {
                        if (!wasDesktopLocked)
                        {
                            ProcessFullMonitorFrame(
                                latestFrame,
                                d3dDevice,
                                d3dContext,
                                monLeft,
                                monTop,
                                ref stagingTex,
                                ref stagingW,
                                ref stagingH);
                            receivedAnyFrame = true;
                            lastFrameMs = sw.ElapsedMilliseconds;
                        }
                    }
                }

                int effectiveInterval = (monW * monH > 4_000_000) ? Math.Max(_minIntervalMs, 24) : _minIntervalMs;
                long elapsed = sw.ElapsedMilliseconds - nowMs;
                int waitMs = (int)Math.Max(1, effectiveInterval - elapsed);
                _wakeEvent.WaitOne(waitMs);
            }

            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("DesktopBackdropCapture SharedDesktopSceneCapture 异常: " + ex.Message);
            if (!_initEvent.IsSet)
            {
                _initSucceeded = false;
                _initEvent.Set();
            }
            return false;
        }
        finally
        {
            if (hookDestroyHide != IntPtr.Zero) { try { UnhookWinEvent(hookDestroyHide); } catch { } }
            if (hookMinimize != IntPtr.Zero) { try { UnhookWinEvent(hookMinimize); } catch { } }
            if (hookForeground != IntPtr.Zero) { try { UnhookWinEvent(hookForeground); } catch { } }
            GC.KeepAlive(winEventProc);

            if (captureItem != null)
            {
                try { captureItem.Closed -= OnWgcItemClosed; } catch { }
            }

            if (framePool != null)
            {
                try { framePool.FrameArrived -= OnWgcFrameArrived; } catch { }
            }

            try { captureSession?.Dispose(); } catch { }
            try { framePool?.Dispose(); } catch { }
            try { winrtDevice?.Dispose(); } catch { }

            if (stagingTex != IntPtr.Zero) Marshal.Release(stagingTex);
            if (multiWinThumb != IntPtr.Zero) { try { DwmUnregisterThumbnail(multiWinThumb); } catch { } }
            if (desktopThumb != IntPtr.Zero) { try { DwmUnregisterThumbnail(desktopThumb); } catch { } }
            if (multiWinVisual != IntPtr.Zero) Marshal.Release(multiWinVisual);
            if (desktopVisual != IntPtr.Zero) Marshal.Release(desktopVisual);
            if (rootVisual != IntPtr.Zero) Marshal.Release(rootVisual);
            if (dcompTarget != IntPtr.Zero) Marshal.Release(dcompTarget);
            if (dcompDevice != IntPtr.Zero) Marshal.Release(dcompDevice);
            if (winrtDeviceAbi != IntPtr.Zero) Marshal.Release(winrtDeviceAbi);
            if (dxgiDevice != IntPtr.Zero) Marshal.Release(dxgiDevice);
            if (d3dContext != IntPtr.Zero) Marshal.Release(d3dContext);
            if (d3dDevice != IntPtr.Zero) Marshal.Release(d3dDevice);

            if (carrierHwnd != IntPtr.Zero) DestroyWindow(carrierHwnd);
            if (ownerHwnd != IntPtr.Zero) DestroyWindow(ownerHwnd);
            if (dwmMod != IntPtr.Zero) FreeLibrary(dwmMod);
        }
    }

    private static bool TryCreateDesktopShellVisual(
        DwmpCreateSharedThumbnailVisualDelegate createSharedThumbVisual,
        IntPtr carrierHwnd,
        IntPtr dcompDevice,
        int monLeft,
        int monTop,
        int monW,
        int monH,
        out IntPtr desktopVisual,
        out IntPtr desktopThumb)
    {
        desktopVisual = IntPtr.Zero;
        desktopThumb = IntPtr.Zero;

        IntPtr shellHwnd = GetShellWindow();
        if (shellHwnd == IntPtr.Zero || !GetWindowRect(shellHwnd, out RECT shellRect))
            return false;

        var thumbProps = new DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = 0x0400001F,
            rcDestination = new RECT { left = 0, top = 0, right = monW, bottom = monH },
            rcSource = new RECT
            {
                left = Math.Max(0, monLeft - shellRect.left),
                top = Math.Max(0, monTop - shellRect.top),
                right = Math.Max(1, monLeft - shellRect.left + monW),
                bottom = Math.Max(1, monTop - shellRect.top + monH)
            },
            opacity = 255,
            fVisible = true,
            fSourceClientAreaOnly = false
        };

        if (createSharedThumbVisual(carrierHwnd, shellHwnd, 2, ref thumbProps, dcompDevice, out desktopVisual, out desktopThumb) >= 0 &&
            desktopVisual != IntPtr.Zero)
        {
            return true;
        }

        if (desktopThumb != IntPtr.Zero)
        {
            try { DwmUnregisterThumbnail(desktopThumb); } catch { }
            desktopThumb = IntPtr.Zero;
        }
        desktopVisual = IntPtr.Zero;
        return false;
    }

    private static bool IsWindowCloaked(IntPtr hwnd)
    {
        return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0;
    }

    private bool UpdateMultiWindowExclusionsIfChanged(
        DwmpUpdateSharedMultiWindowVisualDelegate updateFn,
        IntPtr multiWinThumb,
        IntPtr carrierHwnd,
        IntPtr ownerHwnd,
        int monLeft,
        int monTop,
        int monW,
        int monH,
        List<IntPtr> excludedList,
        List<IntPtr> lastExcludedList,
        ref int lastMonLeft,
        ref int lastMonTop,
        ref int lastMonW,
        ref int lastMonH,
        bool force)
    {
        excludedList.Clear();

        if (_excludedHwnd != IntPtr.Zero)
            excludedList.Add(_excludedHwnd);

        EnumWindows((h, _) =>
        {
            if (h == ownerHwnd || h == carrierHwnd || h == _excludedHwnd)
                return true;

            GetWindowThreadProcessId(h, out uint pid);
            if (pid == _currentPid && IsWindowVisible(h) && !IsWindowCloaked(h) && !excludedList.Contains(h))
            {
                excludedList.Add(h);
            }
            return true;
        }, IntPtr.Zero);

        excludedList.Sort((a, b) => a.ToInt64().CompareTo(b.ToInt64()));

        bool sameBounds =
            monLeft == lastMonLeft &&
            monTop == lastMonTop &&
            monW == lastMonW &&
            monH == lastMonH;

        bool sameList = excludedList.Count == lastExcludedList.Count;
        if (sameList)
        {
            for (int i = 0; i < excludedList.Count; i++)
            {
                if (excludedList[i] != lastExcludedList[i])
                {
                    sameList = false;
                    break;
                }
            }
        }

        if (!force && sameBounds && sameList)
            return false;

        IntPtr[]? exclArray = excludedList.Count > 0 ? excludedList.ToArray() : null;
        uint exclCount = exclArray != null ? (uint)exclArray.Length : 0;

        RECT srcRect = new RECT
        {
            left = monLeft,
            top = monTop,
            right = monLeft + monW,
            bottom = monTop + monH
        };
        SIZE dstSize = new SIZE { cx = monW, cy = monH };

        int hr = updateFn(multiWinThumb, null, 0, exclArray, exclCount, ref srcRect, ref dstSize, 1);
        if (hr < 0 && exclArray != null && _excludedHwnd != IntPtr.Zero)
        {
            IntPtr[] fallback = new[] { _excludedHwnd };
            updateFn(multiWinThumb, null, 0, fallback, 1, ref srcRect, ref dstSize, 1);
        }

        lastExcludedList.Clear();
        lastExcludedList.AddRange(excludedList);
        lastMonLeft = monLeft;
        lastMonTop = monTop;
        lastMonW = monW;
        lastMonH = monH;
        return true;
    }

    private void OnWgcFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        try
        {
            if (!_disposed)
                _wakeEvent.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnWgcItemClosed(GraphicsCaptureItem sender, object args)
    {
        try
        {
            if (!_disposed)
            {
                _rebuildRequested = true;
                _wakeEvent.Set();
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private const uint DESKTOP_READOBJECTS = 0x0001;
    private const int UOI_NAME = 2;

    private static bool IsInputDesktopActive()
    {
        IntPtr hDesk = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
        if (hDesk == IntPtr.Zero)
            return false;

        try
        {
            char[] nameBuf = new char[64];
            if (!GetUserObjectInformationW(hDesk, UOI_NAME, nameBuf, (uint)(nameBuf.Length * sizeof(char)), out uint needed))
                return true;

            int charLen = (int)(needed / sizeof(char));
            if (charLen > 0 && charLen <= nameBuf.Length && nameBuf[charLen - 1] == '\0')
                charLen--;

            return MemoryExtensions.Equals(
                nameBuf.AsSpan(0, Math.Clamp(charLen, 0, nameBuf.Length)),
                "Default".AsSpan(),
                StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseDesktop(hDesk);
        }
    }

    private void ProcessFullMonitorFrame(
        Direct3D11CaptureFrame frame,
        IntPtr d3dDevice,
        IntPtr d3dContext,
        int monLeft,
        int monTop,
        ref IntPtr stagingTex,
        ref int stagingW,
        ref int stagingH)
    {
        IntPtr surfaceAbi = MarshalInterface<IDirect3DSurface>.FromManaged(frame.Surface);
        if (surfaceAbi == IntPtr.Zero)
            return;

        IntPtr srcTex = IntPtr.Zero;
        try
        {
            srcTex = GetTexture2DFromSurface(surfaceAbi);
            if (srcTex == IntPtr.Zero)
                return;

            GetTexture2DDesc(srcTex, out D3D11_TEXTURE2D_DESC srcDesc);
            int texW = Math.Clamp((int)srcDesc.Width, 0, 7680);
            int texH = Math.Clamp((int)srcDesc.Height, 0, 4320);
            if (texW < 4 || texH < 4)
                return;

            if (stagingTex == IntPtr.Zero || stagingW != texW || stagingH != texH)
            {
                if (stagingTex != IntPtr.Zero)
                {
                    Marshal.Release(stagingTex);
                    stagingTex = IntPtr.Zero;
                }

                var desc = new D3D11_TEXTURE2D_DESC
                {
                    Width = (uint)texW,
                    Height = (uint)texH,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                    SampleDescCount = 1,
                    SampleDescQuality = 0,
                    Usage = D3D11_USAGE_STAGING,
                    BindFlags = 0,
                    CPUAccessFlags = D3D11_CPU_ACCESS_READ,
                    MiscFlags = 0
                };

                stagingTex = CreateTexture2D(d3dDevice, ref desc);
                if (stagingTex == IntPtr.Zero)
                    return;

                stagingW = texW;
                stagingH = texH;
            }

            var srcBox = new D3D11_BOX
            {
                left = 0,
                top = 0,
                front = 0,
                right = (uint)texW,
                bottom = (uint)texH,
                back = 1
            };

            CopySubresourceRegion(d3dContext, stagingTex, 0, 0, 0, 0, srcTex, 0, ref srcBox);

            if (MapResource(d3dContext, stagingTex, 0, D3D11_MAP_READ, 0, out D3D11_MAPPED_SUBRESOURCE mapped) >= 0 &&
                mapped.pData != IntPtr.Zero)
            {
                try
                {
                    int dstStride = texW * 4;
                    int byteCount = dstStride * texH;

                    byte[]? writeBuf = _workerSpareBuf;
                    _workerSpareBuf = null;
                    if (writeBuf == null || writeBuf.Length != byteCount)
                    {
                        lock (_frameLock)
                        {
                            if (_recyclePixels != null && _recyclePixels.Length == byteCount)
                            {
                                writeBuf = _recyclePixels;
                                _recyclePixels = null;
                            }
                        }
                    }
                    if (writeBuf == null || writeBuf.Length != byteCount)
                        writeBuf = new byte[byteCount];

                    int srcPitch = (int)mapped.RowPitch;
                    if (srcPitch == dstStride)
                    {
                        Marshal.Copy(mapped.pData, writeBuf, 0, byteCount);
                    }
                    else
                    {
                        for (int y = 0; y < texH; y++)
                        {
                            Marshal.Copy(IntPtr.Add(mapped.pData, y * srcPitch), writeBuf, y * dstStride, dstStride);
                        }
                    }

                    if (IsAllZeroTransparent(writeBuf, texW, texH))
                    {
                        _workerSpareBuf = writeBuf;
                        return;
                    }

                    int dirtyTop = 0;
                    int dirtyHeight = texH;

                    if (_lastPublishedPixels != null &&
                        _lastPublishedPixels.Length == byteCount &&
                        _lastPublishedLeft == monLeft &&
                        _lastPublishedTop == monTop &&
                        _lastPublishedW == texW &&
                        _lastPublishedH == texH)
                    {
                        ReadOnlySpan<byte> curSpan = writeBuf.AsSpan(0, byteCount);
                        ReadOnlySpan<byte> prevSpan = _lastPublishedPixels.AsSpan(0, byteCount);

                        int firstDiffRow = -1;
                        for (int y = 0; y < texH; y++)
                        {
                            int rowOff = y * dstStride;
                            if (!curSpan.Slice(rowOff, dstStride).SequenceEqual(prevSpan.Slice(rowOff, dstStride)))
                            {
                                firstDiffRow = y;
                                break;
                            }
                        }

                        if (firstDiffRow < 0)
                        {
                            _workerSpareBuf = writeBuf;
                            return;
                        }

                        int lastDiffRow = firstDiffRow;
                        for (int y = texH - 1; y > firstDiffRow; y--)
                        {
                            int rowOff = y * dstStride;
                            if (!curSpan.Slice(rowOff, dstStride).SequenceEqual(prevSpan.Slice(rowOff, dstStride)))
                            {
                                lastDiffRow = y;
                                break;
                            }
                        }

                        dirtyTop = firstDiffRow;
                        dirtyHeight = lastDiffRow - firstDiffRow + 1;
                    }

                    if (_lastPublishedPixels == null || _lastPublishedPixels.Length != byteCount)
                        _lastPublishedPixels = new byte[byteCount];
                    Buffer.BlockCopy(writeBuf, dirtyTop * dstStride, _lastPublishedPixels, dirtyTop * dstStride, dirtyHeight * dstStride);
                    _lastPublishedLeft = monLeft;
                    _lastPublishedTop = monTop;
                    _lastPublishedW = texW;
                    _lastPublishedH = texH;

                    byte[]? superseded;
                    lock (_frameLock)
                    {
                        bool hadUnconsumed = _readyPixels != null && _readyW == texW && _readyH == texH;
                        if (hadUnconsumed)
                        {
                            int mergedTop = Math.Min(_readyDirtyTop, dirtyTop);
                            int mergedBottom = Math.Max(_readyDirtyTop + _readyDirtyHeight, dirtyTop + dirtyHeight);
                            dirtyTop = mergedTop;
                            dirtyHeight = mergedBottom - mergedTop;
                        }

                        superseded = _readyPixels;
                        _readyPixels = writeBuf;
                        _readyLeft = monLeft;
                        _readyTop = monTop;
                        _readyW = texW;
                        _readyH = texH;
                        _readyDirtyTop = dirtyTop;
                        _readyDirtyHeight = dirtyHeight;
                        _readyVersion++;
                    }

                    if (superseded != null)
                        _workerSpareBuf = superseded;
                }
                finally
                {
                    UnmapResource(d3dContext, stagingTex, 0);
                }
            }
        }
        finally
        {
            if (srcTex != IntPtr.Zero) Marshal.Release(srcTex);
            Marshal.Release(surfaceAbi);
        }
    }

    private static bool IsAllZeroTransparent(byte[] bgra, int width, int height)
    {
        int stride = width * 4;
        for (int gy = 0; gy < 5; gy++)
        {
            int y = (height - 1) * gy / 4;
            int rowOff = y * stride;
            for (int gx = 0; gx < 5; gx++)
            {
                int x = (width - 1) * gx / 4;
                int off = rowOff + x * 4;
                if (off + 3 < bgra.Length &&
                    (bgra[off] | bgra[off + 1] | bgra[off + 2] | bgra[off + 3]) != 0)
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static GraphicsCaptureItem? CreateCaptureItemForWindow(IntPtr hwnd)
    {
        IntPtr hstr = IntPtr.Zero;
        IntPtr factory = IntPtr.Zero;
        IntPtr itemAbi = IntPtr.Zero;
        try
        {
            const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
            if (WindowsCreateString(className, (uint)className.Length, out hstr) < 0)
                return null;

            Guid iidInterop = IID_IGraphicsCaptureItemInterop;
            if (RoGetActivationFactory(hstr, ref iidInterop, out factory) < 0 || factory == IntPtr.Zero)
                return null;

            IntPtr vtable = Marshal.ReadIntPtr(factory);
            var createForWindow = Marshal.GetDelegateForFunctionPointer<CreateForWindowDelegate>(
                Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size));

            Guid iidItem = IID_IGraphicsCaptureItem;
            if (createForWindow(factory, hwnd, ref iidItem, out itemAbi) < 0 || itemAbi == IntPtr.Zero)
                return null;

            return MarshalInterface<GraphicsCaptureItem>.FromAbi(itemAbi);
        }
        finally
        {
            if (itemAbi != IntPtr.Zero) Marshal.Release(itemAbi);
            if (factory != IntPtr.Zero) Marshal.Release(factory);
            if (hstr != IntPtr.Zero) WindowsDeleteString(hstr);
        }
    }

    private static void CheckHr(int hr)
    {
        if (hr < 0)
            Marshal.ThrowExceptionForHR(hr);
    }

    private static int DCompCommit(IntPtr dcompDevice)
    {
        IntPtr vt = Marshal.ReadIntPtr(dcompDevice);
        var fn = Marshal.GetDelegateForFunctionPointer<DCompCommitDelegate>(Marshal.ReadIntPtr(vt, 3 * IntPtr.Size));
        return fn(dcompDevice);
    }

    // IDCompositionDesktopDevice vtable: 3=Commit, 6=CreateVisual, 24=CreateTargetForHwnd
    private static int DCompDesktopCreateVisual(IntPtr dcompDesktopDevice, out IntPtr visual)
    {
        IntPtr vt = Marshal.ReadIntPtr(dcompDesktopDevice);
        var fn = Marshal.GetDelegateForFunctionPointer<DCompCreateVisualDelegate>(Marshal.ReadIntPtr(vt, 6 * IntPtr.Size));
        return fn(dcompDesktopDevice, out visual);
    }

    private static int DCompDesktopCreateTargetForHwnd(IntPtr dcompDesktopDevice, IntPtr hwnd, bool topmost, out IntPtr target)
    {
        IntPtr vt = Marshal.ReadIntPtr(dcompDesktopDevice);
        var fn = Marshal.GetDelegateForFunctionPointer<DCompCreateTargetForHwndDelegate>(Marshal.ReadIntPtr(vt, 24 * IntPtr.Size));
        return fn(dcompDesktopDevice, hwnd, topmost, out target);
    }

    private static int DCompTargetSetRoot(IntPtr target, IntPtr visual)
    {
        IntPtr vt = Marshal.ReadIntPtr(target);
        var fn = Marshal.GetDelegateForFunctionPointer<DCompSetRootDelegate>(Marshal.ReadIntPtr(vt, 3 * IntPtr.Size));
        return fn(target, visual);
    }

    private static int DCompVisualAddVisual(IntPtr parentVisual, IntPtr childVisual, bool insertAbove, IntPtr refVisual)
    {
        IntPtr vt = Marshal.ReadIntPtr(parentVisual);
        var fn = Marshal.GetDelegateForFunctionPointer<DCompAddVisualDelegate>(Marshal.ReadIntPtr(vt, 16 * IntPtr.Size));
        return fn(parentVisual, childVisual, insertAbove, refVisual);
    }

    private static int DCompVisualRemoveVisual(IntPtr parentVisual, IntPtr childVisual)
    {
        IntPtr vt = Marshal.ReadIntPtr(parentVisual);
        var fn = Marshal.GetDelegateForFunctionPointer<DCompRemoveVisualDelegate>(Marshal.ReadIntPtr(vt, 17 * IntPtr.Size));
        return fn(parentVisual, childVisual);
    }

    private static IntPtr GetTexture2DFromSurface(IntPtr surfaceAbi)
    {
        Guid iidAccess = IID_IDirect3DDxgiInterfaceAccess;
        if (Marshal.QueryInterface(surfaceAbi, ref iidAccess, out IntPtr access) < 0 || access == IntPtr.Zero)
            return IntPtr.Zero;

        try
        {
            IntPtr vt = Marshal.ReadIntPtr(access);
            var getIface = Marshal.GetDelegateForFunctionPointer<GetInterfaceDelegate>(Marshal.ReadIntPtr(vt, 3 * IntPtr.Size));
            Guid iidTex = IID_ID3D11Texture2D;
            return getIface(access, ref iidTex, out IntPtr tex) >= 0 ? tex : IntPtr.Zero;
        }
        finally
        {
            Marshal.Release(access);
        }
    }

    private static void GetTexture2DDesc(IntPtr tex, out D3D11_TEXTURE2D_DESC desc)
    {
        IntPtr vt = Marshal.ReadIntPtr(tex);
        var fn = Marshal.GetDelegateForFunctionPointer<GetDescDelegate>(Marshal.ReadIntPtr(vt, 10 * IntPtr.Size));
        fn(tex, out desc);
    }

    private static IntPtr CreateTexture2D(IntPtr d3dDevice, ref D3D11_TEXTURE2D_DESC desc)
    {
        IntPtr vt = Marshal.ReadIntPtr(d3dDevice);
        var fn = Marshal.GetDelegateForFunctionPointer<CreateTexture2DDelegate>(Marshal.ReadIntPtr(vt, 5 * IntPtr.Size));
        return fn(d3dDevice, ref desc, IntPtr.Zero, out IntPtr tex) >= 0 ? tex : IntPtr.Zero;
    }

    private static void CopySubresourceRegion(
        IntPtr context,
        IntPtr dstResource,
        uint dstSubresource,
        uint dstX,
        uint dstY,
        uint dstZ,
        IntPtr srcResource,
        uint srcSubresource,
        ref D3D11_BOX srcBox)
    {
        IntPtr vt = Marshal.ReadIntPtr(context);
        var fn = Marshal.GetDelegateForFunctionPointer<CopySubresourceRegionDelegate>(Marshal.ReadIntPtr(vt, 46 * IntPtr.Size));
        fn(context, dstResource, dstSubresource, dstX, dstY, dstZ, srcResource, srcSubresource, ref srcBox);
    }

    private static int MapResource(
        IntPtr context,
        IntPtr resource,
        uint subresource,
        uint mapType,
        uint mapFlags,
        out D3D11_MAPPED_SUBRESOURCE mapped)
    {
        IntPtr vt = Marshal.ReadIntPtr(context);
        var fn = Marshal.GetDelegateForFunctionPointer<MapDelegate>(Marshal.ReadIntPtr(vt, 14 * IntPtr.Size));
        return fn(context, resource, subresource, mapType, mapFlags, out mapped);
    }

    private static void UnmapResource(IntPtr context, IntPtr resource, uint subresource)
    {
        IntPtr vt = Marshal.ReadIntPtr(context);
        var fn = Marshal.GetDelegateForFunctionPointer<UnmapDelegate>(Marshal.ReadIntPtr(vt, 15 * IntPtr.Size));
        fn(context, resource, subresource);
    }

    private static void PumpMessages()
    {
        while (PeekMessageW(out MSG msg, IntPtr.Zero, 0, 0, PM_REMOVE))
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _captureActive = false;
        _wakeEvent.Set();

        try
        {
            _workerThread?.Join(800);
        }
        catch
        {
        }

        _workerThread = null;
        _wakeEvent.Dispose();
        _initEvent.Dispose();
        _targetBitmap = null;
        _uiOwnedPixels = null;
        _excludedHwnd = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx, cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public UIntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWCOMPOSITIONATTRIBDATA
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DWM_THUMBNAIL_PROPERTIES
    {
        public uint dwFlags;
        public RECT rcDestination;
        public RECT rcSource;
        public byte opacity;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fVisible;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fSourceClientAreaOnly;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_TEXTURE2D_DESC
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public int Format;
        public uint SampleDescCount;
        public uint SampleDescQuality;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_BOX
    {
        public uint left, top, front, right, bottom, back;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_SUBRESOURCE
    {
        public IntPtr pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DwmpCreateSharedThumbnailVisualDelegate(
        IntPtr hwndDestination,
        IntPtr hwndSource,
        uint dwThumbnailFlags,
        ref DWM_THUMBNAIL_PROPERTIES pThumbnailProperties,
        IntPtr pDCompDevice,
        out IntPtr ppVisual,
        out IntPtr phThumbnailId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DwmpCreateSharedMultiWindowVisualDelegate(
        IntPtr hwndDestination,
        IntPtr pDCompDevice,
        out IntPtr ppVisual,
        out IntPtr phThumbnailId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DwmpUpdateSharedMultiWindowVisualDelegate(
        IntPtr hThumbnailId,
        [MarshalAs(UnmanagedType.LPArray)] IntPtr[]? phwndInclude,
        uint chwndInclude,
        [MarshalAs(UnmanagedType.LPArray)] IntPtr[]? phwndExclude,
        uint chwndExclude,
        ref RECT prcSource,
        ref SIZE pSizeDestination,
        uint dwFlags);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DCompCommitDelegate(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DCompCreateTargetForHwndDelegate(IntPtr self, IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool topmost, out IntPtr target);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DCompCreateVisualDelegate(IntPtr self, out IntPtr visual);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DCompSetRootDelegate(IntPtr self, IntPtr visual);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DCompAddVisualDelegate(IntPtr self, IntPtr childVisual, [MarshalAs(UnmanagedType.Bool)] bool insertAbove, IntPtr refVisual);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DCompRemoveVisualDelegate(IntPtr self, IntPtr childVisual);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateForWindowDelegate(IntPtr self, IntPtr hwnd, ref Guid iid, out IntPtr result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetInterfaceDelegate(IntPtr self, ref Guid iid, out IntPtr result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetMultithreadProtectedDelegate(IntPtr self, [MarshalAs(UnmanagedType.Bool)] bool bMTProtect);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GetDescDelegate(IntPtr self, out D3D11_TEXTURE2D_DESC desc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateTexture2DDelegate(IntPtr self, ref D3D11_TEXTURE2D_DESC desc, IntPtr initialData, out IntPtr tex);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CopySubresourceRegionDelegate(
        IntPtr self, IntPtr dstResource, uint dstSubresource, uint dstX, uint dstY, uint dstZ,
        IntPtr srcResource, uint srcSubresource, ref D3D11_BOX srcBox);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int MapDelegate(IntPtr self, IntPtr resource, uint subresource, uint mapType, uint mapFlags, out D3D11_MAPPED_SUBRESOURCE mapped);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void UnmapDelegate(IntPtr self, IntPtr resource, uint subresource);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string lpLibFileName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr hModule);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, IntPtr procName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter, uint driverType, IntPtr software, uint flags,
        [MarshalAs(UnmanagedType.LPArray)] uint[] featureLevels, uint featureLevelsCount,
        uint sdkVersion, out IntPtr ppDevice, out uint pFeatureLevel, out IntPtr ppImmediateContext);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [DllImport("dcomp.dll")]
    private static extern int DCompositionCreateDevice3(IntPtr renderingDevice, ref Guid iid, out IntPtr dcompositionDevice);

    [DllImport("dwmapi.dll")]
    private static extern int DwmUnregisterThumbnail(IntPtr hThumbnailId);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint pdwAffinity);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowCompositionAttribute(IntPtr hwnd, ref WINDOWCOMPOSITIONATTRIBDATA data);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool PeekMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, [MarshalAs(UnmanagedType.Bool)] bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformationW(IntPtr hObj, int nIndex, [Out] char[] pvInfo, uint nLength, out uint lpnLengthNeeded);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);
}

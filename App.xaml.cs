using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media.Animation;
using WinForms = System.Windows.Forms;

namespace GlassDock;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    private const string SingleInstanceMutexName = "Local\\AeroDock_SingleInstance_Mutex";
    private const string ActivateEventName = "Local\\AeroDock_Activate_Event";

    private Mutex? singleInstanceMutex;
    private EventWaitHandle? activateEvent;
    private volatile bool isExiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        RegisterGlobalExceptionHandlers();

        bool createdNew;

        try
        {
            singleInstanceMutex = new Mutex(
                initiallyOwned: true,
                name: SingleInstanceMutexName,
                createdNew: out createdNew);
        }
        catch (AbandonedMutexException)
        {
            createdNew = true;
        }
        catch
        {
            createdNew = true;
        }

        if (!createdNew)
        {
            try
            {
                using EventWaitHandle existingEvent =
                    EventWaitHandle.OpenExisting(ActivateEventName);
                existingEvent.Set();
            }
            catch
            {
                // 已有实例可能正在启动中，直接退出即可
            }

            try
            {
                singleInstanceMutex?.Dispose();
                singleInstanceMutex = null;
            }
            catch
            {
            }

            Shutdown();
            return;
        }

        base.OnStartup(e);

        ConfigureHighRefreshRateAnimations();

        StartActivateListener();

        MainWindow mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    private void StartActivateListener()
    {
        try
        {
            activateEvent = new EventWaitHandle(
                initialState: false,
                mode: EventResetMode.AutoReset,
                name: ActivateEventName);

            Thread listener = new Thread(() =>
            {
                while (!isExiting)
                {
                    try
                    {
                        if (activateEvent == null || !activateEvent.WaitOne())
                            break;

                        if (isExiting)
                            break;

                        Dispatcher.BeginInvoke(() =>
                        {
                            if (MainWindow == null)
                                return;

                            if (!MainWindow.IsVisible)
                                MainWindow.Show();

                            if (MainWindow.WindowState == WindowState.Minimized)
                                MainWindow.WindowState = WindowState.Normal;

                            MainWindow.Activate();
                        });
                    }
                    catch
                    {
                        break;
                    }
                }
            })
            {
                IsBackground = true,
                Name = "AeroDock_SingleInstanceListener"
            };

            listener.Start();
        }
        catch
        {
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        isExiting = true;

        try
        {
            activateEvent?.Set();
            activateEvent?.Dispose();
            activateEvent = null;
        }
        catch
        {
        }

        try
        {
            if (singleInstanceMutex != null)
            {
                singleInstanceMutex.ReleaseMutex();
                singleInstanceMutex.Dispose();
                singleInstanceMutex = null;
            }
        }
        catch
        {
        }

        base.OnExit(e);
    }

    private static bool desiredFrameRateConfigured;

    private static void ConfigureHighRefreshRateAnimations()
    {
        if (desiredFrameRateConfigured)
            return;

        desiredFrameRateConfigured = true;

        int targetFps = DetectMaxDisplayRefreshRate();

        try
        {
            Timeline.DesiredFrameRateProperty.OverrideMetadata(
                typeof(Timeline),
                new FrameworkPropertyMetadata { DefaultValue = targetFps });
        }
        catch
        {
        }
    }

    private static int DetectMaxDisplayRefreshRate()
    {
        int maxHz = 0;

        try
        {
            foreach (WinForms.Screen screen in WinForms.Screen.AllScreens)
            {
                DEVMODE dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
                if (EnumDisplaySettings(screen.DeviceName, ENUM_CURRENT_SETTINGS, ref dm) &&
                    dm.dmDisplayFrequency > maxHz)
                {
                    maxHz = (int)dm.dmDisplayFrequency;
                }
            }
        }
        catch
        {
        }

        if (maxHz <= 1)
        {
            try
            {
                DEVMODE dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
                if (EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, ref dm))
                    maxHz = (int)dm.dmDisplayFrequency;
            }
            catch
            {
            }
        }

        if (maxHz <= 1)
            return 120;

        return Math.Clamp(maxHz, 60, 360);
    }

    private const int ENUM_CURRENT_SETTINGS = -1;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(
        string? lpszDeviceName,
        int iModeNum,
        ref DEVMODE lpDevMode);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            AppPaths.LogCrash("ui-unhandled", args.Exception);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                AppPaths.LogCrash("domain-unhandled", ex);
        };

        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppPaths.LogCrash("task-unobserved", args.Exception);
            args.SetObserved();
        };
    }
}


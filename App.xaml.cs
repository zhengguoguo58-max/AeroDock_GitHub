using System;
using System.Threading;
using System.Windows;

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


using System;
using System.Threading.Tasks;
using MechControl.Theme;
using Microsoft.UI.Xaml;

namespace MechControl;

public partial class App : Application
{
    private Window? _window;

    public static MainWindow? CurrentWindow { get; private set; }

    // 单实例：第二个进程只负责把已存在的窗口叫出来，然后退出。
    private static Mutex? _instanceMutex;
    private static EventWaitHandle? _showEvent;
    private static RegisteredWaitHandle? _showWait;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => LogCrash("XAML", e.Exception);
        AppDomain.CurrentDomain.UnhandledException +=
            (_, e) => LogCrash("AppDomain", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogCrash("Task", e.Exception);
            e.SetObserved();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => LogLifecycle("process exit");
        try
        {
            Microsoft.Win32.SystemEvents.SessionEnding +=
                (_, e) =>
                {
                    LogLifecycle($"session ending: {e.Reason}");
                    Services.GpuOcService.OnSessionEnding(e.Reason);
                };
        }
        catch
        {
        }
    }

    /// <summary>追加一条生命周期日志：启动、切页、关闭原因，崩溃后可以还原现场。</summary>
    public static void LogLifecycle(string message)
    {
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(AppContext.BaseDirectory, "lifecycle.log"),
                $"{DateTime.Now:O} pid={Environment.ProcessId} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    /// <summary>追加崩溃日志，不覆盖上一次记录。</summary>
    public static void LogCrash(string source, Exception? exception)
    {
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(AppContext.BaseDirectory, "crash.log"),
                $"{DateTime.Now:O} [{source}]{Environment.NewLine}" +
                (exception?.ToString() ?? "(no exception object)") + Environment.NewLine +
                "---" + Environment.NewLine);
        }
        catch
        {
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // CLI 分支优先：不创建窗口、不初始化主题资源。
        if (Services.CliCommandService.TryHandle(
                System.Environment.GetCommandLineArgs(), out int cliExitCode))
        {
            System.Environment.Exit(cliExitCode);
        }

        // 单实例：多个进程会抢 EC、HID、托盘图标，而且看起来像“崩了”。
        _instanceMutex = new Mutex(initiallyOwned: true, @"Local\MechControl.SingleInstance",
            out bool isPrimary);
        if (!isPrimary)
        {
            try
            {
                EventWaitHandle.OpenExisting(@"Local\MechControl.ShowWindow").Set();
            }
            catch
            {
            }

            Environment.Exit(0);
        }

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset,
            @"Local\MechControl.ShowWindow");
        _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) =>
        {
            CurrentWindow?.DispatcherQueue.TryEnqueue(() => CurrentWindow?.ShowFromTray());
        }, null, Timeout.Infinite, executeOnlyOnce: false);

        // 必须在第一帧前写入 M3 调色板，否则 ThemeResource 会取到空画刷。
        Services.AppSettings.Load();
        switch (Services.AppSettings.Accent)
        {
            case "custom":
                MaterialColor.ApplyToResourcesWithSeed(
                    MaterialColor.AccentSeedFromHex(Services.AppSettings.AccentHex));
                break;
            case "system":
                MaterialColor.ApplyToResources();
                break;
            default:
                MaterialColor.ApplyToResourcesWithSeed(
                    MaterialColor.AccentSeedFromName(Services.AppSettings.Accent));
                break;
        }

        // 显卡超频持久化：用户开启过才自动重放，未开启时不碰 NVAPI。
        Services.GpuOcService.Start();

        // 屏幕调色持久化：只在用户开启过且当前不是 HDR 时重放。
        Services.DisplayColorTuningService.InitializeOnStartup();

        string[] commandLine = System.Environment.GetCommandLineArgs();
        bool startHidden =
            System.Array.IndexOf(commandLine, "--silent") >= 0 ||
            System.Array.IndexOf(commandLine, "--background") >= 0;

        _window = new MainWindow();
        CurrentWindow = (MainWindow)_window;
        if (startHidden)
        {
            CurrentWindow.StartInBackground();
        }
        else
        {
            _window.Activate();
        }

        // 调试/截图用：--page power 直接落到指定页面。
        LogLifecycle($"start v{Services.AppInfo.VersionText} args={string.Join(' ', commandLine)}");
        int index = System.Array.IndexOf(commandLine, "--page");
        if (index >= 0 && index + 1 < commandLine.Length && CurrentWindow is not null)
        {
            string tag = commandLine[index + 1];
            CurrentWindow.DispatcherQueue.TryEnqueue(() => CurrentWindow.NavigateTo(tag));
        }

        // 调试：直接弹出托盘性能面板。
        if (System.Array.IndexOf(commandLine, "--panel") >= 0 && CurrentWindow is not null)
        {
            MainWindow window = CurrentWindow;
            bool queued = window.DispatcherQueue.TryEnqueue(() => window.ShowTrayPanel());
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(System.AppContext.BaseDirectory, "panel.log"),
                    $"{System.DateTime.Now:O} enqueue panel={queued}{System.Environment.NewLine}");
            }
            catch
            {
            }
        }

        // 调试：直接打开托盘右键面板，用于截图和交互验收。
        if (System.Array.IndexOf(commandLine, "--tray-menu") >= 0 && CurrentWindow is not null)
        {
            MainWindow window = CurrentWindow;
            window.DispatcherQueue.TryEnqueue(() => window.ShowTrayMenuAt(300, 300));
        }
        else if (System.Array.IndexOf(commandLine, "--tray-menu-live") >= 0 && CurrentWindow is not null)
        {
            MainWindow window = CurrentWindow;
            window.DispatcherQueue.TryEnqueue(() => window.ShowTrayMenuAtLive(300, 300));
        }

        // 调试：运行时切换主题色，用于验证不重启也能重算调色板。
        int accentIndex = System.Array.IndexOf(commandLine, "--accent");
        if (accentIndex >= 0 && accentIndex + 1 < commandLine.Length && CurrentWindow is not null)
        {
            Services.AppSettings.Accent = commandLine[accentIndex + 1];
            CurrentWindow.DispatcherQueue.TryEnqueue(() => CurrentWindow.RefreshPalette());
        }
    }

    /// <summary>主题色改变后重启进程：ThemeResource 不会在运行时整体重算。</summary>
    public static void Restart()
    {
        try
        {
            string? exe = System.Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
                {
                    UseShellExecute = true
                });
            }
        }
        catch
        {
        }

        CurrentWindow?.CloseForReal();
    }
}

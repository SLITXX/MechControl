using System;
using System.Threading.Tasks;
using MechControl.Controls;
using MechControl.Motion;
using MechControl.Theme;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MechControl.Services;
using Windows.Graphics;
using Windows.UI.ViewManagement;

namespace MechControl;

public sealed partial class MainWindow : Window
{
    private readonly EcService _ec = new();
    private SensorService? _sensors;
    private readonly DispatcherQueue _queue;
    private FrameworkElement? _currentPage;
    private string _currentPageTag = "dashboard";
    private bool _navPlaced;
    private bool _fanBoost;
    private TrayIcon? _tray;
    private TrayPanelWindow? _trayPanel;
    private TrayMenuWindow? _trayMenu;
    private PerformanceKeyService? _perfKey;
    private ProfileStore? _profiles;
    private ReapplyService? _reapply;
    private AutomationService? _automation;
    private ChargeGuardService? _chargeGuard;
    private CliPipeServer? _cliPipe;
    private DispatcherTimer? _trayTimer;
    private DispatcherTimer? _officialTimer;
    private readonly UISettings _uiSettings = new();
    private DispatcherTimer? _accentTimer;
    private readonly System.Collections.Generic.List<FrameworkElement> _detachedPages = new();
    private bool _backgroundReleased;
    private bool _sensorLoading;
    private DateTime _sensorLoadStartedUtc;
    private DispatcherTimer? _sensorWatchdog;
    private bool _reallyExit;
    private Spring.Handle? _pageFadeHandle;
    private Spring.Handle? _pageSlideHandle;
    private readonly System.Collections.Generic.Dictionary<FrameworkElement, Spring.Handle> _fadeOutHandles = new();
    private Spring.Handle? _navSlideHandle;
    private Spring.Handle? _navScaleHandle;
    private Spring.Handle? _windowScaleHandle;
    private bool _startHidden;
    private bool _backgroundStartupPending;
    private RectInt32 _normalWindowRect;
    private bool _hasNormalWindowRect;
    private bool _mainWindowVisible = true;
    private int _showGeneration;

    public MainWindow()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        ConfigureWindow();

        VersionLabel.Text = $"v{AppInfo.VersionText} · EC 直连";

        RootGrid.Loaded += OnRootLoaded;
        Closed += OnClosed;

        InitializeTray();

        // 传感器看门狗：可见状态下服务丢失会重建；加载卡死超过 15 秒也会复位重试。
        _sensorWatchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _sensorWatchdog.Tick += (_, _) => CheckSensorHealth();
        _sensorWatchdog.Start();

        // 系统强调色（包括“从壁纸自动取色”）变化时，跟随系统主题色的模式要实时刷新。
        _uiSettings.ColorValuesChanged += OnSystemColorValuesChanged;
        _accentTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _accentTimer.Tick += (_, _) =>
        {
            _accentTimer?.Stop();
            if (AppSettings.Accent == "system")
            {
                RefreshPalette();
                _trayPanel?.RefreshThemeColors();
            }
        };

        // 官方控制中心接管：开启后即使它被系统重新拉起，也会在几秒内被停掉。
        _officialTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _officialTimer.Tick += (_, _) =>
        {
            if (AppSettings.OfficialTakeover)
            {
                _ = Task.Run(OfficialControlCenterService.EnforceTakeover);
            }
        };
        _officialTimer.Start();

        foreach (Button button in new[] { NavDashboard, NavPerformance, NavFan, NavPower, NavLighting, NavDisplay, NavGpu, NavDrivers, NavSystem, NavSettings })
        {
            PressFeedback.Attach(button, 1.04, 0.96);
            button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            button.Foreground = new SolidColorBrush();

            // 液体选中胶囊：只有当前选中项被悬停/按压时，胶囊横向挤压回弹。
            bool hovered = false;
            button.PointerEntered += (_, _) =>
            {
                hovered = true;
                if (IsCurrentNav(button))
                {
                    AnimateNavPill(1.012);
                }
            };
            button.PointerExited += (_, _) =>
            {
                hovered = false;
                if (IsCurrentNav(button))
                {
                    AnimateNavPill(1.0);
                }
            };
            button.PointerPressed += (_, _) =>
            {
                if (IsCurrentNav(button))
                {
                    AnimateNavPill(0.97);
                }
            };
            button.PointerReleased += (_, _) =>
            {
                if (IsCurrentNav(button))
                {
                    AnimateNavPill(hovered ? 1.012 : 1.0);
                }
            };
            button.PointerCaptureLost += (_, _) =>
            {
                if (IsCurrentNav(button))
                {
                    AnimateNavPill(hovered ? 1.012 : 1.0);
                }
            };
        }

        PressFeedback.Attach(QuickCool, 1.04, 0.96);
        PressFeedback.Attach(QuickMonitor, 1.04, 0.96);

        SetNavSelection("dashboard");
        ShowPage("dashboard", animate: false);
    }

    private void InitializeTray()
    {
        _tray = new TrayIcon();
        if (!_tray.Initialize())
        {
            _tray = null;
            return;
        }

        _tray.ShowRequested += () => _queue.TryEnqueue(ShowFromTray);
        _tray.PerformanceModeRequested += mode =>
            _queue.TryEnqueue(() => SetPerformanceMode(mode));

        // 左键单击：托盘性能面板（不是置顶 OSD，不会抢 FluentFlyout）。
        _tray.PanelRequested += () => _queue.TryEnqueue(() => ShowTrayPanel());

        // 右键：自绘 M3E 菜单（原生 TrackPopupMenu 只在没有订阅者时兜底）。
        _tray.MenuRequested += (x, y) => _queue.TryEnqueue(() => ShowTrayMenu(x, y));

        _tray.ExitRequested += () => _queue.TryEnqueue(() =>
        {
            App.LogLifecycle("tray exit requested");
            _reallyExit = true;
            Close();
        });

        // 点关闭按钮时收进托盘，而不是退出。
        AppWindow.Closing += (sender, e) =>
        {
            App.LogLifecycle($"closing reallyExit={_reallyExit}");
            if (!_reallyExit)
            {
                e.Cancel = true;
                try
                {
                    _normalWindowRect = CurrentWindowRect();
                    _hasNormalWindowRect = true;
                }
                catch
                {
                }

                AppWindow.Hide();
                _mainWindowVisible = false;
                WaveProgress.SetShellVisible(false);
                ReleaseBackgroundResources();
            }
        };

        _trayTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _trayTimer.Tick += (_, _) =>
        {
            _tray?.SetEcAvailable(_ec.IsOpen);
            int? mode = _ec.IsOpen ? _ec.ReadPerformanceMode() : null;
            _tray?.SetMode(mode ?? 1);
            if (mode.HasValue)
            {
                GpuOcService.SetPerformanceMode(mode.Value);
            }
        };
        _trayTimer.Start();
    }

    private void ConfigureWindow()
    {
        Title = "MechControl";

        if (DesktopAcrylicController.IsSupported())
        {
            SystemBackdrop = new DesktopAcrylicBackdrop();
        }
        else if (MicaController.IsSupported())
        {
            SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
        }

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarArea);

        try
        {
            string iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (System.IO.File.Exists(iconPath))
            {
                AppWindow.SetIcon(iconPath);
            }
        }
        catch
        {
        }

        // 在窗口第一次显示之前就把尺寸/位置定好，避免 Loaded 之后再 MoveAndResize 造成闪烁。
        try
        {
            IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            uint dpi = GetDpiForWindow(hwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;

            DisplayArea area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            RectInt32 work = area.WorkArea;
            int width = (int)Math.Min(1420 * scale, work.Width - 32 * scale);
            int height = (int)Math.Min(900 * scale, work.Height - 32 * scale);
            int x = work.X + (work.Width - width) / 2;
            int y = work.Y + (work.Height - height) / 2;
            _normalWindowRect = new RectInt32(x, y, width, height);
            _hasNormalWindowRect = true;
            AppWindow.MoveAndResize(_normalWindowRect);
        }
        catch
        {
        }
    }

    /// <summary>按设置应用主题：system / dark / light。</summary>
    public void ApplyTheme()
    {
        RootGrid.RequestedTheme = AppSettings.Theme switch
        {
            "dark" => ElementTheme.Dark,
            "light" => ElementTheme.Light,
            _ => ElementTheme.Default
        };

        SetNavSelection(_currentPageTag);
        DashboardView.ApplyThemeColors();
        PerformanceView.ApplyThemeColors();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct CursorPoint
    {
        public int X;
        public int Y;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPoint point);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>
    /// 窗口隐藏时若关闭按钮正处于 hover/pressed，非客户区状态会被冻结；
    /// 重新显示时即使光标不在按钮上，关闭按钮也会保持红色。
    /// 发送 WM_NCMOUSEMOVE + HTNOWHERE 让系统按当前指针重新判定非客户区 hover。
    /// </summary>
    private void ResetCaptionHover()
    {
        try
        {
            IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            GetCursorPos(out CursorPoint cursor);
            IntPtr lParam = (IntPtr)((cursor.Y << 16) | (cursor.X & 0xFFFF));
            SendMessage(hwnd, 0x00A0 /* WM_NCMOUSEMOVE */, IntPtr.Zero /* HTNOWHERE */, lParam);
        }
        catch
        {
        }
    }

    /// <summary>
    /// 开机后台自启：窗口先放到屏幕外再显示（不激活），触发完整的 XAML/服务初始化；
    /// Loaded 后立刻隐藏并回到正常工作区位置。不调用 Activate，避免抢前台/闪烁。
    /// </summary>
    public void StartInBackground()
    {
        _startHidden = true;
        _backgroundStartupPending = true;

        // 刚登录时 DWM/桌面可能还没就绪，立刻离屏 Show 会被钳到屏幕内露出白底；
        // 系统启动 3 分钟内延迟 2 秒再初始化，之后手动启动不延迟。
        int delayMs = Environment.TickCount64 < 180_000 ? 2000 : 0;
        if (delayMs == 0)
        {
            ShowOffscreenForInitialization();
            return;
        }

        _ = Task.Delay(delayMs).ContinueWith(_ =>
            _queue.TryEnqueue(ShowOffscreenForInitialization));
    }

    private void ShowOffscreenForInitialization()
    {
        if (!_startHidden || !_backgroundStartupPending || _reallyExit)
        {
            return;
        }

        try
        {
            RectInt32 rect = _hasNormalWindowRect
                ? _normalWindowRect
                : new RectInt32(0, 0, 1420, 900);

            // 首帧兜底底色：即使窗口被系统钳回屏幕内，也只会闪深色，不会是白屏。
            RootGrid.Background = new SolidColorBrush(
                Windows.UI.Color.FromArgb(255, 30, 27, 32));

            AppWindow.MoveAndResize(new RectInt32(-16000, -16000, rect.Width, rect.Height));
            AppWindow.Show(false);
        }
        catch
        {
            // 绝不回退到 Activate：登录早期失败时直接保持隐藏，等用户从托盘打开。
            _backgroundStartupPending = false;
            _startHidden = false;
            RootGrid.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            try
            {
                AppWindow.Hide();
            }
            catch
            {
            }
        }
    }

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        if (_startHidden)
        {
            _startHidden = false;
            _backgroundStartupPending = false;
            try
            {
                AppWindow.Hide();
                _mainWindowVisible = false;
                WaveProgress.SetShellVisible(false);
                if (_hasNormalWindowRect)
                {
                    AppWindow.MoveAndResize(_normalWindowRect);
                }

                // 恢复透明根背景，桌面亚克力继续透上来。
                RootGrid.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            }
            catch
            {
            }

            App.LogLifecycle("started hidden");

            // 后台启动时主窗口不可见，停止仪表盘/风扇页的每秒轮询；
            // 从托盘恢复时 RestoreBackgroundResources 会按当前页重新启用。
            DashboardView.SetActive(false);
            FanView.SetActive(false);
        }

        ApplyTheme();

        // 旧版用 HKCU Run，管理员程序登录时不会启动；后台迁移成最高权限计划任务。
        _ = Task.Run(StartupService.MigrateLegacy);
        bool attached = _ec.TryOpen(out int error);
        if (!attached)
        {
            SetEcStatus($"EC 未连接 (需要管理员权限, Win32={error})", connected: false);
        }
        else
        {
            int? projectId = _ec.ReadProjectId();
            SetEcStatus(projectId is null
                ? "EC 已连接"
                : $"EC 已连接 · project {projectId}", connected: true);
        }

        DispatcherQueue.GetForCurrentThread().TryEnqueue(() =>
        {
            _navPlaced = false;
            SetNavSelection(_currentPageTag);
        });

        DashboardView.Attach(_ec, null);
        DashboardView.RetrySensorsRequested += (_, _) => RetrySensors();
        PerformanceView.Attach(_ec);
        FanView.Attach(_ec);
        PowerView.Attach(_ec);
        LightingView.Attach(_ec);
        DisplayView.Attach(_ec);
        GpuModeView.Attach(_ec);
        DriverView.Attach(_ec);
        SystemView.Attach(_ec);
        SettingsView.Attach(_ec);

        // 全局果冻按压：静态按钮一次挂满，动态按钮在各自创建处补挂。
        PressFeedback.AttachAll(RootGrid);

        // 用户要求：软件一启动就自动接管键盘灯效，不需要每次手动开。
        LightingView.AutoStart();

        // CLI 命名管道：运行中的实例接管命令行请求。
        if (_cliPipe is null)
        {
            _cliPipe = new CliPipeServer(_ec, () => _sensors?.Read());
            _cliPipe.Start();
        }

        // 自动重放与自动化规则（开机不主动重放，避免首次启动写入空配置）。
        if (attached)
        {
            _profiles = new ProfileStore();
            _ec.FanBoostChanged += OnFanBoostChanged;
            PerformanceView.AttachProfiles(_profiles);
            FanView.AttachProfiles(_profiles);
            GpuModeView.AttachProfiles(_profiles);

            // 显卡模式是固件变量，配置槽里保存的值必须和机器一致；
            // 否则设置页会显示“混合”，而实际已经是独显直连。
            try
            {
                var gpu = new GpuModeService();
                if (gpu.Refresh(out _) && gpu.Mode is GpuMode liveGpu)
                {
                    _profiles.UpdateActive(slot => slot.GpuMode = (int)liveGpu);
                }
            }
            catch
            {
            }
            // 充电上限是机器级设置：记录到 settings.json，避免插拔电切配置槽时被旧值覆盖。
            _ec.ChargeLimitChanged += limit => AppSettings.BatteryLimit = limit;
            // 启动时补写一次，EC 被固件重置后也能恢复上限。
            _ = Task.Run(() => _ec.SetChargeLimit(AppSettings.BatteryLimit, out _));
            _reapply = new ReapplyService(_ec, _profiles);
            _reapply.Start(null, reapplyOnStart: false);
            // 开机后延迟重放：等 EC 和系统服务稳定，避免和固件初始化抢写。
            _reapply.ReapplyAfter(TimeSpan.FromSeconds(2));
            _automation = new AutomationService(
                _profiles, _reapply, () => _ec.IsOpen ? _ec.IsPluggedIn() : null);
            _automation.Start();

            // 限充守护：开机 2.5 秒后检查门控，之后每 5 秒一次。
            _chargeGuard = new ChargeGuardService(_ec);
            _chargeGuard.Log = message => _reapply?.LogMessage(message);
            _chargeGuard.Start();
            SettingsView.AttachAutomation(_profiles, _automation, _reapply);
        }

        // 物理性能键：ACPI WMI 事件（payload 176），按下时循环办公/均衡/狂暴。
        if (attached)
        {
            _perfKey = new PerformanceKeyService(_ec);
            _perfKey.EnsureManualGate(out _);
            _perfKey.Pressed += (_, _) => _queue.TryEnqueue(CyclePerformanceMode);
            _perfKey.Start(out _);
        }

        // 首次创建传感器，同时预创建托盘面板，避免第一次点击时冷启动。
        EnsureSensors();
    }

    /// <summary>
    /// 运行时切换主题色：重建调色板后强制 ThemeResource 重新求值，
    /// 再刷新各页面的程序化画刷。不重启进程。
    /// </summary>
    public void RefreshPalette()
    {
        App.LogLifecycle($"accent {AppSettings.Accent} hex={AppSettings.AccentHex}");
        switch (AppSettings.Accent)
        {
            case "custom":
                MaterialColor.ApplyToResourcesWithSeed(
                    MaterialColor.AccentSeedFromHex(AppSettings.AccentHex), animate: true);
                break;
            case "system":
                MaterialColor.ApplyToResources(animate: true);
                break;
            default:
                MaterialColor.ApplyToResourcesWithSeed(
                    MaterialColor.AccentSeedFromName(AppSettings.Accent), animate: true);
                break;
        }

        // ThemeResource 画刷已在 MaterialColor 里原地改色，不需要翻转主题。
        // 程序化画刷（ModeCard / M3Switch 等）逐页、逐控件显式重刷。
        try
        {
            DashboardView.ApplyThemeColors();
            PerformanceView.ApplyThemeColors();
            FanView.ApplyThemeColors();
            PowerView.ApplyThemeColors();
            DisplayView.ApplyThemeColors();
            GpuModeView.ApplyThemeColors();
            SettingsView.ApplyThemeColors();
            LightingView.ApplyThemeColors();
        }
        catch
        {
        }

        RefreshThemeControllers(RootGrid);
        _trayPanel?.RefreshThemeColors();
        SetNavSelection(_currentPageTag);
    }

    /// <summary>EC 状态胶囊：连接成功用 secondaryContainer，失败用 tertiaryContainer。</summary>
    private void SetEcStatus(string text, bool connected)
    {
        ProbeText.Text = text;
        string backgroundKey = connected ? "McSecondaryContainerBrush" : "McTertiaryContainerBrush";
        string foregroundKey = connected ? "McOnSecondaryContainerBrush" : "McOnTertiaryContainerBrush";

        if (Application.Current.Resources.TryGetValue(backgroundKey, out object? background) &&
            background is Brush backgroundBrush)
        {
            EcStatusChip.Background = backgroundBrush;
        }

        if (Application.Current.Resources.TryGetValue(foregroundKey, out object? foreground) &&
            foreground is Brush foregroundBrush)
        {
            ProbeText.Foreground = foregroundBrush;
        }
    }

    private static void RefreshThemeControllers(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            switch (child)
            {
                case ModeCard card:
                    card.RefreshThemeColors();
                    break;
                case M3Switch toggle:
                    toggle.RefreshThemeColors();
                    break;
            }

            RefreshThemeControllers(child);
        }
    }

    /// <summary>应用内 M3E 对话框宿主；页面通过 M3Dialog 静态入口使用。</summary>
    public M3DialogHost AppDialogHost => DialogHost;

    /// <summary>从托盘恢复主窗口：内容 scale 0.96→1 弹簧，且首帧不露空窗口。 </summary>
    public void ShowFromTray()
    {
        App.LogLifecycle("show from tray");

        // 用户主动打开时取消尚未执行的后台静默初始化，避免它把窗口再挪回屏幕外。
        _backgroundStartupPending = false;
        _startHidden = false;

        // 静默初始化可能把根背景临时设成深色；主动打开时恢复透明，让亚克力透上来。
        RootGrid.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        int generation = ++_showGeneration;
        bool wasHidden = !_mainWindowVisible;
        if (wasHidden)
        {
            RestoreBackgroundResources();
        }

        if (RootGrid.RenderTransform is not ScaleTransform scale)
        {
            scale = new ScaleTransform();
            RootGrid.RenderTransform = scale;
            RootGrid.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        }

        scale.ScaleX = 0.96;
        scale.ScaleY = 0.96;
        RootGrid.Opacity = 1;

        RectInt32 normalRect = _hasNormalWindowRect ? _normalWindowRect : CurrentWindowRect();
        if (wasHidden)
        {
            // 先在整个窗口在屏幕外完成一帧合成，再移回工作区。
            // 直接 Show() 的第一帧只有窗口底色，用户看到的就是“闪一下”。
            try
            {
                AppWindow.MoveAndResize(new RectInt32(-20000, -20000, normalRect.Width, normalRect.Height));
            }
            catch
            {
            }
        }

        AppWindow.Show();
        Activate();
        WindowForeground.BringToFront(WinRT.Interop.WindowNative.GetWindowHandle(this));
        _mainWindowVisible = true;
        WaveProgress.SetShellVisible(true);

        // 后台启动路径没有触发 ReleaseBackgroundResources，RestoreBackgroundResources
        // 会直接返回；这里显式恢复当前页的定时器，否则仪表盘会停在旧值。
        DashboardView.SetActive(ReferenceEquals(_currentPage, DashboardView));
        FanView.SetActive(ReferenceEquals(_currentPage, FanView));

        if (!wasHidden)
        {
            StartShowSpring(scale);
            return;
        }

        _ = ShowAfterCompositionAsync(generation, normalRect, scale);
    }

    private async Task ShowAfterCompositionAsync(int generation, RectInt32 normalRect,
        ScaleTransform scale)
    {
        await Task.Delay(70);
        if (generation != _showGeneration || !_mainWindowVisible)
        {
            return;
        }

        try
        {
            AppWindow.MoveAndResize(normalRect);
        }
        catch
        {
        }

        ResetCaptionHover();
        StartShowSpring(scale);

        // 标题栏在移回工作区后的入场动画期间还会重绘一次，延迟再清两次，
        // 避免 DWM 在动画帧里又把关闭按钮画成红色。
        _ = Task.Delay(180).ContinueWith(_ => _queue.TryEnqueue(ResetCaptionHover));
        _ = Task.Delay(420).ContinueWith(_ => _queue.TryEnqueue(ResetCaptionHover));
    }

    private void StartShowSpring(ScaleTransform scale)
    {
        _windowScaleHandle?.Cancel();
        _windowScaleHandle = Spring.Start(scale.ScaleX, 1.0, 0.7, 520, v =>
        {
            scale.ScaleX = v;
            scale.ScaleY = v;
        });
    }

    private RectInt32 CurrentWindowRect()
    {
        try
        {
            return new RectInt32(
                AppWindow.Position.X, AppWindow.Position.Y,
                AppWindow.Size.Width, AppWindow.Size.Height);
        }
        catch
        {
            return new RectInt32(0, 0, 1420, 900);
        }
    }

    /// <summary>真正退出（绕过“关闭到托盘”）。</summary>
    public void CloseForReal()
    {
        _reallyExit = true;
        Close();
    }

    /// <summary>显示托盘性能面板；供托盘左键与调试参数共用。</summary>
    private FrameworkElement[] AllPages() => new FrameworkElement[]
    {
        DashboardView, PerformanceView, FanView, PowerView, LightingView,
        DisplayView, GpuModeView, DriverView, SystemView, SettingsView
    };

    /// <summary>页面被内存优化卸载后，需要重新挂回 PageHost 才能显示。</summary>
    private void EnsurePageAttached(FrameworkElement page)
    {
        _detachedPages.Remove(page);
        if (!PageHost.Children.Contains(page))
        {
            PageHost.Children.Add(page);
        }
    }

    /// <summary>
    /// 关闭到托盘后的中度内存优化：
    /// 释放传感器和托盘面板、卸载非灯效页面，然后 GC + 压缩工作集。
    /// 灯效页面保留，避免后台灯效中断。
    /// </summary>
    private void ReleaseBackgroundResources()
    {
        if (_backgroundReleased)
        {
            return;
        }

        _backgroundReleased = true;
        try
        {
            DashboardView.SetActive(false);
            FanView.SetActive(false);
        }
        catch
        {
        }

        foreach (FrameworkElement page in AllPages())
        {
            if (ReferenceEquals(page, LightingView))
            {
                continue;
            }

            if (PageHost.Children.Contains(page))
            {
                PageHost.Children.Remove(page);
                if (!_detachedPages.Contains(page))
                {
                    _detachedPages.Add(page);
                }
            }
        }

        _trayPanel?.UpdateSensors(null);
        try
        {
            _trayPanel?.Dispose();
        }
        catch
        {
        }

        _trayPanel = null;

        bool keepSensors = FanView.IsFanSafetyEnabled;
        SensorService? sensors = _sensors;
        if (keepSensors)
        {
            LogSensor("ReleaseBackgroundResources keep sensors for fan safety");
        }
        else
        {
            _sensors = null;
            LogSensor("ReleaseBackgroundResources release sensors");
            DashboardView.Attach(_ec, null);
            FanView.AttachSensors(null);
        }

        Task.Run(() =>
        {
            if (!keepSensors)
            {
                try
                {
                    sensors?.Dispose();
                }
                catch
                {
                }
            }

            // 非压缩回收：避免为了压缩 LOH 临时申请新堆段，反而抬高提交内存。
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);

            try
            {
                EmptyWorkingSet(GetCurrentProcess());
            }
            catch
            {
            }
        });
    }

    /// <summary>从托盘恢复：只重新挂当前页，其余页面首次导航时再加载。</summary>
    private void RestoreBackgroundResources()
    {
        if (!_backgroundReleased)
        {
            return;
        }

        _backgroundReleased = false;

        if (_currentPage is not null)
        {
            EnsurePageAttached(_currentPage);
        }

        foreach (FrameworkElement page in AllPages())
        {
            page.Visibility = ReferenceEquals(page, _currentPage)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        DashboardView.SetActive(ReferenceEquals(_currentPage, DashboardView));
        FanView.SetActive(ReferenceEquals(_currentPage, FanView));
        LightingView.SetActive(ReferenceEquals(_currentPage, LightingView));
        EnsureSensors();
    }

    /// <summary>按需（重新）创建传感器服务；首次读数需要几百毫秒到两秒。</summary>
    private void EnsureSensors()
    {
        if (_sensors is not null)
        {
            DashboardView.Attach(_ec, _sensors);
            _trayPanel?.UpdateSensors(_sensors);
            return;
        }

        if (_sensorLoading)
        {
            LogSensor("EnsureSensors skipped: loading");
            return;
        }

        _sensorLoading = true;
        _sensorLoadStartedUtc = DateTime.UtcNow;
        LogSensor($"EnsureSensors start released={_backgroundReleased} panel={_trayPanel?.IsPanelVisible}");
        Task.Run(() =>
        {
            SensorService? sensors = null;
            try
            {
                sensors = new SensorService();
            }
            catch (Exception ex)
            {
                LogSensor("SensorService create failed: " + ex.Message);
            }

            _queue.TryEnqueue(() =>
            {
                _sensorLoading = false;
                LogSensor($"EnsureSensors complete null={sensors is null} released={_backgroundReleased} panel={_trayPanel?.IsPanelVisible}");
                if (sensors is null)
                {
                    LogSensor("EnsureSensors failed; watchdog will retry when visible");
                }

                // 主窗口在后台时仍然允许托盘面板单独使用传感器；
                // 只有主窗口后台且面板没开时才丢弃这次加载。
                if (_backgroundReleased && (_trayPanel is null || !_trayPanel.IsPanelVisible))
                {
                    LogSensor("EnsureSensors discard");
                    try
                    {
                        sensors?.Dispose();
                    }
                    catch
                    {
                    }

                    return;
                }

                _sensors = sensors;
                FanView.AttachSensors(_sensors);

                // 仅在窗口/托盘面板都不可见时预热，避免和仪表盘首帧读取抢 SensorService 锁。
                SensorService? prewarm = sensors;
                bool prewarmHidden = !_mainWindowVisible &&
                    (_trayPanel is null || !_trayPanel.IsPanelVisible);
                if (prewarm is not null && prewarmHidden)
                {
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            prewarm.Read();
                        }
                        catch
                        {
                        }
                    });
                }
                DashboardView.Attach(_ec, _sensors);
                if (_trayPanel is null)
                {
                    _trayPanel = CreateTrayPanel(_sensors);
                }

                _trayPanel.UpdateSensors(_sensors);
                LogSensor("EnsureSensors assigned");
            });
        });
    }

    /// <summary>仪表盘点“重试”：丢弃旧服务并重新加载传感器。</summary>
    private void RetrySensors()
    {
        LogSensor("manual sensor retry requested");
        SensorService? old = _sensors;
        _sensors = null;
        DashboardView.Attach(_ec, null);
        FanView.AttachSensors(null);
        _trayPanel?.UpdateSensors(null);

        if (old is not null)
        {
            Task.Run(() =>
            {
                try
                {
                    old.Dispose();
                }
                catch
                {
                }
            });
        }

        EnsureSensors();
    }

    /// <summary>
    /// 传感器看门狗：可见状态下服务丢失会重建；加载卡死超过 15 秒会解除锁并重试。
    /// 之前后台面板快速开关可能让 Dash 一直停在 --，没有重试入口。
    /// </summary>
    private void CheckSensorHealth()
    {
        if (_sensorLoading && (DateTime.UtcNow - _sensorLoadStartedUtc).TotalSeconds > 15)
        {
            LogSensor("watchdog reset stuck sensor load");
            _sensorLoading = false;
        }

        bool visible = _mainWindowVisible || (_trayPanel?.IsPanelVisible ?? false);
        if (!visible || _sensors is not null || _sensorLoading)
        {
            return;
        }

        LogSensor("watchdog recreate sensors");
        EnsureSensors();
    }

    private static void LogSensor(string message)
    {
        try
        {
            string folder = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MechControl");
            System.IO.Directory.CreateDirectory(folder);
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(folder, "sensors.log"),
                $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [System.Runtime.InteropServices.DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr process);

    private TrayPanelWindow CreateTrayPanel(SensorService? sensors)
    {
        var panel = new TrayPanelWindow(_ec, sensors, _profiles);
        panel.Hidden += (_, _) => OnTrayPanelHidden();
        return panel;
    }

    /// <summary>
    /// 主窗口在后台时，托盘面板关闭后释放传感器；
    /// 主窗口已经恢复时继续复用，避免仪表盘重新加载。
    /// </summary>
    private void OnTrayPanelHidden()
    {
        if (!_backgroundReleased || _mainWindowVisible)
        {
            return;
        }

        // 风扇安全需要后台持续读温度；这里再释放传感器会和 ReleaseBackgroundResources
        // 的“保留”决定冲突，导致托盘/面板来回开关时反复销毁、重建 LHM。
        if (FanView.IsFanSafetyEnabled)
        {
            LogSensor("OnTrayPanelHidden keep sensors for fan safety");
            return;
        }

        _trayPanel?.UpdateSensors(null);
        SensorService? sensors = _sensors;
        _sensors = null;
        LogSensor("OnTrayPanelHidden release sensors");
        DashboardView.Attach(_ec, null);

        if (sensors is null)
        {
            return;
        }

        Task.Run(() =>
        {
            try
            {
                sensors.Dispose();
            }
            catch
            {
            }
        });
    }

    /// <summary>
    /// 打开性能面板。anchor 为空时贴托盘图标；从主界面按钮打开时传按钮，
    /// 面板会贴在按钮上方，离鼠标更近。
    /// </summary>
    public void ShowTrayPanel(FrameworkElement? anchor = null)
    {
        _trayMenu?.HideMenuForExternal();

        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(AppContext.BaseDirectory, "panel.log"),
                $"{DateTime.Now:O} ShowTrayPanel enter{Environment.NewLine}");
        }
        catch
        {
        }

        RectInt32? anchorRect = null;
        if (anchor is not null)
        {
            try
            {
                var transform = anchor.TransformToVisual(null);
                Windows.Foundation.Point point =
                    transform.TransformPoint(new Windows.Foundation.Point(0, 0));
                double scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
                anchorRect = new RectInt32(
                    AppWindow.Position.X + (int)Math.Round(point.X * scale),
                    AppWindow.Position.Y + (int)Math.Round(point.Y * scale),
                    Math.Max(1, (int)Math.Round(anchor.ActualWidth * scale)),
                    Math.Max(1, (int)Math.Round(anchor.ActualHeight * scale)));
            }
            catch
            {
                anchorRect = null;
            }
        }

        try
        {
            _trayPanel ??= CreateTrayPanel(_sensors);
            _trayPanel.UpdateSensors(_sensors);
            _trayPanel.ShowNearTray(anchorRect);
            EnsureSensors();
        }
        catch (Exception ex)
        {
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(AppContext.BaseDirectory, "panel.log"),
                    $"{DateTime.Now:O} {ex}{Environment.NewLine}");
            }
            catch
            {
            }
        }
    }

    /// <summary>诊断用：从命令行直接打开右键面板（正常失焦/点外部关闭）。</summary>
    public void ShowTrayMenuAt(int x, int y) => ShowTrayMenu(x, y, keepOpen: true);

    /// <summary>诊断用：正常右键行为（点外部关闭）。</summary>
    public void ShowTrayMenuAtLive(int x, int y) => ShowTrayMenu(x, y);

    /// <summary>右键托盘图标：自有 M3E 面板，替代原生 TrackPopupMenu。</summary>
    private void ShowTrayMenu(int x, int y, bool keepOpen = false)
    {
        App.LogLifecycle($"ShowTrayMenu {x},{y}");
        try
        {
            // 左键性能面板如果还开着，会变成右键菜单下面的一层灰面板。
            _trayPanel?.HidePanelForExternal();

            if (_trayMenu is null)
            {
                _trayMenu = new TrayMenuWindow(_ec, _profiles);
                _trayMenu.ShowMainRequested += (_, _) => ShowFromTray();
                _trayMenu.SettingsRequested += (_, _) =>
                {
                    ShowFromTray();
                    NavigateTo("settings");
                };
                _trayMenu.PerformanceModeRequested += mode => SetPerformanceMode(mode);
                _trayMenu.ExitRequested += (_, _) =>
                {
                    App.LogLifecycle("tray menu exit requested");
                    _reallyExit = true;
                    Close();
                };
                _trayMenu.Closed += (_, _) => _trayMenu = null;
            }

            _trayMenu.KeepOpenForTest = keepOpen;
            _trayMenu.ShowAt(x, y);
        }
        catch (Exception ex)
        {
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(AppContext.BaseDirectory, "panel.log"),
                    $"{DateTime.Now:O} ShowTrayMenu {ex}{Environment.NewLine}");
            }
            catch
            {
            }
        }
    }

    /// <summary>物理性能键：办公 → 均衡 → 狂暴 → 办公。</summary>
    private void CyclePerformanceMode()
    {
        if (_ec is not { IsOpen: true })
        {
            return;
        }

        int current = _ec.ReadPerformanceMode() ?? 1;
        SetPerformanceMode(current >= 2 ? 0 : current + 1);
    }

    /// <summary>
    /// 托盘右键菜单 / 物理性能键共用的切挡入口。
    /// 复用主界面的 EC 写入、Windows 电源和活动配置槽同步逻辑。
    /// </summary>
    private void SetPerformanceMode(int mode)
    {
        if (_ec is not { IsOpen: true } || mode is < 0 or > 2)
        {
            return;
        }

        int turboSubMode = TurboSubModeService.Read();
        _ = Task.Run(() =>
        {
            bool ok = _ec.ApplyPerformanceMode(mode, turboSubMode, out _);
            if (ok)
            {
                // 与 OpenRevo 对齐：办公/静音狂暴最佳能效，均衡平衡，高能狂暴/自定义最佳性能。
                WindowsPower.SetOverlayForMode(mode, turboSubMode, out _);
                _profiles?.UpdateActive(slot => slot.PerformanceMode = mode);
                GpuOcService.SetPerformanceMode(mode);
            }

            _queue.TryEnqueue(() =>
            {
                PerformanceView.Attach(_ec);
                _tray?.SetMode(_ec.ReadPerformanceMode() ?? mode);
            });
        });
    }

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string tag)
        {
            return;
        }

        _currentPageTag = tag;
        SetNavSelection(tag);
        ShowPage(tag, animate: true);
    }

    /// <summary>供启动参数跳转页面（--page power）。</summary>
    public void NavigateTo(string tag)
    {
        _currentPageTag = tag;
        SetNavSelection(tag);
        ShowPage(tag, animate: false);
    }

    private void ShowPage(string tag, bool animate)
    {
        FrameworkElement target = tag switch
        {
            "performance" => PerformanceView,
            "fan" => FanView,
            "power" => PowerView,
            "lighting" => LightingView,
            "display" => DisplayView,
            "gpu" => GpuModeView,
            "drivers" => DriverView,
            "system" => SystemView,
            "settings" => SettingsView,
            _ => DashboardView
        };

        EnsurePageAttached(target);

        if (_currentPage == target && target.Visibility == Visibility.Visible)
        {
            return;
        }

        FrameworkElement? previous = _currentPage;

        foreach (FrameworkElement page in new FrameworkElement[]
                 { DashboardView, PerformanceView, FanView, PowerView, LightingView,
                   DisplayView, GpuModeView, DriverView, SystemView, SettingsView })
        {
            if (page != target && page != previous)
            {
                page.Visibility = Visibility.Collapsed;
            }
        }

        // 旧页淡出后收起，新页位移 + 淡入（Shared Axis 交叉）。
        if (previous is not null && previous != target && previous.Visibility == Visibility.Visible)
        {
            FrameworkElement fading = previous;
            // 若该页正被淡出、用户又快速切回来，旧动画必须能取消，
            // 否则它的 completed 回调会把当前页重新 Collapsed。
            if (_fadeOutHandles.TryGetValue(fading, out Spring.Handle? oldHandle))
            {
                oldHandle.Cancel();
                _fadeOutHandles.Remove(fading);
            }

            _fadeOutHandles[fading] = Spring.Start(fading.Opacity, 0, 1.0, 1600,
                v => fading.Opacity = v,
                () =>
                {
                    fading.Visibility = Visibility.Collapsed;
                    _fadeOutHandles.Remove(fading);
                });
        }

        // 目标页若还在淡出队列里，先撤销并恢复可见，再走淡入。
        if (_fadeOutHandles.TryGetValue(target, out Spring.Handle? pendingFade))
        {
            pendingFade.Cancel();
            _fadeOutHandles.Remove(target);
        }

        target.Opacity = 1;
        target.Visibility = Visibility.Visible;
        _currentPage = target;
        PressFeedback.AttachAll(target);
        App.LogLifecycle($"page {tag}");

        DashboardView.SetActive(target == DashboardView);
        FanView.SetActive(target == FanView);
        LightingView.SetActive(target == LightingView);

        if (!animate)
        {
            target.Opacity = 1;
            target.RenderTransform = new TranslateTransform();
            return;
        }

        var offset = new TranslateTransform { X = 18 };
        target.RenderTransform = offset;
        target.Opacity = 0;

        // 快速连点导航时取消旧弹簧，避免两条动画抢同一属性。
        _pageSlideHandle?.Cancel();
        _pageFadeHandle?.Cancel();
        _pageSlideHandle = Spring.Start(18, 0, 0.7, 380, v => offset.X = v);
        _pageFadeHandle = Spring.Start(0, 1, 1.0, 1600, v => target.Opacity = v);
    }

    private void SetNavSelection(string tag)
    {
        bool dark = RootGrid.ActualTheme == ElementTheme.Dark;
        Scheme scheme = MaterialColor.Current(dark);

        (Button Button, string Tag)[] items =
        {
            (NavDashboard, "dashboard"),
            (NavPerformance, "performance"),
            (NavFan, "fan"),
            (NavPower, "power"),
            (NavLighting, "lighting"),
            (NavDisplay, "display"),
            (NavGpu, "gpu"),
            (NavDrivers, "drivers"),
            (NavSystem, "system"),
            (NavSettings, "settings"),
        };

        Windows.UI.Color selectedForeground = scheme.OnPrimaryContainer.ToColor();
        Windows.UI.Color idleForeground = scheme.OnSurfaceVariant.ToColor();

        if (NavIndicator.Background is not SolidColorBrush indicatorBrush)
        {
            indicatorBrush = new SolidColorBrush(scheme.PrimaryContainer.ToColor());
            NavIndicator.Background = indicatorBrush;
        }
        else
        {
            ThemeAnimator.To(indicatorBrush, scheme.PrimaryContainer.ToColor());
        }

        Button? selectedButton = null;
        foreach (var (button, itemTag) in items)
        {
            bool selected = itemTag == tag;
            if (selected)
            {
                selectedButton = button;
            }

            ThemeAnimator.To((SolidColorBrush)button.Foreground, selected ? selectedForeground : idleForeground);
        }

        if (selectedButton is not null)
        {
            // 切页时胶囊回到标准宽度，避免上一次按压的缩放残留。
            _navScaleHandle?.Cancel();
            NavIndicatorTransform.ScaleX = 1.0;
            NavIndicatorTransform.ScaleY = 1.0;
            MoveIndicator(selectedButton);
        }
    }

    private bool IsCurrentNav(Button button) =>
        button.Tag is string tag && tag == _currentPageTag;

    /// <summary>选中胶囊的横向挤压：按下收窄、悬停微胀、释放过冲回弹。</summary>
    private void AnimateNavPill(double scaleX)
    {
        _navScaleHandle?.Cancel();
        _navScaleHandle = Spring.Start(NavIndicatorTransform.ScaleX, scaleX, 0.55, 380,
            v => NavIndicatorTransform.ScaleX = v);
    }

    private void MoveIndicator(Button target)
    {
        try
        {
            var transform = target.TransformToVisual(NavHost);
            double y = transform.TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            double height = target.ActualHeight > 0 ? target.ActualHeight : 48;
            NavIndicator.Height = height;
            NavIndicator.CornerRadius = new CornerRadius(height / 2);

            if (!_navPlaced)
            {
                _navPlaced = true;
                NavIndicatorTransform.TranslateY = y;
            }
            else
            {
                // 跨分组大跳（例如设置 -> 仪表盘）不要用欠阻尼弹簧：
                // 距离越长惯性越大，ζ=0.55 会直接冲出导航区。大跳改用接近临界阻尼，
                // 同时把位移限制在 NavHost 内部，避免胶囊飞出背景。
                double current = NavIndicatorTransform.TranslateY;
                double distance = Math.Abs(y - current);
                double zeta = distance > 220 ? 0.78 : 0.6;
                double stiffness = distance > 220 ? 430 : 420;
                double maxY = Math.Max(0, NavHost.ActualHeight - NavIndicator.ActualHeight);

                _navSlideHandle?.Cancel();

                if (distance > 220)
                {
                    // 大跳：位移 + 纵向液体拉伸共用一条归一化进度。
                    // 中途先拉长到 1.15，再回弹到 1.0；位移轴仍保留轻微过冲。
                    double startY = current;
                    _navSlideHandle = Spring.Start(0, 1, 0.78, 430, p =>
                    {
                        double ty = startY + (y - startY) * p;
                        NavIndicatorTransform.TranslateY = Math.Clamp(ty, -8, maxY + 8);
                        NavIndicatorTransform.ScaleY =
                            1.0 + 0.15 * Math.Sin(Math.PI * Math.Clamp(p, 0, 1));
                    }, () => NavIndicatorTransform.ScaleY = 1.0);
                }
                else
                {
                    // 保留一点过冲的果冻感，但把过冲限制在导航区上下 8px 内，不飞出侧栏。
                    NavIndicatorTransform.ScaleY = 1.0;
                    _navSlideHandle = Spring.Start(current, y, zeta, stiffness,
                        v => NavIndicatorTransform.TranslateY = Math.Clamp(v, -8, maxY + 8));
                }
            }
        }
        catch
        {
        }
    }

    private void QuickMonitor_Click(object sender, RoutedEventArgs e) => ShowTrayPanel(QuickCool);

    private void QuickCool_Click(object sender, RoutedEventArgs e)
    {
        if (_ec is not { IsOpen: true })
        {
            ProbeText.Text = "EC 未连接，无法开启强冷";
            return;
        }

        _fanBoost = !_fanBoost;
        bool target = _fanBoost;

        _ = Task.Run(() =>
        {
            bool ok = _ec.SetFanBoost(target, out string log);
            _queue.TryEnqueue(() =>
            {
                if (ok)
                {
                    QuickCoolText.Text = target ? "关闭强冷" : "一键强冷";
                }
                else
                {
                    _fanBoost = !target;
                    ProbeText.Text = $"强冷写入失败 · {log}";
                }
            });
        });
    }

    /// <summary>任何入口改强冷后统一同步导航文案并保存到活动配置槽。</summary>
    private void OnFanBoostChanged(bool enabled)
    {
        _fanBoost = enabled;
        _profiles?.UpdateActive(slot => slot.FanBoost = enabled);
        _queue.TryEnqueue(() => QuickCoolText.Text = enabled ? "关闭强冷" : "一键强冷");
    }

    private void OnSystemColorValuesChanged(UISettings sender, object args)
    {
        // 事件可能在后台线程触发，合并连续的系统颜色事件后再统一刷新。
        _queue.TryEnqueue(() =>
        {
            _accentTimer?.Stop();
            _accentTimer?.Start();
        });
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        App.LogLifecycle("closed");
        _uiSettings.ColorValuesChanged -= OnSystemColorValuesChanged;
        _accentTimer?.Stop();
        _trayTimer?.Stop();
        _officialTimer?.Stop();
        _cliPipe?.Dispose();
        _cliPipe = null;
        _automation?.Dispose();
        _chargeGuard?.Dispose();
        _reapply?.Dispose();
        _perfKey?.Dispose();
        _perfKey = null;
        _trayPanel?.Dispose();
        _trayPanel = null;
        _trayMenu?.Dispose();
        _trayMenu = null;
        _tray?.Dispose();
        _sensors?.Dispose();
        _ec.Dispose();
    }
}

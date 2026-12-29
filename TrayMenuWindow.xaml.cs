using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MechControl.Motion;
using MechControl.Services;
using MechControl.Theme;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace MechControl;

/// <summary>
/// 托盘右键面板：亚克力 M3E 弹层，提供主界面、性能面板、强冷、模式切换、设置与退出。
/// 复用 TrayPanelWindow 的窗口裁剪、离屏首帧和弹簧入场方式。
/// </summary>
public sealed partial class TrayMenuWindow : Window, IDisposable
{
    private const int OffscreenX = -20000;
    private const int OffscreenY = -20000;
    private const double PanelWidth = 180;
    // 高度按内容测量；这里只是测量失败时的兜底值。
    private const double FallbackPanelHeight = 150;
    // ApplyRoundedRegion 在窗口四边各裁掉 2 物理像素。
    private const int RegionInsetPx = 2;
    private const double GapDip = 8;
    private const int DwmWcpDoNotRound = 1;
    private const int DwmColorNone = unchecked((int)0xFFFFFFFE);
    private const int DwmNcrpDisabled = 1;
    private const int DwmwaNcRenderingPolicy = 2;
    private const int GwlExStyle = -20;
    private const int GwlStyle = -16;
    private const long WsExToolWindow = 0x00000080;
    private const long WsPopup = 0x80000000L;
    private const long WsCaption = 0x00C00000L;
    private const long WsThickFrame = 0x00040000L;
    private const long WsSysMenu = 0x00080000L;
    private const long WsMinimizeBox = 0x00020000L;
    private const long WsMaximizeBox = 0x00010000L;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaUseImmersiveDarkMode = 20;

    private readonly EcService _ec;
    private readonly ProfileStore? _profiles;
    private readonly DispatcherQueue _queue;
    private readonly DispatcherTimer _statusTimer;
    private readonly DispatcherTimer _outsideClickTimer;
    private readonly IntPtr _hwnd;
    private bool _prevLeftDown;
    private bool _prevRightDown;
    private Spring.Handle? _openHandle;
    private int _mode = 1;
    private int _showGeneration;
    private DateTime _ignoreDeactivateUntil;
    private bool _visible;
    private bool _fanBoost;
    private bool _disposed;
    private WndProcDelegate? _borderlessProc;
    private IntPtr _oldWndProc;

    public event EventHandler? ShowMainRequested;
    public event EventHandler? SettingsRequested;
    public event EventHandler? ExitRequested;

    /// <summary>切挡交给 MainWindow 的 SetPerformanceMode，保持电源/配置槽逻辑一致。</summary>
    public event Action<int>? PerformanceModeRequested;

    public TrayMenuWindow(EcService ec, ProfileStore? profiles = null)
    {
        InitializeComponent();
        _ec = ec;
        _profiles = profiles;
        _queue = DispatcherQueue.GetForCurrentThread();

        Title = "MechControl";
        ConfigureWindow();
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ApplyToolWindowStyle();

        RootGrid.RequestedTheme = AppSettings.Theme switch
        {
            "dark" => ElementTheme.Dark,
            "light" => ElementTheme.Light,
            _ => ElementTheme.Default
        };

        PressFeedback.Attach(ShowMainRow, 0.98, 0.98);
        PressFeedback.Attach(FanBoostRow, 0.98, 0.98);
        PressFeedback.Attach(SettingsRow, 0.98, 0.98);
        PressFeedback.Attach(ExitRow, 0.98, 0.98);

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _statusTimer.Tick += (_, _) => RefreshStatus();

        // 不装全局鼠标钩子：只在菜单可见时 50ms 轮询按键边沿，
        // 点面板外（即使菜单没拿到前台）也能可靠收起。
        _outsideClickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        _outsideClickTimer.Tick += (_, _) => CheckOutsideClick();

        Activated += OnActivated;
        RootGrid.ActualThemeChanged += (_, _) => ApplyModeStyles();
        _ec.FanBoostChanged += OnFanBoostChanged;

        RefreshStatus();
        ApplyModeStyles();
    }

    public bool IsMenuVisible => _visible;

    /// <summary>供主窗口在打开性能面板时先收起右键菜单。</summary>
    public void HideMenuForExternal() => HideMenu();

    /// <summary>诊断/截图用：忽略失焦自动收起。</summary>
    public bool KeepOpenForTest { get; set; }

    public void ShowAt(int cursorX, int cursorY)
    {
        if (_disposed)
        {
            return;
        }

        if (_visible)
        {
            HideMenu();
            return;
        }

        App.LogLifecycle($"TrayMenu ShowAt {cursorX},{cursorY}");

        // 先把隐藏窗口挪到目标显示器，GetDpiForWindow 才会返回正确的 144 而不是 96；
        // 否则 320 DIP 的内容会被 320 物理像素的窗口裁掉。
        try
        {
            DisplayArea probeArea = DisplayArea.GetFromPoint(
                new PointInt32(cursorX, cursorY), DisplayAreaFallback.Nearest);
            RectInt32 probeWork = probeArea.WorkArea;
            AppWindow.MoveAndResize(new RectInt32(probeWork.X + 8, probeWork.Y + 8, 80, 80));
        }
        catch
        {
        }

        RectInt32 target = ResolvePlacement(cursorX, cursorY, out double scale);
        App.LogLifecycle(
            $"TrayMenu scale={scale} size={target.Width}x{target.Height} " +
            $"desired={MeasurePanelHeightDip():0.##}");
        PanelScale.ScaleX = 0.94;
        PanelScale.ScaleY = 0.94;

        try
        {
            AppWindow.MoveAndResize(new RectInt32(OffscreenX, OffscreenY, target.Width, target.Height));
            ApplyRoundedRegion(scale);
        }
        catch
        {
        }

        _visible = true;
        int generation = ++_showGeneration;
        AppWindow.Show();
        SetForegroundWindow(_hwnd);
        Activate();
        WindowForeground.BringToFront(_hwnd);
        StripNonClientFrame();
        SuppressDwmFrame();
        // 入口点击/主窗口激活可能立刻把焦点抢走；开场 600ms 内忽略失焦收起。
        _ignoreDeactivateUntil = DateTime.UtcNow.AddMilliseconds(300);
        App.LogLifecycle("TrayMenu shown");
        ShowMainRow.Focus(FocusState.Programmatic);
        _prevLeftDown = IsMouseDown(0x01);
        _prevRightDown = IsMouseDown(0x02);
        _statusTimer.Start();
        _outsideClickTimer.Start();
        RefreshStatus();

        _ = RevealAsync(generation, target);
    }

    private async Task RevealAsync(int generation, RectInt32 target)
    {
        await Task.Delay(70);
        if (_disposed || !_visible || generation != _showGeneration)
        {
            return;
        }

        try
        {
            AppWindow.MoveAndResize(target);
        }
        catch
        {
        }

        StripNonClientFrame();
        SuppressDwmFrame();
        ApplyRoundedRegion(GetDpiForWindow(_hwnd) / 96.0);
        _openHandle?.Cancel();
        _openHandle = Spring.Start(0.94, 1.0, 0.7, 620, v =>
        {
            PanelScale.ScaleX = v;
            PanelScale.ScaleY = v;
        });
    }

    private void HideMenu()
    {
        if (!_visible)
        {
            return;
        }

        _showGeneration++;
        _visible = false;
        _statusTimer.Stop();
        _outsideClickTimer.Stop();
        _openHandle?.Cancel();
        App.LogLifecycle("TrayMenu hide");
        AppWindow.Hide();
    }

    private static short MouseState(int virtualKey) => GetAsyncKeyState(virtualKey);

    private static bool IsMouseDown(short state) => (state & 0x8000) != 0;

    private static bool WasMousePressed(short state) => (state & 0x0001) != 0;

    /// <summary>
    /// 50ms 轮询鼠标按键边沿：不依赖前台激活，也不安装全局钩子。
    /// 打开菜单的那次右键会被 _ignoreDeactivateUntil 跳过。
    /// </summary>
    private void CheckOutsideClick()
    {
        if (!_visible || KeepOpenForTest)
        {
            return;
        }

        short leftState = MouseState(0x01);
        short rightState = MouseState(0x02);
        bool left = IsMouseDown(leftState);
        bool right = IsMouseDown(rightState);

        if (DateTime.UtcNow >= _ignoreDeactivateUntil)
        {
            // GetAsyncKeyState 的 bit0 是“上次查询后按下过”，比只看当前是否按住
            // 更不容易漏掉快速点击，避免点一次外部没关、要点第二次。
            bool edge = WasMousePressed(leftState) || WasMousePressed(rightState) ||
                        (left && !_prevLeftDown) || (right && !_prevRightDown);
            if (edge && GetCursorPos(out NativePoint point) && !CursorInsideMenu(point))
            {
                HideMenu();
            }
        }

        _prevLeftDown = left;
        _prevRightDown = right;
    }

    private bool CursorInsideMenu(NativePoint point)
    {
        if (_hwnd == IntPtr.Zero || !GetWindowRect(_hwnd, out NativeRect rect))
        {
            return false;
        }

        return point.X >= rect.Left && point.X < rect.Right &&
               point.Y >= rect.Top && point.Y < rect.Bottom;
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        App.LogLifecycle($"TrayMenu activation={args.WindowActivationState} visible={_visible}");
        if (args.WindowActivationState == WindowActivationState.Deactivated && _visible &&
            !KeepOpenForTest && DateTime.UtcNow >= _ignoreDeactivateUntil)
        {
            HideMenu();
        }
    }

    private void Root_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape)
        {
            HideMenu();
            e.Handled = true;
        }
    }

    private void Mode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } ||
            !int.TryParse(tag, out int mode) || mode is < 0 or > 2)
        {
            return;
        }

        _mode = mode;
        ApplyModeStyles();
        PerformanceModeRequested?.Invoke(mode);
        RefreshStatus();
    }

    private void FanBoostRow_Click(object sender, RoutedEventArgs e)
    {
        if (_ec is not { IsOpen: true })
        {
            return;
        }

        bool target = !_fanBoost;
        _ = Task.Run(() =>
        {
            bool ok = _ec.SetFanBoost(target, out _);
            if (!ok)
            {
                return;
            }

            _profiles?.UpdateActive(slot => slot.FanBoost = target);
            _queue.TryEnqueue(() =>
            {
                _fanBoost = target;
                UpdateFanBoostUi();
            });
        });
    }

    private void OnFanBoostChanged(bool enabled)
    {
        _queue.TryEnqueue(() =>
        {
            _fanBoost = enabled;
            UpdateFanBoostUi();
        });
    }

    private void UpdateFanBoostUi()
    {
        Scheme scheme = MaterialColor.Current(RootGrid.ActualTheme == ElementTheme.Dark);
        FanBoostHint.Text = _fanBoost ? "开启" : "关闭";
        FanBoostHint.Foreground = new SolidColorBrush(
            (_fanBoost ? scheme.Primary : scheme.OnSurfaceVariant).ToColor());
    }

    private void RefreshStatus()
    {
        if (_disposed)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            int? mode = _ec.IsOpen ? _ec.ReadPerformanceMode() : null;
            bool? boost = _ec.IsOpen ? _ec.IsFanBoostOn() : null;

            _queue.TryEnqueue(() =>
            {
                _mode = mode ?? _mode;
                _fanBoost = boost ?? false;
                UpdateFanBoostUi();
                ApplyModeStyles();
            });
        });
    }

    private void ApplyModeStyles()
    {
        bool dark = RootGrid.ActualTheme == ElementTheme.Dark;
        Scheme scheme = MaterialColor.Current(dark);
        var selectedFg = new SolidColorBrush(scheme.OnPrimaryContainer.ToColor());
        var idleFg = new SolidColorBrush(scheme.OnSurfaceVariant.ToColor());
        var error = new SolidColorBrush(scheme.Error.ToColor());

        ModeOffice.Foreground = _mode == 0 ? selectedFg : idleFg;
        ModeBalanced.Foreground = _mode == 1 ? selectedFg : idleFg;
        ModeTurbo.Foreground = _mode == 2 ? selectedFg : idleFg;
        ModeIndicator.Background = new SolidColorBrush(scheme.PrimaryContainer.ToColor());
        ModeIndicator.Opacity = _mode == 3 ? 0 : 1;
        ExitIcon.Foreground = error;
        ExitText.Foreground = error;
        UpdateFanBoostUi();

        Button targetButton = _mode switch
        {
            0 => ModeOffice,
            2 => ModeTurbo,
            _ => ModeBalanced
        };
        SegmentPill.Move(ModeIndicator, ModeSegmentHost, targetButton,
            ModeIndicatorTransform, _visible);
    }

    private void ShowMain_Click(object sender, RoutedEventArgs e)
    {
        HideMenu();
        ShowMainRequested?.Invoke(this, EventArgs.Empty);
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        HideMenu();
        SettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        HideMenu();
        ExitRequested?.Invoke(this, EventArgs.Empty);
    }

    private void ConfigureWindow()
    {
        if (DesktopAcrylicController.IsSupported())
        {
            SystemBackdrop = new DesktopAcrylicBackdrop();
        }
        else if (MicaController.IsSupported())
        {
            SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
        }

        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.IsAlwaysOnTop = true;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;
    }

    private void ApplyToolWindowStyle()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            long exStyle = GetWindowLongPtrW(_hwnd, GwlExStyle).ToInt64();
            SetWindowLongPtrW(_hwnd, GwlExStyle, new IntPtr(exStyle | WsExToolWindow));
        }
        catch
        {
        }

        StripNonClientFrame();
        InstallBorderlessSubclass();
        SuppressDwmFrame();
    }

    private void InstallBorderlessSubclass()
    {
        if (_hwnd == IntPtr.Zero || _oldWndProc != IntPtr.Zero)
        {
            return;
        }

        try
        {
            _borderlessProc = BorderlessWndProc;
            _oldWndProc = SetWindowLongPtrW(_hwnd, -4,
                Marshal.GetFunctionPointerForDelegate(_borderlessProc));
            SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SwpNoSize | SwpNoMove | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
            App.LogLifecycle($"tray menu borderless subclass old=0x{_oldWndProc:X}");
        }
        catch
        {
        }
    }

    private IntPtr BorderlessWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        const uint WM_NCCALCSIZE = 0x0083;
        const uint WM_NCPAINT = 0x0085;
        const uint WM_NCACTIVATE = 0x0086;

        if (msg == WM_NCCALCSIZE && wParam != IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        if (msg == WM_NCPAINT)
        {
            return IntPtr.Zero;
        }

        if (msg == WM_NCACTIVATE)
        {
            return new IntPtr(1);
        }

        return CallWindowProcW(_oldWndProc, hWnd, msg, wParam, lParam);
    }

    /// <summary>去掉标题栏/边框样式，让客户区铺满整窗，消除客户区 1px 白边。</summary>
    private void StripNonClientFrame()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            long style = GetWindowLongPtrW(_hwnd, GwlStyle).ToInt64();
            long stripped = (style & ~(WsCaption | WsThickFrame | WsSysMenu |
                                       WsMinimizeBox | WsMaximizeBox)) | WsPopup;
            if (stripped != style)
            {
                SetWindowLongPtrW(_hwnd, GwlStyle, new IntPtr(stripped));
                SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
                    SwpNoSize | SwpNoMove | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
                long after = GetWindowLongPtrW(_hwnd, GwlStyle).ToInt64();
                App.LogLifecycle($"tray menu strip style 0x{style:X}->0x{after:X}");
            }
        }
        catch
        {
        }
    }

    /// <summary>显示/抬升后系统可能重置 DWM 边框属性，需要重新关闭。</summary>
    private void SuppressDwmFrame()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            int preference = DwmWcpDoNotRound;
            DwmSetWindowAttribute(_hwnd, DwmwaWindowCornerPreference, ref preference, sizeof(int));
            int border = DwmColorNone;
            DwmSetWindowAttribute(_hwnd, DwmwaBorderColor, ref border, sizeof(int));
            int dark = 1;
            DwmSetWindowAttribute(_hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
            int ncRendering = DwmNcrpDisabled;
            DwmSetWindowAttribute(_hwnd, DwmwaNcRenderingPolicy, ref ncRendering, sizeof(int));
        }
        catch
        {
        }
    }

    /// <summary>窗口外框与客户区的差值（DWM 非客户区，按物理像素计）。</summary>
    private (int Width, int Height) MeasureWindowChrome()
    {
        if (_hwnd == IntPtr.Zero ||
            !GetClientRect(_hwnd, out NativeRect client) ||
            !GetWindowRect(_hwnd, out NativeRect window))
        {
            return (0, 0);
        }

        return ((window.Right - window.Left) - (client.Right - client.Left),
                (window.Bottom - window.Top) - (client.Bottom - client.Top));
    }

    /// <summary>
    /// 按面板宽度重新测量内容高度。PanelSurface 被窗口拉伸时 DesiredSize
    /// 不反映真实内容，必须用有限宽度 + 无限高度单独测一次。
    /// </summary>
    private double MeasurePanelHeightDip()
    {
        PanelSurface.Measure(new Windows.Foundation.Size(PanelWidth, double.PositiveInfinity));
        double height = PanelSurface.DesiredSize.Height;
        return double.IsFinite(height) && height > 0
            ? Math.Ceiling(height)
            : FallbackPanelHeight;
    }

    private RectInt32 ResolvePlacement(int cursorX, int cursorY, out double scale)
    {
        DisplayArea area = DisplayArea.GetFromPoint(
            new PointInt32(cursorX, cursorY), DisplayAreaFallback.Nearest);
        RectInt32 work = area.WorkArea;
        RectInt32 outer = area.OuterBounds;
        scale = GetDpiForWindow(_hwnd) / 96.0;
        if (scale <= 0)
        {
            scale = 1;
        }

        // 无边框 OverlappedPresenter 仍有 3px 左右的 DWM 非客户区：窗口 270×224
        // 时客户区只有 264×218。把 chrome 补进窗口尺寸，客户区才是设计尺寸。
        var (chromeWidth, chromeHeight) = MeasureWindowChrome();
        int width = (int)Math.Round(PanelWidth * scale) + chromeWidth;
        int height = (int)Math.Round(MeasurePanelHeightDip() * scale) + chromeHeight;
        int gap = (int)Math.Round(GapDip * scale);
        int margin = (int)Math.Round(8 * scale);

        int workRight = work.X + work.Width;
        int workBottom = work.Y + work.Height;
        int centerY = outer.Y + outer.Height / 2;
        bool bottom = cursorY > centerY + outer.Height * 0.15;
        bool top = cursorY < centerY - outer.Height * 0.15;
        bool left = !bottom && !top && cursorX < outer.X + outer.Width / 5;
        bool right = !bottom && !top && cursorX > outer.X + outer.Width * 4 / 5;

        int x;
        int y;
        if (top)
        {
            x = cursorX - width / 2;
            y = cursorY + gap;
        }
        else if (left)
        {
            x = cursorX + gap;
            y = cursorY - height / 2;
        }
        else if (right)
        {
            x = cursorX - width - gap;
            y = cursorY - height / 2;
        }
        else
        {
            x = cursorX - width / 2;
            y = cursorY - height - gap;
        }

        x = Math.Clamp(x, work.X + margin, Math.Max(work.X + margin, workRight - width - margin));
        y = Math.Clamp(y, work.Y + margin, Math.Max(work.Y + margin, workBottom - height - margin));
        return new RectInt32(x, y, width, height);
    }

    private void ApplyRoundedRegion(double scale)
    {
        if (_hwnd == IntPtr.Zero || !GetWindowRect(_hwnd, out NativeRect rect))
        {
            return;
        }

        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        int radius = Math.Max(4, (int)Math.Round(20 * scale));
        IntPtr region = CreateRoundRectRgn(
            RegionInsetPx, RegionInsetPx,
            width - RegionInsetPx + 1, height - RegionInsetPx + 1,
            radius * 2, radius * 2);
        SetWindowRgn(_hwnd, region, true);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _visible = false;
        _statusTimer.Stop();
        _outsideClickTimer.Stop();
        _ec.FanBoostChanged -= OnFanBoostChanged;
        _openHandle?.Cancel();
        Close();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    private static double GetScale(IntPtr monitor)
    {
        if (monitor != IntPtr.Zero &&
            GetDpiForMonitor(monitor, 0, out uint dpiX, out _) == 0 && dpiX > 0)
        {
            return dpiX / 96.0;
        }

        return 0;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int index, IntPtr value);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y,
        int cx, int cy, uint flags);

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    private static extern IntPtr CallWindowProcW(IntPtr previous, IntPtr hWnd, uint msg,
        IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hWnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect rect);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(
        int x1, int y1, int x2, int y2, int widthEllipse, int heightEllipse);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool redraw);
}

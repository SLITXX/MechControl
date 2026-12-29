using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MechControl.Motion;
using MechControl.Services;
using MechControl.Theme;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;

namespace MechControl;

/// <summary>
/// 标题栏容器：在自身（含子元素）范围内显示 SizeAll 光标。
/// ProtectedCursor 只能由派生类设置，因此单独派生一个 Grid 供 XAML 使用。
/// </summary>
public sealed class TrayDragHeader : Grid
{
    public TrayDragHeader()
    {
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
    }
}

/// <summary>
/// 托盘性能面板：左键托盘图标弹出，贴托盘上方，不抢 FluentFlyout。
/// 无边框、不可缩放、打开时置顶；失焦即隐藏，窗口本身保留复用。
/// </summary>
public sealed partial class TrayPanelWindow : Window, IDisposable
{
    // 面板设计尺寸（DIP），实际像素按目标显示器 DPI 换算。
    private const double PanelWidth = 368;
    // 高度按内容测量；这里只是测量失败时的兜底值。
    private const double FallbackPanelHeight = 310;
    // ApplyRoundedRegion 在窗口四边各裁掉 2 物理像素。
    private const int RegionInsetPx = 2;
    private const int GapDip = 4;
    private const int MarginDip = 8;

    private const int GWL_EXSTYLE = -20;
    private const int GWL_STYLE = -16;
    private const long WS_EX_TOOLWINDOW = 0x00000080;
    private const long WS_POPUP = 0x80000000L;
    private const long WS_CAPTION = 0x00C00000L;
    private const long WS_THICKFRAME = 0x00040000L;
    private const long WS_SYSMENU = 0x00080000L;
    private const long WS_MINIMIZEBOX = 0x00020000L;
    private const long WS_MAXIMIZEBOX = 0x00010000L;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_NCRENDERING_POLICY = 2;
    private const int DwmColorNone = unchecked((int)0xFFFFFFFE);
    private const int DWMWCP_ROUND = 2;
    private const int MDT_EFFECTIVE_DPI = 0;
    private const uint MonitorDefaultToNearest = 2;

    // 失焦收起后的这个时间内再点托盘，视为“再次点击关闭”，不再弹一次。
    private const double ReopenGuardMs = 260;

    // 先在屏幕外完成一帧合成，再移到目标位置；直接 Show() 的第一帧只有窗口底色。
    private const int OffscreenX = -20000;
    private const int OffscreenY = -20000;

    private readonly EcService _ec;
    private readonly ProfileStore? _profiles;
    private readonly DispatcherQueue _queue;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _outsideClickTimer;
    private readonly IntPtr _hwnd;
    private bool _prevLeftDown;
    private bool _prevRightDown;
    private DateTime _ignoreOutsideUntil;
    private readonly SolidColorBrush _cpuTempBrush = new();
    private readonly SolidColorBrush _gpuTempBrush = new();

    // 标题栏拖动状态：屏幕物理像素差值 → AppWindow.Move，避免 DIP/DPI 混算。
    private bool _dragging;
    private uint _dragPointerId;
    private POINT _dragStartCursor;
    private PointInt32 _dragStartWindow;
    private int _dragOffsetX;
    private int _dragOffsetY;
    private Spring.Handle? _dragHandleWidthHandle;
    private Spring.Handle? _dragGripHandle;
    private int _dragLastCursorX;

    private SensorService? _sensors;
    private Spring.Handle? _openSpring;
    private Color _tempNormal;
    private Color _tempHot;
    private int _mode = 1;
    private bool _fanBoost;
    private bool _visible;
    private bool _refreshing;
    private bool _busyMode;
    private int _segmentMode = -1;
    private bool _segmentPlaced;
    private bool _busyBoost;
    private bool _disposed;
    private int _showGeneration;
    private WndProcDelegate? _borderlessProc;
    private IntPtr _oldWndProc;
    private long _hiddenAt;
    private Spring.Handle? _tiltHandle;
    private Spring.Handle? _dragPressHandle;
    private Spring.Handle? _rubberSpring;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    private const int DwmWcpDoNotRound = 1;
    private const int DwmNcrpDisabled = 1;
    private static readonly IntPtr IdcSizeAll = new(32646);
    private static readonly IntPtr IdcArrow = new(32512);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);

    // CreateRoundRectRgn 在 gdi32，不在 user32；写错会在打开面板时抛 EntryPointNotFoundException。
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(
        int x1, int y1, int x2, int y2, int widthEllipse, int heightEllipse);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool redraw);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr instance, IntPtr cursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr cursor);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT point, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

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

    public TrayPanelWindow(EcService ec, SensorService? sensors, ProfileStore? profiles = null)
    {
        InitializeComponent();
        _ec = ec;
        _profiles = profiles;
        _sensors = sensors;
        _queue = DispatcherQueue.GetForCurrentThread();

        Title = "MechControl 性能监测";
        ConfigureWindow();

        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ApplyToolWindowStyle();

        CpuTempValue.Foreground = _cpuTempBrush;
        GpuTempValue.Foreground = _gpuTempBrush;

        // 跟随主窗口设置；默认 system 时与主窗口保持一致。
        RootGrid.RequestedTheme = AppSettings.Theme switch
        {
            "dark" => ElementTheme.Dark,
            "light" => ElementTheme.Light,
            _ => ElementTheme.Default
        };

        ApplyThemeColors();
        RootGrid.Loaded += (_, _) => ApplyThemeColors();
        RootGrid.ActualThemeChanged += (_, _) => ApplyThemeColors();

        PressFeedback.Attach(OpenMainButton, 1.04, 0.96);
        PressFeedback.Attach(CloseButton, 0.94, 0.94);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += OnTick;

        // 20ms 轮询鼠标按下边沿，点面板外一次即可收起；不依赖窗口是否拿到前台。
        _outsideClickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        _outsideClickTimer.Tick += (_, _) => CheckOutsideClick();

        Activated += OnActivated;
        _ec.FanBoostChanged += OnFanBoostChanged;
        AppWindow.Closing += OnClosing;
        Closed += OnClosed;

        Log("ctor done hwnd=" + _hwnd);
    }

    private static void Log(string message)
    {
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(AppContext.BaseDirectory, "panel.log"),
                $"{DateTime.Now:O} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    /// <summary>面板是否处于打开状态；主窗口用它决定后台释放时是否保留传感器。</summary>
    public bool IsPanelVisible => _visible;

    /// <summary>面板已隐藏（包括失焦收起和点 X）。</summary>
    public event EventHandler? Hidden;

    /// <summary>主窗口的 SensorService 是异步创建的，初始化完成后可回填。</summary>
    public void UpdateSensors(SensorService? sensors)
    {
        _sensors = sensors;
    }

    /// <summary>
    /// 弹出面板。anchor 为空时贴托盘图标；传入主界面按钮时贴在按钮上方。
    /// 已打开时再点一次即收起。
    /// </summary>
    public void ShowNearTray(RectInt32? anchor = null)
    {
        if (_disposed)
        {
            return;
        }

        // 面板刚因点击外部而失焦收起时，这次托盘点击就是“关掉它”。
        long hiddenAt = _hiddenAt;
        _hiddenAt = 0;
        if (hiddenAt != 0 &&
            Stopwatch.GetElapsedTime(hiddenAt).TotalMilliseconds < ReopenGuardMs)
        {
            return;
        }

        if (_visible)
        {
            HidePanel();
            return;
        }

        // 面板可能长时间隐藏，系统强调色在隐藏期间变过；显示前先对齐当前调色板。
        ApplyThemeColors();

        // 先算好目标位置，但窗口先放到屏幕外显示：亚克力和 XAML 还没合成时，
        // 直接显示在目标位置会露一帧窗口底色（闪白）。
        RectInt32 target = ResolvePlacement(anchor, out double scale);

        _openSpring?.Cancel();
        _dragPressHandle?.Cancel();
        _rubberSpring?.Cancel();
        _tiltHandle?.Cancel();
        PanelTilt.Angle = 0;
        PanelScale.ScaleX = 0.94;
        PanelScale.ScaleY = 0.94;
        // 第一帧必须已经是不透明内容：窗口背景/边框先于合成器渲染，
        // 把 RootGrid 透明度压到 0 会露出一帧白底。
        RootGrid.Opacity = 1;

        try
        {
            AppWindow.MoveAndResize(
                new RectInt32(OffscreenX, OffscreenY, target.Width, target.Height));
            ApplyRoundedRegion(scale);
        }
        catch
        {
        }

        _visible = true;
        int generation = ++_showGeneration;
        Log("before show, hwnd=" + _hwnd);
        AppWindow.Show();
        Activate();
        WindowForeground.BringToFront(_hwnd);
        // 激活会把 WS_SYSMENU/WS_DLGFRAME 之类重新加回来，必须在激活后再剥一次。
        StripNonClientFrame();
        SuppressDwmFrame();
        Log("after show/activate");

        _timer.Start();
        _ignoreOutsideUntil = DateTime.UtcNow.AddMilliseconds(300);
        _prevLeftDown = false;
        _prevRightDown = false;
        _outsideClickTimer.Start();
        Refresh();

        _ = RevealAfterCompositionAsync(generation, target, scale);
    }

    /// <summary>等窗口在屏幕外完成一帧合成，再移到目标位置并播放缩放入场。</summary>
    private async Task RevealAfterCompositionAsync(int generation, RectInt32 target, double scale)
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
        ApplyRoundedRegion(scale);
        _openSpring?.Cancel();
        _openSpring = Spring.Start(0, 1, 1.0, 700, p =>
        {
            double scale = 0.94 + 0.06 * p;
            PanelScale.ScaleX = scale;
            PanelScale.ScaleY = scale;
        });
    }

    private void ConfigureWindow()
    {
        // 底层用 Fluent 亚克力，中间是实色 M3 卡片；不再用实色外板把亚克力盖住。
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

        // 不进入 Alt+Tab / 任务栏，避免和主窗口并列。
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
            long exStyle = GetWindowLongPtrW(_hwnd, GWL_EXSTYLE).ToInt64();
            SetWindowLongPtrW(_hwnd, GWL_EXSTYLE, new IntPtr(exStyle | WS_EX_TOOLWINDOW));
        }
        catch
        {
        }

        StripNonClientFrame();
        InstallBorderlessSubclass();
        SuppressDwmFrame();
    }

    /// <summary>
    /// WinUI 会在 SetWindowLong 后立刻把 WS_DLGFRAME/WS_SYSMENU 加回来，
    /// 只能子类化窗口过程，用 WM_NCCALCSIZE 把非客户区裁成 0。
    /// </summary>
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
                SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            App.LogLifecycle($"panel borderless subclass old=0x{_oldWndProc:X}");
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
            long style = GetWindowLongPtrW(_hwnd, GWL_STYLE).ToInt64();
            long stripped = (style & ~(WS_CAPTION | WS_THICKFRAME | WS_SYSMENU |
                                       WS_MINIMIZEBOX | WS_MAXIMIZEBOX)) | WS_POPUP;
            if (stripped != style)
            {
                SetWindowLongPtrW(_hwnd, GWL_STYLE, new IntPtr(stripped));
                SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                long after = GetWindowLongPtrW(_hwnd, GWL_STYLE).ToInt64();
                App.LogLifecycle($"panel strip style 0x{style:X}->0x{after:X}");
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// 关掉 DWM 原生的圆角、1px 描边和非客户区渲染；激活/抬升后系统可能
    /// 重置这些属性，所以每次显示、移回工作区后都要重新应用。
    /// </summary>
    private void SuppressDwmFrame()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            // 关掉 DWM 原生 8px 圆角，改用窗口区域按 20 圆角裁剪。
            int preference = DwmWcpDoNotRound;
            DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE,
                ref preference, sizeof(int));

            // 去掉 Win11 默认的 1px 窗口描边，否则圆角面板四周会有一圈白线。
            int border = DwmColorNone;
            DwmSetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));

            // 让 DWM 用深色非客户区，避免残余边框按浅色主题画成白色。
            int dark = 1;
            DwmSetWindowAttribute(_hwnd, 20, ref dark, sizeof(int));

            // 工具窗口上 DWMWA_BORDER_COLOR 不一定生效，直接禁掉非客户区渲染。
            int ncRendering = DwmNcrpDisabled;
            DwmSetWindowAttribute(_hwnd, DWMWA_NCRENDERING_POLICY,
                ref ncRendering, sizeof(int));
        }
        catch
        {
        }
    }

    /// <summary>
    /// 定位面板：
    /// - anchor 有值：贴主界面按钮上方；
    /// - anchor 为空：贴托盘图标，鼠标就是图标位置。
    /// 托盘场景允许面板压住任务栏顶部一点，避免离图标太远。
    /// </summary>
    private RectInt32 ResolvePlacement(RectInt32? anchor, out double scale)
    {
        GetCursorPos(out POINT cursor);

        int probeX = anchor is RectInt32 a ? a.X + a.Width / 2 : cursor.X;
        int probeY = anchor is RectInt32 b ? b.Y + b.Height / 2 : cursor.Y;
        var probe = new POINT { X = probeX, Y = probeY };

        DisplayArea area = DisplayArea.GetFromPoint(
            new PointInt32(probeX, probeY), DisplayAreaFallback.Nearest);
        RectInt32 work = area.WorkArea;
        RectInt32 outer = area.OuterBounds;

        scale = GetScale(MonitorFromPoint(probe, MonitorDefaultToNearest));
        // 无边框窗口仍有 DWM 非客户区，必须补进窗口尺寸，
        // 否则客户区比设计尺寸小 4 DIP，卡片底部会被裁、间距也不均匀。
        var (chromeWidth, chromeHeight) = MeasureWindowChrome();
        int width = (int)Math.Round(PanelWidth * scale) + chromeWidth;
        int height = (int)Math.Round(MeasurePanelHeightDip() * scale) + chromeHeight;
        int gap = (int)Math.Round(GapDip * scale);
        int margin = (int)Math.Round(MarginDip * scale);

        int workRight = work.X + work.Width;
        int workBottom = work.Y + work.Height;
        int outerRight = outer.X + outer.Width;
        int outerBottom = outer.Y + outer.Height;

        // 任务栏方向用托盘点击位置判断。用户开了顶部状态栏/自动隐藏任务栏时，
        // work area 不一定能正确反映底部任务栏，不能只看 work/outer 的差。
        int centerY = outer.Y + outer.Height / 2;
        bool trayBottom = cursor.Y > centerY + (int)(outer.Height * 0.15);
        bool trayTop = cursor.Y < centerY - (int)(outer.Height * 0.15);
        bool trayLeft = !trayBottom && !trayTop && cursor.X < outer.X + outer.Width / 5;
        bool trayRight = !trayBottom && !trayTop && cursor.X > outer.X + outer.Width * 4 / 5;

        int x;
        int y;

        if (anchor is RectInt32 button)
        {
            // 主界面按钮：面板底边贴在按钮上方，鼠标就在下面。
            x = button.X + button.Width / 2 - width / 2;
            y = button.Y - height - gap;
            x = Math.Clamp(x, work.X + margin, Math.Max(work.X + margin, workRight - width - margin));
            y = Math.Clamp(y, work.Y + margin, Math.Max(work.Y + margin, workBottom - height - margin));
        }
        else
        {
            int iconHalf = (int)Math.Round(22 * scale);
            int iconOffset = (int)Math.Round(24 * scale);

            if (trayBottom)
            {
                // 面板底边只比图标中心高一点，不再按工作区上沿留 50px。
                x = cursor.X < work.X + work.Width / 2
                    ? cursor.X - iconOffset
                    : cursor.X - width + iconOffset;
                y = cursor.Y - height - iconHalf - gap;
            }
            else if (trayTop)
            {
                x = cursor.X < work.X + work.Width / 2
                    ? cursor.X - iconOffset
                    : cursor.X - width + iconOffset;
                y = cursor.Y + iconHalf + gap;
            }
            else if (trayLeft)
            {
                x = cursor.X + iconHalf + gap;
                y = cursor.Y - height / 2;
            }
            else if (trayRight)
            {
                x = cursor.X - width - iconHalf - gap;
                y = cursor.Y - height / 2;
            }
            else
            {
                x = cursor.X - width / 2;
                y = cursor.Y - height - iconHalf - gap;
            }

            x = Math.Clamp(x, work.X + margin, Math.Max(work.X + margin, workRight - width - margin));

            // 托盘场景允许面板压住任务栏边缘，才能贴近图标。
            int lowerBound = outer.Y + margin;
            int upperBound = outerBottom - height - margin;
            y = Math.Clamp(y, lowerBound, Math.Max(lowerBound, upperBound));
        }

        // 从任务栏/按钮方向长出来：底部以底边为原点，顶部/左右同理。
        RootGrid.RenderTransformOrigin = anchor is not null
            ? new Windows.Foundation.Point(0.5, 1)
            : trayTop
                ? new Windows.Foundation.Point(0.5, 0)
                : trayLeft
                    ? new Windows.Foundation.Point(0, 0.5)
                    : trayRight
                        ? new Windows.Foundation.Point(1, 0.5)
                        : new Windows.Foundation.Point(0.5, 1);

        return new RectInt32(x, y, width, height);
    }

    /// <summary>用窗口区域裁剪出 20dp 圆角，避免内容圆角被 DWM 切出缺口。</summary>
    private void ApplyRoundedRegion(double scale)
    {
        if (_hwnd == IntPtr.Zero || !GetWindowRect(_hwnd, out RECT rect))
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

        // 窗口最外圈有 1–2px 的系统白边（DWM 边框/非客户区），DWMWA_BORDER_COLOR
        // 在这类无标题工具窗口上不一定生效。直接把区域向内缩 2px，把白边裁掉。
        IntPtr region = CreateRoundRectRgn(
            RegionInsetPx, RegionInsetPx,
            width - RegionInsetPx + 1, height - RegionInsetPx + 1,
            radius * 2, radius * 2);
        SetWindowRgn(_hwnd, region, true);
    }

    /// <summary>窗口外框与客户区的差值（DWM 非客户区，物理像素）。</summary>
    private (int Width, int Height) MeasureWindowChrome()
    {
        if (_hwnd == IntPtr.Zero ||
            !GetClientRect(_hwnd, out RECT client) ||
            !GetWindowRect(_hwnd, out RECT window))
        {
            return (0, 0);
        }

        return ((window.Right - window.Left) - (client.Right - client.Left),
                (window.Bottom - window.Top) - (client.Bottom - client.Top));
    }

    /// <summary>按面板宽度实测内容高度；间距改一处时窗口高度自动跟随。</summary>
    private double MeasurePanelHeightDip()
    {
        PanelSurface.Measure(new Windows.Foundation.Size(PanelWidth, double.PositiveInfinity));
        double height = PanelSurface.DesiredSize.Height;
        return double.IsFinite(height) && height > 0
            ? Math.Ceiling(height)
            : FallbackPanelHeight;
    }

    private static double GetScale(IntPtr monitor)
    {
        if (monitor != IntPtr.Zero &&
            GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 &&
            dpiX > 0)
        {
            return dpiX / 96.0;
        }

        return 1.0;
    }

    private void DragHandle_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        bool dark = RootGrid.ActualTheme == ElementTheme.Dark;
        DragHandle.Background = new SolidColorBrush(dark
            ? Color.FromArgb(26, 255, 255, 255)
            : Color.FromArgb(20, 0, 0, 0));
    }

    private void DragHandle_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging)
        {
            DragHandle.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        }
    }

    /// <summary>专用拖动手柄：按住移动面板，松开结束。</summary>
    private void TitleBar_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse)
        {
            return;
        }

        if (!e.GetCurrentPoint(TitleBar).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (!GetCursorPos(out POINT cursor))
        {
            return;
        }

        _rubberSpring?.Cancel();
        _tiltHandle?.Cancel();
        _dragPressHandle?.Cancel();

        _dragging = true;
        _dragPointerId = e.Pointer.PointerId;
        _dragStartCursor = cursor;
        _dragStartWindow = AppWindow.Position;
        _dragOffsetX = 0;
        _dragOffsetY = 0;
        _dragLastCursorX = cursor.X;

        // 手柄从 26 圆长成 32 胶囊，抓握线同时淡入；面板本身不缩放。
        _dragHandleWidthHandle?.Cancel();
        _dragHandleWidthHandle = Spring.Start(DragHandle.Width, 32, 1.0, 600,
            v => DragHandle.Width = v);
        _dragGripHandle?.Cancel();
        _dragGripHandle = Spring.Start(DragGrip.Opacity, 1, 1.0, 1600,
            v => DragGrip.Opacity = v);

        // 只从右侧小拖动手柄启动；捕获后即使指针移出窗口也能持续收到 Moved/Released。
        DragHandle.CapturePointer(e.Pointer);
        SetCursor(LoadCursorW(IntPtr.Zero, IdcSizeAll));
        e.Handled = true;
    }

    private void TitleBar_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || e.Pointer.PointerId != _dragPointerId)
        {
            return;
        }

        // 指针在窗口外松开时事件可能丢失，这里用按键状态兜底结束拖动。
        if (!e.GetCurrentPoint(DragHandle).Properties.IsLeftButtonPressed)
        {
            EndDrag();
            return;
        }

        if (!GetCursorPos(out POINT cursor))
        {
            return;
        }

        // 拖动时指针会掠过头像/文字/按钮，光标会被它们反复改回箭头；
        // 每帧强制 SizeAll，避免光标来回跳。
        SetCursor(LoadCursorW(IntPtr.Zero, IdcSizeAll));

        int dx = cursor.X - _dragStartCursor.X;
        int dy = cursor.Y - _dragStartCursor.Y;
        if (dx == _dragOffsetX && dy == _dragOffsetY)
        {
            return;
        }

        _dragOffsetX = dx;
        _dragOffsetY = dy;

        // 跟手速度让手柄横向拉长最多 4 DIP，慢拖时回落到 32。
        int stepX = Math.Abs(cursor.X - _dragLastCursorX);
        _dragLastCursorX = cursor.X;
        double handleWidth = 32 + Math.Min(4, stepX * 0.35);
        _dragHandleWidthHandle?.Cancel();
        _dragHandleWidthHandle = Spring.Start(DragHandle.Width, handleWidth, 0.72, 380,
            v => DragHandle.Width = v);

        // 靠近工作区边缘时做 rubber-band：只允许拖出三分之一的距离。
        DisplayArea area = DisplayArea.GetFromPoint(
            new PointInt32(cursor.X, cursor.Y), DisplayAreaFallback.Nearest);
        RectInt32 work = area.WorkArea;
        int width = AppWindow.Size.Width;
        int height = AppWindow.Size.Height;

        int targetX = RubberBand(_dragStartWindow.X + dx, work.X, work.X + work.Width - width);
        int targetY = RubberBand(_dragStartWindow.Y + dy, work.Y, work.Y + work.Height - height);

        // AppWindow 坐标是物理像素，GetCursorPos 也是物理像素，直接相加。
        AppWindow.Move(new PointInt32(targetX, targetY));

        // 拖动时面板允许 ±0.6° 轻微倾斜，像被手带着走。
        double targetTilt = Math.Clamp(dx * 0.01, -0.6, 0.6);
        PanelTilt.Angle += (targetTilt - PanelTilt.Angle) * 0.25;
        e.Handled = true;
    }

    private void TitleBar_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || e.Pointer.PointerId != _dragPointerId)
        {
            return;
        }

        EndDrag();
        e.Handled = true;
    }

    private void TitleBar_PointerCanceled(object sender, PointerRoutedEventArgs e) => EndDrag();

    private void TitleBar_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => EndDrag();

    /// <summary>结束拖动：倾斜回正，并吸回工作区。</summary>
    private void EndDrag()
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        _dragPointerId = 0;
        DragHandle.ReleasePointerCaptures();
        SetCursor(LoadCursorW(IntPtr.Zero, IdcArrow));

        _dragPressHandle?.Cancel();
        _dragHandleWidthHandle?.Cancel();
        _dragHandleWidthHandle = Spring.Start(DragHandle.Width, 26, 0.8, 380,
            v => DragHandle.Width = v);
        _dragGripHandle?.Cancel();
        _dragGripHandle = Spring.Start(DragGrip.Opacity, 0.35, 1.0, 1600,
            v => DragGrip.Opacity = v);

        _tiltHandle?.Cancel();
        _tiltHandle = Spring.Start(PanelTilt.Angle, 0, 0.55, 380, v => PanelTilt.Angle = v);

        // 如果被拖到工作区外，松手后弹回最近的可视位置。
        if (!GetCursorPos(out POINT cursor))
        {
            return;
        }

        DisplayArea area = DisplayArea.GetFromPoint(
            new PointInt32(cursor.X, cursor.Y), DisplayAreaFallback.Nearest);
        RectInt32 work = area.WorkArea;
        PointInt32 current = AppWindow.Position;
        int width = AppWindow.Size.Width;
        int height = AppWindow.Size.Height;

        int toX = Math.Clamp(current.X, work.X, Math.Max(work.X, work.X + work.Width - width));
        int toY = Math.Clamp(current.Y, work.Y, Math.Max(work.Y, work.Y + work.Height - height));
        if (toX == current.X && toY == current.Y)
        {
            return;
        }

        int fromX = current.X;
        int fromY = current.Y;
        _rubberSpring?.Cancel();
        _rubberSpring = Spring.Start(0, 1, 0.7, 500, p =>
        {
            int x = (int)Math.Round(fromX + (toX - fromX) * p);
            int y = (int)Math.Round(fromY + (toY - fromY) * p);
            AppWindow.Move(new PointInt32(x, y));
        });
    }

    private static int RubberBand(int value, int min, int max)
    {
        int upper = Math.Max(min, max);
        if (value < min)
        {
            return min - (min - value) / 3;
        }

        if (value > upper)
        {
            return upper + (value - upper) / 3;
        }

        return value;
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated)
        {
            return;
        }

        // 拖动窗口时可能触发失焦，不能把面板收起来。
        if (_dragging)
        {
            return;
        }

        if (!_visible)
        {
            return;
        }

        _hiddenAt = Stopwatch.GetTimestamp();
        HidePanel();
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_disposed)
        {
            return;
        }

        // 关闭按钮 / Alt+F4 一律只隐藏，窗口留着重用。
        args.Cancel = true;
        HidePanel();
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _timer.Stop();
        _visible = false;
    }

    /// <summary>主题色切换后由主窗口调用。</summary>
    public void RefreshThemeColors() => ApplyThemeColors();

    private void Close_Click(object sender, RoutedEventArgs e) => HidePanel();

    /// <summary>供主窗口在打开右键菜单时先收起性能面板，避免两层弹层叠在一起。</summary>
    public void HidePanelForExternal() => HidePanel();

    private void HidePanel()
    {
        if (!_visible)
        {
            return;
        }

        // 收起必须是同步的：主界面存在时，失焦和关闭按钮可能连续触发，
        // 旧的弹簧收起会在失焦时把 _visible 置 false 却迟迟不隐藏，
        // 结果面板卡在屏幕上、定时器停止、CPU/GPU 数值也不再刷新。
        _visible = false;
        _showGeneration++;
        _timer.Stop();
        _outsideClickTimer.Stop();
        _openSpring?.Cancel();
        _dragPressHandle?.Cancel();
        _dragHandleWidthHandle?.Cancel();
        _dragGripHandle?.Cancel();
        _tiltHandle?.Cancel();
        _rubberSpring?.Cancel();

        RootGrid.Opacity = 1;
        PanelScale.ScaleX = 1;
        PanelScale.ScaleY = 1;
        PanelTilt.Angle = 0;
        DragHandle.Width = 26;
        DragGrip.Opacity = 0.35;
        AppWindow.Hide();
        Hidden?.Invoke(this, EventArgs.Empty);
    }

    private void OnTick(object? sender, object e) => Refresh();

    /// <summary>点面板外一次即收起；鼠标锁存位可捕获两次轮询之间的快速点击。</summary>
    private void CheckOutsideClick()
    {
        if (!_visible || _dragging || _disposed)
        {
            return;
        }

        short leftState = GetAsyncKeyState(0x01);
        short rightState = GetAsyncKeyState(0x02);
        bool left = (leftState & 0x8000) != 0;
        bool right = (rightState & 0x8000) != 0;

        if (DateTime.UtcNow >= _ignoreOutsideUntil)
        {
            bool edge = (leftState & 0x0001) != 0 || (rightState & 0x0001) != 0 ||
                        (left && !_prevLeftDown) || (right && !_prevRightDown);
            if (edge && GetCursorPos(out POINT point) && !CursorInsidePanel(point))
            {
                HidePanel();
            }
        }

        _prevLeftDown = left;
        _prevRightDown = right;
    }

    private bool CursorInsidePanel(POINT point)
    {
        if (_hwnd == IntPtr.Zero || !GetWindowRect(_hwnd, out RECT rect))
        {
            return true;
        }

        return point.X >= rect.Left && point.X < rect.Right &&
               point.Y >= rect.Top && point.Y < rect.Bottom;
    }

    /// <summary>每秒刷新一次；窗口隐藏时定时器已停止，不会空转。</summary>
    private void Refresh()
    {
        if (!_visible || _refreshing || _disposed)
        {
            return;
        }

        _refreshing = true;

        _ = Task.Run(() =>
        {
            int? fan1 = null;
            int? fan2 = null;
            int? mode = null;
            bool fanBoost = _fanBoost;

            try
            {
                if (_ec.IsOpen)
                {
                    fan1 = _ec.ReadFanRpm(second: false);
                    fan2 = _ec.ReadFanRpm(second: true);
                    mode = _ec.ReadPerformanceMode();

                    if (_ec.TryRead(EcService.AddrFanBoostClamp, out byte clamp, out _))
                    {
                        fanBoost = (clamp & 0x40) != 0;
                    }
                }
            }
            catch
            {
            }

            SensorSnapshot? snapshot = null;
            try
            {
                snapshot = _sensors?.Read();
            }
            catch
            {
                snapshot = null;
            }

            _queue.TryEnqueue(() => Apply(snapshot, fan1, fan2, mode, fanBoost));
        });
    }

    private void Apply(SensorSnapshot? snapshot, int? fan1, int? fan2, int? mode, bool fanBoost)
    {
        _refreshing = false;

        if (!_visible || _disposed)
        {
            return;
        }

        if (mode is int value && value >= 0)
        {
            _mode = value;
        }

        UpdateModeSegment();

        // 切换中的开关以用户操作目标为准，避免 1 秒刷新把 UI 拽回去。
        if (!_busyBoost)
        {
            _fanBoost = fanBoost;
            FanBoostSwitch.IsOn = fanBoost;
        }

        SetTemperature(CpuTempValue, _cpuTempBrush, snapshot?.CpuTemp);
        SetTemperature(GpuTempValue, _gpuTempBrush, snapshot?.GpuTemp);

        CpuLoadValue.Text = Format(snapshot?.CpuLoad);
        CpuPowerValue.Text = FormatPower(snapshot?.CpuPower);
        GpuLoadValue.Text = Format(snapshot?.GpuLoad);
        GpuPowerValue.Text = FormatPower(snapshot?.GpuPower);

        Fan1Value.Text = fan1?.ToString() ?? "--";
        Fan2Value.Text = fan2?.ToString() ?? "--";
    }

    private void ApplyThemeColors()
    {
        // 构造阶段 ActualTheme 可能还是 Default，退回系统主题判断。
        bool dark = RootGrid.ActualTheme == ElementTheme.Dark ||
                    (RootGrid.ActualTheme == ElementTheme.Default &&
                     Application.Current.RequestedTheme == ApplicationTheme.Dark);

        Scheme scheme = MaterialColor.Current(dark);
        _tempNormal = scheme.OnSurface.ToColor();
        _tempHot = scheme.Error.ToColor();

        ThemeAnimator.To(_cpuTempBrush, _tempNormal);
        ThemeAnimator.To(_gpuTempBrush, _tempNormal);
        // M3Switch 的轨道/thumb 是程序化画刷，必须显式重刷；
        // 否则面板打开时强冷开关还停留在旧强调色。
        FanBoostSwitch?.RefreshThemeColors();
        UpdateModeSegment();
    }

    private void SetTemperature(TextBlock target, SolidColorBrush brush, float? value)
    {
        target.Text = Format(value);
        bool hot = value is float degrees && degrees >= 90;
        ThemeAnimator.To(brush, hot ? _tempHot : _tempNormal);
    }

    private void ModeSegment_Click(object sender, RoutedEventArgs e)
    {
        if (_busyMode || sender is not Button { Tag: string tag } ||
            !int.TryParse(tag, out int target) || target is < 0 or > 2 || target == _mode)
        {
            return;
        }

        if (_ec is not { IsOpen: true })
        {
            return;
        }

        int previous = _mode;
        _busyMode = true;
        SetModeSegmentEnabled(false);
        _mode = target;
        UpdateModeSegment();

        _ = Task.Run(() =>
        {
            bool ok = _ec.ApplyPerformanceMode(target, out _);
            if (ok)
            {
                WindowsPower.SetOverlayForMode(target, TurboSubModeService.Read(), out _);
                _profiles?.UpdateActive(slot => slot.PerformanceMode = target);
            }

            _queue.TryEnqueue(() =>
            {
                _busyMode = false;
                SetModeSegmentEnabled(true);
                if (!ok)
                {
                    _mode = previous;
                }

                UpdateModeSegment();
                Refresh();
            });
        });
    }

    private void SetModeSegmentEnabled(bool enabled)
    {
        ModeOffice.IsEnabled = enabled;
        ModeBalanced.IsEnabled = enabled;
        ModeTurbo.IsEnabled = enabled;
    }

    /// <summary>液态分段指示器：宽度贴住槽位，只有 X 走弹簧。</summary>
    private void UpdateModeSegment()
    {
        bool dark = RootGrid.ActualTheme == ElementTheme.Dark ||
                    (RootGrid.ActualTheme == ElementTheme.Default &&
                     Application.Current.RequestedTheme == ApplicationTheme.Dark);
        Scheme scheme = MaterialColor.Current(dark);

        var selectedForeground = new SolidColorBrush(scheme.OnPrimaryContainer.ToColor());
        var idleForeground = new SolidColorBrush(scheme.OnSurfaceVariant.ToColor());
        Button[] buttons = { ModeOffice, ModeBalanced, ModeTurbo };

        int index = _mode is >= 0 and <= 2 ? _mode : -1;
        for (int i = 0; i < buttons.Length; i++)
        {
            buttons[i].Foreground = i == index ? selectedForeground : idleForeground;
        }

        if (index < 0)
        {
            ModeIndicator.Visibility = Visibility.Collapsed;
            _segmentMode = -1;
            return;
        }

        if (index == _segmentMode && _segmentPlaced)
        {
            return;
        }

        _segmentMode = index;
        SegmentPill.Move(ModeIndicator, ModeSegmentHost, buttons[index],
            ModeIndicatorTransform, _segmentPlaced);
        _segmentPlaced = true;
    }

    private void FanBoost_Toggled(object? sender, EventArgs e)
    {
        bool target = FanBoostSwitch.IsOn;

        if (_busyBoost)
        {
            return;
        }

        if (_ec is not { IsOpen: true })
        {
            FanBoostSwitch.IsOn = _fanBoost;
            return;
        }

        _busyBoost = true;

        _ = Task.Run(() =>
        {
            bool ok = _ec.SetFanBoost(target, out _);
            _queue.TryEnqueue(() =>
            {
                _busyBoost = false;

                if (ok)
                {
                    _fanBoost = target;
                }
                else
                {
                    // 写入失败回滚开关。
                    FanBoostSwitch.IsOn = _fanBoost;
                }
            });
        });
    }

    private void OnFanBoostChanged(bool enabled)
    {
        _queue.TryEnqueue(() =>
        {
            _fanBoost = enabled;
            if (FanBoostSwitch.IsOn != enabled)
            {
                _busyBoost = true;
                FanBoostSwitch.IsOn = enabled;
                _busyBoost = false;
            }
        });
    }

    private void OpenMain_Click(object sender, RoutedEventArgs e)
    {
        HidePanel();

        MainWindow? window = App.CurrentWindow;
        if (window is null)
        {
            return;
        }

        // 必须走统一入口：先摆好 scale 0.96 再显示，并播放回弹；
        // 直接 AppWindow.Show() 会没有动画，还会先露一帧窗口底色。
        window.ShowFromTray();
    }

    private static string Format(float? value) =>
        value is float number ? Math.Round(number).ToString("0") : "--";

    // 数字不带百分号；功耗单位跟随项目现有写法。
    private static string FormatPower(float? value) =>
        value is float number ? $"{Math.Round(number)} W" : "--";

    private static string ModeName(int mode) => mode switch
    {
        0 => "办公",
        2 => "狂暴",
        3 => "自定义",
        _ => "均衡"
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
        Activated -= OnActivated;
        _ec.FanBoostChanged -= OnFanBoostChanged;
        AppWindow.Closing -= OnClosing;
        Closed -= OnClosed;
        _openSpring?.Cancel();

        try
        {
            if (_visible)
            {
                _visible = false;
                AppWindow.Hide();
            }

            Close();
        }
        catch
        {
        }
    }
}

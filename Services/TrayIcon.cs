using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace MechControl.Services;

/// <summary>
/// 托盘图标：跟随性能模式变色。纯 Win32 Shell_NotifyIcon，不依赖 WinForms。
/// 左键单击弹出性能面板，左键双击 / 菜单“显示主界面”唤起主窗口，右键弹出菜单。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int WM_USER = 0x0400;
    private const int WM_TRAYICON = WM_USER + 2;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_COMMAND = 0x0111;
    private const int WM_DESTROY = 0x0002;

    private const int NIM_ADD = 0;
    private const int NIM_MODIFY = 1;
    private const int NIM_DELETE = 2;

    private const int NIF_MESSAGE = 0x01;
    private const int NIF_ICON = 0x02;
    private const int NIF_TIP = 0x04;

    private const int ID_SHOW = 1;
    private const int ID_EXIT = 2;
    private const int ID_PANEL = 3;
    private const int ID_MODE_OFFICE = 10;
    private const int ID_MODE_BALANCED = 11;
    private const int ID_MODE_TURBO = 12;

    // TrackPopupMenu / AppendMenu 的菜单项标志
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint MF_GRAYED = 0x00000001;
    private const uint MF_CHECKED = 0x00000008;
    private const uint MF_POPUP = 0x00000010;
    private const uint MF_RADIOCHECK = 0x00000200;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    // 必须是完整版本的 NOTIFYICONDATAW。只声明前几个字段会让 cbSize
    // 落在未知值上，Shell_NotifyIcon 直接返回失败，托盘图标不出现。
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public IntPtr lpszMenuName;
        public IntPtr lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIconW(int message, ref NOTIFYICONDATA data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEX wndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr menu, uint flags, IntPtr id, string? text);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hWnd, IntPtr rect);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string name);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref ICONINFO info);

    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO info);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    private IntPtr _hwnd;
    private IntPtr _icon;
    private NOTIFYICONDATA _data;
    private WndProcDelegate? _proc;
    private bool _disposed;
    private int _mode = 1;
    private uint _taskbarCreatedMessage;
    private bool _ecAvailable = true;

    /// <summary>左键单击：弹出托盘性能面板。</summary>
    public event Action? PanelRequested;

    /// <summary>左键双击或菜单“显示主界面”。</summary>
    public event Action? ShowRequested;

    /// <summary>右键菜单直接切换性能模式：0 办公 / 1 均衡 / 2 狂暴。</summary>
    public event Action<int>? PerformanceModeRequested;

    /// <summary>右键请求：参数为鼠标屏幕坐标；有订阅者时走自绘 M3E 面板，不再弹原生菜单。</summary>
    public event Action<int, int>? MenuRequested;

    public event Action? ExitRequested;

    /// <summary>EC 不可用时灰掉右键菜单里的模式项。</summary>
    public void SetEcAvailable(bool available) => _ecAvailable = available;

    public bool Initialize()
    {
        try
        {
            IntPtr instance = GetModuleHandleW(null);
            _proc = WindowProc;

            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                hInstance = instance,
                lpszClassName = Marshal.StringToHGlobalUni("MechControlTrayWindow")
            };

            if (RegisterClassExW(ref wc) == 0)
            {
                int regError = Marshal.GetLastWin32Error();
                if (regError != 1410) // ERROR_CLASS_ALREADY_EXISTS
                {
                    WriteLog($"RegisterClassEx failed: {regError}");
                    return false;
                }
            }

            _hwnd = CreateWindowExW(0, "MechControlTrayWindow", "MechControl", 0,
                0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);

            if (_hwnd == IntPtr.Zero)
            {
                WriteLog($"CreateWindowEx failed: {Marshal.GetLastWin32Error()}");
                return false;
            }

            // 资源管理器重启会广播 TaskbarCreated 并清空通知区，
            // 必须收到后重新 NIM_ADD，否则进程还在、图标永远消失。
            _taskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");

            _icon = CreateModeIcon(1);
            _data = new NOTIFYICONDATA
            {
                cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = 1,
                uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
                uCallbackMessage = WM_TRAYICON,
                hIcon = _icon,
                szTip = "MechControl · 均衡",
                szInfo = string.Empty,
                szInfoTitle = string.Empty
            };

            bool added = Shell_NotifyIconW(NIM_ADD, ref _data);
            if (!added)
            {
                WriteLog($"NIM_ADD failed, cbSize={_data.cbSize}, win32={Marshal.GetLastWin32Error()}");
            }

            return added;
        }
        catch (Exception ex)
        {
            WriteLog("Initialize exception: " + ex);
            return false;
        }
    }

    /// <summary>资源管理器重启后重新注册托盘图标。</summary>
    private void ReAddIcon()
    {
        if (_hwnd == IntPtr.Zero || _disposed)
        {
            return;
        }

        _data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        bool added = Shell_NotifyIconW(NIM_ADD, ref _data);
        if (!added)
        {
            WriteLog($"NIM_ADD on TaskbarCreated failed, win32={Marshal.GetLastWin32Error()}");
            return;
        }

        Shell_NotifyIconW(NIM_MODIFY, ref _data);
        WriteLog("tray icon re-added after TaskbarCreated");
    }

    /// <summary>按性能模式更新托盘图标：0 办公 / 1 均衡 / 2 狂暴 / 3 自定义。</summary>
    public void SetMode(int mode)
    {
        if (_hwnd == IntPtr.Zero || _disposed)
        {
            return;
        }

        _mode = mode;
        IntPtr old = _icon;
        _icon = CreateModeIcon(mode);
        _data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        _data.hIcon = _icon;
        _data.szTip = $"MechControl · {ModeName(mode)}";
        Shell_NotifyIconW(NIM_MODIFY, ref _data);

        if (old != IntPtr.Zero)
        {
            DestroyIcon(old);
        }
    }

    private static void WriteLog(string message)
    {
        try
        {
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(AppContext.BaseDirectory, "tray.log"), message);
        }
        catch
        {
        }
    }

    private static string ModeName(int mode) => mode switch
    {
        0 => "办公",
        2 => "狂暴",
        3 => "自定义",
        _ => "均衡"
    };

    private static Color ModeColor(int mode) => mode switch
    {
        0 => Color.FromArgb(76, 175, 80),   // 办公 绿
        2 => Color.FromArgb(255, 87, 34),   // 狂暴 红橙
        3 => Color.FromArgb(156, 39, 176),  // 自定义 紫
        _ => Color.FromArgb(33, 150, 243)   // 均衡 蓝
    };

    private static IntPtr CreateModeIcon(int mode)
    {
        const int size = 32;
        using var bitmap = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            // 与系统托盘图标一致：透明底 + 单色线稿，不带色块背景。
            // 性能模式只改变线条颜色，形状始终是同一条波浪。
            using var pen = new Pen(ModeColor(mode), 3.4f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };

            const int count = 17;
            PointF[] points = new PointF[count];
            for (int i = 0; i < count; i++)
            {
                float x = 5 + i * (22f / (count - 1));
                float y = 16 + (float)Math.Sin(i * Math.PI / 4.0) * 5.2f;
                points[i] = new PointF(x, y);
            }

            g.DrawLines(pen, points);
        }

        return bitmap.GetHicon();
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (_taskbarCreatedMessage != 0 && msg == _taskbarCreatedMessage)
        {
            ReAddIcon();
            return IntPtr.Zero;
        }

        if (msg == WM_TRAYICON)
        {
            int evt = lParam.ToInt32() & 0xFFFF;
            if (evt == WM_LBUTTONUP)
            {
                // 先前台握手，否则后面 Show/Activate 会被前台锁拒绝，窗口留在底层。
                SetForegroundWindow(_hwnd);
                // 单击只看性能面板，不再直接弹主窗口。
                PanelRequested?.Invoke();
            }
            else if (evt == WM_LBUTTONDBLCLK)
            {
                SetForegroundWindow(_hwnd);
                ShowRequested?.Invoke();
            }
            else if (evt == WM_RBUTTONUP)
            {
                WriteLog($"right-click subscriber={MenuRequested is not null}");
                if (MenuRequested is not null && GetCursorPos(out POINT pt))
                {
                    MenuRequested(pt.X, pt.Y);
                }
                else
                {
                    ShowMenu();
                }
            }

            return IntPtr.Zero;
        }

        if (msg == WM_COMMAND)
        {
            int id = wParam.ToInt32() & 0xFFFF;
            if (id == ID_SHOW)
            {
                ShowRequested?.Invoke();
            }
            else if (id == ID_PANEL)
            {
                PanelRequested?.Invoke();
            }
            else if (id == ID_EXIT)
            {
                ExitRequested?.Invoke();
            }
            else if (id == ID_MODE_OFFICE)
            {
                PerformanceModeRequested?.Invoke(0);
            }
            else if (id == ID_MODE_BALANCED)
            {
                PerformanceModeRequested?.Invoke(1);
            }
            else if (id == ID_MODE_TURBO)
            {
                PerformanceModeRequested?.Invoke(2);
            }

            return IntPtr.Zero;
        }

        if (msg == WM_DESTROY)
        {
            return IntPtr.Zero;
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void ShowMenu()
    {
        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        AppendMenuW(menu, 0, new IntPtr(ID_SHOW), "显示主界面");
        AppendMenuW(menu, 0, new IntPtr(ID_PANEL), "性能面板");
        AppendMenuW(menu, MF_SEPARATOR, IntPtr.Zero, null);

        // 性能模式子菜单：单选圆点标记当前挡位，EC 未连接时整组灰掉。
        IntPtr modes = CreatePopupMenu();
        if (modes != IntPtr.Zero)
        {
            uint ModeFlags(int mode)
            {
                uint flags = MF_RADIOCHECK;
                if (!_ecAvailable)
                {
                    flags |= MF_GRAYED;
                }

                if (_mode == mode)
                {
                    flags |= MF_CHECKED;
                }

                return flags;
            }

            AppendMenuW(modes, ModeFlags(0), new IntPtr(ID_MODE_OFFICE), "办公");
            AppendMenuW(modes, ModeFlags(1), new IntPtr(ID_MODE_BALANCED), "均衡");
            AppendMenuW(modes, ModeFlags(2), new IntPtr(ID_MODE_TURBO), "狂暴");
            AppendMenuW(menu, MF_POPUP | (_ecAvailable ? 0u : MF_GRAYED), modes, "性能模式");
        }

        AppendMenuW(menu, MF_SEPARATOR, IntPtr.Zero, null);
        AppendMenuW(menu, 0, new IntPtr(ID_EXIT), "退出 MechControl");

        GetCursorPos(out POINT pt);
        SetForegroundWindow(_hwnd);
        TrackPopupMenu(menu, 0x0100, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
        DestroyMenu(menu);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_hwnd != IntPtr.Zero)
        {
            Shell_NotifyIconW(NIM_DELETE, ref _data);
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        if (_icon != IntPtr.Zero)
        {
            DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }
    }
}

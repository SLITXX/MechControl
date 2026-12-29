using System;
using System.Runtime.InteropServices;

namespace MechControl.Services;

/// <summary>
/// 从托盘/后台恢复窗口时的前台握手。
/// AppWindow.Show() 只负责显示，后台进程的 Activate/SetForegroundWindow 会被
/// Windows 前台锁忽略，窗口停在原来的底层 z 序；这里先抬 z 序，再按需
/// AttachThreadInput 到当前前台线程重试。
/// </summary>
internal static class WindowForeground
{
    private const int SW_RESTORE = 9;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private static readonly IntPtr HWND_TOP = IntPtr.Zero;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int command);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    public static void BringToFront(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            // 不激活也要抬 z 序：激活被前台锁拒绝时至少保证可见。
            SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);

            if (IsIconic(hwnd))
            {
                ShowWindow(hwnd, SW_RESTORE);
            }

            if (SetForegroundWindow(hwnd))
            {
                return;
            }

            IntPtr foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero || foreground == hwnd)
            {
                return;
            }

            uint foregroundThread = GetWindowThreadProcessId(foreground, out _);
            uint currentThread = GetCurrentThreadId();
            if (foregroundThread == 0 || foregroundThread == currentThread)
            {
                return;
            }

            if (AttachThreadInput(currentThread, foregroundThread, true))
            {
                try
                {
                    BringWindowToTop(hwnd);
                    SetForegroundWindow(hwnd);
                }
                finally
                {
                    AttachThreadInput(currentThread, foregroundThread, false);
                }
            }
        }
        catch
        {
        }
    }
}

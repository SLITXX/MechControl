using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace MechControl.Services;

/// <summary>
/// 官方控制中心接管：只停止它的进程，避免和 MechControl 抢 EC/HID。
/// 不卸载、不禁用官方程序；关闭接管后官方仍可正常启动。
/// </summary>
public static class OfficialControlCenterService
{
    private static readonly string[] ProcessNames =
    {
        // 5.56.60.22 起的官方包（CCU.WinUI）主界面进程。
        "CCUWinUI",
        // 托盘常驻组件；旧版 ControlCenter3 / GamingCenter3 也用它。
        "SystrayComponent",
        // 旧版命名，保留兼容。
        "GamingCenter3_Cross",
        "GamingCenter3"
    };

    public static bool IsRunning
    {
        get
        {
            try
            {
                foreach (string name in ProcessNames)
                {
                    using Process? process = Process.GetProcessesByName(name).FirstOrDefault();
                    if (process is not null)
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }

            return false;
        }
    }

    public static bool IsInstalled
    {
        get
        {
            try
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\OEM\GamingCenter2");
                if (key is not null)
                {
                    return true;
                }
            }
            catch
            {
            }

            try
            {
                string windowsApps = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
                if (Directory.Exists(windowsApps))
                {
                    foreach (string pattern in new[] { "CCU.WinUI_*", "ControlCenter3_*", "GamingCenter*" })
                    {
                        foreach (string dir in Directory.EnumerateDirectories(windowsApps, pattern))
                        {
                            _ = dir;
                            return true;
                        }
                    }
                }
            }
            catch
            {
            }

            return false;
        }
    }

    public static string Status
    {
        get
        {
            if (!IsInstalled)
            {
                return "未检测到官方控制中心";
            }

            if (IsRunning)
            {
                return AppSettings.OfficialTakeover ? "运行中 · 正在接管" : "运行中";
            }

            return AppSettings.OfficialTakeover ? "已接管 · 官方未运行" : "未运行";
        }
    }

    public static bool Takeover(out string log)
    {
        int killed = StopRunning();
        log = killed > 0
            ? $"已接管：停止官方控制中心 {killed} 个进程"
            : "已接管：官方控制中心当前未运行";
        return true;
    }

    public static bool Release(out string log)
    {
        log = "已关闭接管；官方控制中心可正常启动";
        return true;
    }

    /// <summary>后台定时器调用：接管开启时，官方进程重新拉起也会被停掉。</summary>
    public static void EnforceTakeover()
    {
        if (AppSettings.OfficialTakeover)
        {
            StopRunning();
        }
    }

    private static int StopRunning()
    {
        int killed = 0;
        foreach (string name in ProcessNames)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(name);
            }
            catch
            {
                continue;
            }

            foreach (Process process in processes)
            {
                try
                {
                    process.Kill();
                    killed++;
                }
                catch
                {
                }
                finally
                {
                    process.Dispose();
                }
            }
        }

        return killed;
    }
}

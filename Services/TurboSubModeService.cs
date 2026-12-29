using System;
using Microsoft.Win32;

namespace MechControl.Services;

/// <summary>
/// 狂暴子模式：静音狂暴 / 高能狂暴。
/// 官方 UI 用 HKLM\SOFTWARE\OEM\GamingCenter2\ItemSupport\SilentPerformanceModeSwitch 保存选择：
/// 0 = 静音狂暴，1 = 高能狂暴。EC 只暴露基础狂暴位（FAN_CONTROL bit4），
/// 子模式的功耗墙由 BIOS / 官方服务设置，这里同步开关与 Windows 电源策略。
/// </summary>
public static class TurboSubModeService
{
    public const int Silent = 0;
    public const int Extreme = 1;

    private const string KeyPath = @"SOFTWARE\OEM\GamingCenter2\ItemSupport";
    private const string ValueName = "SilentPerformanceModeSwitch";
    private const string SupportName = "IsTurboSubModeSupport";

    public static bool IsSupported
    {
        get
        {
            try
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(KeyPath);
                return Convert.ToInt32(key?.GetValue(SupportName, 0)) == 1;
            }
            catch
            {
                return false;
            }
        }
    }

    public static int Read()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(KeyPath);
            return Convert.ToInt32(key?.GetValue(ValueName, 0)) == 1 ? Extreme : Silent;
        }
        catch
        {
            return Silent;
        }
    }

    public static bool Write(int subMode)
    {
        try
        {
            using RegistryKey key = Registry.LocalMachine.CreateSubKey(KeyPath, writable: true);
            key.SetValue(ValueName, subMode == Extreme ? 1 : 0, RegistryValueKind.DWord);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string Name(int subMode) => subMode == Extreme ? "高能狂暴" : "静音狂暴";

    public static string Description(int subMode) => subMode == Extreme
        ? "同步官方高能开关，Windows 走高性能、风扇响应更激进"
        : "同步官方静音开关，Windows 走最佳能效、风扇更安静";
}

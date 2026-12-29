using System;
using System.Runtime.InteropServices;

namespace MechControl.Services;

/// <summary>
/// Windows「电源模式」（power overlay scheme）读写。
/// 对应设置 → 系统 → 电源和电池 → 电源模式：最佳能效 / 平衡 / 最佳性能。
/// 不切换电源计划，避免破坏用户自定义的 plan。
/// </summary>
public static class WindowsPower
{
    private static readonly Guid BestEfficiency = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
    private static readonly Guid BestPerformance = new("ded574b5-45a0-4f42-8737-46345c09c238");
    private static readonly Guid Balanced = Guid.Empty;

    /// <summary>Windows「电源模式」overlay。</summary>
    public enum PowerOverlay
    {
        Efficiency,
        Balanced,
        Performance
    }

    /// <summary>
    /// 按 OpenRevo 的映射应用 Windows overlay：
    /// 办公、静音狂暴 → 最佳能效；均衡 → 平衡；高能狂暴、自定义 → 最佳性能。
    /// 只改 overlay，不动用户自定义的电源计划。
    /// </summary>
    public static bool SetOverlayForMode(int mode, int turboSubMode, out string log)
    {
        PowerOverlay overlay = mode switch
        {
            0 => PowerOverlay.Efficiency,
            1 => PowerOverlay.Balanced,
            2 => turboSubMode == TurboSubModeService.Silent
                ? PowerOverlay.Efficiency
                : PowerOverlay.Performance,
            _ => PowerOverlay.Performance
        };

        return SetOverlay(overlay, out log);
    }

    public static bool SetOverlay(PowerOverlay overlay, out string log)
    {
        Guid target = overlay switch
        {
            PowerOverlay.Efficiency => BestEfficiency,
            PowerOverlay.Performance => BestPerformance,
            _ => Balanced
        };

        try
        {
            uint result = PowerSetActiveOverlayScheme(target);
            if (result != 0)
            {
                log = $"电源模式写入失败（0x{result:X}）";
                return false;
            }

            log = overlay switch
            {
                PowerOverlay.Efficiency => "已切换到最佳能效电源模式",
                PowerOverlay.Performance => "已切换到最佳性能电源模式",
                _ => "已恢复到平衡电源模式"
            };
            OverlayChanged?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            log = $"电源模式不可用 · {ex.GetType().Name}";
            return false;
        }
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveOverlayScheme(Guid overlaySchemeGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActualOverlayScheme(out Guid overlaySchemeGuid);

    /// <summary>任意入口切换 Windows 电源模式后通知 UI（电源页开关需要同步）。</summary>
    public static event Action? OverlayChanged;

    public static bool IsHighPerformance => GetOverlay() == PowerOverlay.Performance;

    /// <summary>读取 Windows 当前实际的电源 overlay。</summary>
    public static PowerOverlay GetOverlay()
    {
        try
        {
            if (PowerGetActualOverlayScheme(out Guid current) == 0)
            {
                if (current == BestEfficiency)
                {
                    return PowerOverlay.Efficiency;
                }

                if (current == BestPerformance)
                {
                    return PowerOverlay.Performance;
                }
            }
        }
        catch
        {
        }

        return PowerOverlay.Balanced;
    }

    public static bool SetHighPerformance(bool on, out string log)
    {
        Guid target = on ? BestPerformance : Balanced;

        try
        {
            uint result = PowerSetActiveOverlayScheme(target);
            if (result != 0)
            {
                log = $"电源模式写入失败（0x{result:X}）";
                return false;
            }

            bool actual = IsHighPerformance;
            if (actual != on)
            {
                log = "电源模式已被系统策略覆盖";
                return false;
            }

            log = on ? "已切换到高性能电源模式" : "已恢复平衡电源模式";
            OverlayChanged?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            log = $"电源模式不可用 · {ex.GetType().Name}";
            return false;
        }
    }
}

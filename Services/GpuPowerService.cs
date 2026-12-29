using System;
using System.Management;
using System.Runtime.InteropServices;

namespace MechControl.Services;

/// <summary>
/// GPU 省电档位。
/// Saving = 省电（禁用 NVIDIA dGPU），Performance = 性能（启用 dGPU），
/// Auto = 跟随系统（不锁定，确保 dGPU 交给系统/驱动调度）。
/// </summary>
public enum GpuPowerMode
{
    Saving,
    Performance,
    Auto
}

/// <summary>dGPU 当前状态。</summary>
public sealed record GpuPowerStatus(
    bool Found,
    string DeviceId,
    string DisplayName,
    bool Disabled,
    string Detail)
{
    public static GpuPowerStatus NotFound(string detail) =>
        new(false, string.Empty, string.Empty, false, detail);
}

/// <summary>切换结果；Success 为 true 时 Disabled 是切换后的真实状态。</summary>
public sealed record GpuPowerResult(bool Success, bool Disabled, string Message);

/// <summary>
/// NVIDIA 独立显卡热切换：CM_Disable_DevNode / CM_Enable_DevNode，
/// 失败时回退 Win32_PnPEntity 的 Disable/Enable（System.Management）。
/// 不写注册表；不加 CM_DISABLE_PERSIST，重启后设备自动恢复启用，避免被永久锁在禁用态。
/// 需要管理员权限，且只在混合模式下有意义（由调用方先用 GpuModeService 确认）。
/// </summary>
public sealed class GpuPowerService
{
    private const uint CmGetIdListFilterClass = 0x00000200;
    private const uint CmDisableUiNotOk = 0x00000004;

    private const uint DnHasProblem = 0x00000400;
    private const uint CmProbDisabled = 22; // CM_PROB_DISABLED

    // CONFIGRET
    private const uint CrSuccess = 0x00000000;
    private const uint CrNoSuchDevNode = 0x0000000D;
    private const uint CrFailure = 0x00000013;
    private const uint CrInvalidDeviceId = 0x0000001A;
    private const uint CrNotDisableable = 0x00000028;
    private const uint CrAccessDenied = 0x00000033;

    private const string NvidiaVendorToken = "VEN_10DE";

    private string _friendlyName = string.Empty;
    private string _friendlyNameDeviceId = string.Empty;

    /// <summary>读取 NVIDIA dGPU 是否存在、是否被禁用。WMI 不可用不影响 CM 状态判断。</summary>
    public GpuPowerStatus GetStatus()
    {
        try
        {
            if (!TryFindNvidiaDevice(out string deviceId, out string findDetail))
            {
                return GpuPowerStatus.NotFound(findDetail);
            }

            uint configRet = CM_Locate_DevNodeW(out uint devInst, deviceId, 0);
            if (configRet != CrSuccess)
            {
                return new GpuPowerStatus(
                    true,
                    deviceId,
                    GetFriendlyName(deviceId),
                    false,
                    $"无法定位设备节点（CONFIGRET=0x{configRet:X}）");
            }

            if (!TryGetDisabled(devInst, out bool disabled, out string statusDetail))
            {
                return new GpuPowerStatus(
                    true, deviceId, GetFriendlyName(deviceId), false, statusDetail);
            }

            return new GpuPowerStatus(true, deviceId, GetFriendlyName(deviceId), disabled, string.Empty);
        }
        catch (Exception ex)
        {
            return GpuPowerStatus.NotFound($"配置管理器接口不可用 · {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>切换 dGPU 供电档位。失败会尝试恢复切换前的设备状态。</summary>
    public GpuPowerResult SetMode(GpuPowerMode mode)
    {
        bool targetDisabled = mode == GpuPowerMode.Saving;

        try
        {
            if (!TryFindNvidiaDevice(out string deviceId, out string findDetail))
            {
                return new GpuPowerResult(false, false, findDetail);
            }

            uint configRet = CM_Locate_DevNodeW(out uint devInst, deviceId, 0);
            if (configRet != CrSuccess)
            {
                return new GpuPowerResult(
                    false,
                    false,
                    $"无法定位 NVIDIA 设备节点（CONFIGRET=0x{configRet:X}，{DescribeConfigRet(configRet)}）");
            }

            bool knownState = TryGetDisabled(devInst, out bool wasDisabled, out string stateDetail);
            string previousState = knownState
                ? wasDisabled ? "已禁用" : "已启用"
                : "未知";

            if (knownState && wasDisabled == targetDisabled)
            {
                string idleMessage = mode switch
                {
                    GpuPowerMode.Saving => "独立显卡已处于省电（禁用）状态",
                    GpuPowerMode.Performance => "独立显卡已处于性能（启用）状态",
                    _ => "独立显卡已启用，由系统调度"
                };

                return new GpuPowerResult(true, targetDisabled, idleMessage);
            }

            configRet = targetDisabled
                ? CM_Disable_DevNode(devInst, CmDisableUiNotOk)
                : CM_Enable_DevNode(devInst, 0);

            string cmDetail = configRet == CrSuccess
                ? string.Empty
                : $"CM 调用失败（CONFIGRET=0x{configRet:X}，{DescribeConfigRet(configRet)}）";

            if (configRet == CrSuccess &&
                TryGetDisabled(devInst, out bool afterDisabled, out _) &&
                afterDisabled == targetDisabled)
            {
                return new GpuPowerResult(true, targetDisabled, SuccessMessage(mode));
            }

            // CM 返回成功但状态未变，或直接失败：用 WMI 再试一次并带回 System.Management 错误。
            (bool wmiOk, string wmiDetail) = TrySetWmi(deviceId, targetDisabled);

            if (wmiOk &&
                TryGetDisabled(devInst, out bool wmiDisabled, out _) &&
                wmiDisabled == targetDisabled)
            {
                return new GpuPowerResult(
                    true,
                    targetDisabled,
                    $"{SuccessMessage(mode)}（WMI）");
            }

            // 回滚到操作前的状态，避免 UI 与硬件长时间不一致。
            uint rollbackRet = CrSuccess;

            if (knownState)
            {
                rollbackRet = wasDisabled
                    ? CM_Disable_DevNode(devInst, CmDisableUiNotOk)
                    : CM_Enable_DevNode(devInst, 0);
            }

            string rollbackText = !knownState
                ? "原状态未知，未自动回滚"
                : rollbackRet == CrSuccess
                    ? $"已尝试恢复原状态（{previousState}）"
                    : $"恢复原状态失败（CONFIGRET=0x{rollbackRet:X}）";

            string detail = string.IsNullOrEmpty(cmDetail) ? "设备状态未按预期改变" : cmDetail;
            string wmiText = wmiOk ? "WMI 调用成功但状态校验失败" : wmiDetail;

            return new GpuPowerResult(false, wasDisabled, $"{detail}；{wmiText}；{rollbackText}");
        }
        catch (Exception ex)
        {
            return new GpuPowerResult(
                false,
                false,
                $"GPU 省电切换异常 · {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool TryGetDisabled(uint devInst, out bool disabled, out string detail)
    {
        disabled = false;
        detail = string.Empty;

        uint configRet = CM_Get_DevNode_Status(out uint status, out uint problem, devInst, 0);
        if (configRet != CrSuccess)
        {
            detail = $"读取设备状态失败（CONFIGRET=0x{configRet:X}，{DescribeConfigRet(configRet)}）";
            return false;
        }

        disabled = (status & DnHasProblem) != 0 && problem == CmProbDisabled;
        return true;
    }

    /// <summary>枚举显示类设备，找出 NVIDIA（PCI\VEN_10DE）独立显卡。</summary>
    private static bool TryFindNvidiaDevice(out string deviceId, out string detail)
    {
        deviceId = string.Empty;
        detail = string.Empty;

        try
        {
            uint configRet = CM_Get_Device_ID_List_SizeW(
                out uint bufferLength, "Display", CmGetIdListFilterClass);

            if (configRet != CrSuccess || bufferLength == 0)
            {
                detail = $"无法枚举显示设备（CONFIGRET=0x{configRet:X}，{DescribeConfigRet(configRet)}）";
                return false;
            }

            var buffer = new char[bufferLength];
            configRet = CM_Get_Device_ID_ListW(
                "Display", buffer, bufferLength, CmGetIdListFilterClass);

            if (configRet != CrSuccess)
            {
                detail = $"无法读取显示设备列表（CONFIGRET=0x{configRet:X}，{DescribeConfigRet(configRet)}）";
                return false;
            }

            string list = new(buffer);
            foreach (string candidate in list.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (candidate.Contains(NvidiaVendorToken, StringComparison.OrdinalIgnoreCase))
                {
                    deviceId = candidate;
                    return true;
                }
            }

            // CM 枚举为空或没有 NVIDIA 时，用 WMI 补一次；设备被禁用时仍会出现在 Win32_PnPEntity。
            if (TryFindNvidiaDeviceWmi(out deviceId, out detail))
            {
                return true;
            }

            detail = string.IsNullOrEmpty(detail) ? "未检测到 NVIDIA 独立显卡" : detail;
            return false;
        }
        catch (Exception ex)
        {
            detail = $"配置管理器不可用 · {ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private static bool TryFindNvidiaDeviceWmi(out string deviceId, out string detail)
    {
        deviceId = string.Empty;
        detail = string.Empty;

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT DeviceID, Name FROM Win32_PnPEntity " +
                "WHERE ClassGuid = '{4d36e96e-e325-11ce-bfc1-08002be10318}'");

            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    string id = item["DeviceID"]?.ToString() ?? string.Empty;
                    string name = item["Name"]?.ToString() ?? string.Empty;

                    if (id.Contains(NvidiaVendorToken, StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                    {
                        deviceId = id;
                        return !string.IsNullOrEmpty(deviceId);
                    }
                }
            }

            detail = "未检测到 NVIDIA 独立显卡";
            return false;
        }
        catch (ManagementException ex)
        {
            detail = $"System.Management 枚举失败 · {ex.Message}（{ex.ErrorCode}）";
            return false;
        }
        catch (Exception ex)
        {
            detail = $"System.Management 不可用 · {ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private static (bool Ok, string Detail) TrySetWmi(string deviceId, bool disable)
    {
        string method = disable ? "Disable" : "Enable";

        try
        {
            string escapedId = deviceId.Replace("\\", "\\\\");
            using var searcher = new ManagementObjectSearcher(
                $"SELECT * FROM Win32_PnPEntity WHERE DeviceID = '{escapedId}'");

            bool found = false;

            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    found = true;
                    object? result = item.InvokeMethod(method, null);
                    uint returnValue = result is null ? 0 : Convert.ToUInt32(result);

                    if (returnValue != 0)
                    {
                        return (false, $"WMI {method} 返回 {returnValue}");
                    }
                }
            }

            return found
                ? (true, string.Empty)
                : (false, $"WMI 未找到设备 {deviceId}");
        }
        catch (ManagementException ex)
        {
            return (false, $"System.Management {method} 失败 · {ex.Message}（{ex.ErrorCode}）");
        }
        catch (Exception ex)
        {
            return (false, $"System.Management 不可用 · {ex.GetType().Name}: {ex.Message}");
        }
    }

    private string GetFriendlyName(string deviceId)
    {
        if (string.Equals(_friendlyNameDeviceId, deviceId, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(_friendlyName))
        {
            return _friendlyName;
        }

        try
        {
            string escapedId = deviceId.Replace("\\", "\\\\");
            using var searcher = new ManagementObjectSearcher(
                $"SELECT Name FROM Win32_PnPEntity WHERE DeviceID = '{escapedId}'");

            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    string name = item["Name"]?.ToString() ?? string.Empty;
                    if (!string.IsNullOrEmpty(name))
                    {
                        _friendlyName = name;
                        _friendlyNameDeviceId = deviceId;
                        return name;
                    }
                }
            }
        }
        catch
        {
        }

        _friendlyName = "NVIDIA 独立显卡";
        _friendlyNameDeviceId = deviceId;
        return _friendlyName;
    }

    private static string SuccessMessage(GpuPowerMode mode) => mode switch
    {
        GpuPowerMode.Saving => "独立显卡已禁用（省电）；外接显示器可能短暂黑屏",
        GpuPowerMode.Performance => "独立显卡已启用（性能）",
        _ => "独立显卡已交由系统调度（保持启用）"
    };

    private static string DescribeConfigRet(uint configRet) => configRet switch
    {
        CrSuccess => "成功",
        CrAccessDenied => "拒绝访问，请以管理员身份运行",
        CrNoSuchDevNode => "设备节点不存在",
        CrNotDisableable => "该设备不可禁用（可能被显示驱动占用）",
        CrInvalidDeviceId => "设备 ID 无效",
        CrFailure => "配置管理器返回失败",
        _ => "未知错误"
    };

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_List_SizeW(
        out uint pulLen,
        string? pszFilter,
        uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_ListW(
        string? pszFilter,
        [Out] char[] buffer,
        uint bufferLen,
        uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(
        out uint pdnDevInst,
        string? pDeviceID,
        uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_DevNode_Status(
        out uint pulStatus,
        out uint pulProblemNumber,
        uint dnDevInst,
        uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Disable_DevNode(uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Enable_DevNode(uint dnDevInst, uint ulFlags);
}

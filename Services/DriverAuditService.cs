using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;

namespace MechControl.Services;

/// <summary>一个有问题的设备节点（Code 28 / 10 / 43 等）。</summary>
public sealed record ProblemDevice(
    string DeviceName,
    string ClassName,
    uint ProblemCode,
    string StatusText);

/// <summary>已安装驱动的只读快照，数据来自 Win32_PnPSignedDriver。</summary>
public sealed record InstalledDriver(
    string DeviceName,
    string DeviceClass,
    string DriverVersion,
    DateTime? DriverDate,
    string Manufacturer,
    string InfName);

/// <summary>
/// 体检结果。SetupAPI 与 WMI 相互独立：其中一个失败时对应列表为空，
/// Error 里给出中文原因，另一个来源仍可正常返回数据。
/// </summary>
public sealed record DriverAuditResult(
    IReadOnlyList<ProblemDevice> ProblemDevices,
    IReadOnlyList<InstalledDriver> InstalledDrivers,
    string? Error);

/// <summary>
/// 本机驱动体检。只用 SetupAPI / CfgMgr32 与 WMI，不访问第三方驱动站。
/// 全部为只读操作，可在后台线程调用。
/// </summary>
public static class DriverAuditService
{
    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfAllClasses = 0x00000004;

    private const uint SpdrpDeviceDesc = 0x00000000;
    private const uint SpdrpClass = 0x00000007;
    private const uint SpdrpFriendlyName = 0x0000000C;

    private const uint DnHasProblem = 0x00000400;

    /// <summary>一次完整体检。任何异常都在内部消化，不向调用方抛出。</summary>
    public static DriverAuditResult Read()
    {
        var errors = new List<string>();
        IReadOnlyList<ProblemDevice> problems = ReadProblemDevices(errors);
        IReadOnlyList<InstalledDriver> drivers = ReadInstalledDrivers(errors);

        return new DriverAuditResult(
            problems,
            drivers,
            errors.Count == 0 ? null : string.Join(" · ", errors));
    }

    // ── SetupAPI：有问题的设备节点 ──

    private static IReadOnlyList<ProblemDevice> ReadProblemDevices(List<string> errors)
    {
        IntPtr deviceInfoSet = IntPtr.Zero;
        try
        {
            deviceInfoSet = SetupDiGetClassDevs(
                IntPtr.Zero, null, IntPtr.Zero, DigcfPresent | DigcfAllClasses);

            if (deviceInfoSet == IntPtr.Zero || deviceInfoSet == new IntPtr(-1))
            {
                errors.Add($"SetupAPI 枚举失败（Win32={Marshal.GetLastWin32Error()}）");
                return Array.Empty<ProblemDevice>();
            }

            var devices = new List<ProblemDevice>();
            uint index = 0;

            while (true)
            {
                var info = new SpDeviceInfoData
                {
                    Size = (uint)Marshal.SizeOf<SpDeviceInfoData>()
                };

                if (!SetupDiEnumDeviceInfo(deviceInfoSet, index, ref info))
                {
                    break;
                }

                index++;

                if (CM_Get_DevNode_Status(
                        out uint status, out uint problem, info.DevInst, 0) != 0)
                {
                    continue;
                }

                if ((status & DnHasProblem) == 0 || problem == 0)
                {
                    continue;
                }

                string name = ReadStringProperty(deviceInfoSet, ref info, SpdrpFriendlyName);
                if (name.Length == 0)
                {
                    name = ReadStringProperty(deviceInfoSet, ref info, SpdrpDeviceDesc);
                }

                if (name.Length == 0)
                {
                    name = "未知设备";
                }

                string className = ReadStringProperty(deviceInfoSet, ref info, SpdrpClass);
                if (className.Length == 0)
                {
                    className = "未知类";
                }

                devices.Add(new ProblemDevice(
                    name, className, problem, DescribeProblem(problem)));
            }

            return devices
                .GroupBy(d => $"{d.DeviceName}|{d.ClassName}|{d.ProblemCode}",
                    StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(d => d.ProblemCode)
                .ThenBy(d => d.DeviceName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            errors.Add($"设备状态检查失败（{ex.GetType().Name}）");
            return Array.Empty<ProblemDevice>();
        }
        finally
        {
            if (deviceInfoSet != IntPtr.Zero && deviceInfoSet != new IntPtr(-1))
            {
                try
                {
                    SetupDiDestroyDeviceInfoList(deviceInfoSet);
                }
                catch
                {
                    // 释放失败不影响已取得的结果。
                }
            }
        }
    }

    private static string ReadStringProperty(
        IntPtr deviceInfoSet, ref SpDeviceInfoData info, uint property)
    {
        try
        {
            SetupDiGetDeviceRegistryProperty(
                deviceInfoSet, ref info, property, out _, null, 0, out uint required);

            if (required < 2 || required > 64 * 1024)
            {
                return string.Empty;
            }

            var buffer = new byte[required];
            if (!SetupDiGetDeviceRegistryProperty(
                    deviceInfoSet, ref info, property, out _,
                    buffer, (uint)buffer.Length, out _))
            {
                return string.Empty;
            }

            return Encoding.Unicode.GetString(buffer).TrimEnd('\0').Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// CfgMgr32 问题码 → 中文说明。与设备管理器里的 Code XX 对应，
    /// 未收录的码给出原始数字，绝不瞎猜。
    /// </summary>
    private static string DescribeProblem(uint code) => code switch
    {
        1 => "设备未配置（Code 1）",
        2 => "加载设备失败（Code 2）",
        3 => "系统内存不足（Code 3）",
        4 => "多功能设备配置无效（Code 4）",
        5 => "驱动程序加载失败（Code 5）",
        6 => "上一驱动未能卸载（Code 6）",
        7 => "没有有效的日志配置（Code 7）",
        10 => "设备无法启动（Code 10）",
        14 => "设备需要重启（Code 14）",
        18 => "需要重新安装驱动（Code 18）",
        19 => "注册表配置损坏（Code 19）",
        21 => "设备正在被移除（Code 21）",
        22 => "设备已被禁用（Code 22）",
        24 => "设备当前不存在（Code 24）",
        28 => "未安装驱动程序（Code 28）",
        31 => "驱动加载失败（Code 31）",
        32 => "设备驱动未提供（Code 32）",
        37 => "驱动入口初始化失败（Code 37）",
        39 => "驱动加载失败（Code 39）",
        43 => "设备报告问题，已被系统停止（Code 43）",
        44 => "设备已停止（Code 44）",
        45 => "设备当前未连接（Code 45）",
        48 => "驱动被系统阻止（Code 48）",
        52 => "驱动签名无法验证（Code 52）",
        _ => $"设备存在问题（码 {code}）"
    };

    // ── WMI：已安装驱动清单 ──

    private static IReadOnlyList<InstalledDriver> ReadInstalledDrivers(List<string> errors)
    {
        try
        {
            var scope = new ManagementScope(@"root\CIMV2");
            scope.Connect();

            using var searcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery(
                    "SELECT DeviceName, DeviceClass, DriverVersion, DriverDate, " +
                    "Manufacturer, InfName, DeviceID FROM Win32_PnPSignedDriver"));

            using ManagementObjectCollection results = searcher.Get();
            var drivers = new List<InstalledDriver>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    string name = ReadString(item, "DeviceName");
                    if (name.Length == 0)
                    {
                        continue;
                    }

                    string version = ReadString(item, "DriverVersion");
                    string deviceId = ReadString(item, "DeviceID");

                    // 同一设备可能被 WMI 重复暴露，按 DeviceID + 版本去重。
                    string key = $"{(deviceId.Length > 0 ? deviceId : name)}|{version}";
                    if (!seen.Add(key))
                    {
                        continue;
                    }

                    string deviceClass = ReadString(item, "DeviceClass");
                    if (deviceClass.Length == 0)
                    {
                        deviceClass = "其他";
                    }

                    drivers.Add(new InstalledDriver(
                        name,
                        deviceClass,
                        version.Length > 0 ? version : "--",
                        ReadDriverDate(item),
                        ReadString(item, "Manufacturer"),
                        ReadString(item, "InfName")));
                }
            }

            return drivers
                .OrderBy(d => d.DeviceClass, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(d => d.DeviceName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            errors.Add($"WMI 驱动列表读取失败（{ex.GetType().Name}）");
            return Array.Empty<InstalledDriver>();
        }
    }

    private static string ReadString(ManagementObject item, string property)
    {
        try
        {
            return (item[property] as string)?.Trim() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static DateTime? ReadDriverDate(ManagementObject item)
    {
        object? raw;
        try
        {
            raw = item["DriverDate"];
        }
        catch
        {
            return null;
        }

        if (raw is DateTime date)
        {
            return NormalizeDate(date);
        }

        if (raw is string text && text.Length > 0)
        {
            try
            {
                return NormalizeDate(ManagementDateTimeConverter.ToDateTime(text));
            }
            catch
            {
                // 某些机型返回非标准字符串，尝试按本地时间解析。
            }

            if (DateTime.TryParse(
                    text, CultureInfo.CurrentCulture, DateTimeStyles.None, out DateTime parsed))
            {
                return NormalizeDate(parsed);
            }
        }

        return null;
    }

    /// <summary>WMI 里的日期常带 0001 年哨兵值，按无效处理。</summary>
    private static DateTime? NormalizeDate(DateTime date)
    {
        if (date.Year is < 1980 or > 2100)
        {
            return null;
        }

        return date.Date;
    }

    // ── P/Invoke ──

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInfoData
    {
        public uint Size;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "SetupDiGetClassDevsW")]
    private static extern IntPtr SetupDiGetClassDevs(
        IntPtr classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet, uint memberIndex, ref SpDeviceInfoData deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "SetupDiGetDeviceRegistryPropertyW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceRegistryProperty(
        IntPtr deviceInfoSet,
        ref SpDeviceInfoData deviceInfoData,
        uint property,
        out uint propertyRegDataType,
        byte[]? propertyBuffer,
        uint propertyBufferSize,
        out uint requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("cfgmgr32.dll", SetLastError = true)]
    private static extern int CM_Get_DevNode_Status(
        out uint status, out uint problemNumber, uint devInst, uint flags);
}

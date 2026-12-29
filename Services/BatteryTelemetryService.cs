using System;
using System.Collections.Generic;
using System.Globalization;
using System.Management;

namespace MechControl.Services;

/// <summary>
/// 电池完整遥测。数据来自 root\WMI 的 ACPI 电池类：
/// BatteryStaticData / BatteryFullChargedCapacity / BatteryStatus / MSBatteryClass。
/// 任一字段读不到时返回 null，绝不猜测数值。
/// </summary>
public sealed record BatteryTelemetry(
    uint? DesignCapacityMWh,
    uint? FullChargeCapacityMWh,
    uint? CycleCount,
    double? HealthPercent,
    double? TemperatureC,
    double? VoltageV,
    double? ChargePowerW,
    double? DischargePowerW);

public static class BatteryTelemetryService
{
    /// <summary>读取一次完整电池遥测。WMI 不可用或字段缺失时对应值为 null。</summary>
    public static BatteryTelemetry Read()
    {
        Dictionary<string, object?> staticData = ReadClass("BatteryStaticData");
        Dictionary<string, object?> fullCharge = ReadClass("BatteryFullChargedCapacity");
        Dictionary<string, object?> status = ReadClass("BatteryStatus");
        Dictionary<string, object?> legacy = ReadClass("MSBatteryClass");
        Dictionary<string, object?> cycleData = staticData.ContainsKey("CycleCount")
            ? staticData
            : ReadClass("BatteryCycleCount");

        uint? design = ToCapacity(GetLong(staticData, "DesignedCapacity", "DesignCapacity"));
        uint? full = ToCapacity(GetLong(fullCharge, "FullChargedCapacity", "DesignedCapacity"));
        uint? cycles = ToCycles(GetLong(cycleData, "CycleCount"));
        double? health = null;
        if (design is > 0 && full is > 0)
        {
            double ratio = (double)full.Value / design.Value * 100.0;
            if (ratio is > 0 and < 200)
            {
                health = Math.Clamp(ratio, 0, 100);
            }
        }

        double? temperature =
            ToCelsius(GetLong(status, "Temperature")) ??
            ToCelsius(GetLong(ReadClass("BatteryTemperature"), "Temperature")) ??
            ToCelsius(GetLong(legacy, "Temperature"));

        double? voltage =
            ToVoltage(GetLong(status, "Voltage")) ??
            ToVoltage(GetLong(legacy, "Voltage"));

        double? charge = ToPower(GetLong(status, "ChargeRate"));
        double? discharge = ToPower(GetLong(status, "DischargeRate"));
        if (charge is null && discharge is null)
        {
            // MSBatteryClass.Rate 是带符号毫瓦，正为充电、负为放电。
            long? rate = GetLong(legacy, "Rate");
            if (rate is long raw)
            {
                long signed = unchecked((int)(uint)raw);
                if (signed > 0)
                {
                    charge = ToPower(signed);
                }
                else if (signed < 0)
                {
                    discharge = ToPower(-signed);
                }
            }
        }

        return new BatteryTelemetry(design, full, cycles, health, temperature, voltage, charge, discharge);
    }

    private static Dictionary<string, object?> ReadClass(string className)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var scope = new ManagementScope(@"root\WMI");
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(
                scope, new ObjectQuery($"SELECT * FROM {className}"));
            using ManagementObjectCollection results = searcher.Get();
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    foreach (PropertyData property in item.Properties)
                    {
                        values[property.Name] = property.Value;
                    }
                }

                break;
            }
        }
        catch
        {
            // 某些机型不暴露该类，或 WMI 权限不足；按字段缺失处理。
        }

        return values;
    }

    private static long? GetLong(Dictionary<string, object?> values, params string[] names)
    {
        foreach (string name in names)
        {
            if (values.TryGetValue(name, out object? raw) && raw is not null &&
                TryToLong(raw, out long value))
            {
                return value;
            }
        }

        return null;
    }

    private static bool TryToLong(object raw, out long value)
    {
        try
        {
            value = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
            return true;
        }
        catch
        {
            value = 0;
            return false;
        }
    }

    private static uint? ToCapacity(long? value)
    {
        if (value is not long v || v <= 0 || v > 1_000_000)
        {
            return null;
        }

        return (uint)v;
    }

    private static uint? ToCycles(long? value)
    {
        // 0 是多数固件“未实现”的哨兵值，不作为有效循环次数。
        if (value is not long v || v <= 0 || v > 20_000)
        {
            return null;
        }

        return (uint)v;
    }

    /// <summary>ACPI 温度单位是 0.1 K；也兼容直接返回摄氏度的机型。</summary>
    private static double? ToCelsius(long? value)
    {
        if (value is not long v || v <= 0)
        {
            return null;
        }

        double celsius = v > 500 ? v / 10.0 - 273.15 : v;
        return celsius is > -20 and < 120 ? celsius : null;
    }

    private static double? ToVoltage(long? value)
    {
        if (value is not long v || v <= 0)
        {
            return null;
        }

        double volts = v >= 1_000 ? v / 1000.0 : v;
        return volts is >= 5 and <= 30 ? volts : null;
    }

    /// <summary>ACPI 功率单位是毫瓦。</summary>
    private static double? ToPower(long? value)
    {
        if (value is not long v || v < 0)
        {
            return null;
        }

        double watts = v / 1000.0;
        return watts is >= 0 and <= 500 ? watts : null;
    }
}

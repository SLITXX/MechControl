using System;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MechControl.Services;

/// <summary>
/// NVIDIA 显卡功耗能力探测与 Dynamic Boost / cTGP 写入。
/// 行为对齐 OpenRevo：
///   - 用 nvidia-smi 读 default_limit / max_limit 判断 full-power 还是 wide cTGP；
///   - full-power 只写 DB_CTRL1 / TGP_OFFSET(0) / DB_FLAG1(0xFF) / DB_WATTS1；
///   - wide cTGP 写 DB_CTRL1 / TGP_OFFSET / DB_WATTS1，绝不写超级性能位；
///   - 20 系及更早、或探测失败时完全跳过，避免污染旧机型的风扇 PWM 寄存器。
/// </summary>
public static class GpuTuningService
{
    public sealed record Capabilities(
        bool Supported,
        bool IsFullPower,
        int BaseTgpWatts,
        int MaxDbWatts,
        int FloorWatts,
        int MaxOffsetWatts,
        int MaxTotalWatts,
        string Name);

    private static readonly object Gate = new();
    private static Capabilities? _cached;
    private static DateTime _cachedAt;

    public static Capabilities? GetCapabilities(bool refresh = false)
    {
        lock (Gate)
        {
            if (!refresh && _cached is not null &&
                (DateTime.UtcNow - _cachedAt).TotalMinutes < 10)
            {
                return _cached;
            }

            _cached = Probe();
            _cachedAt = DateTime.UtcNow;
            return _cached;
        }
    }

    /// <summary>
    /// 官方控制中心 OC OFF 时的 GPU 邮箱默认值（实测 X6AR55）：
    ///   办公       ctrl=0x00 ctgp=0x00 DB总=0xFF DB上限=0x19
    ///   均衡/狂暴  ctrl=0x00 ctgp=0x32 DB总=0xFF DB上限=0x19
    ///   自定义     ctrl=0x05 ctgp=0x32 DB总=0x00 DB上限=0x00
    /// 只写 1859–1862，不碰 NVAPI 频率偏移。
    /// </summary>
    public static bool ApplyForMode(EcService ec, int mode, int turboSubMode, out string log)
    {
        log = string.Empty;
        if (!ec.IsOpen)
        {
            log = "EC 未连接，GPU 功耗未写入";
            return false;
        }

        (byte ctrl, byte tgp, byte dbTotal, byte dbMax) = mode switch
        {
            0 => ((byte)0x00, (byte)0x00, (byte)0xFF, (byte)0x19),
            1 or 2 => ((byte)0x00, (byte)0x32, (byte)0xFF, (byte)0x19),
            _ => ((byte)0x05, (byte)0x32, (byte)0x00, (byte)0x00)
        };

        bool ok = ec.TryWrite(EcService.AddrDbCtrl1, ctrl, out _);
        ok &= ec.TryWrite(EcService.AddrTgpOffset, tgp, out _);
        ok &= ec.TryWrite(EcService.AddrDbFlag1, dbTotal, out _);
        ok &= ec.TryWrite(EcService.AddrDbWatts1, dbMax, out _);

        ec.TryRead(EcService.AddrDbCtrl1, out byte ctrlAfter, out _);
        ec.TryRead(EcService.AddrTgpOffset, out byte tgpAfter, out _);
        ec.TryRead(EcService.AddrDbFlag1, out byte dbTotalAfter, out _);
        ec.TryRead(EcService.AddrDbWatts1, out byte dbMaxAfter, out _);
        log = ok
            ? $"GPU 官方默认 ctrl=0x{ctrlAfter:X2} ctgp=0x{tgpAfter:X2} " +
              $"DB总=0x{dbTotalAfter:X2} DB上限=0x{dbMaxAfter:X2}"
            : "GPU 官方默认写入失败";
        return ok;
    }

    private static bool Apply(
        EcService ec, Capabilities caps, bool dbEnabled, int dbWatts, int offset, out string log)
    {
        log = string.Empty;
        if (!ec.IsOpen)
        {
            log = "EC 未连接，GPU 功耗未写入";
            return false;
        }

        int safeOffset = caps.IsFullPower
            ? 0
            : Math.Clamp(offset, 0, caps.MaxOffsetWatts);
        int safeWatts = dbEnabled
            ? Math.Clamp(dbWatts, 5, Math.Max(5, caps.MaxDbWatts))
            : 0;
        byte ctrl = (byte)(dbEnabled && safeWatts > 0 ? 0x07 : 0x05);

        // 驱动握手位必须是 0xFF，清成 0x00 会让 EC 认为驱动离线。
        if (ec.TryRead(EcService.AddrDbFlag1, out byte flag, out _) && flag != 0xFF)
        {
            ec.TryWrite(EcService.AddrDbFlag1, 0xFF, out _);
        }

        bool ok = true;
        ok &= ec.TryWrite(EcService.AddrDbCtrl1, ctrl, out _);
        ok &= ec.TryWrite(EcService.AddrTgpOffset, (byte)safeOffset, out _);
        ok &= ec.TryWrite(EcService.AddrDbWatts1, (byte)safeWatts, out _);

        // 部分 EC 固件会在写入后改写信箱字节（例如把 ctrl 加上其它状态位），
        // 以“写调用成功”为准，回读只记录到日志，不能因此把模式切换判失败。
        ec.TryRead(EcService.AddrDbCtrl1, out byte ctrlAfter, out _);
        ec.TryRead(EcService.AddrDbWatts1, out byte wattsAfter, out _);
        ec.TryRead(EcService.AddrTgpOffset, out byte offsetAfter, out _);

        string arch = caps.IsFullPower ? "full-power" : "wide-ctgp";
        log = ok
            ? $"GPU {arch} DB={(dbEnabled ? $"{safeWatts}W" : "off")} offset={safeOffset}W " +
              $"回读 ctrl=0x{ctrlAfter:X2} watts={wattsAfter} offset={offsetAfter} ({caps.Name})"
            : $"GPU {arch} 写入失败 ctrl=0x{ctrl:X2} watts={safeWatts}";
        return ok;
    }

    private static Capabilities? Probe()
    {
        try
        {
            var startInfo = new ProcessStartInfo("nvidia-smi")
            {
                Arguments =
                    "--query-gpu=name,power.default_limit,power.max_limit --format=csv,noheader,nounits",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);
            if (process.ExitCode != 0)
            {
                return null;
            }

            string[] parts = output.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length < 3 ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double defW) ||
                !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double maxW) ||
                defW <= 0 || maxW <= 0)
            {
                return null;
            }

            string name = parts[0];
            Match genMatch = Regex.Match(name, @"RTX\s*(\d{2})", RegexOptions.IgnoreCase);
            int generation = genMatch.Success && int.TryParse(genMatch.Groups[1].Value, out int gen)
                ? gen
                : 0;

            // Pascal / Turing / RTX 20 系与老模具：1859–1863 是风扇 PWM 表，不能碰。
            if (generation is > 0 and <= 20)
            {
                return new Capabilities(false, false, 0, 0, 0, 0, 0, name);
            }

            int def = (int)Math.Round(defW);
            int max = (int)Math.Round(maxW);
            int delta = max - def;
            int hardwareDbCap = max <= 115 ? 15 : 25;

            if (delta > 0 && delta <= 25)
            {
                return new Capabilities(
                    true, true, def, delta, def, 0, max, name);
            }

            if (delta == 0)
            {
                // 边界情况：default == max，按 full-power 处理，base 由总上限反推。
                int fixedDb = hardwareDbCap;
                int fixedBase = Math.Max(0, max - fixedDb);
                return new Capabilities(
                    true, true, fixedBase, fixedDb, fixedBase, 0, max, name);
            }

            // wide cTGP：default 是下限，max 是总上限。
            int db = Math.Min(hardwareDbCap, Math.Max(5, delta));
            int baseTgp = Math.Max(0, max - db);
            int floor = def;
            int maxOffset = Math.Max(0, baseTgp - floor);
            return new Capabilities(true, false, baseTgp, db, floor, maxOffset, max, name);
        }
        catch
        {
            return null;
        }
    }
}

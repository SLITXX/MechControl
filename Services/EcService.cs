using System;
using System.Runtime.InteropServices;

namespace MechControl.Services;

/// <summary>
/// 同方 / 机械革命 EC 访问层。
/// 通过 UWACPIDriver.sys 暴露的 \\.\ACPIDriver 设备做单字节读写。
/// 协议与地址表来自 OpenRevo（GPL-3.0）与 Uniwill Control Utility，已在 X6AR55 上实测。
/// </summary>
public sealed class EcService : IDisposable
{
    private const string DevicePath = @"\\.\ACPIDriver";
    private const uint IoctlEcRead = 0x9C40A488;
    private const uint IoctlEcWrite = 0x9C40A48C;
    private const uint GenericReadWrite = 0xC0000000;
    private const uint FileShareReadWrite = 3;
    private const uint OpenExisting = 3;

    private static readonly IntPtr InvalidHandle = new(-1);
    private readonly object _gate = new();
    private IntPtr _handle = InvalidHandle;
    private bool _disposed;

    /// <summary>充电上限成功写入后触发（后台线程），用于同步活动配置槽。</summary>
    public event Action<int>? ChargeLimitChanged;

    /// <summary>风扇强冷状态变化（任何入口写入成功后触发）。</summary>
    public event Action<bool>? FanBoostChanged;

    // ── 寄存器地址（来自 OpenRevo ec_registry.json）──
    public const ushort AddrProjectId = 1856;
    public const ushort AddrApOemByte = 1857;
    public const ushort AddrTriggerByte = 1895;
    public const ushort AddrStatusByte = 1896;
    public const ushort AddrFnLock = 1870;
    public const ushort AddrAcRecovery = 1830;
    public const ushort AddrCameraCutoff = 1831;
    public const ushort AddrTcc = 1926;
    public const ushort AddrCustomMode = 1798;
    public const ushort AddrTurboTrigger = 1115;
    public const ushort AddrPlatformRealId = 1987;
    public const ushort AddrSupportByte1 = 1893;
    public const ushort AddrSupportByte2 = 1894;
    public const ushort AddrMainFanRpmHigh = 1124;
    public const ushort AddrMainFanRpmLow = 1125;
    public const ushort AddrSecondFanRpmHigh = 1132;
    public const ushort AddrSecondFanRpmLow = 1131;
    public const ushort AddrMainFanLeftDuty = 1883;
    public const ushort AddrMainFanRightDuty = 1884;
    public const ushort AddrModeIndex = 1963;
    public const ushort AddrPowerStatus = 1996;
    public const ushort AddrBatteryProtMode = 1958;
    public const ushort AddrBatteryLimitUp = 1977;
    public const ushort AddrBatteryLimitDown = 2000;
    /// <summary>0x770：旧的平台覆盖位。固件门控要求 0x7C3 或 0x770 为 4/5，这里只负责清成 0xFF。</summary>
    public const ushort AddrBatteryPlatformOverride = 1904;
    /// <summary>0x742：EC 报告的电池门控状态，bit2 表示限充环路已激活（只读诊断）。</summary>
    public const ushort AddrBatteryGateStatus = 1858;
    public const ushort AddrFanBoostClamp = 1873;
    // GPU Dynamic Boost / cTGP 邮箱（OpenRevo 同款）。
    public const ushort AddrDbCtrl1 = 1859;
    public const ushort AddrTgpOffset = 1860;
    public const ushort AddrDbFlag1 = 1861;
    public const ushort AddrDbWatts1 = 1862;
    public const ushort AddrFanIsolated = 1989;
    public const ushort AddrFanRampRate = 1927;
    public const ushort AddrOfficePl1 = 1844;
    public const ushort AddrOfficePl2 = 1845;
    public const ushort AddrBalancePl1 = 1840;
    public const ushort AddrBalancePl2 = 1841;
    public const ushort AddrTurboPl1 = 1959;
    public const ushort AddrTurboPl2 = 1960;
    public const ushort AddrCustomPl1 = 1923;
    public const ushort AddrCustomPl2 = 1924;
    public const ushort AddrCustomPl4 = 1925;
    public const ushort AddrCustomTcc = 1926;
    public const ushort AddrRgbRed = 1897;      // 0x769 Logo R
    public const ushort AddrRgbGreen = 1898;    // 0x76A Logo G
    public const ushort AddrRgbBlue = 1899;     // 0x76B Logo B
    public const ushort AddrLogoOnOff = 1963;   // 0x7AB Logo 亮度/开关（旧代码误当模式索引）
    public const ushort AddrLogoCommit = 1932;  // 0x78C Logo 持久化提交
    public const ushort AddrLogoTrigger = 1895; // 0x767 Logo 触发
    public const ushort AddrFanCurveEnable = 1989; // 0x7C5 bit5 参与 Logo 颜色模式
    public const ushort AddrWaterCoolerFlag = 1991;

    /// <summary>
    /// 充电档位掩码。BATTERY_PROTECTION_MODE(0x7A6) 的 bit5:4 才是档位：
    /// 00 = 100 长效、01 = 80 均衡、10 = 60 工作站。其余位（触控板 bit3 等）必须保留。
    /// </summary>
    public const byte BatteryProtModeMask = 0x30;

    /// <summary>从保护模式字节解出充电上限。与 Linux uniwill-laptop / OpenRevo 一致。</summary>
    public static int ChargeLimitFromProtMode(byte value) => ((value & BatteryProtModeMask) >> 4) switch
    {
        1 => 80,
        2 => 60,
        _ => 100,
    };

    /// <summary>把充电上限映射成保护模式的 bit5:4。OpenRevo 阈值：>=95 满充、<=65 工作站、其余均衡。</summary>
    public static byte ProtModeForChargeLimit(int percent) => percent switch
    {
        >= 95 => 0x00,
        <= 65 => 0x20,
        _ => 0x10,
    };

    // ── 写入安全边界 ──
    /// <summary>风扇 duty 表合法上限（OpenRevo 自定义曲线最高按 200 缩放）。</summary>
    public const byte MaxFanDutyValue = 200;

    /// <summary>风扇升速档位范围，寄存器编码为 0x80 | （毫秒 / 100）。</summary>
    public const int MinFanRampDelayMs = 100;
    public const int MaxFanRampDelayMs = 12700;
    public const int DefaultFanRampDelayMs = 300;

    /// <summary>
    /// 允许写入的离散寄存器白名单。风扇表 3840–3935 为连续区间，单独放行。
    /// 1925 是 CustomPl4（ReapplyService 用 AddrCustomPl1 + 2 写入）。
    /// </summary>
    private static readonly System.Collections.Generic.HashSet<ushort> WriteAllowlist = new()
    {
        AddrProjectId,
        AddrApOemByte,
        AddrTriggerByte,
        AddrStatusByte,
        AddrFnLock,
        AddrAcRecovery,
        AddrCameraCutoff,
        AddrTcc,
        AddrCustomMode,
        AddrTurboTrigger,
        AddrPlatformRealId,
        AddrSupportByte1,
        AddrSupportByte2,
        AddrMainFanRpmHigh,
        AddrMainFanRpmLow,
        AddrSecondFanRpmHigh,
        AddrSecondFanRpmLow,
        AddrMainFanLeftDuty,
        AddrMainFanRightDuty,
        AddrModeIndex,
        AddrPowerStatus,
        AddrBatteryProtMode,
        AddrBatteryPlatformOverride,
        AddrDbCtrl1,
        AddrTgpOffset,
        AddrDbFlag1,
        AddrDbWatts1,
        AddrFanBoostClamp,
        AddrFanIsolated,
        AddrFanRampRate,
        AddrOfficePl1,
        AddrOfficePl2,
        AddrBalancePl1,
        AddrBalancePl2,
        AddrTurboPl1,
        AddrTurboPl2,
        AddrCustomPl1,
        AddrCustomPl2,
        1925, // AddrCustomPl4（无独立常量）
        AddrRgbRed,
        AddrRgbGreen,
        AddrRgbBlue,
        AddrLogoOnOff,
        AddrLogoCommit,
        AddrLogoTrigger,
        AddrFanCurveEnable,
        AddrWaterCoolerFlag,
        AddrFanTableLatch,
    };

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        IntPtr device, uint ioControlCode,
        ref uint inBuffer, uint inBufferSize,
        out uint outBuffer, uint outBufferSize,
        out uint bytesReturned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        IntPtr device, uint ioControlCode,
        [In] uint[] inBuffer, uint inBufferSize,
        out uint outBuffer, uint outBufferSize,
        out uint bytesReturned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    public bool IsOpen
    {
        get
        {
            lock (_gate)
            {
                return _handle != InvalidHandle && _handle != IntPtr.Zero;
            }
        }
    }

    /// <summary>打开 EC 设备。需要管理员权限。</summary>
    public bool TryOpen(out int win32Error)
    {
        lock (_gate)
        {
            if (IsOpen)
            {
                win32Error = 0;
                return true;
            }

            _handle = CreateFileW(DevicePath, GenericReadWrite, FileShareReadWrite,
                IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);

            if (_handle == InvalidHandle || _handle == IntPtr.Zero)
            {
                win32Error = Marshal.GetLastWin32Error();
                _handle = InvalidHandle;
                return false;
            }

            win32Error = 0;
            return true;
        }
    }

    /// <summary>读取一个 EC 寄存器。</summary>
    public bool TryRead(ushort address, out byte value, out int win32Error)
    {
        lock (_gate)
        {
            value = 0;
            win32Error = 0;
            if (!IsOpen)
            {
                win32Error = 6; // ERROR_INVALID_HANDLE
                return false;
            }

            uint input = address;
            bool ok = DeviceIoControl(_handle, IoctlEcRead,
                ref input, 4, out uint output, 4, out _, IntPtr.Zero);

            win32Error = ok ? 0 : Marshal.GetLastWin32Error();
            if (ok)
            {
                value = (byte)(output & 0xFF);
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// 写入一个 EC 寄存器。地址必须落在白名单或风扇表区间内，
    /// 且数值必须符合该寄存器的值域；任何越界都直接拒绝并返回 ERROR_INVALID_PARAMETER。
    /// </summary>
    public bool TryWrite(ushort address, byte value, out int win32Error)
    {
        lock (_gate)
        {
            win32Error = 0;
            if (!IsOpen)
            {
                win32Error = 6;
                return false;
            }

            if (!IsWriteAllowed(address) || !IsValueAllowed(address, value))
            {
                win32Error = 87; // ERROR_INVALID_PARAMETER
                return false;
            }

            uint[] input = { address, value };
            bool ok = DeviceIoControl(_handle, IoctlEcWrite,
                input, 8, out _, 4, out _, IntPtr.Zero);

            win32Error = ok ? 0 : Marshal.GetLastWin32Error();
            return ok;
        }
    }

    /// <summary>地址是否在可写白名单内：离散寄存器 + RamFan1p5 表区间 3840–3935。</summary>
    private static bool IsWriteAllowed(ushort address)
    {
        if (address >= AddrRamFanCpuUpBase && address <= AddrRamFanTableCtrl)
        {
            return true;
        }

        return WriteAllowlist.Contains(address);
    }

    /// <summary>按寄存器语义校验数值。非法值直接拒绝，不做静默截断。</summary>
    private static bool IsValueAllowed(ushort address, byte value)
    {
        // TABLE_CTRL 绝不能写 0，否则 EC 会判定控制器复位并把风扇锁到全速。
        if (address == AddrRamFanTableCtrl)
        {
            return value is > 0 and <= MaxFanDutyValue;
        }

        if (address is AddrRamFanGpuMax1 or AddrRamFanGpuMax2)
        {
            return value <= MaxFanDutyValue;
        }

        // 风扇 duty 表：CPU 16 档，GPU 只写前 13 档（3920–3932）。
        if (address >= AddrRamFanCpuDutyBase && address <= AddrRamFanCpuDutyBase + 15)
        {
            return value <= MaxFanDutyValue;
        }

        if (address >= AddrRamFanGpuDutyBase && address <= AddrRamFanGpuDutyBase + 12)
        {
            return value <= MaxFanDutyValue;
        }

        return address switch
        {
            // 0x7B9 / 0x7D0 是另一套 charge-limit 接口，本项目只读不写；
            // 它们不在写入白名单里，防止与固件档位策略混用。

            // 保护模式：bit5:4 是档位，其余位（触控板 bit3 等）保留。
            AddrBatteryProtMode => (value & BatteryProtModeMask) is 0x00 or 0x10 or 0x20,

            // 平台覆盖位只允许复位成 0xFF；旧的 4/5 会破坏 Fn 键。
            AddrBatteryPlatformOverride => value == 0xFF,

            // 平台 ID：4 = 启用限充门控，7 = 恢复。
            AddrPlatformRealId => value is 0x04 or 0x07,

            // TCC：bit7 使能 + 低 7 位偏移，offset 0–127 即全部合法编码。
            AddrTcc => true,

            // 升速：0x00 为官方瞬时档；其余必须是 0x80 | 步数（步数不能为 0）。
            AddrFanRampRate => value == 0x00 || ((value & 0x80) != 0 && (value & 0x7F) != 0),

            // GPU DB/cTGP 邮箱：官方默认用 0x00，打开用 0x07，关闭用 0x05；
            // 握手位必须保持 0xFF；DB 功率 0–35W；TGP offset 0–100W。
            AddrDbCtrl1 => value is 0x00 or 0x05 or 0x07,
            AddrDbFlag1 => value is 0x00 or 0xFF,
            AddrDbWatts1 => value <= 35,
            AddrTgpOffset => value <= 100,

            // Custom Mode 只有 0x40（退出）/ 0x41（进入）两种合法写值。
            AddrCustomMode => value is 0x40 or 0x41,

            AddrTurboTrigger => value <= 1,

            // Logo 持久化：RGB 按 0–60 缩放，0x7AB 是 25% 档一位有效编码。
            AddrRgbRed or AddrRgbGreen or AddrRgbBlue => value <= 60,
            AddrLogoOnOff => value is 0x01 or 0x21 or 0x41 or 0x61 or 0x81,
            AddrLogoCommit => value == 0x10,
            // 0x767 与性能模式 TRIGGER 共用，不能限制为只写 0；Logo 的 0 值本身合法。
            _ => true,
        };
    }

    // ── 组合读取 ──

    public int? ReadFanRpm(bool second)
    {
        ushort highAddr = second ? AddrSecondFanRpmHigh : AddrMainFanRpmHigh;
        ushort lowAddr = second ? AddrSecondFanRpmLow : AddrMainFanRpmLow;
        if (TryRead(highAddr, out byte high, out _) && TryRead(lowAddr, out byte low, out _))
        {
            return high * 256 + low;
        }

        return null;
    }

    public int? ReadProjectId() =>
        TryRead(AddrProjectId, out byte v, out _) ? v : null;

    public int? ReadModeIndex() =>
        TryRead(AddrModeIndex, out byte v, out _) ? v : null;

    public bool? IsPluggedIn()
    {
        if (TryRead(AddrPowerStatus, out byte v, out _))
        {
            return (v & 0x01) != 0;
        }

        return null;
    }

    /// <summary>
    /// 读取当前性能模式：0 办公、1 平衡、2 狂暴。
    /// TRIGGER_BYTE 与 TURBO_TRIGGER 写入后会被 EC 立即消费，读不回来，
    /// 所以用 MODE_INDEX 的 mode 位 + FAN_BOOST_CLAMP 的 Q-Key 底色组合判断：
    /// 狂暴 MODE=0x1x 且 clamp=0x10；办公 clamp 含 0xA0；平衡 clamp=0x00。
    /// </summary>
    public int? ReadPerformanceMode()
    {
        // FAN_CONTROL (0x751) 才是性能模式的权威 clamp：
        //   office = 0xA0, turbo = bit4 (0x10), balanced = 其余。
        // 0x7AB 在 X6AR55xY 上是 Logo 亮度寄存器（MyFanCCI Mode Index），
        // 旧实现拿它猜模式，会把 Logo 状态误判成狂暴。
        if (!TryRead(AddrFanBoostClamp, out byte clamp, out _))
        {
            return null;
        }

        if ((clamp & 0xA0) == 0xA0)
        {
            return 0;
        }

        if ((clamp & 0x10) != 0)
        {
            return 2;
        }

        return 1;
    }

    /// <summary>
    /// 切换性能模式：0 办公、1 均衡、2 狂暴。
    /// 顺序严格照 OpenRevo：APExist → 清白灯 → FAN_CLAMP → MODE_INDEX → TRIGGER →
    /// TURBO_TRIGGER → 交还 TCC → 退出 Custom → 风扇过渡 → 风扇表 → 同步官方 JSON。
    /// </summary>
    public bool ApplyPerformanceMode(int mode, out string log) =>
        ApplyPerformanceMode(mode, TurboSubModeService.Read(), out log);

    public bool ApplyPerformanceMode(int mode, int turboSubMode, out string log)
    {
        log = string.Empty;
        if (!IsOpen)
        {
            log = "EC 未连接";
            return false;
        }

        // 0 办公 / 1 均衡 / 2 狂暴 / 3 自定义（沿用旧行为按均衡链处理）。
        if (mode is < 0 or > 3)
        {
            log = $"非法性能模式 {mode}（仅支持 0–3）";
            return false;
        }

        var steps = new System.Text.StringBuilder();

        // 0. APExist
        if (TryRead(AddrApOemByte, out byte ap, out _) && (ap & 0x01) == 0)
        {
            TryWrite(AddrApOemByte, (byte)(ap | 0x01), out _);
        }

        // 1. 清除 Q-Key 白光覆盖位
        if (TryRead(AddrAcRecovery, out byte ac, out _))
        {
            TryWrite(AddrAcRecovery, (byte)(ac & 0x7F), out _);
        }

        if (TryRead(AddrCameraCutoff, out byte cam, out _))
        {
            TryWrite(AddrCameraCutoff, (byte)(cam & 0xBF), out _);
        }

        // 2. FAN_BOOST_CLAMP 必须在 MODE_INDEX 之前，保留强冷 bit6
        byte clampBase = mode switch
        {
            0 => 0xA0,
            2 => 0x10,
            _ => 0x00
        };

        if (TryRead(AddrFanBoostClamp, out byte clampCur, out _))
        {
            byte next = (byte)(clampBase | (clampCur & 0x40));
            TryWrite(AddrFanBoostClamp, next, out _);
            steps.Append($"FAN_CLAMP=0x{next:X2}; ");
        }

        // 3. MODE_INDEX(0x7AB) 与 Logo 共用：只写 mode 位 [4:1]，
        //    保留亮度位 [7:5] 和 Logo 支持位 bit0（照 OpenRevo set_ec_mode_index）。
        byte modeCode = mode is 2 or 3 ? (byte)0x10 : (byte)0x00;
        if (TryRead(AddrModeIndex, out byte modeCur, out _))
        {
            byte nextMode = (byte)((modeCur & 0xE0) | (modeCode & 0x1E) | 0x01);
            TryWrite(AddrModeIndex, nextMode, out _);
            steps.Append($"MODE_INDEX=0x{nextMode:X2}; ");
        }

        // 4. TRIGGER + 静音标志
        // 静音狂暴沿用办公的 0x08 静音位，但保留狂暴 clamp；高能狂暴使用普通位。
        bool quiet = mode == 0 || (mode == 2 && turboSubMode == TurboSubModeService.Silent);
        if (TryRead(AddrTriggerByte, out byte tr, out _))
        {
            TryWrite(AddrTriggerByte, (byte)((tr & 0x10) | (quiet ? 0x28 : 0x20)), out _);
        }

        TryWrite(AddrTurboTrigger, mode == 0 ? (byte)1 : (byte)0, out _);

        // 5. 非自定义模式交还出厂 TCC（清使能位，不覆盖 offset）。
        // 自定义模式或该挡位启用了功耗预设时保留用户 TCC。
        bool hasPreset = AppSettings.GetModePreset(mode).Enabled;
        if (mode != 3 && !hasPreset && TryRead(AddrTcc, out byte tcc, out _))
        {
            TryWrite(AddrTcc, (byte)(tcc & 0x7F), out _);
        }

        // 6. 退出 Custom 模式
        TryWrite(AddrCustomMode, 0x40, out _);

        // 官方自定义档默认 PL1/PL2/PL4 = 75/85/145；用户改过就保留，不覆盖。
        bool customDefaultsOk = true;
        string customDefaultsLog = string.Empty;
        if (mode == 3 && !hasPreset)
        {
            customDefaultsOk = EnsureCustomPowerDefaults(out customDefaultsLog);
        }

        // 7. 风扇过渡：官方默认 FanSwitchSpeed=300ms，所有挡位一致。
        //    模式切换/启动重放都会走到这里，必须把用户选择写回去，否则会被默认值覆盖。
        int? rampOverride = AppSettings.FanRampDelayMs;
        int rampMs = rampOverride ?? DefaultFanRampDelayMs;
        byte rampValue = EncodeFanRampDelay(rampMs);
        TryWrite(AddrFanRampRate, rampValue, out _);
        if (TryRead(AddrFanIsolated, out byte iso, out _))
        {
            TryWrite(AddrFanIsolated, (byte)(iso & 0x7F), out _);
        }

        // 8. 风扇表（强冷生效时不覆盖）
        bool boost = TryRead(AddrFanBoostClamp, out byte clampNow, out _) && (clampNow & 0x40) != 0;
        bool fanOk = true;
        string fanLog = string.Empty;
        if (!boost)
        {
            fanOk = ApplyFanTable(FanDefaults.ForMode(Math.Clamp(mode, 0, 2)), out fanLog);
        }

        // 9. 每挡用户功耗预设（启用时覆盖 EC 出厂 PL/TCC）
        bool presetOk = ApplyModePreset(mode, out string presetLog);
        steps.Append(presetOk ? $"预设ok; " : $"预设fail; ");

        // 10. GPU：官方默认 OC OFF，不按挡位写 cTGP / Dynamic Boost。
        bool gpuOk = GpuTuningService.ApplyForMode(this, mode, turboSubMode, out string gpuLog);
        steps.Append($"GPU={(gpuOk ? "ok" : "fail")}; ");

        // 11. 同步官方控制中心配置（官方 UI 读的是 JSON，不读 EC）
        OemSyncService.SyncOperatingMode(mode, out string syncLog);

        // 写入后必须回读 FAN_CONTROL，不能只凭“风扇表写成功”就认为模式生效。
        int? actual = ReadPerformanceMode();
        bool modeOk = actual == mode;

        steps.Append($"风扇表{(fanOk ? "ok" : "fail")}{(string.IsNullOrEmpty(fanLog) ? "" : ":" + fanLog)}; 回读={(actual?.ToString() ?? "null")}; {presetLog}; {customDefaultsLog}; {gpuLog}; {syncLog}");
        log = steps.ToString();
        return fanOk && modeOk && presetOk && gpuOk && customDefaultsOk;
    }

    /// <summary>
    /// 进入官方自定义档：FAN_CLAMP=0x00、MODE_INDEX 清除 turbo 位、全表风扇、
    /// 自定义默认/用户 PL，最后写 CUSTOM_MODE=0x41。与官方控制中心一致。
    /// </summary>
    public bool ApplyCustomMode(out string log)
    {
        log = string.Empty;
        if (!IsOpen)
        {
            log = "EC 未连接";
            return false;
        }

        var steps = new System.Text.StringBuilder();

        if (TryRead(AddrFanBoostClamp, out byte clamp, out _))
        {
            byte next = (byte)(clamp & 0x40);
            TryWrite(AddrFanBoostClamp, next, out _);
            steps.Append($"FAN_CLAMP=0x{next:X2}; ");
        }

        if (TryRead(AddrModeIndex, out byte modeIndex, out _))
        {
            byte next = (byte)((modeIndex & 0xE0) | 0x01);
            TryWrite(AddrModeIndex, next, out _);
            steps.Append($"MODE_INDEX=0x{next:X2}; ");
        }

        if (TryRead(AddrTriggerByte, out byte trigger, out _))
        {
            TryWrite(AddrTriggerByte, (byte)((trigger & 0x10) | 0x20), out _);
        }

        TryWrite(AddrTurboTrigger, 0, out _);

        int rampMs = AppSettings.FanRampDelayMs ?? DefaultFanRampDelayMs;
        TryWrite(AddrFanRampRate, EncodeFanRampDelay(rampMs), out _);

        bool boost = TryRead(AddrFanBoostClamp, out byte clampNow, out _) && (clampNow & 0x40) != 0;
        bool fanOk = true;
        string fanLog = string.Empty;
        if (!boost)
        {
            fanOk = ApplyFanTable(FanDefaults.ForMode(2), out fanLog);
        }

        bool defaultsOk = EnsureCustomPowerDefaults(out string defaultsLog);
        bool gpuOk = GpuTuningService.ApplyForMode(this, 3, TurboSubModeService.Read(), out string gpuLog);
        bool entered = TryWrite(AddrCustomMode, 0x41, out int customError);
        OemSyncService.SyncOperatingMode(3, out string syncLog);

        steps.Append($"风扇表{(fanOk ? "ok" : "fail")}{(string.IsNullOrEmpty(fanLog) ? "" : ":" + fanLog)}; ");
        if (!string.IsNullOrEmpty(defaultsLog))
        {
            steps.Append(defaultsLog + "; ");
        }

        steps.Append($"{gpuLog}; CUSTOM_MODE={(entered ? "ok" : $"fail({customError})")}; {syncLog}");
        log = steps.ToString();
        return fanOk && defaultsOk && gpuOk && entered;
    }

    /// <summary>读取某模式的工厂功耗墙（瓦）。</summary>
    public (int Pl1, int Pl2, int Pl4)? ReadPowerLimits(int mode)
    {
        (ushort pl1Addr, ushort pl2Addr, ushort pl4Addr) = mode switch
        {
            0 => (AddrOfficePl1, AddrOfficePl2, (ushort)1846),
            1 => (AddrBalancePl1, AddrBalancePl2, (ushort)1842),
            2 => (AddrTurboPl1, AddrTurboPl2, (ushort)1961),
            _ => (AddrCustomPl1, AddrCustomPl2, (ushort)1925)
        };

        if (!TryRead(pl1Addr, out byte pl1, out _) ||
            !TryRead(pl2Addr, out byte pl2, out _) ||
            !TryRead(pl4Addr, out byte pl4, out _))
        {
            return null;
        }

        return (pl1, pl2, pl4);
    }

    // ── 风扇曲线表（RamFan1p5）──
    public const ushort AddrRamFanCpuUpBase = 3840;
    public const ushort AddrRamFanCpuDownBase = 3856;
    public const ushort AddrRamFanCpuDutyBase = 3872;
    public const ushort AddrRamFanGpuUpBase = 3888;
    public const ushort AddrRamFanGpuDownBase = 3904;
    public const ushort AddrRamFanGpuDutyBase = 3920;
    public const ushort AddrRamFanGpuMax1 = 3933;
    public const ushort AddrRamFanGpuMax2 = 3934;
    public const ushort AddrRamFanTableCtrl = 3935;
    public const ushort AddrFanTableLatch = 1990;

    public sealed class FanTable
    {
        public byte[] CpuUp { get; } = new byte[16];
        public byte[] CpuDown { get; } = new byte[16];
        public byte[] CpuDuty { get; } = new byte[16];
        public byte[] GpuUp { get; } = new byte[16];
        public byte[] GpuDown { get; } = new byte[16];
        public byte[] GpuDuty { get; } = new byte[16];
    }

    /// <summary>读取 16 点风扇曲线表。</summary>
    public FanTable? ReadFanTable()
    {
        var table = new FanTable();

        if (!ReadBlock(AddrRamFanCpuUpBase, table.CpuUp) ||
            !ReadBlock(AddrRamFanCpuDownBase, table.CpuDown) ||
            !ReadBlock(AddrRamFanCpuDutyBase, table.CpuDuty) ||
            !ReadBlock(AddrRamFanGpuUpBase, table.GpuUp) ||
            !ReadBlock(AddrRamFanGpuDownBase, table.GpuDown) ||
            !ReadBlock(AddrRamFanGpuDutyBase, table.GpuDuty))
        {
            return null;
        }

        return table;
    }

    private bool ReadBlock(ushort baseAddress, byte[] target)
    {
        for (int i = 0; i < target.Length; i++)
        {
            if (!TryRead((ushort)(baseAddress + i), out target[i], out _))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsDutyTableValid(byte[] duty)
    {
        for (int i = 0; i < duty.Length; i++)
        {
            if (duty[i] > MaxFanDutyValue)
            {
                return false;
            }
        }

        return true;
    }

    private bool WriteBlock(ushort baseAddress, byte[] values, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (!TryWrite((ushort)(baseAddress + i), values[i], out _))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 写入风扇曲线并提交。严格照抄 OpenRevo 的写入顺序：
    /// 温度阈值必须全写（否则 EC 会把任何温度判成第 15 档导致全速锁死），
    /// Step 0 的 duty 必须为 0，TABLE_CTRL 绝不能写 0。
    /// </summary>
    public bool ApplyFanTable(FanTable table, out string log)
    {
        log = string.Empty;
        if (!IsOpen)
        {
            log = "EC 未连接";
            return false;
        }

        if (!IsDutyTableValid(table.CpuDuty) || !IsDutyTableValid(table.GpuDuty))
        {
            log = $"风扇 duty 必须在 0–{MaxFanDutyValue} 之间，已拒绝写入";
            return false;
        }

        // A. 预 latch 脉冲。
        TryWrite(AddrFanTableLatch, 0x00, out _);

        // B. APExist + AP Active。
        if (TryRead(AddrApOemByte, out byte ap, out _))
        {
            TryWrite(AddrApOemByte, (byte)(ap | 0x81), out _);
        }

        // C. 写入全部表项。
        table.CpuDuty[0] = 0;
        table.GpuDuty[0] = 0;

        bool ok = WriteBlock(AddrRamFanCpuUpBase, table.CpuUp, 16)
               && WriteBlock(AddrRamFanCpuDownBase, table.CpuDown, 16)
               && WriteBlock(AddrRamFanCpuDutyBase, table.CpuDuty, 16)
               && WriteBlock(AddrRamFanGpuUpBase, table.GpuUp, 16)
               && WriteBlock(AddrRamFanGpuDownBase, table.GpuDown, 16)
               && WriteBlock(AddrRamFanGpuDutyBase, table.GpuDuty, 13);

        if (!ok)
        {
            log = "写入曲线表失败，已中止（未提交 latch）";
            return false;
        }

        // D. 同步 GPU 最大阈值与控制字节。TABLE_CTRL 绝不能是 0。
        byte maxGpu = table.GpuDuty[15];
        byte ctrl = maxGpu > 0 ? Math.Max(maxGpu, (byte)0xA0) : (byte)0xA0;
        TryWrite(AddrRamFanGpuMax1, maxGpu, out _);
        TryWrite(AddrRamFanGpuMax2, maxGpu, out _);
        TryWrite(AddrRamFanTableCtrl, ctrl, out _);

        // E. 提交 latch。
        bool latched = TryWrite(AddrFanTableLatch, 0x04, out int latchErr);

        // F. TRIGGER_BYTE 复位（保留 USB 充电位）。
        if (TryRead(AddrTriggerByte, out byte trigger, out _))
        {
            TryWrite(AddrTriggerByte, (byte)((trigger & 0x10) | 0x20), out _);
        }

        // 回读实际生效值：部分 EC 固件会把 duty 夹到 180，界面读到的就是夹后的值。
        FanTable? verify = ReadFanTable();
        string readback = verify is null
            ? "回读失败"
            : $"回读 CPU[{10}]={verify.CpuDuty[10]} GPU[{10}]={verify.GpuDuty[10]} CTRL=0x{(verify.GpuDuty[15]):X2}";

        log = latched
            ? $"曲线已提交 · GPU 最大 duty {maxGpu} · CTRL 0x{ctrl:X2} · {readback}"
            : $"latch 提交失败({latchErr})";

        return latched;
    }

    /// <summary>
    /// 设置充电上限，走官方控制中心同一条路径：
    /// 1. 低于 95 时写 0x7C3(平台 ID)=4，启用固件限充环路；满充时恢复 0x7；
    /// 2. 0x770 统一复位为 0xFF，清掉会破坏 Fn 键的旧残留；
    /// 3. 只写保护模式 bit5:4（00=100 / 01=80 / 10=60），其余位保留。
    ///
    /// 不写 0x7B9 / 0x7D0：官方 CCU 和 Linux 内核的 charge-modes 接口都只写 0x7A6，
    /// 阈值与 40–60 回差由固件档位自己管理。0x7B9 是另一套 charge-limit 接口，
    /// 内核文档明确警告部分机型实现不正确，混写反而可能改变官方回差。
    /// percent: 100 长效 / 80 平衡 / 60 工作站（也接受其他 50–100）。
    /// </summary>
    public bool SetChargeLimit(int percent, out string log)
    {
        log = string.Empty;
        if (!IsOpen)
        {
            log = "EC 未连接";
            return false;
        }

        if (percent is < 50 or > 100)
        {
            log = $"充电上限 {percent} 超出 50–100，已拒绝写入";
            return false;
        }

        byte limit = (byte)percent;
        bool restoring = limit >= 95;

        // 1. 平台门控：只有 0x7C3 = 4 时固件才会启用限充环路。
        //    OpenRevo 的 Platform4 Gate：低于 95 写 4，满充时恢复 7。
        //    0x770 的 4/5 是旧版本残留，会破坏 Fn 键，统一清成 0xFF。
        int eg = 0, eo = 0, e3 = 0;
        bool gateOk = true;
        if (restoring)
        {
            if (TryRead(AddrPlatformRealId, out byte platform, out _) && platform is 0x04 or 0x05)
            {
                gateOk = TryWrite(AddrPlatformRealId, 0x07, out eg);
            }
        }
        else
        {
            gateOk = TryWrite(AddrPlatformRealId, 0x04, out eg);
        }

        bool overrideOk = TryWrite(AddrBatteryPlatformOverride, 0xFF, out eo);

        // 2. 档位只改 bit5:4，保留触控板位和其他未知位。
        byte next = 0;
        bool verifyFailed = false;
        bool modeOk = TryRead(AddrBatteryProtMode, out byte current, out _);
        if (modeOk)
        {
            next = (byte)((current & ~BatteryProtModeMask) | ProtModeForChargeLimit(percent));
            modeOk = TryWrite(AddrBatteryProtMode, next, out e3);

            // 固件在开机/插拔电瞬间可能短暂拒绝写入：回读 bit5:4，不一致再补写一次。
            if (modeOk && !ProtModeMatches(next))
            {
                verifyFailed = true;
                modeOk = TryWrite(AddrBatteryProtMode, next, out e3) && ProtModeMatches(next);
                verifyFailed = !modeOk;
            }
        }

        bool ok = gateOk && overrideOk && modeOk;
        log = ok
            ? $"充电上限 {limit}，档位 0x{next:X2}，门控 {(restoring ? "0x7" : "0x4")}，固件按官方区间管理，下次充电生效"
            : $"写入失败 gate({eg}) override({eo}) mode({e3}){(verifyFailed ? " 回读不一致" : "")}";

        bool ProtModeMatches(byte expected) =>
            TryRead(AddrBatteryProtMode, out byte check, out _) &&
            (check & BatteryProtModeMask) == (expected & BatteryProtModeMask);

        if (ok)
        {
            // 配置槽持久化失败不能影响硬件写入结果。
            try
            {
                ChargeLimitChanged?.Invoke(percent);
            }
            catch
            {
            }
        }

        return ok;
    }

    /// <summary>
    /// 限充守护：检查平台门控 0x7C3 是否仍为 4（限充环路开启）。
    /// 被固件或官方服务重置时补写门控、0x770 复位值和保护模式档位。
    /// 只写门控与 0x7A6，不写 0x7B9/0x7D0。
    /// </summary>
    public bool EnsureChargeGate(out string log)
    {
        log = string.Empty;
        if (!IsOpen)
        {
            log = "EC 未连接";
            return false;
        }

        int limit = AppSettings.BatteryLimit;
        if (!AppSettings.BatteryLimitGuard || limit >= 95)
        {
            return true;
        }

        if (!TryRead(AddrPlatformRealId, out byte platform, out int readError))
        {
            log = $"读取平台门控失败 {readError}";
            return false;
        }

        if (platform == 0x04)
        {
            return true;
        }

        bool gateOk = TryWrite(AddrPlatformRealId, 0x04, out int gateError);
        bool overrideOk = TryWrite(AddrBatteryPlatformOverride, 0xFF, out int overrideError);

        int modeError = 0;
        bool modeOk = TryRead(AddrBatteryProtMode, out byte current, out _);
        if (modeOk)
        {
            byte next = (byte)((current & ~BatteryProtModeMask) | ProtModeForChargeLimit(limit));
            modeOk = TryWrite(AddrBatteryProtMode, next, out modeError);
        }

        bool ok = gateOk && overrideOk && modeOk;
        log = ok
            ? $"门控原值 0x{platform:X2}，已补写为 4（上限 {limit}）"
            : $"门控补写失败 gate({gateError}) override({overrideError}) mode({modeError})";
        return ok;
    }

    /// <summary>
    /// 官方自定义档默认值：PL1=75W、PL2=85W、PL4=145W。
    /// 只有寄存器为空或明显无效时才补写，用户已经改过的值保持不动。
    /// </summary>
    public bool EnsureCustomPowerDefaults(out string log)
    {
        log = string.Empty;
        if (!TryRead(AddrCustomPl1, out byte pl1, out _) ||
            !TryRead(AddrCustomPl2, out byte pl2, out _) ||
            !TryRead(AddrCustomPl4, out byte pl4, out _))
        {
            log = "自定义默认值读取失败";
            return false;
        }

        bool invalid = pl1 < 25 || pl2 < 25 || pl4 < 45 ||
                       pl1 > pl2 || pl4 < pl2 + 20;
        if (!invalid)
        {
            return true;
        }

        bool ok1 = TryWrite(AddrCustomPl1, 75, out int e1);
        bool ok2 = TryWrite(AddrCustomPl2, 85, out int e2);
        bool ok3 = TryWrite(AddrCustomPl4, 145, out int e3);
        bool ok = ok1 && ok2 && ok3;
        log = ok
            ? "自定义默认 PL1=75 PL2=85 PL4=145"
            : $"自定义默认写入失败 PL1({e1}) PL2({e2}) PL4({e3})";
        return ok;
    }

    /// <summary>应用每挡用户功耗预设；未启用时直接返回成功，不覆盖 EC 出厂表。</summary>
    private bool ApplyModePreset(int mode, out string log)
    {
        log = string.Empty;
        AppSettings.ModePowerPreset preset = AppSettings.GetModePreset(mode);
        if (!preset.Enabled)
        {
            return true;
        }

        int pl1 = Math.Clamp(preset.Pl1, 25, 240);
        int pl2 = Math.Clamp(Math.Max(preset.Pl2, pl1), 25, 250);
        int pl4 = Math.Clamp(Math.Max(preset.Pl4, pl2 + 20), 45, 250);
        int tcc = Math.Clamp(preset.TccOffset, 0, 30);

        bool ok = WriteCustomPowerLimits(
            (byte)pl1, (byte)pl2, (byte)pl4, (byte)tcc, out string detail);
        log = ok ? $"预设 PL1={pl1} PL2={pl2} PL4={pl4} TCC={tcc}" : "预设写入失败";
        return ok;
    }

    /// <summary>写入自定义功耗墙（PL1/PL2，单位瓦）。不切换模式，需再切到自定义模式生效。</summary>
    public bool WriteCustomPowerLimits(byte pl1, byte pl2, out string log)
    {
        log = string.Empty;
        if (!IsOpen)
        {
            log = "EC 未连接";
            return false;
        }

        bool ok1 = TryWrite(AddrCustomPl1, pl1, out int e1);
        bool ok2 = TryWrite(AddrCustomPl2, pl2, out int e2);

        log = ok1 && ok2
            ? $"自定义功耗墙 PL1={pl1}W / PL2={pl2}W"
            : $"写入失败 PL1({e1}) PL2({e2})";

        return ok1 && ok2;
    }

    /// <summary>
    /// 完整自定义功耗墙：PL1 / PL2 / PL4 / TCC，对应 OpenRevo 的 custom_profile。
    /// 写入前需已读取过 EC，值域 45–200W，TCC 0–30。
    /// </summary>
    public bool WriteCustomPowerLimits(byte pl1, byte pl2, byte pl4, byte tcc, out string log)
    {
        log = string.Empty;
        if (!IsOpen)
        {
            log = "EC 未连接";
            return false;
        }

        bool ok1 = TryWrite(AddrCustomPl1, pl1, out int e1);
        bool ok2 = TryWrite(AddrCustomPl2, pl2, out int e2);
        bool ok3 = TryWrite(AddrCustomPl4, pl4, out int e3);

        // Intel TCC 编码：bit7 = 使能，低 7 位 = 相对 TjMax 的 offset。
        // 之前直接写 offset（bit7=0）会被固件当成“未启用”，随后 ApplyPerformanceMode
        // 又清了一次 bit7，所以自定义 TCC 实际从未生效。
        byte tccRaw = (byte)(0x80 | (tcc & 0x7F));
        bool ok4 = TryWrite(AddrTcc, tccRaw, out int e4);
        bool verified = TryRead(AddrTcc, out byte tccAfter, out _) && tccAfter == tccRaw;

        bool ok = ok1 && ok2 && ok3 && ok4 && verified;
        log = ok
            ? $"自定义功耗墙 PL1={pl1}W / PL2={pl2}W / PL4={pl4}W / TCC=offset {tcc}°C (0x{tccRaw:X2})"
            : $"写入失败 PL1({e1}) PL2({e2}) PL4({e3}) TCC({e4}) 回读0x{tccAfter:X2}";
        return ok;
    }

    /// <summary>
    /// Win 键锁。EC 只在 TRIGGER_BYTE bit0 出现 0→1 边沿时翻转状态，
    /// 所以必须先清位、再置位；只写 0 不会解锁。
    /// </summary>
    public bool SetWinKeyLock(bool locked, out string log)
    {
        log = string.Empty;
        if (!IsOpen)
        {
            log = "EC 未连接";
            return false;
        }

        bool? current = IsWinKeyLocked();
        if (current == locked)
        {
            log = locked ? "Win 键已是锁定状态" : "Win 键已是解锁状态";
            return true;
        }

        if (!TryRead(AddrTriggerByte, out byte trigger, out _))
        {
            log = "读取 TRIGGER_BYTE 失败";
            return false;
        }

        byte cleared = (byte)(trigger & ~0x01);
        TryWrite(AddrTriggerByte, cleared, out _);
        System.Threading.Thread.Sleep(30);

        if (!TryWrite(AddrTriggerByte, (byte)(cleared | 0x01), out int error))
        {
            log = $"触发失败({error})";
            return false;
        }

        System.Threading.Thread.Sleep(40);

        bool? after = IsWinKeyLocked();
        bool ok = after == locked;
        log = ok
            ? (locked ? "Win 键已锁定" : "Win 键已解锁")
            : $"状态未变化（当前 {(after == true ? "锁定" : "解锁")}）";
        return ok;
    }

    public bool? IsWinKeyLocked()
    {
        if (TryRead(AddrStatusByte, out byte status, out _))
        {
            return (status & 0x01) != 0;
        }

        return null;
    }

    /// <summary>Fn 锁：ADDR_FN_LOCK 的 bit4（0x10），读改写保留其他位。</summary>
    public bool SetFnLock(bool locked, out string log)
    {
        log = string.Empty;
        if (!IsOpen)
        {
            log = "EC 未连接";
            return false;
        }

        if (!TryRead(AddrFnLock, out byte current, out _))
        {
            log = "读取 FN_LOCK 失败";
            return false;
        }

        byte next = locked
            ? (byte)(current | 0x10)
            : (byte)(current & ~0x10);

        if (!TryWrite(AddrFnLock, next, out int error))
        {
            log = $"写入失败({error})";
            return false;
        }

        bool? after = null;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            System.Threading.Thread.Sleep(60);
            after = IsFnLocked();
            if (after == locked)
            {
                break;
            }
        }

        log = after == locked
            ? (locked ? "Fn 锁已开启" : "Fn 锁已关闭")
            : $"状态未变化（当前 0x{(after == true ? 0x10 : 0x00):X2}，部分机型需重启）";
        return after == locked;
    }

    public bool? IsFnLocked()
    {
        if (TryRead(AddrFnLock, out byte value, out _))
        {
            return (value & 0x10) != 0;
        }

        return null;
    }

    /// <summary>读取风扇强冷状态（FAN_BOOST_CLAMP bit6）。</summary>
    public bool? IsFanBoostOn()
    {
        if (TryRead(AddrFanBoostClamp, out byte value, out _))
        {
            return (value & 0x40) != 0;
        }

        return null;
    }

    /// <summary>
    /// 读取风扇升速档位（毫秒/步）。0 表示官方“瞬时”编码，
    /// null 表示读取失败或寄存器值不符合 0x80|步数 编码。
    /// </summary>
    public int? ReadFanRampDelayMs()
    {
        if (!TryRead(AddrFanRampRate, out byte value, out _))
        {
            return null;
        }

        if (value == 0x00)
        {
            return 0;
        }

        return (value & 0x80) != 0 ? (value & 0x7F) * 100 : null;
    }

    /// <summary>风扇升速编码：0 或 &lt;100ms 为瞬时 0x00，其余 0x80 | (毫秒/100)。</summary>
    public static byte EncodeFanRampDelay(int milliseconds)
    {
        if (milliseconds < MinFanRampDelayMs)
        {
            return 0x00;
        }

        int steps = Math.Clamp((milliseconds + 50) / 100, 1, 127);
        return (byte)(0x80 | steps);
    }

    /// <summary>
    /// 写入风扇升速档位并回读确认。编码来自 OpenRevo：0x80 | (毫秒 / 100)。
    /// 100–12700 ms 之外的值为非法值，直接拒绝。
    /// </summary>
    public bool SetFanRampDelayMs(int milliseconds, out string log)
    {
        log = string.Empty;
        if (!IsOpen)
        {
            log = "EC 未连接";
            return false;
        }

        if (milliseconds is < MinFanRampDelayMs or > MaxFanRampDelayMs)
        {
            log = $"风扇升速 {milliseconds} ms 超出 {MinFanRampDelayMs}–{MaxFanRampDelayMs}";
            return false;
        }

        byte value = EncodeFanRampDelay(milliseconds);
        if (!TryWrite(AddrFanRampRate, value, out int error))
        {
            log = $"写入升速失败({error})";
            return false;
        }

        if (!TryRead(AddrFanRampRate, out byte readback, out _) || readback != value)
        {
            log = "升速写入后回读不一致";
            return false;
        }

        log = $"风扇升速 {(value & 0x7F) * 100} ms/步";
        return true;
    }

    /// <summary>风扇强冷开关（FAN_BOOST_CLAMP bit6）。</summary>
    public bool SetFanBoost(bool enabled, out string log)
    {
        log = string.Empty;
        if (!IsOpen)
        {
            log = "EC 未连接";
            return false;
        }

        if (!TryRead(AddrFanBoostClamp, out byte current, out _))
        {
            log = "读取 FAN_BOOST_CLAMP 失败";
            return false;
        }

        byte next = enabled
            ? (byte)(current | 0x40)
            : (byte)(current & ~0x40);

        if (!TryWrite(AddrFanBoostClamp, next, out int err))
        {
            log = $"写入失败({err})";
            return false;
        }

        log = $"FAN_BOOST_CLAMP 0x{current:X2}->0x{next:X2}";

        try
        {
            FanBoostChanged?.Invoke(enabled);
        }
        catch
        {
        }

        return true;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (IsOpen)
            {
                CloseHandle(_handle);
            }

            _handle = InvalidHandle;
            _disposed = true;
        }
    }
}

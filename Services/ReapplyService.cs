using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace MechControl.Services;

/// <summary>
/// 开机、唤醒、解锁后把活动配置槽重新写回 EC：
/// 性能模式（含自定义功耗墙）、风扇曲线、风扇强冷、充电上限、Windows 电源模式。
/// 不直接持有窗口或页面引用，只依赖注入的 EcService 与 ProfileStore。
/// 所有失败写入 %LOCALAPPDATA%\MechControl\reapply.log。
/// </summary>
public sealed class ReapplyService : IDisposable
{
    private static readonly string LogFolder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MechControl");

    private static readonly string LogPath = Path.Combine(LogFolder, "reapply.log");

    /// <summary>事件触发去抖窗口，避免 Resume 与 StatusChange 连续触发两次重放。</summary>
    private static readonly TimeSpan DebounceWindow = TimeSpan.FromSeconds(1.5);

    private readonly EcService _ec;
    private readonly ProfileStore _store;
    private readonly object _gate = new();
    private readonly object _logGate = new();
    private readonly SemaphoreSlim _runGate = new(1, 1);

    private Action<string>? _log;
    private bool _started;
    private bool _eventsAttached;
    private DateTime _lastReapplyUtc = DateTime.MinValue;

    public ReapplyService(EcService ec, ProfileStore store)
    {
        _ec = ec ?? throw new ArgumentNullException(nameof(ec));
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>
    /// 开始监听电源与会话事件。默认会立即重放一次，覆盖“开机/程序启动后”。
    /// 重复调用只会更新日志回调。
    /// </summary>
    public void Start(Action<string>? log = null, bool reapplyOnStart = true)
    {
        bool first;
        lock (_gate)
        {
            _log = log;
            first = !_started;
            _started = true;
        }

        if (first)
        {
            try
            {
                // 桌面运行时自带 Microsoft.Win32.SystemEvents；不可用时退化为仅手动重放。
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
                SystemEvents.SessionSwitch += OnSessionSwitch;
                _eventsAttached = true;
                LogInfo("自动重放已启动：监听唤醒、电源状态变化与解锁");
            }
            catch (Exception ex)
            {
                _eventsAttached = false;
                LogInfo($"SystemEvents 不可用，自动重放仅保留手动调用：{ex.Message}");
            }
        }

        if (first && reapplyOnStart)
        {
            ReapplyNow();
        }
    }

    /// <summary>停止监听并释放事件订阅。已排队的重放仍会完成。</summary>
    public void Stop()
    {
        bool attached;
        lock (_gate)
        {
            if (!_started)
            {
                return;
            }

            _started = false;
            attached = _eventsAttached;
            _eventsAttached = false;
        }

        if (attached)
        {
            try
            {
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                SystemEvents.SessionSwitch -= OnSessionSwitch;
            }
            catch
            {
                // 退出阶段系统事件可能已不可用，忽略。
            }
        }

        LogInfo("自动重放已停止");
    }

    /// <summary>立即重放活动配置槽。始终执行，不受去抖影响。</summary>
    public void ReapplyNow() => RequestReapply("手动重放", force: true);

    /// <summary>供其他服务（如限充守护）复用同一个 reapply.log。</summary>
    public void LogMessage(string message) => LogInfo(message);

    /// <summary>
    /// 开机后延迟重放一次：等 EC 和系统服务稳定，避免和固件初始化抢写。
    /// </summary>
    public void ReapplyAfter(TimeSpan delay)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay).ConfigureAwait(false);
            }
            catch
            {
            }

            RequestReapply("开机重放", force: true);
        });
    }

    /// <summary>
    /// 供自动化规则使用的去抖入口：与事件重放共享 1.5 秒窗口，
    /// 避免 ReapplyService 自身的唤醒监听与自动化规则重复写 EC。
    /// </summary>
    internal void RequestReplay() => RequestReapply("自动化重放", force: false);

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode is PowerModes.Resume or PowerModes.StatusChange)
        {
            RequestReapply($"电源事件 {e.Mode}", force: false);
        }
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            RequestReapply("会话解锁", force: false);
        }
    }

    private void RequestReapply(string reason, bool force)
    {
        if (!_ec.IsOpen)
        {
            LogInfo($"{reason}：EC 未连接，跳过重放");
            return;
        }

        if (!force)
        {
            lock (_gate)
            {
                DateTime now = DateTime.UtcNow;
                if (now - _lastReapplyUtc < DebounceWindow)
                {
                    LogInfo($"{reason}：与上次重放间隔过短，已合并");
                    return;
                }

                _lastReapplyUtc = now;
            }
        }
        else
        {
            lock (_gate)
            {
                _lastReapplyUtc = DateTime.UtcNow;
            }
        }

        if (!_runGate.Wait(0))
        {
            LogInfo($"{reason}：已有重放任务在执行，本次跳过");
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                ReapplyCore(reason);
            }
            catch (Exception ex)
            {
                LogFailure($"{reason}：重放异常 {ex.GetType().Name} {ex.Message}");
            }
            finally
            {
                _runGate.Release();
            }
        });
    }

    private void ReapplyCore(string reason)
    {
        if (!_ec.IsOpen)
        {
            LogInfo($"{reason}：EC 已断开，跳过");
            return;
        }

        ProfileSlot profile = _store.ActiveSlot;
        LogInfo($"{reason}：开始重放「{profile.Name}」");

        if (profile.PerformanceMode == 3)
        {
            RunStep("自定义性能模式",
                () => ApplyCustom(profile, out string customLog) ? (true, customLog) : (false, customLog));
        }
        else
        {
            RunStep("性能模式",
                () => _ec.ApplyPerformanceMode(Math.Clamp(profile.PerformanceMode, 0, 2), out string modeLog)
                    ? (true, modeLog)
                    : (false, modeLog));
        }

        RunStep("风扇曲线", () =>
        {
            EcService.FanTable? table = profile.ToFanTable();
            if (table is null)
            {
                return (false, "配置槽风扇曲线不完整");
            }

            // 旧配置槽保存的是 OpenRevo 默认表（55/65°C、最高 180）。
            // 启动重放时不能再把它写回去，否则会覆盖 ApplyPerformanceMode
            // 刚写入的 OEM 出厂表（48/46°C、最高 200）。用户真正自定义过的表照常重放。
            if (IsLegacyDefaultFanTable(table))
            {
                return (true, "旧默认风扇表，已交由 OEM 出厂表");
            }

            bool ok = _ec.ApplyFanTable(table, out string tableLog);
            return (ok, tableLog);
        });

        RunStep("风扇强冷",
            () => _ec.SetFanBoost(profile.FanBoost, out string boostLog)
                ? (true, boostLog)
                : (false, boostLog));

        // 充电上限是机器级设置：插电/电池自动切槽时也必须保持不变。
        int batteryLimit = AppSettings.BatteryLimit;
        RunStep("充电上限",
            () => _ec.SetChargeLimit(batteryLimit, out string batteryLog)
                ? (true, batteryLog)
                : (false, batteryLog));

        // 来电自动开机：EC 1830 bit3。模式写入只清 bit7，这里按用户意图补齐 bit3。
        bool acBoot = AppSettings.AcBootEnabled;
        RunStep("来电自启", () =>
        {
            if (!_ec.TryRead(EcService.AddrAcRecovery, out byte ac, out _))
            {
                return (false, "读取 AC 恢复字节失败");
            }

            byte next = acBoot ? (byte)(ac | 0x08) : (byte)(ac & ~0x08);
            bool ok = _ec.TryWrite(EcService.AddrAcRecovery, next, out int error);
            return (ok, ok ? (acBoot ? "已开启" : "已关闭") : $"写入失败 {error}");
        });

        // 0x767 bit4 是关机 USB 供电的触发位，关机时会被 EC 消费；
        // 每次启动/唤醒都按用户意图重新置位，保留该字节里的 Logo/模式位。
        bool usbCharge = AppSettings.UsbChargeEnabled;
        RunStep("关机 USB 供电", () =>
        {
            if (!_ec.TryRead(EcService.AddrTriggerByte, out byte trigger, out _))
            {
                return (false, "读取触发字节失败");
            }

            byte next = usbCharge ? (byte)(trigger | 0x10) : (byte)(trigger & ~0x10);
            bool ok = _ec.TryWrite(EcService.AddrTriggerByte, next, out int error);
            return (ok, ok ? (usbCharge ? "已开启" : "已关闭") : $"写入失败 {error}");
        });

        RunStep("Windows 电源模式",
            () => WindowsPower.SetOverlayForMode(
                    profile.PerformanceMode, TurboSubModeService.Read(), out string powerLog)
                ? (true, powerLog)
                : (false, powerLog));

        LogInfo($"{reason}：重放结束");
    }

    private static readonly byte[] LegacyOfficeDuty =
    {
        0, 60, 60, 60, 60, 70, 70, 90, 110, 110, 110, 110, 110, 110, 110, 110
    };

    private static readonly byte[] LegacyBalancedDuty =
    {
        0, 60, 70, 80, 100, 110, 120, 130, 150, 160, 160, 160, 160, 160, 160, 160
    };

    private static readonly byte[] LegacyTurboDuty =
    {
        0, 60, 70, 80, 100, 110, 120, 130, 150, 160, 180, 180, 180, 180, 180, 180
    };

    // 旧版 FanDefaults 用 FactoryDuty 按 110/160/180 封顶、阈值仍是 55/58 那套。
    // 这些配置槽看起来像自定义曲线，但实际是自动生成的，重放会把 OEM 的 200 覆盖回 180。
    private static readonly byte[] LegacyFactoryOfficeDuty =
    {
        0, 60, 70, 80, 100, 110, 110, 110, 110, 110, 110, 110, 110, 110, 110, 110
    };

    private static readonly byte[] LegacyFactoryBalancedDuty =
    {
        0, 60, 70, 80, 100, 110, 120, 140, 160, 160, 160, 160, 160, 160, 160, 160
    };

    private static readonly byte[] LegacyFactoryTurboDuty =
    {
        0, 60, 70, 80, 100, 110, 120, 140, 160, 180, 180, 180, 180, 180, 180, 180
    };

    /// <summary>
    /// 只把“完全等于旧 OpenRevo 默认 duty 数组”的配置槽当作旧默认表。
    /// 用户改过任意一个 duty 值都不会命中，避免误跳过真正自定义的曲线。
    /// </summary>
    private static bool IsLegacyDefaultFanTable(EcService.FanTable table)
    {
        bool thresholdsLegacy = table.CpuUp[1] == 55 && table.CpuUp[2] == 58 &&
                                table.CpuDown[0] == 48 && table.GpuUp[1] is 55 or 65;
        if (!thresholdsLegacy)
        {
            return false;
        }

        return MatchesDuty(table.CpuDuty, LegacyOfficeDuty) ||
               MatchesDuty(table.CpuDuty, LegacyBalancedDuty) ||
               MatchesDuty(table.CpuDuty, LegacyTurboDuty) ||
               MatchesDuty(table.CpuDuty, LegacyFactoryOfficeDuty) ||
               MatchesDuty(table.CpuDuty, LegacyFactoryBalancedDuty) ||
               MatchesDuty(table.CpuDuty, LegacyFactoryTurboDuty);
    }

    private static bool MatchesDuty(byte[] actual, byte[] expected)
    {
        for (int i = 0; i < expected.Length; i++)
        {
            if (actual[i] != expected[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 自定义模式：写入 PL1/PL2/PL4 与 TCC，最后写 CUSTOM_MODE=0x41 进入自定义模式。
    /// 0x41 是 EcService 白名单中唯一合法的“进入自定义模式”写值（0x40 为退出）。
    /// </summary>
    private bool ApplyCustom(ProfileSlot profile, out string log)
    {
        var builder = new StringBuilder();
        bool ok = true;

        int pl1 = Math.Clamp(profile.CustomPl1, 5, 255);
        int pl2 = Math.Clamp(profile.CustomPl2, 5, 255);
        int pl4 = Math.Clamp(profile.CustomPl4, 5, 255);

        bool limitOk = _ec.WriteCustomPowerLimits((byte)pl1, (byte)pl2, out string limitLog);
        builder.Append(limitLog);
        if (!limitOk)
        {
            ok = false;
        }

        // 自定义 PL4 紧跟在 PL1 / PL2 之后（与本机 ReadPowerLimits 的地址一致）。
        if (_ec.TryWrite((ushort)(EcService.AddrCustomPl1 + 2), (byte)pl4, out int pl4Error))
        {
            builder.Append($"; PL4={pl4}W");
        }
        else
        {
            ok = false;
            builder.Append($"; PL4 写入失败({pl4Error})");
        }

        // TCC：bit7 使能 + 低 7 位偏移；偏移 0 时清使能位，交还出厂 TCC。
        int offset = Math.Clamp(profile.TccOffset, 0, 127);
        byte tccValue = (byte)((offset > 0 ? 0x80 : 0x00) | (offset & 0x7F));
        if (_ec.TryWrite(EcService.AddrTcc, tccValue, out int tccError))
        {
            builder.Append($"; TCC={offset}{(offset > 0 ? "（已使能）" : "（出厂）")}");
        }
        else
        {
            ok = false;
            builder.Append($"; TCC 写入失败({tccError})");
        }

        // 最后进入自定义模式：同时应用官方风扇表、GPU 默认值和 MODE_INDEX，
        // 避免重放后只剩 PL 生效、挡位仍停留在狂暴。
        bool entered = _ec.ApplyCustomMode(out string customLog);
        builder.Append("; " + customLog);
        ok &= entered;

        log = builder.ToString();
        return ok;
    }

    private void RunStep(string name, Func<(bool Ok, string Log)> step)
    {
        try
        {
            (bool ok, string detail) = step();
            if (ok)
            {
                LogInfo($"{name}：{detail}");
            }
            else
            {
                LogFailure($"{name}失败：{detail}");
            }
        }
        catch (Exception ex)
        {
            LogFailure($"{name}异常：{ex.GetType().Name} {ex.Message}");
        }
    }

    private void LogInfo(string message)
    {
        try
        {
            _log?.Invoke(message);
        }
        catch
        {
            // 调用方日志回调异常不能中断重放。
        }

        WriteLogLine(message);
    }

    /// <summary>EC 写失败额外标记 [FAIL]，方便开机后直接查 reapply.log。</summary>
    private void LogFailure(string message)
    {
        string line = "[FAIL] " + message;
        WriteLogLine(line);
        try
        {
            _log?.Invoke(line);
        }
        catch
        {
        }
    }

    private void WriteLogLine(string message)
    {
        try
        {
            System.IO.Directory.CreateDirectory(LogFolder);
            lock (_logGate)
            {
                File.AppendAllText(LogPath,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch
        {
        }
    }

    public void Dispose() => Stop();
}

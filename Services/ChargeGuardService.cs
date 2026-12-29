using System;
using System.Threading;

namespace MechControl.Services;

/// <summary>
/// 限充守护：限充上限低于 95 时，每 5 秒检查平台门控 0x7C3。
/// 固件初始化或官方服务把它重置回 0x07 时自动补写 0x04、0x770=0xFF 和档位位。
/// 开机 2.5 秒后先补一次，避开 ACPI 驱动竞态；连续失败 3 次暂停 5 分钟，避免和官方服务互相覆盖。
/// </summary>
public sealed class ChargeGuardService : IDisposable
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan FailurePause = TimeSpan.FromMinutes(5);

    private readonly EcService _ec;
    private readonly object _gate = new();

    private Timer? _timer;
    private bool _started;
    private int _failureStreak;
    private DateTime _pauseUntilUtc = DateTime.MinValue;

    public ChargeGuardService(EcService ec)
    {
        _ec = ec ?? throw new ArgumentNullException(nameof(ec));
    }

    /// <summary>写日志（失败与自动修复都会写入 reapply.log）。</summary>
    public Action<string>? Log { get; set; }

    /// <summary>门控被重置并修复后触发，供电源页刷新状态。</summary>
    public event Action<string>? Repaired;

    public void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        Report($"限充守护已启动（上限 {AppSettings.BatteryLimit}，门控开启={AppSettings.BatteryLimitGuard}）");
        _timer = new Timer(_ => Tick(), null, StartupDelay, CheckInterval);
    }

    private void Tick()
    {
        if (!_started || !_ec.IsOpen)
        {
            return;
        }

        // 满充或守护关闭时不碰门控。
        if (!AppSettings.BatteryLimitGuard || AppSettings.BatteryLimit >= 95)
        {
            return;
        }

        lock (_gate)
        {
            if (!_started || DateTime.UtcNow < _pauseUntilUtc)
            {
                return;
            }

            bool ok = _ec.EnsureChargeGate(out string log);
            if (ok)
            {
                _failureStreak = 0;
                if (!string.IsNullOrEmpty(log))
                {
                    Report(log);
                    Repaired?.Invoke(log);
                }

                return;
            }

            _failureStreak++;
            Report($"[FAIL] 限充守护：{log}");
            if (_failureStreak >= 3)
            {
                _failureStreak = 0;
                _pauseUntilUtc = DateTime.UtcNow.Add(FailurePause);
                Report("[FAIL] 限充守护：连续 3 次补写失败，暂停 5 分钟");
            }
        }
    }

    private void Report(string message)
    {
        try
        {
            Log?.Invoke(message);
        }
        catch
        {
            // 日志回调异常不能中断守护。
        }
    }

    public void Dispose()
    {
        _started = false;
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }
}

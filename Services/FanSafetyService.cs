using System;
using System.Threading;
using System.Threading.Tasks;

namespace MechControl.Services;

public sealed record FanSafetyStatus(
    bool Enabled,
    bool Active,
    float? TemperatureC,
    string Message);

/// <summary>
/// 过热失效保护：后台每 2 秒读取 CPU / GPU 温度。
/// 持续 ≥95 °C 达 5 秒后通过 FAN_BOOST_CLAMP bit6 强制风扇拉满；
/// 温度回落到 85 °C 以下时恢复用户原来的强冷状态。
/// 默认关闭；停止、禁用或进程退出时都会尝试恢复。
/// </summary>
public sealed class FanSafetyService : IDisposable
{
    public const float TriggerTemperatureC = 95f;
    public const float ReleaseTemperatureC = 85f;
    public static readonly TimeSpan HotHoldDuration = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private EcService? _ec;
    private SensorService? _sensors;
    private CancellationTokenSource? _cts;
    private DateTime? _hotSince;
    private bool _enabled;
    private bool _active;
    private bool _boostWasOn;
    private bool _disposed;
    private float? _lastTemperature;
    private SensorService? _sharedSensors;
    private bool _ownsSensors;

    public FanSafetyService()
    {
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    }

    public event EventHandler<FanSafetyStatus>? StatusChanged;

    public bool IsEnabled
    {
        get
        {
            lock (_gate)
            {
                return _enabled;
            }
        }
    }

    public bool IsActive
    {
        get
        {
            lock (_gate)
            {
                return _active;
            }
        }
    }

    public float? LastTemperatureC
    {
        get
        {
            lock (_gate)
            {
                return _lastTemperature;
            }
        }
    }

    public void Attach(EcService ec) => _ec = ec;

    /// <summary>优先复用主窗口已有的 SensorService，避免再开一份 LibreHardwareMonitor。</summary>
    public void AttachSensors(SensorService? sensors)
    {
        lock (_gate)
        {
            _sharedSensors = sensors;
        }
    }

    /// <summary>开启或关闭保护。开启失败（EC 未连接）返回 false。</summary>
    public bool SetEnabled(bool enabled)
    {
        bool ok = true;
        FanSafetyStatus? status = null;

        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            if (enabled)
            {
                if (_ec is not { IsOpen: true })
                {
                    ok = false;
                    status = new FanSafetyStatus(false, false, null, "EC 未连接，无法启用过热保护");
                }
                else if (!_enabled)
                {
                    _enabled = true;
                    _hotSince = null;
                    StartLoopLocked();
                    status = new FanSafetyStatus(true, false, null,
                        $"过热保护已启用 · 触发 {TriggerTemperatureC:0} °C / 恢复 {ReleaseTemperatureC:0} °C");
                }
            }
            else if (_enabled)
            {
                _enabled = false;
                _hotSince = null;
                StopLoopLocked();
                status = new FanSafetyStatus(false, false, _lastTemperature, "过热保护已关闭");
            }
        }

        if (status is not null)
        {
            StatusChanged?.Invoke(this, status);
        }

        return ok;
    }

    private static void Log(string message)
    {
        try
        {
            string folder = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MechControl");
            System.IO.Directory.CreateDirectory(folder);
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(folder, "fan_safety.log"),
                $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    private void StartLoopLocked()
    {
        var cts = new CancellationTokenSource();
        _cts = cts;
        _ = Task.Run(() => RunAsync(cts));
    }

    private void StopLoopLocked()
    {
        _cts?.Cancel();
        _cts = null;
        RestoreBoostLocked();
    }

    private async Task RunAsync(CancellationTokenSource cts)
    {
        CancellationToken token = cts.Token;
        SensorService? sensors;
        bool owns;
        lock (_gate)
        {
            sensors = _sharedSensors;
            owns = sensors is null;
        }

        try
        {
            Log(owns ? "using own SensorService" : "using shared SensorService");
            try
            {
                if (owns)
                {
                    sensors = await Task.Run(() => new SensorService(), token).ConfigureAwait(false);
                }

                lock (_gate)
                {
                    if (!_enabled)
                    {
                        return;
                    }

                    _sensors = sensors;
                    _ownsSensors = owns;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    _enabled = false;
                    _cts = null;
                }

                Publish(new FanSafetyStatus(false, false, null, $"温度传感器不可用：{ex.Message}"));
                return;
            }

            if (sensors is null)
            {
                return;
            }

            while (!token.IsCancellationRequested)
            {
                float? temperature = null;
                try
                {
                    SensorSnapshot snapshot = sensors.Read();
                    temperature = MaxTemperature(snapshot.CpuTemp, snapshot.GpuTemp);
                }
                catch
                {
                    // 单次读取失败不改变保护状态，下一轮重试。
                }

                bool engage = false;
                bool release = false;
                lock (_gate)
                {
                    if (!_enabled)
                    {
                        break;
                    }

                    _lastTemperature = temperature;
                    if (temperature is float value)
                    {
                        if (value >= TriggerTemperatureC)
                        {
                            _hotSince ??= DateTime.UtcNow;
                            if (!_active && DateTime.UtcNow - _hotSince.Value >= HotHoldDuration)
                            {
                                engage = true;
                            }
                        }
                        else
                        {
                            _hotSince = null;
                            if (_active && value < ReleaseTemperatureC)
                            {
                                release = true;
                            }
                        }
                    }
                    else
                    {
                        _hotSince = null;
                    }
                }

                if (engage)
                {
                    EngageBoost(temperature ?? 0);
                }
                else if (release)
                {
                    ReleaseBoost(temperature ?? 0);
                }
                else
                {
                    Publish(new FanSafetyStatus(true, IsActive, temperature,
                        temperature is float t
                            ? (IsActive ? $"过热保护中 · {t:0} °C" : $"监控中 · 当前 {t:0} °C")
                            : (IsActive ? "过热保护中 · 温度不可用" : "监控中 · 温度不可用")));
                }

                try
                {
                    await Task.Delay(PollInterval, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                RestoreBoostLocked();
                if (ReferenceEquals(_sensors, sensors))
                {
                    _sensors = null;
                }
            }

            if (_ownsSensors)
            {
                sensors?.Dispose();
            }

            cts.Dispose();
        }
    }

    private void EngageBoost(float temperature)
    {
        FanSafetyStatus? status = null;
        lock (_gate)
        {
            if (!_enabled || _active)
            {
                return;
            }

            EcService? ec = _ec;
            if (ec is not { IsOpen: true })
            {
                return;
            }

            _boostWasOn = ec.IsFanBoostOn() ?? false;
            if (!ec.SetFanBoost(true, out string log))
            {
                status = new FanSafetyStatus(true, false, temperature, $"强制散热失败：{log}");
            }
            else
            {
                _active = true;
                status = new FanSafetyStatus(true, true, temperature,
                    $"过热保护已触发 · 风扇已强制拉满 · {temperature:0} °C");
            }
        }

        if (status is not null)
        {
            Publish(status);
        }
    }

    private void ReleaseBoost(float temperature)
    {
        FanSafetyStatus? status = null;
        lock (_gate)
        {
            if (!_active)
            {
                return;
            }

            bool restored = _ec is not { IsOpen: true } ||
                            _ec.SetFanBoost(_boostWasOn, out _);
            if (restored)
            {
                _active = false;
            }

            status = new FanSafetyStatus(true, _active, temperature,
                restored
                    ? $"温度已回落 · 已恢复自动温控 · {temperature:0} °C"
                    : "温度已回落 · 恢复强冷原状态失败，将继续重试");
        }

        if (status is not null)
        {
            Publish(status);
        }
    }

    /// <summary>停止/退出时恢复用户原本的强冷状态。可在持锁或非持锁状态调用。</summary>
    private void RestoreBoostLocked()
    {
        if (!_active)
        {
            return;
        }

        _active = false;
        if (_ec is { IsOpen: true } ec)
        {
            ec.SetFanBoost(_boostWasOn, out _);
        }
    }

    private void Publish(FanSafetyStatus status)
    {
        try
        {
            StatusChanged?.Invoke(this, status);
        }
        catch
        {
            // UI 回调异常不能中断保护循环。
        }
    }

    private static float? MaxTemperature(float? a, float? b)
    {
        if (a.HasValue && b.HasValue)
        {
            return Math.Max(a.Value, b.Value);
        }

        return a ?? b;
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            _enabled = false;
            _hotSince = null;
            RestoreBoostLocked();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _enabled = false;
            _hotSince = null;
            _cts?.Cancel();
            _cts = null;
            RestoreBoostLocked();
        }

        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using LibreHardwareMonitor.Hardware;

namespace MechControl.Services;

public sealed record SensorSnapshot(
    float? CpuTemp,
    float? CpuPower,
    float? CpuLoad,
    float? GpuTemp,
    float? GpuPower,
    float? GpuLoad,
    float? MemLoad,
    float? CpuClock,
    float? GpuClock,
    float? MemUsedGb,
    float? MemTotalGb);

/// <summary>
/// CPU / GPU / 内存传感器读取。基于 LibreHardwareMonitorLib，需要管理员权限。
/// </summary>
public sealed class SensorService : IDisposable
{
    // CPU / GPU 用同一个刷新节拍，避免两个温度数字更新节奏不一致。
    // CPU 全核 Update 约 370ms、GPU 约 60ms：1.5s 一次对 16 线程 CPU 约 1.5–2% 占用，
    // 温度变化仍然跟得上，又不会每秒都在滚动换数。
    private static readonly TimeSpan GpuUpdateInterval = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan CpuUpdateInterval = TimeSpan.FromMilliseconds(1500);

    // LibreHardwareMonitor 的 Ring0 驱动是进程级全局资源：旧的 Computer.Close()
    // 和新的 Computer.Open() 并发时，新实例会拿到一个没有 Ring0 的 Computer，
    // 表现为 GPU 正常、CPU 温度/功耗/频率全是空。这里用进程级门闩保证同一时刻
    // 最多只有一个 SensorService 持有驱动。
    private static readonly SemaphoreSlim RuntimeGate = new(1, 1);

    private Computer? _computer;
    private readonly object _gate = new();
    private DateTime _lastCpuUpdateUtc = DateTime.MinValue;
    private DateTime _lastGpuUpdateUtc = DateTime.MinValue;
    private bool _disposed;
    private bool _holdsGate;
    private int _cpuFailureStreak;

    /// <summary>最近一次读取中超过 50ms 的硬件刷新耗时，用于诊断仪表盘慢的问题。</summary>
    public string LastTiming { get; private set; } = string.Empty;

    /// <summary>最近一次成功快照；页面重新显示时先画缓存，避免 800ms 的首次读取空窗。</summary>
    public SensorSnapshot? LastSnapshot { get; private set; }

    public SensorService()
    {
        if (!RuntimeGate.Wait(TimeSpan.FromSeconds(15)))
        {
            throw new TimeoutException("上一个传感器实例尚未释放，无法重新打开 LibreHardwareMonitor。");
        }

        _holdsGate = true;
        try
        {
            Computer? computer = null;
            Exception? lastError = null;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                computer = new Computer
                {
                    IsCpuEnabled = true,
                    IsGpuEnabled = true,
                    // 内存改用 GlobalMemoryStatusEx，每秒都能读，不再让 LHM 参与。
                    IsMemoryEnabled = false,
                    IsMotherboardEnabled = false,
                    IsStorageEnabled = false,
                    IsControllerEnabled = false,
                    IsNetworkEnabled = false,
                };

                try
                {
                    computer.Open();
                    lastError = null;
                    break;
                }
                catch (Exception ex)
                {
                    // 上一条驱动还没完全卸载时 Open() 会抛 NullReferenceException；
                    // 关掉半开的实例，退避后再试，不能把坏实例交给 UI。
                    lastError = ex;
                    try
                    {
                        computer.Close();
                    }
                    catch
                    {
                    }

                    computer = null;
                    if (attempt < 3)
                    {
                        Thread.Sleep(200 * attempt);
                    }
                }
            }

            if (computer is null)
            {
                throw new InvalidOperationException("LibreHardwareMonitor 打开失败。", lastError);
            }

            _computer = computer;
            VerifyCpuSensors();
        }
        catch
        {
            _holdsGate = false;
            RuntimeGate.Release();
            throw;
        }
    }

    /// <summary>
    /// 打开后先确认 CPU 的 Ring0 传感器真的可用。缺失时直接判定实例无效，
    /// 让看门狗换一个新实例，而不是把“GPU 有数、CPU 全空”的半残状态交给界面。
    /// </summary>
    private void VerifyCpuSensors()
    {
        if (_computer is null)
        {
            return;
        }

        IHardware? cpu = _computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
        if (cpu is null)
        {
            return;
        }

        try
        {
            cpu.Update();
            foreach (IHardware sub in cpu.SubHardware)
            {
                sub.Update();
            }
        }
        catch
        {
        }

        bool ring0Ready = cpu.Sensors.Any(s => s.Value.HasValue &&
            s.SensorType is SensorType.Temperature or SensorType.Clock or SensorType.Power);
        if (!ring0Ready)
        {
            throw new InvalidOperationException("CPU 传感器不可用：内核驱动未加载。");
        }
    }

    public SensorSnapshot Read()
    {
        lock (_gate)
        {
            float? cpuTemp = null, cpuPower = null, cpuLoad = null, cpuClock = null;
            float? gpuTemp = null, gpuPower = null, gpuLoad = null, gpuClock = null;
            float? memLoad = null, memUsed = null, memTotal = null;

            DateTime now = DateTime.UtcNow;
            bool updateGpu = now - _lastGpuUpdateUtc >= GpuUpdateInterval;
            bool updateCpu = now - _lastCpuUpdateUtc >= CpuUpdateInterval;
            bool cpuUpdated = false;
            bool gpuUpdated = false;
            bool cpuSeen = false;
            var timings = new List<string>();

            Computer? computer = _computer;
            if (computer is null || _disposed)
            {
                throw new ObjectDisposedException(nameof(SensorService));
            }

            foreach (IHardware hardware in computer.Hardware)
            {
                bool isGpu = hardware.HardwareType is
                    HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel;
                bool isCpu = hardware.HardwareType == HardwareType.Cpu;
                cpuSeen |= isCpu;

                var hardwareWatch = Stopwatch.StartNew();

                // CPU 的 LHM 全核刷新约 370ms，GPU 约 60ms；两者统一 1 秒一次，
                // 其余硬件仍每次刷新。未刷新时 LHM 保留上一次值，界面仍能读到。
                bool shouldUpdate = isCpu ? updateCpu : isGpu ? updateGpu : true;
                if (shouldUpdate)
                {
                    hardware.Update();
                    foreach (IHardware sub in hardware.SubHardware)
                    {
                        sub.Update();
                    }

                    if (isCpu)
                    {
                        cpuUpdated = true;
                    }

                    if (isGpu)
                    {
                        gpuUpdated = true;
                    }
                }

                hardwareWatch.Stop();
                if (hardwareWatch.ElapsedMilliseconds >= 50)
                {
                    timings.Add($"{hardware.HardwareType}:{hardware.Name}={hardwareWatch.ElapsedMilliseconds}ms");
                }

                switch (hardware.HardwareType)
                {
                    case HardwareType.Cpu:
                        cpuTemp = TemperatureMax(hardware, "Core Max", "CPU Package", "Core Average");
                        cpuPower = Power(hardware, "Package");
                        cpuLoad = Load(hardware, "CPU Total");
                        cpuClock = ClockMax(hardware);
                        break;

                    case HardwareType.GpuNvidia:
                    case HardwareType.GpuAmd:
                    case HardwareType.GpuIntel:
                        gpuTemp ??= TemperatureMax(hardware, "GPU Core", "GPU Hot Spot");
                        gpuPower ??= Power(hardware, "GPU Package");
                        gpuLoad ??= Load(hardware, "GPU Core");
                        gpuClock ??= ClockMax(hardware);
                        break;

                    case HardwareType.Memory:
                        memLoad ??= Load(hardware, "Memory");
                        memUsed ??= Data(hardware, "Memory Used");
                        memTotal ??= Data(hardware, "Memory Available");
                        break;
                }
            }

            // Ring0 可能在运行中途失效（驱动被卸载、策略拦截）。CPU 使用率走
            // GetSystemTimes 不受影响，所以只看温度/频率/功耗；连续两轮全空就
            // 抛错，让仪表盘走离线重试并换新实例，而不是永久显示空白。
            if (cpuSeen && cpuTemp is null && cpuClock is null && cpuPower is null)
            {
                if (++_cpuFailureStreak >= 2)
                {
                    _cpuFailureStreak = 0;
                    throw new InvalidOperationException("CPU 传感器不可用：Ring0 驱动已失效。");
                }
            }
            else
            {
                _cpuFailureStreak = 0;
            }

            LastTiming = string.Join("; ", timings);

            if (cpuUpdated)
            {
                _lastCpuUpdateUtc = now;
            }

            if (gpuUpdated)
            {
                _lastGpuUpdateUtc = now;
            }

            float? memTotalCombined = memUsed.HasValue && memTotal.HasValue
                ? memUsed + memTotal
                : null;

            var snapshot = new SensorSnapshot(cpuTemp, cpuPower, cpuLoad, gpuTemp, gpuPower,
                gpuLoad, memLoad, cpuClock, gpuClock, memUsed, memTotalCombined);
            LastSnapshot = snapshot;
            return snapshot;
        }
    }

    private static float? TemperatureMax(IHardware hardware, params string[] preferredNames)
    {
        foreach (string name in preferredNames)
        {
            ISensor? match = hardware.Sensors.FirstOrDefault(
                s => s.SensorType == SensorType.Temperature &&
                     s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (match?.Value is float value)
            {
                return value;
            }
        }

        ISensor? hottest = hardware.Sensors
            .Where(s => s.SensorType == SensorType.Temperature && s.Value.HasValue)
            .OrderByDescending(s => s.Value!.Value)
            .FirstOrDefault();

        return hottest?.Value;
    }

    private static float? Power(IHardware hardware, string name)
    {
        ISensor? sensor = hardware.Sensors.FirstOrDefault(
            s => s.SensorType == SensorType.Power &&
                 s.Name.Contains(name, StringComparison.OrdinalIgnoreCase));

        return sensor?.Value;
    }

    private static float? ClockMax(IHardware hardware)
    {
        // GPU 的显存频率（14001 MHz）会污染最大值，优先取核心时钟。
        foreach (string name in new[] { "GPU Core", "Core #1", "CPU Core" })
        {
            ISensor? preferred = hardware.Sensors.FirstOrDefault(
                s => s.SensorType == SensorType.Clock &&
                     s.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                     s.Value.HasValue);
            if (preferred?.Value is float value)
            {
                return value;
            }
        }

        ISensor? sensor = hardware.Sensors
            .Where(s => s.SensorType == SensorType.Clock &&
                        s.Value.HasValue &&
                        !s.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase) &&
                        !s.Name.Contains("Bus", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.Value!.Value)
            .FirstOrDefault();

        return sensor?.Value;
    }

    private static float? Data(IHardware hardware, string name)
    {
        ISensor? sensor = hardware.Sensors.FirstOrDefault(
            s => s.SensorType == SensorType.Data &&
                 s.Name.Contains(name, StringComparison.OrdinalIgnoreCase));

        return sensor?.Value;
    }

    private static float? Load(IHardware hardware, string name)
    {
        ISensor? sensor = hardware.Sensors.FirstOrDefault(
            s => s.SensorType == SensorType.Load &&
                 s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        sensor ??= hardware.Sensors.FirstOrDefault(
            s => s.SensorType == SensorType.Load &&
                 s.Name.Contains(name, StringComparison.OrdinalIgnoreCase));

        return sensor?.Value;
    }

    public void Dispose()
    {
        bool releaseGate = false;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _computer?.Close();
            }
            catch
            {
            }

            _computer = null;
            if (_holdsGate)
            {
                _holdsGate = false;
                releaseGate = true;
            }
        }

        if (releaseGate)
        {
            RuntimeGate.Release();
        }
    }
}

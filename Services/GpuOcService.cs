using System;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace MechControl.Services;

/// <summary>
/// 显卡超频持久化：只在狂暴/自定义模式、系统稳定且没有更新任务时应用。
/// 关机前清零；锁屏（Win+L）不触发；异常关机后下一轮自动关闭 OC，
/// 等用户在性能页重新打开，避免带着超频进入崩溃循环。
/// </summary>
public static class GpuOcService
{
    private static readonly GpuService Gpu = new();
    private static readonly object Gate = new();
    private static Timer? _timer;
    private static bool _started;
    private static bool _applying;
    private static int _zeroReads;
    private static long _lastAttemptTicks;

    // -1 = 尚未读到模式；0 办公 / 1 均衡 / 2 狂暴 / 3 自定义。
    private static int _mode = -1;
    private static bool _settled;
    private static bool _safeMode;
    private static bool _sessionEnded;
    private static bool _updateDeferredLogged;

    private static bool ModeAllowsOc => _mode is 2 or 3;

    public static void Start()
    {
        lock (Gate)
        {
            if (_started)
            {
                return;
            }

            _started = true;
        }

        // 上一次如果是异常关机（蓝屏/断电），这一轮不自动开启 OC。
        _safeMode = LastShutdownWasUnexpected();
        if (_safeMode)
        {
            App.LogLifecycle("gpu oc safe mode: last shutdown was unexpected");
            if (AppSettings.GpuOcEnabled)
            {
                AppSettings.GpuOcEnabled = false;
                App.LogLifecycle("gpu oc disabled after unexpected shutdown; user must re-enable");
            }
        }

        try
        {
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
        }
        catch
        {
        }

        _ = Task.Run(async () =>
        {
            // 登录后先让系统稳定：更新/驱动初始化期间不写 OC。
            while (Environment.TickCount64 < 150_000)
            {
                await Task.Delay(5000);
            }

            // 等主窗口把当前性能模式推过来。
            for (int i = 0; i < 60 && _mode < 0; ++i)
            {
                await Task.Delay(1000);
            }

            _settled = true;
            if (CanApply && !UpdateBusy())
            {
                Reapply("startup");
            }
            else if (!CanApply)
            {
                App.LogLifecycle("gpu oc startup skipped: disabled or mode does not allow oc");
            }
            else
            {
                App.LogLifecycle("gpu oc startup deferred: windows update in progress");
            }

            _timer = new Timer(_ => Watchdog(), null,
                TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        });
    }

    /// <summary>主窗口每次读到 EC 模式后推送；只在模式变化时动作。</summary>
    public static void SetPerformanceMode(int mode)
    {
        if (mode < 0 || mode == _mode)
        {
            return;
        }

        int previous = _mode;
        _mode = mode;
        if (!_settled || _sessionEnded)
        {
            return;
        }

        if (!ModeAllowsOc)
        {
            ZeroIfApplied("mode " + previous + "->" + mode);
            return;
        }

        if (CanApply)
        {
            _lastAttemptTicks = 0;
            _ = Task.Run(() => Reapply("mode " + mode));
        }
    }

    /// <summary>用户开关成功后调用，持久化“是否要自动恢复”。</summary>
    public static void SetEnabled(bool enabled)
    {
        AppSettings.GpuOcEnabled = enabled;
        _zeroReads = 0;
        if (!enabled)
        {
            ZeroIfApplied("user off");
            return;
        }

        _safeMode = false;
        _lastAttemptTicks = 0;
        if (!_settled)
        {
            return;
        }

        if (!ModeAllowsOc)
        {
            App.LogLifecycle("gpu oc enabled, waiting for turbo/custom mode");
            return;
        }

        _ = Task.Run(() => Reapply("user on"));
    }

    /// <summary>关机/重启前清零；注销和 Win+L 锁屏不处理。</summary>
    public static void OnSessionEnding(SessionEndReasons reason)
    {
        if (reason != SessionEndReasons.SystemShutdown)
        {
            return;
        }

        _sessionEnded = true;
        ZeroNow("session shutdown");
    }

    private static bool CanApply =>
        AppSettings.GpuOcEnabled && !_safeMode && !_sessionEnded && _settled && ModeAllowsOc;

    private static void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(2000);
            if (CanApply && !UpdateBusy())
            {
                Reapply("resume");
            }
        });
    }

    private static void Watchdog()
    {
        if (_applying || !_settled || _sessionEnded)
        {
            return;
        }

        if (!ModeAllowsOc)
        {
            ZeroIfApplied("mode gate");
            return;
        }

        if (!AppSettings.GpuOcEnabled || _safeMode)
        {
            return;
        }

        if (UpdateBusy())
        {
            if (!_updateDeferredLogged)
            {
                _updateDeferredLogged = true;
                App.LogLifecycle("gpu oc paused: windows update in progress");
            }

            ZeroIfApplied("update");
            return;
        }

        _updateDeferredLogged = false;

        if (!Gpu.TryGetClockOffsets(out int core, out int memory, out _))
        {
            return;
        }

        if (core != 0 || memory != 0)
        {
            _zeroReads = 0;
            return;
        }

        // 连续两次读到 0 才补写，避免把驱动切换 pstate 的瞬间误判为“被清掉”。
        _zeroReads++;
        if (_zeroReads >= 2)
        {
            Reapply("watchdog");
        }
    }

    private static void Reapply(string reason)
    {
        if (!CanApply)
        {
            return;
        }

        lock (Gate)
        {
            if (_applying)
            {
                return;
            }

            long now = Environment.TickCount64;
            if (_lastAttemptTicks != 0 && now - _lastAttemptTicks < 60_000)
            {
                return;
            }

            _applying = true;
            _lastAttemptTicks = now;
        }

        try
        {
            int core = AppSettings.GpuOcCore;
            int memory = AppSettings.GpuOcMemory;
            if (Gpu.SetClockOffsets(core, memory, out string log))
            {
                _zeroReads = 0;
                App.LogLifecycle($"gpu oc reapply ({reason}): core {core}, mem {memory}");
            }
            else
            {
                App.LogLifecycle($"gpu oc reapply failed ({reason}): {log}");
            }
        }
        finally
        {
            _applying = false;
        }
    }

    private static void ZeroIfApplied(string reason)
    {
        if (!Gpu.TryGetClockOffsets(out int core, out int memory, out _))
        {
            return;
        }

        if (core == 0 && memory == 0)
        {
            return;
        }

        _ = Task.Run(() => ZeroNow(reason));
    }

    private static void ZeroNow(string reason)
    {
        lock (Gate)
        {
            if (_applying)
            {
                return;
            }

            _applying = true;
        }

        try
        {
            if (Gpu.SetClockOffsets(0, 0, out string log))
            {
                _zeroReads = 0;
                App.LogLifecycle($"gpu oc zero ({reason})");
            }
            else
            {
                App.LogLifecycle($"gpu oc zero failed ({reason}): {log}");
            }
        }
        finally
        {
            _applying = false;
        }
    }

    private static bool UpdateBusy()
    {
        try
        {
            if (Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired") != null)
            {
                return true;
            }

            if (Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending") != null)
            {
                return true;
            }
        }
        catch
        {
        }

        try
        {
            return Process.GetProcessesByName("TrustedInstaller").Length > 0 ||
                   Process.GetProcessesByName("TiWorker").Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 读取系统日志里最近一次关机标记：41/6008 = 异常关机，1074/6006 = 正常关机。
    /// 跳过 6005（本次开机的事件日志服务启动）。
    /// </summary>
    private static bool LastShutdownWasUnexpected()
    {
        try
        {
            var start = new ProcessStartInfo("wevtutil",
                "qe System /q:\"*[System[(EventID=41 or EventID=6008 or EventID=1074 or EventID=6006 or EventID=6005)]]\" /c:8 /rd:true /f:xml")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8
            };

            using Process? process = Process.Start(start);
            if (process == null)
            {
                return false;
            }

            string xml = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);

            foreach (Match match in Regex.Matches(xml, "<EventID[^>]*>(\\d+)</EventID>"))
            {
                int id = int.Parse(match.Groups[1].Value);
                if (id == 6005)
                {
                    continue;
                }

                return id is 41 or 6008;
            }
        }
        catch
        {
        }

        return false;
    }
}

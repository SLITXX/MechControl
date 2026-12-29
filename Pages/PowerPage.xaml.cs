using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MechControl.Controls;
using MechControl.Motion;
using MechControl.Services;
using MechControl.Theme;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MechControl.Pages;

public sealed partial class PowerPage : UserControl
{
    private readonly DispatcherQueue _queue;
    private EcService? _ec;
    private int _limit = 100;
    private int _batteryPercent = -1;
    private bool _busy;
    private bool _syncing;
    private readonly Dictionary<ModeCard, Spring.Handle> _widthSprings = new();

    private ModeCard[] Cards => new[] { CardLong, CardBalance, CardStation };
    private DispatcherTimer? _telemetryTimer;

    public PowerPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        Loaded += (_, _) =>
        {
            Refresh();
            StartTelemetryTimer();
        };
        Unloaded += (_, _) => StopTelemetryTimer();

        foreach (ModeCard card in Cards)
        {
            card.HoverChanged += Card_HoverChanged;
        }

    }

    private void Card_HoverChanged(object? sender, bool hovered) =>
        AnimateWeights(hovered ? sender as ModeCard : null);

    /// <summary>三张卡权重让位：悬停卡 +14，其余各 −7，总宽守恒。</summary>
    private void AnimateWeights(ModeCard? emphasized)
    {
        const double baseWidth = 190;
        const double grow = 14;
        ModeCard[] cards = Cards;
        ModeCard? focus = emphasized ?? cards.FirstOrDefault(card => card.IsSelected);
        double shrink = grow / (cards.Length - 1);

        foreach (ModeCard card in cards)
        {
            double target = card == focus ? baseWidth + grow : baseWidth - shrink;

            if (_widthSprings.TryGetValue(card, out Spring.Handle? previous))
            {
                previous.Cancel();
            }

            _widthSprings[card] = Spring.Start(card.Width, target, 0.55, 480, v => card.Width = v);
        }
    }

    /// <summary>强调色切换后重建程序化画刷（三段胶囊选中色、电源页开关）。</summary>
    public void ApplyThemeColors()
    {
        ApplyPowerOverlayStyles(WindowsPower.GetOverlay());
        Scheme scheme = MaterialColor.Current(ActualTheme == ElementTheme.Dark);
        BatteryWave.TrackColor = scheme.SurfaceContainerHighest.ToColor();
        BatteryWave.ActiveColor = _batteryPercent >= 0 && _batteryPercent <= 20
            ? scheme.Error.ToColor()
            : scheme.Secondary.ToColor();
        ChargeGuardSwitch.RefreshThemeColors();
        UsbSwitch.RefreshThemeColors();
        AcBootSwitch.RefreshThemeColors();
    }

    public void Attach(EcService ec)
    {
        if (_ec is not null)
        {
            _ec.ChargeLimitChanged -= OnChargeLimitChanged;
        }

        _ec = ec;
        _ec.ChargeLimitChanged += OnChargeLimitChanged;
        WindowsPower.OverlayChanged -= OnOverlayChanged;
        WindowsPower.OverlayChanged += OnOverlayChanged;
        Refresh();
    }

    /// <summary>性能页/托盘切换静音狂暴或高能狂暴后，电源页开关立即对齐。</summary>
    private void OnOverlayChanged() => _queue.TryEnqueue(Refresh);

    /// <summary>启动重放/CLI 写入充电上限后，让电源页立即显示新档位。</summary>
    private void OnChargeLimitChanged(int limit) => _queue.TryEnqueue(Refresh);

    private void Refresh()
    {
        _ = Task.Run(() =>
        {
            int? battery = ReadBatteryPercent();
            BatteryTelemetry telemetry = BatteryTelemetryService.Read();
            bool? plugged = _ec is { IsOpen: true } ? _ec.IsPluggedIn() : null;
            WindowsPower.PowerOverlay overlay = WindowsPower.GetOverlay();

            int limit = 100;
            byte platform = 0;
            if (_ec is { IsOpen: true })
            {
                if (_ec.TryRead(EcService.AddrBatteryProtMode, out byte prot, out _))
                {
                    limit = EcService.ChargeLimitFromProtMode(prot);
                }

                _ec.TryRead(EcService.AddrPlatformRealId, out platform, out _);
            }

            _queue.TryEnqueue(() =>
            {
                _limit = limit;
                _batteryPercent = battery ?? -1;
                BatteryValue.Text = battery?.ToString() ?? "--";
                AcText.Text = plugged switch
                {
                    true => "已连接电源适配器",
                    false => "使用电池",
                    null => "--"
                };
                LimitText.Text = limit == 60 ? "区间 40–60" : $"上限 {limit}";
                BatteryWave.Value = battery is int percent
                    ? Math.Clamp(percent / 100.0, 0, 1)
                    : 0;
                Scheme scheme = MaterialColor.Current(ActualTheme == ElementTheme.Dark);
                BatteryWave.TrackColor = scheme.SurfaceContainerHighest.ToColor();
                BatteryWave.ActiveColor = battery is int level && level <= 20
                    ? scheme.Error.ToColor()
                    : scheme.Secondary.ToColor();
                BatteryGuardStatus.Text = BatteryGuardText(limit, platform);
                ApplyTelemetry(telemetry);

                CardLong.IsSelected = limit >= 100;
                CardBalance.IsSelected = limit == 80;
                CardStation.IsSelected = limit == 60;

                _syncing = true;
                ChargeGuardSwitch.IsOn = AppSettings.BatteryLimitGuard;
                // 0x767 bit4 在关机时会被 EC 消费，不能拿它当 UI 状态；
                // 以持久化的用户意图为准，启动/唤醒时由 ReapplyService 重新置位。
                UsbSwitch.IsOn = AppSettings.UsbChargeEnabled;
                AcBootSwitch.IsOn = AppSettings.AcBootEnabled;
                _syncing = false;
                ApplyPowerOverlayStyles(overlay);
                AnimateWeights(null);
            });
        });
    }

    private string BatteryGuardText(int limit, byte platform)
    {
        if (limit >= 95)
        {
            return AppSettings.BatteryLimitGuard
                ? "满充模式 · 限充守护待命"
                : "满充模式";
        }

        if (!AppSettings.BatteryLimitGuard)
        {
            return "限充守护已关闭";
        }

        if (_ec is not { IsOpen: true })
        {
            return "EC 未连接 · 守护待命";
        }

        return platform == 0x04
            ? $"硬件锁定 {limit} · 门控 0x04 已生效"
            : $"门控为 0x{platform:X2} · 等待守护补写";
    }

    private void StartTelemetryTimer()
    {
        if (_telemetryTimer is not null)
        {
            return;
        }

        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _telemetryTimer.Tick += (_, _) => RefreshTelemetry();
        _telemetryTimer.Start();
    }

    private void StopTelemetryTimer()
    {
        _telemetryTimer?.Stop();
        _telemetryTimer = null;
    }

    private void RefreshTelemetry()
    {
        _ = Task.Run(() =>
        {
            BatteryTelemetry telemetry = BatteryTelemetryService.Read();
            _queue.TryEnqueue(() => ApplyTelemetry(telemetry));
        });
    }

    /// <summary>只读遥测：数字不带百分号，单位用独立小字。</summary>
    private void ApplyTelemetry(BatteryTelemetry telemetry)
    {
        HealthValue.Text = telemetry.HealthPercent is double health
            ? Math.Round(health).ToString("0")
            : "--";
        CycleValue.Text = telemetry.CycleCount is uint cycles ? cycles.ToString("0") : "--";
        BatteryTempValue.Text = telemetry.TemperatureC is double temperature
            ? Math.Round(temperature).ToString("0")
            : "--";
        VoltageValue.Text = telemetry.VoltageV is double voltage
            ? voltage.ToString("0.0")
            : "--";
        ChargePowerValue.Text = telemetry.ChargePowerW is double charge
            ? Math.Round(charge).ToString("0")
            : "--";
        DischargePowerValue.Text = telemetry.DischargePowerW is double discharge
            ? Math.Round(discharge).ToString("0")
            : "--";
        DesignCapacityValue.Text = telemetry.DesignCapacityMWh is uint design
            ? (design / 1000.0).ToString("0.0")
            : "--";
        FullCapacityValue.Text = telemetry.FullChargeCapacityMWh is uint full
            ? (full / 1000.0).ToString("0.0")
            : "--";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    private static int? ReadBatteryPercent()
    {
        // 优先用内核接口：Win32_Battery 在这台机器上经常拿不到值。
        if (GetSystemPowerStatus(out SystemPowerStatus status) &&
            status.BatteryLifePercent != 255)
        {
            return status.BatteryLifePercent;
        }

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT EstimatedChargeRemaining FROM Win32_Battery");
            foreach (ManagementObject item in searcher.Get())
            {
                if (item["EstimatedChargeRemaining"] is uint value)
                {
                    return (int)value;
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private void Health_Click(object? sender, EventArgs e)
    {
        if (_busy || sender is not ModeCard card || card.Tag is not string tag ||
            !int.TryParse(tag, out int percent))
        {
            return;
        }

        if (_ec is not { IsOpen: true })
        {
            StatusLine.Error(StatusText, "EC 未连接");
            return;
        }

        _busy = true;
        StatusLine.Clear(StatusText);

        _ = Task.Run(() =>
        {
            bool ok = _ec.SetChargeLimit(percent, out string log);
            _queue.TryEnqueue(() =>
            {
                _busy = false;
                if (ok)
                {
                    StatusLine.Clear(StatusText);
                }
                else
                {
                    StatusLine.Error(StatusText, $"写入失败 · {log}");
                }

                Refresh();
            });
        });
    }

    /// <summary>
    /// 限充守护只控制后台是否补写门控；关闭时不会主动把 0x7C3 改回 7，
    /// 避免用户在已限充状态下误以为上限被撤销。
    /// </summary>
    private void ChargeGuard_Toggled(object? sender, EventArgs e)
    {
        if (_syncing)
        {
            return;
        }

        bool target = ChargeGuardSwitch.IsOn;
        AppSettings.BatteryLimitGuard = target;
        if (!target)
        {
            StatusLine.Clear(StatusText);
            return;
        }

        if (_ec is not { IsOpen: true })
        {
            StatusLine.Error(StatusText, "EC 未连接，守护会在连接后补写");
            return;
        }

        _ = Task.Run(() =>
        {
            bool ok = _ec.EnsureChargeGate(out string log);
            _queue.TryEnqueue(() =>
            {
                if (ok)
                {
                    StatusLine.Clear(StatusText);
                }
                else
                {
                    StatusLine.Error(StatusText, log);
                }
            });
        });
    }

    private void Usb_Toggled(object? sender, EventArgs e)
    {
        if (_syncing)
        {
            return;
        }

        ToggleTriggerBit(UsbSwitch, "关机 USB 供电", 0x10,
            on => AppSettings.UsbChargeEnabled = on);
    }

    private void PowerOverlay_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag })
        {
            return;
        }

        WindowsPower.PowerOverlay target = tag switch
        {
            "efficiency" => WindowsPower.PowerOverlay.Efficiency,
            "performance" => WindowsPower.PowerOverlay.Performance,
            _ => WindowsPower.PowerOverlay.Balanced
        };

        _ = Task.Run(() =>
        {
            bool ok = WindowsPower.SetOverlay(target, out string log);
            _queue.TryEnqueue(() =>
            {
                ApplyPowerOverlayStyles(ok ? target : WindowsPower.GetOverlay());
                if (ok)
                {
                    StatusLine.Clear(StatusText);
                }
                else
                {
                    StatusLine.Error(StatusText, log);
                }
            });
        });
    }

    private void ApplyPowerOverlayStyles(WindowsPower.PowerOverlay overlay)
    {
        Scheme scheme = MaterialColor.Current(ActualTheme == ElementTheme.Dark);
        var selectedFg = new SolidColorBrush(scheme.OnPrimaryContainer.ToColor());
        var idle = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var idleFg = new SolidColorBrush(scheme.OnSurfaceVariant.ToColor());

        Apply(OverlayEfficiencyButton, WindowsPower.PowerOverlay.Efficiency);
        Apply(OverlayBalancedButton, WindowsPower.PowerOverlay.Balanced);
        Apply(OverlayPerformanceButton, WindowsPower.PowerOverlay.Performance);

        void Apply(Button button, WindowsPower.PowerOverlay option)
        {
            // 选中底色只由滑动指示器绘制；按钮自身保持透明，避免出现两个胶囊。
            bool active = overlay == option;
            button.Background = idle;
            button.Foreground = active ? selectedFg : idleFg;
        }

        // M3E 液态指示器：宽度贴槽，只有 X 走弹簧。
        Button target = overlay switch
        {
            WindowsPower.PowerOverlay.Efficiency => OverlayEfficiencyButton,
            WindowsPower.PowerOverlay.Performance => OverlayPerformanceButton,
            _ => OverlayBalancedButton
        };
        SegmentPill.Move(OverlayIndicator, OverlaySegmentHost, target,
            OverlayIndicatorTransform, animate: true);
    }

    private void AcBoot_Toggled(object? sender, EventArgs e)
    {
        if (_syncing)
        {
            return;
        }

        if (_ec is not { IsOpen: true })
        {
            AcBootSwitch.IsOn = false;
            return;
        }

        bool target = AcBootSwitch.IsOn;
        _ = Task.Run(() =>
        {
            bool ok = _ec.TryRead(EcService.AddrAcRecovery, out byte cur, out _) &&
                      _ec.TryWrite(EcService.AddrAcRecovery,
                          target ? (byte)(cur | 0x08) : (byte)(cur & ~0x08), out _);
            _queue.TryEnqueue(() =>
            {
                if (!ok)
                {
                    AcBootSwitch.IsOn = !target;
                    StatusLine.Error(StatusText, "写入失败");
                }
                else
                {
                    AppSettings.AcBootEnabled = target;
                    StatusLine.Clear(StatusText);
                }
            });
        });
    }

    private void ToggleTriggerBit(M3Switch toggle, string label, byte bit, Action<bool>? onSuccess = null)
    {
        if (_ec is not { IsOpen: true })
        {
            toggle.IsOn = false;
            return;
        }

        bool target = toggle.IsOn;
        _ = Task.Run(() =>
        {
            bool ok = _ec.TryRead(EcService.AddrTriggerByte, out byte cur, out _) &&
                      _ec.TryWrite(EcService.AddrTriggerByte,
                          target ? (byte)(cur | bit) : (byte)(cur & ~bit), out _);
            _queue.TryEnqueue(() =>
            {
                if (!ok)
                {
                    toggle.IsOn = !target;
                    StatusLine.Error(StatusText, "写入失败");
                }
                else
                {
                    onSuccess?.Invoke(target);
                    StatusLine.Clear(StatusText);
                }
            });
        });
    }
}

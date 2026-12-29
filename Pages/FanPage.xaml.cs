using System;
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

public sealed partial class FanPage : UserControl
{
    private readonly DispatcherQueue _queue;
    private readonly FanSafetyService _safety = new();
    private readonly RotatingFan _fanRotation;
    private EcService? _ec;
    private ProfileStore? _profiles;
    private EcService.FanTable? _table;
    private DispatcherTimer? _rpmTimer;
    private bool _gpu;
    private bool _hoverCpu;
    private bool _hoverGpu;
    private bool _safetySyncing;
    private int? _rampDelayMs;
    private Spring.Handle? _cpuWidthHandle;
    private Spring.Handle? _gpuWidthHandle;
    private DispatcherTimer? _segmentPulseTimer;
    private bool _rampPlaced;
    private int? _rampTier;
    private int _rampPlaceRetries;

    public FanPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        _fanRotation = new RotatingFan(HeaderFanIcon, 0.02);
        Loaded += (_, _) =>
        {
            Reload();
            StartRpmTimer();
            // 首次显示就要体现“选中段更宽”；否则要等 hover 才触发权重计算。
            _queue.TryEnqueue(() => AnimateSegmentWeights());
        };
        Unloaded += (_, _) =>
        {
            // 过热保护是后台保护，不随页面卸载关闭；只有用户手动关闭或退出程序才停。
            StopRpmTimer();
        };
        ActualThemeChanged += (_, _) => ApplyColors();
        Editor.DutyChanged += (_, _) => UpdateStatus();
        _safety.StatusChanged += OnSafetyStatus;

        PressFeedback.Attach(CpuTab, 1.04, 0.96);
        PressFeedback.Attach(GpuTab, 1.04, 0.96);
        PressFeedback.Attach(ApplyButton, 1.04, 0.96);
        PressFeedback.Attach(ReloadButton, 1.04, 0.96);
        PressFeedback.Attach(ResetButton, 1.04, 0.96);
        PressFeedback.Attach(RestoreAutoButton, 1.04, 0.96);
        CpuTab.Background = new SolidColorBrush();
        CpuTab.Foreground = new SolidColorBrush();
        GpuTab.Background = new SolidColorBrush();
        GpuTab.Foreground = new SolidColorBrush();
        RampSlowButton.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        RampSlowButton.Foreground = new SolidColorBrush();
        RampStandardButton.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        RampStandardButton.Foreground = new SolidColorBrush();
        RampFastButton.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        RampFastButton.Foreground = new SolidColorBrush();
        RampSegmentHost.SizeChanged += (_, _) => PlaceRampIndicator(false);
        RampSegmentHost.LayoutUpdated += RampSegment_LayoutUpdated;

        // 悬浮也让位：鼠标指到哪一段，哪一段变宽，另一段等量收缩。
        CpuTab.PointerEntered += (_, _) => SetHover(true, true);
        CpuTab.PointerExited += (_, _) => SetHover(true, false);
        GpuTab.PointerEntered += (_, _) => SetHover(false, true);
        GpuTab.PointerExited += (_, _) => SetHover(false, false);
    }

    public void Attach(EcService ec)
    {
        _ec = ec;
        _safety.Attach(ec);
        Reload();
    }

    /// <summary>MainWindow 创建配置槽后回填，用于把应用过的曲线记到活动槽。</summary>
    public void AttachProfiles(ProfileStore profiles) => _profiles = profiles;

    /// <summary>主窗口传感器就绪后注入；过热保护尽量复用这份传感器。</summary>
    public void AttachSensors(SensorService? sensors)
    {
        _safety.AttachSensors(sensors);
        if (AppSettings.FanSafetyEnabled && !_safety.IsEnabled)
        {
            if (!_safety.SetEnabled(true))
            {
                _safetySyncing = true;
                SafetySwitch.IsOn = false;
                _safetySyncing = false;
            }
        }
    }

    public bool IsFanSafetyEnabled => _safety.IsEnabled;

    /// <summary>切页时启动/停止转速轮询，隐藏页不再读 EC。</summary>
    public void SetActive(bool active)
    {
        if (active)
        {
            StartRpmTimer();
            RefreshRpm();
            Reload();
        }
        else
        {
            StopRpmTimer();
        }
    }

    private void StartRpmTimer()
    {
        if (_rpmTimer is not null)
        {
            _rpmTimer.Start();
            return;
        }

        _rpmTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _rpmTimer.Tick += (_, _) => RefreshRpm();
        _rpmTimer.Start();
        RefreshRpm();
    }

    private void StopRpmTimer()
    {
        _rpmTimer?.Stop();
        _fanRotation.Suspend();
    }

    private void RefreshRpm()
    {
        if (_ec is not { IsOpen: true } || _rpmTimer is null)
        {
            return;
        }

        bool gpu = _gpu;
        _ = Task.Run(() =>
        {
            int? rpm = _ec.ReadFanRpm(gpu);
            _queue.TryEnqueue(() =>
            {
                if (gpu == _gpu)
                {
                    _fanRotation.Rpm = rpm ?? 0;
                }
            });
        });
    }

    private void Reload()
    {
        if (_ec is not { IsOpen: true })
        {
            StatusLine.Error(StatusText, "EC 未连接");
            return;
        }

        _ = Task.Run(() =>
        {
            EcService.FanTable? table = _ec.ReadFanTable();
            int? rampDelayMs = _ec.ReadFanRampDelayMs();
            if (table is not null && !FanBaseline.Exists)
            {
                FanBaseline.Save(table);
            }

            _queue.TryEnqueue(() =>
            {
                _table = table;
                ApplyRampSelection(rampDelayMs);
                if (table is null)
                {
                    StatusLine.Error(StatusText, "读取曲线失败");
                    return;
                }

                ApplyColors();
                LoadEditor(false);
                StatusLine.Clear(StatusText);
            });
        });
    }

    private void LoadEditor(bool animate)
    {
        if (_table is null)
        {
            return;
        }

        if (_gpu)
        {
            Editor.SetCurve(_table.GpuDuty, _table.GpuUp, animate);
        }
        else
        {
            Editor.SetCurve(_table.CpuDuty, _table.CpuUp, animate);
        }
    }

    /// <summary>供主窗口主题色切换后重刷程序化画刷。</summary>
    public void ApplyThemeColors() => ApplyColors();

    private void ApplyColors()
    {
        bool dark = ActualTheme == ElementTheme.Dark;
        Scheme scheme = MaterialColor.Current(dark);

        Windows.UI.Color selected = scheme.PrimaryContainer.ToColor();
        Windows.UI.Color selectedForeground = scheme.OnPrimaryContainer.ToColor();
        Windows.UI.Color idleForeground = scheme.OnSurfaceVariant.ToColor();
        // Microsoft.UI.Colors.Transparent 是 #00FFFFFF（白色透明）。ThemeAnimator
        // 会先插值 RGB 再淡出 alpha，紫色→白色→消失，点击瞬间就闪一下灰白。
        // 透明目标必须用同色 alpha=0，只淡出透明度。
        Windows.UI.Color transparent = Windows.UI.Color.FromArgb(0, selected.R, selected.G, selected.B);

        // 连接组：外缘 20、内缝 8
        CpuTab.CornerRadius = new CornerRadius(20, 8, 8, 20);
        GpuTab.CornerRadius = new CornerRadius(8, 20, 20, 8);

        ThemeAnimator.To((SolidColorBrush)CpuTab.Background, _gpu ? transparent : selected);
        ThemeAnimator.To((SolidColorBrush)CpuTab.Foreground, _gpu ? idleForeground : selectedForeground);
        ThemeAnimator.To((SolidColorBrush)GpuTab.Background, _gpu ? selected : transparent);
        ThemeAnimator.To((SolidColorBrush)GpuTab.Foreground, _gpu ? selectedForeground : idleForeground);

        Editor.SetColors(
            scheme.Primary.ToColor(),
            scheme.OnSurfaceVariant.ToColor(),
            scheme.OnSurfaceVariant.ToColor());

        ApplyRampSelection(_rampDelayMs);
    }

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string tag)
        {
            return;
        }

        _gpu = tag == "gpu";
        // 点击后吃掉当前 hover 权重，让段宽能真正回落到基准；
        // 鼠标移出再移入时 hover 仍会生效。
        _hoverCpu = false;
        _hoverGpu = false;
        ApplyColors();
        LoadEditor(true);
        UpdateStatus();
        PulseSegmentWidth();
        RefreshRpm();
    }

    /// <summary>点击时选中段先扩张，再回落到基准宽度，形成一次“弹一下”。</summary>
    private void PulseSegmentWidth()
    {
        AnimateSegmentWeights(24);

        _segmentPulseTimer ??= new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(180)
        };
        _segmentPulseTimer.Tick -= SegmentPulse_Tick;
        _segmentPulseTimer.Tick += SegmentPulse_Tick;
        _segmentPulseTimer.Stop();
        _segmentPulseTimer.Start();
    }

    private void SegmentPulse_Tick(object? sender, object e)
    {
        _segmentPulseTimer?.Stop();
        AnimateSegmentWeights();
    }

    private void SetHover(bool cpu, bool on)
    {
        if (cpu)
        {
            _hoverCpu = on;
        }
        else
        {
            _hoverGpu = on;
        }

        AnimateSegmentWeights();
    }

    /// <summary>
    /// 分段权重让位：静息时两段等宽，点击时选中段短暂 +14 后回落；
    /// hover 只在当前基础上做 +8 的轻微增量，总宽守恒。
    /// </summary>
    private void AnimateSegmentWeights(double pulseGrow = 0)
    {
        const double baseWidth = 104;
        const double hoverGrow = 8;
        double cpuTarget = baseWidth;
        double gpuTarget = baseWidth;

        if (pulseGrow > 0)
        {
            if (_gpu)
            {
                gpuTarget += pulseGrow;
                cpuTarget -= pulseGrow;
            }
            else
            {
                cpuTarget += pulseGrow;
                gpuTarget -= pulseGrow;
            }
        }

        if (_hoverCpu && !_hoverGpu)
        {
            cpuTarget += hoverGrow;
            gpuTarget -= hoverGrow;
        }
        else if (_hoverGpu && !_hoverCpu)
        {
            gpuTarget += hoverGrow;
            cpuTarget -= hoverGrow;
        }

        _cpuWidthHandle?.Cancel();
        _gpuWidthHandle?.Cancel();
        // 宽度轴允许过冲：ζ=0.55 的液体回弹，而不是临界阻尼。
        _cpuWidthHandle = Spring.Start(CpuTab.Width > 0 ? CpuTab.Width : baseWidth,
            cpuTarget, 0.55, 450, v => CpuTab.Width = v);
        _gpuWidthHandle = Spring.Start(GpuTab.Width > 0 ? GpuTab.Width : baseWidth,
            gpuTarget, 0.55, 450, v => GpuTab.Width = v);
    }

    private void UpdateStatus() => StatusLine.Clear(StatusText);

    /// <summary>升速档位：慢 1000 ms / 标准 300 ms / 快 100 ms；0 为官方瞬时编码。</summary>
    private void ApplyRampSelection(int? delayMs)
    {
        _rampDelayMs = delayMs;
        int tier = delayMs switch
        {
            null => -1,
            0 => 2,
            <= 150 => 2,
            <= 500 => 1,
            _ => 0
        };

        bool dark = ActualTheme == ElementTheme.Dark;
        Scheme scheme = MaterialColor.Current(dark);
        Windows.UI.Color selectedForeground = scheme.OnPrimaryContainer.ToColor();
        Windows.UI.Color idleForeground = scheme.OnSurfaceVariant.ToColor();

        ApplyRampButton(RampSlowButton, tier == 0, selectedForeground, idleForeground);
        ApplyRampButton(RampStandardButton, tier == 1, selectedForeground, idleForeground);
        ApplyRampButton(RampFastButton, tier == 2, selectedForeground, idleForeground);

        bool first = !_rampPlaced;
        bool animate = _rampPlaced && _rampTier != tier;
        _rampTier = tier;
        PlaceRampIndicator(animate);
        _rampPlaced = true;
        if (first)
        {
            // 首次调用时按钮还没测量，等一轮布局后再放一次。
            _queue.TryEnqueue(() => PlaceRampIndicator(false));
        }

        RampStatusText.Text = delayMs is int milliseconds
            ? (milliseconds == 0 ? "瞬时" : $"{milliseconds} ms/步")
            : "--";
    }

    private static void ApplyRampButton(Button button, bool selected,
        Windows.UI.Color selectedForeground, Windows.UI.Color idleForeground)
    {
        ((SolidColorBrush)button.Foreground).Color =
            selected ? selectedForeground : idleForeground;
    }

    private void RampSegment_LayoutUpdated(object? sender, object e)
    {
        if (RampSegmentHost.ActualWidth <= 0)
        {
            return;
        }

        RampSegmentHost.LayoutUpdated -= RampSegment_LayoutUpdated;
        PlaceRampIndicator(false);
    }

    private void PlaceRampIndicator(bool animate)
    {
        Button? target = _rampDelayMs switch
        {
            0 => RampFastButton,
            int value when value <= 150 => RampFastButton,
            int value when value <= 500 => RampStandardButton,
            int => RampSlowButton,
            _ => null
        };

        if (target is null)
        {
            RampIndicator.Visibility = Visibility.Collapsed;
            return;
        }

        if (target.ActualWidth <= 0 || RampSegmentHost.ActualWidth <= 0)
        {
            // Loaded 时按钮还没测量；等布局完成后再放一次，最多重试几帧。
            if (_rampPlaceRetries++ < 6)
            {
                _queue.TryEnqueue(() => PlaceRampIndicator(animate));
            }

            return;
        }

        _rampPlaceRetries = 0;
        SegmentPill.Move(RampIndicator, RampSegmentHost, target,
            RampIndicatorTransform, animate);
    }

    private void Ramp_Click(object sender, RoutedEventArgs e)
    {
        if (_ec is not { IsOpen: true } || sender is not Button button ||
            button.Tag is not string tag || !int.TryParse(tag, out int milliseconds))
        {
            return;
        }

        RampStatusText.Text = "写入中…";
        _ = Task.Run(() =>
        {
            bool ok = _ec.SetFanRampDelayMs(milliseconds, out string log);
            int? actual = _ec.ReadFanRampDelayMs();
            _queue.TryEnqueue(() =>
            {
                ApplyRampSelection(actual ?? (ok ? milliseconds : _rampDelayMs));
                if (ok)
                {
                    AppSettings.FanRampDelayMs = actual ?? milliseconds;
                    StatusLine.Clear(StatusText);
                }
                else
                {
                    StatusLine.Error(StatusText, $"升速写入失败 · {log}");
                }
            });
        });
    }

    private void OnSafetyStatus(object? sender, FanSafetyStatus status)
    {
        _queue.TryEnqueue(() =>
        {
            SafetyStatusText.Text = status.Message;
            _safetySyncing = true;
            SafetySwitch.IsOn = status.Enabled;
            _safetySyncing = false;
        });
    }

    private void Safety_Toggled(object? sender, EventArgs e)
    {
        if (_safetySyncing)
        {
            return;
        }

        bool target = SafetySwitch.IsOn;
        if (!_safety.SetEnabled(target))
        {
            _safetySyncing = true;
            SafetySwitch.IsOn = !target;
            _safetySyncing = false;
            return;
        }

        AppSettings.FanSafetyEnabled = target;
    }

    /// <summary>读回本机基线（或当前模式的官方表）直接写回，并清除手动曲线隔离位。</summary>
    private async void RestoreAuto_Click(object sender, RoutedEventArgs e)
    {
        if (_ec is not { IsOpen: true })
        {
            StatusLine.Error(StatusText, "EC 未连接");
            return;
        }

        if (!await M3Dialog.ShowAsync(
                "恢复自动风扇？",
                "会写回本机风扇基线、清除手动曲线隔离位，并把升速恢复为标准档。",
                "恢复", "取消"))
        {
            return;
        }

        RestoreAutoButton.IsEnabled = false;
        StatusLine.Clear(StatusText);

        _ = Task.Run(() =>
        {
            int mode = _ec.ReadPerformanceMode() ?? 1;
            EcService.FanTable baseline = FanBaseline.Load() ?? FanDefaults.ForMode(Math.Clamp(mode, 0, 2));
            bool tableOk = _ec.ApplyFanTable(baseline, out string tableLog);

            // 清除 FAN_ISOLATED bit7：让 EC 重新使用自动温控。
            bool isolatedOk = _ec.TryRead(EcService.AddrFanIsolated, out byte isolated, out _) &&
                              _ec.TryWrite(EcService.AddrFanIsolated, (byte)(isolated & 0x7F), out _);
            bool customOk = _ec.TryWrite(EcService.AddrCustomMode, 0x40, out _);
            _ec.SetFanRampDelayMs(EcService.DefaultFanRampDelayMs, out _);
            // 恢复自动时清掉用户覆盖，让各性能模式重新使用自己的默认升速。
            AppSettings.FanRampDelayMs = null;

            EcService.FanTable? current = _ec.ReadFanTable();
            int? rampAfter = _ec.ReadFanRampDelayMs();

            _queue.TryEnqueue(() =>
            {
                RestoreAutoButton.IsEnabled = true;
                if (current is not null)
                {
                    _table = current;
                    LoadEditor(false);
                }

                ApplyRampSelection(rampAfter);
                if (tableOk && isolatedOk && customOk)
                {
                    StatusLine.Clear(StatusText);
                }
                else
                {
                    StatusLine.Error(StatusText, $"恢复自动未完全成功 · {tableLog}");
                }
            });
        });
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_ec is not { IsOpen: true } || _table is null)
        {
            StatusLine.Error(StatusText, "EC 未连接");
            return;
        }

        if (!await M3Dialog.ShowAsync(
                "写入风扇曲线？",
                "会写入 16 档温度阈值与 duty 并提交 latch。写入期间风扇可能短暂变化。",
                "写入", "取消"))
        {
            return;
        }

        byte[] duty = Editor.Duty;
        EcService.FanTable table = _table;
        bool gpu = _gpu;
        ApplyButton.IsEnabled = false;
        StatusLine.Clear(StatusText);

        _ = Task.Run(() =>
        {
            if (gpu)
            {
                Array.Copy(duty, table.GpuDuty, 16);
            }
            else
            {
                Array.Copy(duty, table.CpuDuty, 16);
            }

            bool ok = _ec.ApplyFanTable(table, out string log);
            if (ok)
            {
                _profiles?.UpdateActive(slot => slot.CopyFanTable(table));
            }

            _queue.TryEnqueue(() =>
            {
                ApplyButton.IsEnabled = true;
                if (ok)
                {
                    StatusLine.Clear(StatusText);
                }
                else
                {
                    StatusLine.Error(StatusText, $"写入失败 · {log}");
                }
            });
        });
    }

    private void Reload_Click(object sender, RoutedEventArgs e) => Reload();

    /// <summary>
    /// 恢复 X6AR55 出厂 balanced 曲线到编辑器（不写 EC，需再点应用曲线提交）。
    /// </summary>
    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        EcService.FanTable? baseline = FanBaseline.Load();

        if (baseline is not null)
        {
            if (_gpu)
            {
                Editor.SetCurve(baseline.GpuDuty, baseline.GpuUp);
            }
            else
            {
                Editor.SetCurve(baseline.CpuDuty, baseline.CpuUp);
            }

            StatusLine.Clear(StatusText);
            return;
        }

        // 没有基线时退回社区采集表，并提示。
        if (_gpu)
        {
            Editor.SetCurve(FanDefaults.GpuDuty, FanDefaults.GpuUp);
        }
        else
        {
            Editor.SetCurve(FanDefaults.CpuDuty, FanDefaults.CpuUp);
        }

        StatusLine.Clear(StatusText);
    }
}

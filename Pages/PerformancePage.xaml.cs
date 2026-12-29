using System;
using System.Threading.Tasks;
using MechControl.Motion;
using MechControl.Services;
using MechControl.Theme;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using MechControl.Controls;
using Windows.UI;

namespace MechControl.Pages;

public sealed partial class PerformancePage : UserControl
{
    private readonly DispatcherQueue _queue;
    private readonly GpuService _gpu = new();
    private EcService? _ec;
    private ProfileStore? _profiles;
    private int _mode = 1;
    private bool _busy;
    private bool _oc;
    private bool _ocReading;
    private bool _ocSyncing;
    private bool _ocSliderSyncing;
    private readonly DispatcherTimer _ocApplyTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private bool _fanBoost;
    private bool _syncingFanBoost;
    private int _customPl1 = 75;
    private int _customPl2 = 85;
    private int _customPl4 = 145;
    private int _customTcc;
    private int _presetMode = 1;
    private int _presetPl1 = 75;
    private int _presetPl2 = 85;
    private int _presetPl4 = 145;
    private int _presetTcc = 10;
    private bool _presetEnabled;
    private bool _presetSync;
    private bool _presetLoadedOnce;
    private bool _presetExpanded;
    private Spring.Handle? _presetExpandHandle;
    private int _turboSubMode = TurboSubModeService.Read();
    private bool _refreshing;
    private readonly DispatcherTimer _modeTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    public PerformancePage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();

        // 偏移范围对齐官方控制中心：核心 0–250、显存 0–1000 MHz。
        OcCoreSlider.Minimum = 0;
        OcCoreSlider.Maximum = 250;
        OcCoreSlider.StepFrequency = 5;
        OcMemSlider.Minimum = 0;
        OcMemSlider.Maximum = 1000;
        OcMemSlider.StepFrequency = 10;

        OcCoreSlider.ValueFormatter = v => $"{(v > 0 ? "+" : "")}{Math.Round(v):0} MHz";
        OcMemSlider.ValueFormatter = v => $"{(v > 0 ? "+" : "")}{Math.Round(v):0} MHz";

        _ocSliderSyncing = true;
        OcCoreSlider.Value = AppSettings.GpuOcCore;
        OcMemSlider.Value = AppSettings.GpuOcMemory;
        _ocSliderSyncing = false;
        UpdateOcLabels();

        OcCoreSlider.ValueChanged += OcSlider_ValueChanged;
        OcMemSlider.ValueChanged += OcSlider_ValueChanged;

        _ocApplyTimer.Tick += (_, _) =>
        {
            _ocApplyTimer.Stop();
            ApplyOcFromSliders();
        };
        Loaded += (_, _) =>
        {
            Refresh();
            _modeTimer.Start();
        };
        Unloaded += (_, _) => _modeTimer.Stop();

        // 物理性能键、官方控制中心或其他实例都可能改 EC；页面可见时定期对齐 UI。
        _modeTimer.Tick += (_, _) =>
        {
            if (Visibility == Visibility.Visible && !_busy &&
                CustomPanel.Visibility != Visibility.Visible)
            {
                Refresh();
            }
        };

        foreach (Button button in new[]
                 { Pl1Minus, Pl1Plus, Pl2Minus, Pl2Plus, Pl4Minus, Pl4Plus, TccMinus, TccPlus })
        {
            PressFeedback.Attach(button, 1.05, 0.95);
        }

        PressFeedback.Attach(ApplyCustom, 1.04, 0.96);
        PressFeedback.Attach(ApplyPreset, 1.04, 0.96);
        PressFeedback.Attach(PresetOfficeTab, 0.96, 0.96);
        PressFeedback.Attach(PresetBalanceTab, 0.96, 0.96);
        PressFeedback.Attach(PresetTurboTab, 0.96, 0.96);
        PressFeedback.Attach(PresetToggle, 0.92, 0.92);

        LoadPreset(1);

        foreach (ModeCard card in new[] { CardOffice, CardBalanced, CardTurbo, CardCustom })
        {
            card.HoverChanged += Card_Hover;
        }
    }

    private ModeCard? _hoveredCard;

    private void Card_Hover(object? sender, bool entered)
    {
        if (sender is not ModeCard card)
        {
            return;
        }

        if (entered)
        {
            _hoveredCard = card;
            AnimateWeights(card);
            return;
        }

        if (_hoveredCard != card)
        {
            return;
        }

        // 延迟一帧：如果指针直接移到相邻卡，Entered 会先设置新的 hover 卡，避免回弹抖动。
        DispatcherQueue.GetForCurrentThread().TryEnqueue(() =>
        {
            if (_hoveredCard == card)
            {
                _hoveredCard = null;
                AnimateWeights(null);
            }
        });
    }

    public void Attach(EcService ec)
    {
        if (_ec is not null)
        {
            _ec.FanBoostChanged -= OnFanBoostChanged;
        }

        _ec = ec;
        _ec.FanBoostChanged += OnFanBoostChanged;
        Refresh();
    }

    private void OnFanBoostChanged(bool enabled)
    {
        _queue.TryEnqueue(() =>
        {
            _fanBoost = enabled;
            if (FanBoostSwitch.IsOn != enabled)
            {
                _syncingFanBoost = true;
                FanBoostSwitch.IsOn = enabled;
                _syncingFanBoost = false;
            }

            ApplyModeStyles();
        });
    }

    /// <summary>MainWindow 创建配置槽后回填，用于把实时改动记到活动槽。</summary>
    public void AttachProfiles(ProfileStore profiles) => _profiles = profiles;

    private void Refresh()
    {
        if (_ec is not { IsOpen: true } || _refreshing)
        {
            return;
        }

        _refreshing = true;
        _ = Task.Run(() =>
        {
            int mode = _ec.ReadPerformanceMode() ?? -1;
            var limits = _ec.ReadPowerLimits(Math.Clamp(mode, 0, 2));

            _queue.TryEnqueue(() =>
            {
                _refreshing = false;
                if (mode >= 0)
                {
                    _mode = mode;
                }

                // 官方控制台可能改过子模式，刷新时重新对齐。
                _turboSubMode = TurboSubModeService.Read();
                if (!_presetLoadedOnce && _mode is >= 0 and <= 2)
                {
                    _presetLoadedOnce = true;
                    LoadPreset(_mode);
                }

                ApplyModeStyles();
                ModeNameText.Text = ModeName(_mode);
                Pl1Value.Text = limits?.Pl1.ToString() ?? "--";
                Pl2Value.Text = limits?.Pl2.ToString() ?? "--";
                Pl4Value.Text = limits?.Pl4.ToString() ?? "--";
                CustomPanel.Visibility = _mode == 3 ? Visibility.Visible : Visibility.Collapsed;
            });
        });
    }

    public void ApplyThemeColors() => ApplyModeStyles();

    private void ApplyModeStyles()
    {
        bool dark = ActualTheme == ElementTheme.Dark;
        Scheme scheme = MaterialColor.Current(dark);

        CardOffice.IsSelected = _mode == 0;
        CardBalanced.IsSelected = _mode == 1;
        CardTurbo.IsSelected = _mode == 2;
        CardCustom.IsSelected = _mode == 3;
        CardTurbo.BadgeLabel = _oc ? "OC ON" : "OC OFF";

        OcSwitch.IsOn = _oc;
        RefreshOcReadout();
        FanBoostSwitch.IsOn = _fanBoost;

        // 官方接管后 ItemSupport 键可能不存在，不能因此把两个子模式藏掉；
        // 只要当前是狂暴就显示，写入时再创建注册表值。
        TurboSubModePanel.Visibility = _mode == 2
            ? Visibility.Visible
            : Visibility.Collapsed;
        TurboSubModeHint.Text = TurboSubModeService.Description(_turboSubMode);

        var selectedBackground = new SolidColorBrush(scheme.PrimaryContainer.ToColor());
        var selectedForeground = new SolidColorBrush(scheme.OnPrimaryContainer.ToColor());
        var idleForeground = new SolidColorBrush(scheme.OnSurfaceVariant.ToColor());
        var transparent = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        ApplySubModeButton(TurboSilentButton, _turboSubMode == TurboSubModeService.Silent,
            selectedForeground, idleForeground, transparent);
        ApplySubModeButton(TurboExtremeButton, _turboSubMode == TurboSubModeService.Extreme,
            selectedForeground, idleForeground, transparent);
        UpdateTurboSubModeIndicator(selectedBackground);
        ApplyPresetStyles();
    }

    private static void ApplySubModeButton(Button button, bool selected,
        Brush selectedForeground, Brush idleForeground, Brush transparent)
    {
        button.Background = transparent;
        button.Foreground = selected ? selectedForeground : idleForeground;
    }

    /// <summary>液态分段：宽度贴住槽位，只有 X 走弹簧。</summary>
    private void UpdateTurboSubModeIndicator(Brush background)
    {
        TurboSubModeIndicator.Background = background;
        Button targetButton = _turboSubMode == TurboSubModeService.Extreme
            ? TurboExtremeButton : TurboSilentButton;
        SegmentPill.Move(TurboSubModeIndicator, TurboSubModeSegmentHost, targetButton,
            TurboSubModeIndicatorTransform, animate: true);
    }

    private void TurboSubMode_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not Button { Tag: string tag } ||
            !int.TryParse(tag, out int subMode) ||
            subMode is not (TurboSubModeService.Silent or TurboSubModeService.Extreme))
        {
            return;
        }

        if (subMode == _turboSubMode)
        {
            return;
        }

        _turboSubMode = subMode;
        bool saved = TurboSubModeService.Write(subMode);
        ApplyModeStyles();

        if (_mode != 2 || _ec is not { IsOpen: true })
        {
            if (!saved)
            {
                StatusLine.Error(StatusText,
                    $"无法写入官方子模式开关，当前仍为{TurboSubModeService.Name(subMode)}");
            }
            else
            {
                StatusLine.Clear(StatusText);
            }

            return;
        }

        _busy = true;
        StatusLine.Clear(StatusText);
        _ = Task.Run(() =>
        {
            bool ok = _ec.ApplyPerformanceMode(2, subMode, out string log);
            if (ok)
            {
                WindowsPower.SetOverlayForMode(2, subMode, out _);
                _profiles?.UpdateActive(slot => slot.PerformanceMode = 2);
            }

            _queue.TryEnqueue(() =>
            {
                _busy = false;
                if (ok)
                {
                    StatusLine.Clear(StatusText);
                }
                else
                {
                    StatusLine.Error(StatusText, $"子模式应用失败 · {log}");
                }

                Refresh();
            });
        });
    }

    private void Card_Click(object? sender, EventArgs e)
    {
        if (_busy || sender is not ModeCard card || card.Tag is not string tag ||
            !int.TryParse(tag, out int mode))
        {
            return;
        }

        AnimateWeights(card);
        card.PlayGlyphAction();

        if (mode == 3)
        {
            _mode = 3;
            ApplyModeStyles();
            CustomPanel.Visibility = Visibility.Visible;
            StatusLine.Clear(StatusText);
            return;
        }

        if (_ec is not { IsOpen: true })
        {
            StatusLine.Error(StatusText, "EC 未连接，无法写入。");
            return;
        }

        _busy = true;
        StatusLine.Clear(StatusText);

        _ = Task.Run(() =>
        {
            bool ok = _ec.ApplyPerformanceMode(mode, _turboSubMode, out string log);
            if (ok)
            {
                // 与 OpenRevo 对齐：静音狂暴配最佳能效，高能狂暴配最佳性能。
                WindowsPower.SetOverlayForMode(mode, _turboSubMode, out _);

                // 实时改动写回活动槽，重启后按最后一次使用状态重放。
                _profiles?.UpdateActive(slot => slot.PerformanceMode = mode);
            }

            _queue.TryEnqueue(() =>
            {
                _busy = false;
                if (ok)
                {
                    _mode = mode;
                    ApplyModeStyles();
                    ModeNameText.Text = ModeName(mode);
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

    private readonly Dictionary<ModeCard, Spring.Handle> _widthSprings = new();

    /// <summary>权重让位：悬停/选中卡变宽，其余等量收缩，总宽守恒。每张卡只保留一个活动弹簧。</summary>
    private void AnimateWeights(ModeCard? emphasized)
    {
        const double baseWidth = 190;
        const double grow = 14;
        ModeCard[] cards = { CardOffice, CardBalanced, CardTurbo, CardCustom };

        ModeCard? focus = emphasized ?? cards.FirstOrDefault(c => c.IsSelected);
        double shrink = grow / (cards.Length - 1);

        foreach (ModeCard card in cards)
        {
            double target = card == focus ? baseWidth + grow : baseWidth - shrink;

            if (_widthSprings.TryGetValue(card, out Spring.Handle? previous))
            {
                previous.Cancel();
            }

            // 过冲回弹，做出液体让位的重量感。
            _widthSprings[card] = Spring.Start(card.Width, target, 0.55, 480, v => card.Width = v);
        }
    }

    private void LoadPreset(int mode)
    {
        _presetMode = mode;
        AppSettings.ModePowerPreset preset = AppSettings.GetModePreset(mode);
        _presetEnabled = preset.Enabled;
        _presetPl1 = preset.Pl1;
        _presetPl2 = preset.Pl2;
        _presetPl4 = preset.Pl4;
        _presetTcc = preset.TccOffset;

        _presetSync = true;
        PresetEnable.IsOn = _presetEnabled;
        _presetSync = false;

        UpdatePresetTexts();
        ApplyPresetStyles();
    }

    private void UpdatePresetTexts()
    {
        PresetPl1Text.Text = _presetPl1.ToString();
        PresetPl2Text.Text = _presetPl2.ToString();
        PresetPl4Text.Text = _presetPl4.ToString();
        PresetTccText.Text = _presetTcc.ToString();
    }

    private void PresetMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out int mode) &&
            mode is >= 0 and <= 2)
        {
            LoadPreset(mode);
        }
    }

    private void PresetEnable_Toggled(object? sender, EventArgs e)
    {
        if (!_presetSync)
        {
            _presetEnabled = PresetEnable.IsOn;
        }
    }

    private void PresetPl1_Minus(object sender, RoutedEventArgs e) => AdjustPreset(ref _presetPl1, -5, 25, 240);
    private void PresetPl1_Plus(object sender, RoutedEventArgs e) => AdjustPreset(ref _presetPl1, 5, 25, 240);
    private void PresetPl2_Minus(object sender, RoutedEventArgs e) => AdjustPreset(ref _presetPl2, -5, 25, 250);
    private void PresetPl2_Plus(object sender, RoutedEventArgs e) => AdjustPreset(ref _presetPl2, 5, 25, 250);
    private void PresetPl4_Minus(object sender, RoutedEventArgs e) => AdjustPreset(ref _presetPl4, -5, 45, 250);
    private void PresetPl4_Plus(object sender, RoutedEventArgs e) => AdjustPreset(ref _presetPl4, 5, 45, 250);
    private void PresetTcc_Minus(object sender, RoutedEventArgs e) => AdjustPreset(ref _presetTcc, -1, 0, 30);
    private void PresetTcc_Plus(object sender, RoutedEventArgs e) => AdjustPreset(ref _presetTcc, 1, 0, 30);

    private void AdjustPreset(ref int value, int delta, int min, int max)
    {
        value = Math.Clamp(value + delta, min, max);
        // 维持 PL1 ≤ PL2、PL4 ≥ PL2 + 20W 的硬件安全约束。
        _presetPl2 = Math.Max(_presetPl2, _presetPl1);
        _presetPl4 = Math.Max(_presetPl4, _presetPl2 + 20);
        UpdatePresetTexts();
    }

    private void ApplyPresetStyles()
    {
        Scheme scheme = MaterialColor.Current(ActualTheme == ElementTheme.Dark);
        var selected = new SolidColorBrush(scheme.PrimaryContainer.ToColor());
        var selectedFg = new SolidColorBrush(scheme.OnPrimaryContainer.ToColor());
        var idle = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var idleFg = new SolidColorBrush(scheme.OnSurfaceVariant.ToColor());

        foreach (Button button in new[] { PresetOfficeTab, PresetBalanceTab, PresetTurboTab })
        {
            bool active = button.Tag is string tag && int.TryParse(tag, out int m) && m == _presetMode;
            button.Background = active ? selected : idle;
            button.Foreground = active ? selectedFg : idleFg;
        }
    }

    private void ApplyPreset_Click(object sender, RoutedEventArgs e)
    {
        _presetPl1 = Math.Clamp(_presetPl1, 25, 240);
        _presetPl2 = Math.Clamp(Math.Max(_presetPl2, _presetPl1), 25, 250);
        _presetPl4 = Math.Clamp(Math.Max(_presetPl4, _presetPl2 + 20), 45, 250);
        _presetTcc = Math.Clamp(_presetTcc, 0, 30);

        AppSettings.SetModePreset(_presetMode,
            new AppSettings.ModePowerPreset(_presetEnabled, _presetPl1, _presetPl2, _presetPl4, _presetTcc));

        if (!_presetEnabled)
        {
            StatusLine.Clear(StatusText);
            return;
        }

        if (_ec is not { IsOpen: true })
        {
            StatusLine.Clear(StatusText);
            return;
        }

        StatusLine.Clear(StatusText);
        _ = Task.Run(() =>
        {
            bool ok = _ec.ApplyPerformanceMode(_presetMode, TurboSubModeService.Read(), out string log);
            _queue.TryEnqueue(() =>
            {
                if (ok)
                {
                    StatusLine.Clear(StatusText);
                }
                else
                {
                    StatusLine.Error(StatusText, $"预设应用失败 · {log}");
                }

                Refresh();
            });
        });
    }

    private void PresetToggle_Click(object sender, RoutedEventArgs e) => TogglePresetBody();

    private void SetPresetChevron(double progress)
    {
        double clamped = Math.Clamp(progress, 0, 1);
        PresetChevronRotate.Angle = 180 * clamped;
        string name = clamped >= 0.5 ? "收起每挡功耗预设" : "展开每挡功耗预设";
        AutomationProperties.SetName(PresetToggle, name);
        ToolTipService.SetToolTip(PresetToggle, name);
    }

    /// <summary>
    /// 展开/收起用尺寸轴临界阻尼弹簧（ζ1.0/k600），高度、透明度、箭头旋转
    /// 共用同一条 0→1 进度；折叠完成后才 Collapsed，避免占位。
    /// </summary>
    private void TogglePresetBody()
    {
        _presetExpanded = !_presetExpanded;

        if (_presetExpanded)
        {
            PresetBody.Visibility = Visibility.Visible;
            double width = PresetBody.ActualWidth > 0 ? PresetBody.ActualWidth : 800;
            PresetContent.Measure(new Windows.Foundation.Size(width, double.PositiveInfinity));
            double target = Math.Max(1, PresetContent.DesiredSize.Height);
            AnimatePresetBody(0, target);
        }
        else
        {
            AnimatePresetBody(PresetBody.Height, 0);
        }
    }

    private void AnimatePresetBody(double from, double to)
    {
        _presetExpandHandle?.Cancel();
        double span = Math.Max(1, Math.Abs(to - from));

        _presetExpandHandle = Spring.Start(from, to, 1.0, 600, v =>
        {
            double height = Math.Max(0, v);
            double progress = Math.Clamp(height / span, 0, 1);

            PresetBody.Height = height;
            PresetBody.Opacity = progress;
            SetPresetChevron(progress);
            PresetBody.Clip = new RectangleGeometry
            {
                Rect = new Windows.Foundation.Rect(
                    0, 0, Math.Max(1, PresetBody.ActualWidth), height)
            };

            if (!_presetExpanded && height < 0.5)
            {
                PresetBody.Visibility = Visibility.Collapsed;
            }
        }, () =>
        {
            PresetBody.Height = _presetExpanded ? to : 0;
            PresetBody.Opacity = _presetExpanded ? 1 : 0;
            SetPresetChevron(_presetExpanded ? 1 : 0);
            PresetBody.Clip = null;
            if (!_presetExpanded)
            {
                PresetBody.Visibility = Visibility.Collapsed;
            }
        });
    }

    private void Pl1_Minus(object sender, RoutedEventArgs e) => AdjustPl(ref _customPl1, -5, CustomPl1);
    private void Pl1_Plus(object sender, RoutedEventArgs e) => AdjustPl(ref _customPl1, 5, CustomPl1);
    private void Pl2_Minus(object sender, RoutedEventArgs e) => AdjustPl(ref _customPl2, -5, CustomPl2);
    private void Pl2_Plus(object sender, RoutedEventArgs e) => AdjustPl(ref _customPl2, 5, CustomPl2);
    private void Pl4_Minus(object sender, RoutedEventArgs e) => AdjustPl(ref _customPl4, -5, CustomPl4);
    private void Pl4_Plus(object sender, RoutedEventArgs e) => AdjustPl(ref _customPl4, 5, CustomPl4);
    private void Tcc_Minus(object sender, RoutedEventArgs e) => AdjustPl(ref _customTcc, -1, CustomTcc, 0, 30);
    private void Tcc_Plus(object sender, RoutedEventArgs e) => AdjustPl(ref _customTcc, 1, CustomTcc, 0, 30);

    private void AdjustPl(ref int value, int delta, TextBlock target, int min = 45, int max = 200)
    {
        value = Math.Clamp(value + delta, min, max);
        target.Text = value.ToString();
    }

    private void ApplyCustom_Click(object sender, RoutedEventArgs e)
    {
        if (_ec is not { IsOpen: true })
        {
            StatusLine.Error(StatusText, "EC 未连接，无法写入。");
            return;
        }

        int pl1 = _customPl1;
        int pl2 = _customPl2;
        int pl4 = _customPl4;
        int tcc = _customTcc;

        _ = Task.Run(() =>
        {
            bool ok = _ec.WriteCustomPowerLimits(
                (byte)pl1, (byte)pl2, (byte)pl4, (byte)tcc, out string log);
            string modeLog = string.Empty;
            bool applied = ok && _ec.ApplyCustomMode(out modeLog);
            if (applied)
            {
                _profiles?.UpdateActive(slot =>
                {
                    slot.PerformanceMode = 3;
                    slot.CustomPl1 = pl1;
                    slot.CustomPl2 = pl2;
                    slot.CustomPl4 = pl4;
                    slot.TccOffset = tcc;
                });
            }

            _queue.TryEnqueue(() =>
            {
                if (applied)
                {
                    _mode = 3;
                    ApplyModeStyles();
                    ModeNameText.Text = ModeName(3);
                    StatusLine.Clear(StatusText);
                }
                else
                {
                    StatusLine.Error(StatusText, $"写入失败 · {log} {modeLog}");
                }

                Refresh();
            });
        });
    }

    /// <summary>
    /// 读回驱动真实偏移并显示。开关只代表本进程写入过；驱动可能被重启/唤醒/其他工具清掉，
    /// 也可能在程序重启后仍保留，所以状态以这里读到的为准。
    /// </summary>
    private void RefreshOcReadout()
    {
        if (_ocReading)
        {
            return;
        }

        _ocReading = true;
        _ = Task.Run(() =>
        {
            bool ok = _gpu.TryGetClockOffsets(out int core, out int memory, out _);
            _queue.TryEnqueue(() =>
            {
                _ocReading = false;
                if (!ok)
                {
                    OcCurrentText.Text = "驱动当前偏移：读取失败";
                    return;
                }

                OcCurrentText.Text =
                    $"驱动当前偏移：核心 {core:+0;-0;0} MHz · 显存 {memory:+0;-0;0} MHz";

                // 开关跟随驱动真实状态：重启后驱动仍有偏移时，这里会把开关拉回 ON，
                // 不再出现“明明开着却显示关闭”。_ocSyncing 阻止 Toggled 再写一次驱动。
                bool active = core != 0 || memory != 0;
                if (active == _oc)
                {
                    return;
                }

                _oc = active;
                _ocSyncing = true;
                OcSwitch.IsOn = active;
                _ocSyncing = false;
                CardTurbo.BadgeLabel = active ? "OC ON" : "OC OFF";
            });
        });
    }

    private void UpdateOcLabels()
    {
        OcCoreValue.Text = $"{(int)Math.Round(OcCoreSlider.Value):+0;-0;0} MHz";
        OcMemValue.Text = $"{(int)Math.Round(OcMemSlider.Value):+0;-0;0} MHz";
    }

    private void OcSlider_ValueChanged(object? sender, M3SliderValueChangedEventArgs e)
    {
        if (_ocSliderSyncing)
        {
            return;
        }

        UpdateOcLabels();
        AppSettings.GpuOcCore = (int)Math.Round(OcCoreSlider.Value);
        AppSettings.GpuOcMemory = (int)Math.Round(OcMemSlider.Value);

        if (!_oc)
        {
            return;
        }

        // 拖动期间不逐帧写 NVAPI；停手 350ms 后应用一次。
        _ocApplyTimer.Stop();
        _ocApplyTimer.Start();
    }

    private void ApplyOcFromSliders()
    {
        if (!_oc)
        {
            return;
        }

        int core = (int)Math.Round(OcCoreSlider.Value);
        int memory = (int)Math.Round(OcMemSlider.Value);
        _ = Task.Run(() =>
        {
            bool ok = _gpu.SetClockOffsets(core, memory, out string log);
            if (!ok)
            {
                _queue.TryEnqueue(() => StatusLine.Error(StatusText, $"GPU 超频失败 · {log}"));
            }
        });
    }

    private void Oc_Toggled(object? sender, EventArgs e)
    {
        if (_ocSyncing)
        {
            return;
        }

        bool target = OcSwitch.IsOn;
        StatusLine.Clear(StatusText);
        _ocApplyTimer.Stop();

        if (target && _mode is not (2 or 3))
        {
            OcSwitch.IsOn = false;
            StatusLine.Error(StatusText, "超频仅在狂暴/自定义模式生效");
            return;
        }

        int core = target ? (int)Math.Round(OcCoreSlider.Value) : 0;
        int memory = target ? (int)Math.Round(OcMemSlider.Value) : 0;

        _ = Task.Run(() =>
        {
            bool ok = _gpu.SetClockOffsets(core, memory, out string log);

            _queue.TryEnqueue(() =>
            {
                if (ok)
                {
                    _oc = target;
                    GpuOcService.SetEnabled(target);
                    ApplyModeStyles();
                    StatusLine.Clear(StatusText);
                }
                else
                {
                    OcSwitch.IsOn = _oc;
                    StatusLine.Error(StatusText, $"GPU 超频失败 · {log}");
                }
            });
        });
    }

    private void FanBoost_Toggled(object? sender, EventArgs e)
    {
        if (_syncingFanBoost)
        {
            return;
        }

        if (_ec is not { IsOpen: true })
        {
            StatusLine.Error(StatusText, "EC 未连接，无法写入。");
            FanBoostSwitch.IsOn = _fanBoost;
            return;
        }

        bool target = FanBoostSwitch.IsOn;
        _ = Task.Run(() =>
        {
            bool ok = _ec.SetFanBoost(target, out string log);
            _queue.TryEnqueue(() =>
            {
                if (ok)
                {
                    _fanBoost = target;
                    FanBoostSwitch.IsOn = target;
                    ApplyModeStyles();
                    StatusLine.Clear(StatusText);
                }
                else
                {
                    FanBoostSwitch.IsOn = _fanBoost;
                    StatusLine.Error(StatusText, $"强冷写入失败 · {log}");
                }
            });
        });
    }

    private static string ModeName(int mode) => mode switch
    {
        0 => "办公",
        2 => "狂暴",
        3 => "自定义",
        _ => "均衡"
    };
}

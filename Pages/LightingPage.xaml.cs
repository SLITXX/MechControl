using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MechControl.Controls;
using MechControl.Motion;
using MechControl.Services;
using MechControl.Theme;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MechControl.Pages;

public sealed partial class LightingPage : UserControl
{
    private static readonly int[] FrameRates = { 15, 30, 45, 60 };
    private static readonly int[] IdleMinuteValues = { 0, 1, 5, 10, 30 };

    private readonly LightsService _lights = new();
    private readonly AudioReactiveService _audio = new();
    private bool _audioErrorShown;
    private readonly DispatcherQueue _queue;
    private readonly SemaphoreSlim _powerGate = new(1, 1);
    private readonly object _renderGate = new();

    // 灯效时间必须按真实时钟推进：HID 提交如果耗时 150ms，
    // 固定 +0.033 会让动画慢好几倍（预览看起来像卡住）。
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private DispatcherTimer? _renderTimer;
    private DispatcherTimer? _policyTimer;
    private DispatcherTimer? _bodySleepTimer;
    private bool _lightBarSleepOff;
    private bool _logoSleepOff;
    private Task? _cleanupTask;

    private EcService? _ec;
    private IteZoneService? _bodyLights;
    private bool _bodyInitialized;
    private DispatcherTimer? _bodyApplyTimer;
    private int _pendingBodyZone;
    private Color _lightBarColor = Color.FromArgb(255, 0, 229, 208);
    private Color _logoColor = Color.FromArgb(255, 255, 255, 255);
    private int _lightBarEffect = 1;
    private int _logoEffect = 1;

    private Button[] _effectButtons = Array.Empty<Button>();
    private Button[] _swatches = Array.Empty<Button>();
    private Button[] _directionButtons = Array.Empty<Button>();
    private Button[] _fpsButtons = Array.Empty<Button>();
    private Button[] _segmentButtons = Array.Empty<Button>();
    private Button[] _engineButtons = Array.Empty<Button>();
    private readonly List<EffectIconVisual> _hardwareIconVisuals = new();
    private readonly List<EffectIconVisual> _extraIconVisuals = new();
    private bool _directionPlaced;
    private string? _directionTag;
    private bool _enginePlaced;
    private string? _engineTag;

    private string _engine = "streamer";
    private int _hardwareEffect = 3;
    private bool _batteryFirmware = true;
    private bool _batteryEngineSwitched;
    private bool _ceremony = true;
    private bool _ceremonyActive;
    private bool _ceremonyForcedStreamer;
    private double _ceremonyStartedAt;
    private double _ceremonyUntil;
    private DispatcherTimer? _hardwareApplyTimer;

    private const double CeremonySeconds = 4.0;

    /// <summary>拔电自动切固件时只改变运行时引擎，不覆盖用户保存的选择。</summary>
    private string EffectiveEngine => _batteryEngineSwitched ? "hardware" : _engine;

    private string _effect = "static";
    private Color _color = Color.FromArgb(255, 0, 229, 208);
    private Dictionary<string, Color> _customKeyColors = new();
    private double _speed = 1.0;
    private bool _reverse;
    private bool _randomColors;
    private int _selectedFps = 30;
    private int _effectiveFps = 30;
    private int _idleMinutes;

    private volatile bool _powered;
    private volatile bool _policyOff;
    private volatile bool _active;
    private volatile bool _shutdown;
    private bool _loaded;
    private bool _autoStartRequested;
    private bool _autoStartDone;
    private bool _initializing;
    private bool _syncingBatteryOff;
    private readonly List<Spring.Handle> _sleepFlyoutHandles = new();
    private CompositeTransform? _sleepMenuTransform;
    private bool _busy;
    private bool _connecting;
    private bool _recovering;

    private Spring.Handle? _viewSpring;
    private Spring.Handle? _opacitySpring;
    private Spring.Handle? _outSpring;
    private Spring.Handle? _outFade;
    private string _currentView = "hub";

    private double _time;
    private double _lastClockSeconds;
    private long _fpsWindowStart;
    private int _fpsFrames;
    private int _slowSubmits;
    private double _measuredFps;
    private bool _fpsTakeover;
    private bool _fpsModeSet;
    private string _policyReason = string.Empty;
    private double _takeoverStartedAt;
    private double _bodyPolicyStartedAt;
    private bool _bodyPolicyStarted;

    public LightingPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();

        _effectButtons = new[]
        {
            EffectStatic, EffectBreath, EffectRainbow, EffectWave, EffectSparkle,
            EffectFlame, EffectRain, EffectMatrix, EffectRipple, EffectQuicksand, EffectCurrent
        };
        _swatches = new[]
        {
            ColorCyan, ColorBlue, ColorPurple, ColorPink, ColorOrange, ColorGreen, ColorWhite
        };
        _directionButtons = new[] { DirectionForward, DirectionReverse };
        _fpsButtons = new[] { Fps15, Fps30, Fps45, Fps60 };
        _engineButtons = new[] { EngineStreamer, EngineHardware };
        _segmentButtons = _directionButtons.Concat(_fpsButtons).ToArray();

        foreach (Button button in _engineButtons)
        {
            // 引擎段有独立滑块背景，按钮本身不再缩放。
            button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            button.Foreground = new SolidColorBrush();
        }

        EngineSegmentHost.SizeChanged += (_, _) => PlaceEngineIndicator(false);
        EngineSegmentHost.LayoutUpdated += EngineSegment_LayoutUpdated;
        BuildHardwareEffectGrid();
        _effectButtons = _effectButtons.Concat(BuildExtraEffectGrid()).ToArray();
        _effectButtons = _effectButtons.Concat(BuildOfficialEffectGrid()).ToArray();
        StreamerEffectsTitle.Text = $"推流灯效 · {_effectButtons.Length} 种";

        foreach (Button button in _directionButtons)
        {
            button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            button.Foreground = new SolidColorBrush();
        }

        DirectionSegmentHost.SizeChanged += (_, _) => PlaceDirectionIndicator(false);
        DirectionSegmentHost.LayoutUpdated += DirectionSegment_LayoutUpdated;

        foreach (Button button in _effectButtons)
        {
            PressFeedback.Attach(button, 1.04, 0.96);
            button.Background = new SolidColorBrush();
            button.Foreground = new SolidColorBrush();
        }

        foreach (Button swatch in _swatches)
        {
            PressFeedback.Attach(swatch, 0.96, 0.96);
        }

        foreach (Button segment in _segmentButtons)
        {
            // 方向段和发送频率段都有独立滑块背景，按钮自身不能再缩放，
            // 否则按下时高光比背景小一圈。
            if (_directionButtons.Contains(segment) || _fpsButtons.Contains(segment))
            {
                continue;
            }

            PressFeedback.Attach(segment, 0.96, 0.96);
        }

        foreach (Button card in new[] { HubKeyboardCard, HubLightBarCard, HubLogoCard })
        {
            PressFeedback.Attach(card, 1.02, 0.97);
        }

        PressFeedback.Attach(CustomKeyboardButton, 1.02, 0.97);

        PressFeedback.Attach(BackButton, 0.94, 0.94);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += (_, _) =>
        {
            if (_loaded)
            {
                ApplyStyles();
            }
        };

        _hardwareApplyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _hardwareApplyTimer.Tick += (_, _) =>
        {
            _hardwareApplyTimer?.Stop();
            if (_powered && !_policyOff && EffectiveEngine == "hardware")
            {
                _ = ApplyHardwareAsync();
            }
        };
    }

    /// <summary>固件灯效网格：11 个 MCU 内置效果，两列，卡片结构与推流灯效保持一致。</summary>
    private void BuildHardwareEffectGrid()
    {
        HardwareEffectsTitle.Text = $"固件灯效 · {LightsService.HardwareEffects.Length} 种";
        HardwareEffectHost.Children.Clear();
        HardwareEffectHost.RowDefinitions.Clear();
        HardwareEffectHost.ColumnDefinitions.Clear();
        HardwareEffectHost.ColumnDefinitions.Add(new ColumnDefinition
            { Width = new GridLength(1, GridUnitType.Star) });
        HardwareEffectHost.ColumnDefinitions.Add(new ColumnDefinition
            { Width = new GridLength(1, GridUnitType.Star) });

        int rows = (LightsService.HardwareEffects.Length + 1) / 2;
        for (int row = 0; row < rows; row++)
        {
            HardwareEffectHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        var style = (Style)Resources["EffectCardStyle"];
        Scheme scheme = MaterialColor.Current(ActualTheme == ElementTheme.Dark);
        var iconBackground = new SolidColorBrush(scheme.PrimaryContainer.ToColor());
        var iconForeground = new SolidColorBrush(scheme.OnPrimaryContainer.ToColor());

        for (int i = 0; i < LightsService.HardwareEffects.Length; i++)
        {
            (int id, string name, string description) = LightsService.HardwareEffects[i];
            var button = new MorphButton
            {
                Style = style,
                KeepMorphedWhenSelected = true,
                IdleCornerRadius = 16,
                MorphRadius = 16,
                Tag = id,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            EffectIconVisual icon = EffectIconFactory.Create(
                HardwareIconKey(id), iconBackground, iconForeground);
            _hardwareIconVisuals.Add(icon);

            var texts = new StackPanel
            {
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 2
            };
            texts.Children.Add(new TextBlock
            {
                Text = name,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold
            });
            texts.Children.Add(new TextBlock
            {
                Text = description,
                FontSize = 11,
                Opacity = 0.5,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(texts, 1);

            grid.Children.Add(icon.Root);
            grid.Children.Add(texts);
            button.Content = grid;
            button.Click += HardwareEffect_Click;
            PressFeedback.Attach(button, 1.04, 0.96);
            Grid.SetRow(button, i / 2);
            Grid.SetColumn(button, i % 2);
            HardwareEffectHost.Children.Add(button);
        }
    }

    /// <summary>补齐推流引擎的色轮 / 闪电 / 双向电流三种动态效果。</summary>
    private List<Button> BuildExtraEffectGrid()
    {
        ExtraEffectHost.Children.Clear();
        ExtraEffectHost.ColumnDefinitions.Clear();
        ExtraEffectHost.RowDefinitions.Clear();
        for (int i = 0; i < 3; i++)
        {
            ExtraEffectHost.ColumnDefinitions.Add(new ColumnDefinition
                { Width = new GridLength(1, GridUnitType.Star) });
        }

        ExtraEffectHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        (string Tag, string Name)[] effects =
        {
            ("wheel", "色轮"),
            ("lightning", "闪电"),
            ("touch", "双向电流")
        };

        var style = (Style)Resources["EffectCardStyle"];
        Scheme scheme = MaterialColor.Current(ActualTheme == ElementTheme.Dark);
        var iconBackground = new SolidColorBrush(scheme.PrimaryContainer.ToColor());
        var iconForeground = new SolidColorBrush(scheme.OnPrimaryContainer.ToColor());
        var buttons = new List<Button>();

        for (int i = 0; i < effects.Length; i++)
        {
            var button = new MorphButton
            {
                Style = style,
                KeepMorphedWhenSelected = true,
                IdleCornerRadius = 16,
                MorphRadius = 16,
                Tag = effects[i].Tag,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };

            var panel = new StackPanel { Spacing = 6 };
            EffectIconVisual icon = EffectIconFactory.Create(
                effects[i].Tag, iconBackground, iconForeground);
            _extraIconVisuals.Add(icon);
            panel.Children.Add(icon.Root);
            panel.Children.Add(new TextBlock
            {
                Text = effects[i].Name,
                FontSize = 12
            });

            button.Content = panel;
            button.Click += Effect_Click;
            Grid.SetColumn(button, i);
            ExtraEffectHost.Children.Add(button);
            buttons.Add(button);
        }

        return buttons;
    }

    /// <summary>
    /// 官方固件不支持、但官方 UI 里存在的光效，用推流引擎实现。
    /// 音乐效果采集系统音频电平，需要真实播放声音才会亮。
    /// </summary>
    private List<Button> BuildOfficialEffectGrid()
    {
        OfficialEffectHost.Children.Clear();
        OfficialEffectHost.ColumnDefinitions.Clear();
        OfficialEffectHost.RowDefinitions.Clear();
        for (int i = 0; i < 3; i++)
        {
            OfficialEffectHost.ColumnDefinitions.Add(new ColumnDefinition
                { Width = new GridLength(1, GridUnitType.Star) });
        }

        for (int i = 0; i < 2; i++)
        {
            OfficialEffectHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        (string Tag, string Name, string Hint)[] effects =
        {
            ("devour", "吞食", "光带横向吞没"),
            ("flash", "闪烁", "整体明暗脉冲"),
            ("mix", "混色", "多色波浪叠加"),
            ("thinking", "思维", "中心扩散波纹"),
            ("colorfulwave", "多彩波浪", "多色横向扫过"),
            ("music", "音乐", "跟随系统音频")
        };

        var style = (Style)Resources["EffectCardStyle"];
        Scheme scheme = MaterialColor.Current(ActualTheme == ElementTheme.Dark);
        var iconBackground = new SolidColorBrush(scheme.PrimaryContainer.ToColor());
        var iconForeground = new SolidColorBrush(scheme.OnPrimaryContainer.ToColor());
        var buttons = new List<Button>();

        for (int i = 0; i < effects.Length; i++)
        {
            var button = new MorphButton
            {
                Style = style,
                KeepMorphedWhenSelected = true,
                IdleCornerRadius = 16,
                MorphRadius = 16,
                Tag = effects[i].Tag,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };

            var panel = new StackPanel { Spacing = 4 };
            EffectIconVisual icon = EffectIconFactory.Create(
                effects[i].Tag, iconBackground, iconForeground);
            _extraIconVisuals.Add(icon);
            panel.Children.Add(icon.Root);
            panel.Children.Add(new TextBlock
            {
                Text = effects[i].Name,
                FontSize = 12
            });
            panel.Children.Add(new TextBlock
            {
                Text = effects[i].Hint,
                FontSize = 10,
                Opacity = 0.5,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            button.Content = panel;
            button.Click += Effect_Click;
            PressFeedback.Attach(button, 1.04, 0.96);
            Grid.SetRow(button, i / 3);
            Grid.SetColumn(button, i % 3);
            OfficialEffectHost.Children.Add(button);
            buttons.Add(button);
        }

        return buttons;
    }

    private void EngineSegment_LayoutUpdated(object? sender, object e)
    {
        if (EngineSegmentHost.ActualWidth <= 0)
        {
            return;
        }

        EngineSegmentHost.LayoutUpdated -= EngineSegment_LayoutUpdated;
        PlaceEngineIndicator(false);
    }

    private void PlaceEngineIndicator(bool animate)
    {
        Button target = EffectiveEngine == "hardware" ? EngineHardware : EngineStreamer;
        SegmentPill.Move(EngineIndicator, EngineSegmentHost, target,
            EngineIndicatorTransform, animate);
    }

    private void ApplyEngineSegment(Windows.UI.Color selectedForeground,
        Windows.UI.Color idleForeground)
    {
        string selected = EffectiveEngine;
        foreach (Button button in _engineButtons)
        {
            bool on = button.Tag as string == selected;
            button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            button.Foreground = new SolidColorBrush(on ? selectedForeground : idleForeground);
        }

        bool first = !_enginePlaced;
        bool animate = _enginePlaced && _engineTag != selected;
        _engineTag = selected;
        PlaceEngineIndicator(animate);
        _enginePlaced = true;
        if (first)
        {
            _queue.TryEnqueue(() => PlaceEngineIndicator(false));
        }
    }

    private void UpdateHardwareEffectSelection(Scheme scheme)
    {
        var selectedBackground = new SolidColorBrush(scheme.PrimaryContainer.ToColor());
        var selectedForeground = new SolidColorBrush(scheme.OnPrimaryContainer.ToColor());
        var idleBackground = new SolidColorBrush(scheme.SurfaceContainerHigh.ToColor());
        var idleForeground = new SolidColorBrush(scheme.OnSurfaceVariant.ToColor());

        foreach (object child in HardwareEffectHost.Children)
        {
            if (child is not MorphButton button || button.Tag is not int id)
            {
                continue;
            }

            bool on = id == _hardwareEffect;
            button.Background = on ? selectedBackground : idleBackground;
            button.Foreground = on ? selectedForeground : idleForeground;
            button.IsMorphedSelected = on;
        }

        for (int index = 0; index < _hardwareIconVisuals.Count; index++)
        {
            (Brush background, Brush foreground) = RoleBrushes(scheme, index);
            _hardwareIconVisuals[index].SetBrushes(background, foreground);
        }
    }

    private static string HardwareIconKey(int id) => id switch
    {
        1 => "static",
        2 => "breath",
        3 => "wave",
        4 => "keycap",
        5 => "rainbow",
        6 => "ripple",
        9 => "marquee",
        10 => "rain",
        13 => "devour",
        14 => "aurora",
        17 => "firework",
        18 => "flash",
        19 => "mix",
        21 => "esports",
        33 => "thinking",
        52 => "colorfulwave",
        _ => "static"
    };

    private static (Brush Background, Brush Foreground) RoleBrushes(Scheme scheme, int index)
    {
        return (index % 3) switch
        {
            1 => (new SolidColorBrush(scheme.SecondaryContainer.ToColor()),
                new SolidColorBrush(scheme.OnSecondaryContainer.ToColor())),
            2 => (new SolidColorBrush(scheme.TertiaryContainer.ToColor()),
                new SolidColorBrush(scheme.OnTertiaryContainer.ToColor())),
            _ => (new SolidColorBrush(scheme.PrimaryContainer.ToColor()),
                new SolidColorBrush(scheme.OnPrimaryContainer.ToColor()))
        };
    }

    private void UpdateExtraIconBrushes(Scheme scheme)
    {
        for (int index = 0; index < _extraIconVisuals.Count; index++)
        {
            (Brush background, Brush foreground) = RoleBrushes(scheme, index + 1);
            _extraIconVisuals[index].SetBrushes(background, foreground);
        }
    }

    private void UpdateEngineUi()
    {
        bool hardware = EffectiveEngine == "hardware";
        StreamerEffectsPanel.Visibility = hardware ? Visibility.Collapsed : Visibility.Visible;
        HardwareEffectsPanel.Visibility = hardware ? Visibility.Visible : Visibility.Collapsed;

        FpsSegmentHost.Opacity = hardware ? 0.38 : 1;
        FpsSegmentHost.IsHitTestVisible = !hardware;
        FpsText.Text = hardware
            ? (_powered ? "固件引擎 · 0 CPU" : "固件引擎 · 预览")
            : _powered
                ? FpsText.Text
                : $"预览 {_selectedFps} FPS";

        EngineHint.Text = _batteryEngineSwitched
            ? "电池供电 · 已自动切到原厂固件，插电恢复高刷"
            : hardware
                ? "原厂固件 · 键盘 MCU 运算，主机 0 CPU"
                : "高刷推流 · 预览按真实时间推进";

        BatteryFirmwareSwitch.IsOn = _batteryFirmware;
    }

    private async void Engine_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string engine } ||
            engine is not ("streamer" or "hardware"))
        {
            return;
        }

        if (_engine == engine && !_batteryEngineSwitched)
        {
            return;
        }

        _engine = engine;
        _batteryEngineSwitched = false;

        // 手动选高刷推流时关闭“拔电切固件”，否则 1 秒后策略又会切回固件。
        if (engine == "streamer" && _batteryFirmware && LightingSystemState.IsOnBattery)
        {
            _batteryFirmware = false;
        }

        SaveSettings();
        ApplyStyles();
        UpdateEngineUi();
        await SwitchEngineAsync();
    }

    private async void BatteryFirmware_Toggled(object? sender, EventArgs e)
    {
        if (_initializing)
        {
            return;
        }

        _batteryFirmware = BatteryFirmwareSwitch.IsOn;
        SaveSettings();

        if (!_batteryFirmware && _batteryEngineSwitched)
        {
            _batteryEngineSwitched = false;
            await SwitchEngineAsync();
            ApplyStyles();
        }
    }

    private void Ceremony_Toggled(object? sender, EventArgs e)
    {
        if (_initializing)
        {
            return;
        }

        _ceremony = CeremonySwitch.IsOn;
        SaveSettings();
        SyncPrelightTask();
    }

    /// <summary>开机迎宾开关同时管理 SYSTEM 开机任务；登录任务不带迎宾。</summary>
    private void SyncPrelightTask()
    {
        PrelightTaskService.Sync(_ceremony, out string log);
        Log("prelight task: " + log);
    }

    private void StartCeremony()
    {
        if (!_ceremony || !_powered || _policyOff)
        {
            StartRenderLoop();
            return;
        }

        if (EffectiveEngine == "hardware" && !_ceremonyForcedStreamer)
        {
            _ = RunHardwareCeremonyAsync();
            return;
        }

        _ceremonyActive = true;
        _ceremonyStartedAt = _clock.Elapsed.TotalSeconds;
        _ceremonyUntil = _ceremonyStartedAt + CeremonySeconds;
        Log("ceremony start");
        StartRenderLoop();
    }

    /// <summary>
    /// 固件引擎没有“从中心向外填充”的内置效果，迎宾期间临时进入逐帧推流，
    /// 播完再恢复用户选择的固件效果；进入推流失败才回退到固件彩虹。
    /// </summary>
    private async Task RunHardwareCeremonyAsync()
    {
        bool streamer = await Task.Run(() => _lights.EnterStreamerEngine());
        if (!streamer)
        {
            _ceremonyActive = true;
            bool fallback = await Task.Run(() => _lights.ApplyHardwareEffect(
                5, 100, 1.2, false, _color));
            Log($"ceremony firmware fallback effect=5 ok={fallback}");
            await Task.Delay(TimeSpan.FromSeconds(CeremonySeconds));
            _ceremonyActive = false;

            if (_powered && !_policyOff && EffectiveEngine == "hardware")
            {
                await ApplyHardwareAsync();
                SetFpsMode(true);
            }

            return;
        }

        _ceremonyForcedStreamer = true;
        _ceremonyActive = true;
        _ceremonyStartedAt = _clock.Elapsed.TotalSeconds;
        _ceremonyUntil = _ceremonyStartedAt + CeremonySeconds;
        Log("ceremony start (hardware -> streamer)");
        StartRenderLoop();

        await Task.Delay(TimeSpan.FromSeconds(CeremonySeconds));

        if (_shutdown)
        {
            return;
        }

        _ceremonyActive = false;
        _ceremonyForcedStreamer = false;
        Log("ceremony end");

        if (!_powered || _policyOff)
        {
            return;
        }

        if (EffectiveEngine != "hardware")
        {
            StartRenderLoop();
            return;
        }

        StopRenderLoop();
        await ApplyHardwareAsync();
        SetFpsMode(true);
    }

    private async void CustomKeyboard_Click(object sender, RoutedEventArgs e)
    {
        var painter = new KeyboardPainter();
        painter.SetColors(_customKeyColors);
        bool apply = await M3Dialog.ShowAsync("自定义键盘背光", painter, "应用", "取消");
        if (!apply)
        {
            return;
        }

        _customKeyColors = new Dictionary<string, Color>(painter.Colors);
        _lights.SetCustomColors(_customKeyColors);
        _effect = "custom";
        _engine = "streamer";
        _batteryEngineSwitched = false;
        SaveSettings();
        ApplyStyles();
        UpdateEngineUi();

        if (_powered && !_policyOff)
        {
            await SwitchEngineAsync();
        }
        else
        {
            StartRenderLoop();
        }
    }

    private void HardwareEffect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int id })
        {
            return;
        }

        _hardwareEffect = id;
        SaveSettings();
        ApplyStyles();

        if (_powered && !_policyOff && EffectiveEngine == "hardware")
        {
            ScheduleHardwareApply();
        }
        else if (!_powered)
        {
            StartRenderLoop();
        }
    }

    private void ScheduleHardwareApply()
    {
        _hardwareApplyTimer?.Stop();
        _hardwareApplyTimer?.Start();
    }

    private async Task ApplyHardwareAsync()
    {
        if (!_lights.IsConnected || _ceremonyActive)
        {
            return;
        }

        int brightness = (int)Math.Round(BrightnessSlider.Value);
        bool ok = await Task.Run(() => _lights.ApplyHardwareEffect(
            _hardwareEffect, brightness, _speed, _reverse, _color));
        Log($"hardware apply effect={_hardwareEffect} brightness={brightness} ok={ok} " +
            $"engineActive={_lights.HardwareEngineActive} err={_lights.LastError}");

        if (!ok)
        {
            StatusLine.Error(StatusText, $"固件灯效写入失败：{_lights.LastError}");
        }
    }

    private async Task SwitchEngineAsync()
    {
        if (!_powered || _policyOff)
        {
            StartRenderLoop();
            return;
        }

        if (!_lights.IsConnected)
        {
            Connect();
            return;
        }

        if (EffectiveEngine == "hardware")
        {
            StopRenderLoop();
            Log("switch engine -> hardware");
            await ApplyHardwareAsync();
            SetFpsMode(true);
            UpdateHubSubtitles();
            return;
        }

        bool ok = await Task.Run(() => _lights.EnterStreamerEngine() && _lights.SubmitCurrent());
        if (!ok)
        {
            StatusLine.Error(StatusText, $"切回推流失败：{_lights.LastError}");
            return;
        }

        _takeoverStartedAt = _clock.Elapsed.TotalSeconds;
        SetFpsMode(true);
        StartRenderLoop();
        UpdateHubSubtitles();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;

        // 设置范围会让 Value 从默认 0 被钳制到最小值并触发 ValueChanged，
        // 必须放在初始化保护内，避免在读取已保存设置前先写回一份残缺配置。
        _initializing = true;

        // Fluent Slider 的 RangeBase 属性在 XAML 里赋值会触发异常，统一在代码里初始化。
        SpeedSlider.Minimum = 0.5;
        SpeedSlider.Maximum = 2;
        SpeedSlider.StepFrequency = 0.05;

        BrightnessSlider.Minimum = 5;
        BrightnessSlider.Maximum = 100;
        BrightnessSlider.StepFrequency = 1;

        LoadSettingsToUi();
        _initializing = false;

        // 首次加载也镜像一次，并让开机任务与当前开关状态保持一致。
        SaveSettings();
        SyncPrelightTask();

        Preview.SetSource(() => _lights.CurrentFrame);
        ApplyStyles();

        InitializeBodyLights();
        InitializeBodySleep();
        // 键盘接管在后台进行，策略计时器必须从页面加载就开始跑，
        // 不能等用户切到灯效页才启动，否则键盘不会跟灯带/Logo 一起睡眠。
        StartPolicyTimer();

        SubscribeWindowClosed();
        DeviceChip.Text = "待接管";
        StatusLine.Clear(StatusText);

        if (_active)
        {
            ActivatePage();
        }
        else
        {
            FpsText.Text = "实际 0 FPS";
        }

        TryAutoStart();
        UpdateHubSubtitles();
    }

    /// <summary>主窗口注入 EC，用于 Logo 灯的持久化写入。</summary>
    public void Attach(EcService ec)
    {
        _ec = ec;
        _lights.Ec = ec;
        _bodyLights ??= new IteZoneService(ec);
        if (_loaded)
        {
            InitializeBodyLights();
        }
    }

    // ── 海岸线灯带 / Logo ───────────────────────────────────────

    private void InitializeBodyLights()
    {
        if (_bodyInitialized || _bodyLights is null)
        {
            return;
        }

        _bodyInitialized = true;
        _initializing = true;

        LightBarBrightness.Minimum = 1;
        LightBarBrightness.Maximum = 100;
        LightBarBrightness.StepFrequency = 1;
        LogoBrightness.Minimum = 1;
        LogoBrightness.Maximum = 100;
        LogoBrightness.StepFrequency = 1;

        SpeedSlider.ValueFormatter = v =>
            v.ToString("0.0#", CultureInfo.InvariantCulture) + "×";

        // 旧版本在 Logo 关闭时把 EC 的 0 亮度存进了设置，这里回退到 80。
        if (AppSettings.LightBarBrightness < 5)
        {
            AppSettings.LightBarBrightness = 80;
        }

        if (AppSettings.LogoBrightness < 5)
        {
            AppSettings.LogoBrightness = 80;
        }

        LightBarBrightness.Value = AppSettings.LightBarBrightness;
        LogoBrightness.Value = AppSettings.LogoBrightness;
        LightBarBrightnessValue.Text = AppSettings.LightBarBrightness.ToString(CultureInfo.InvariantCulture);
        LogoBrightnessValue.Text = AppSettings.LogoBrightness.ToString(CultureInfo.InvariantCulture);

        // 速度滑杆直接用 1–5 档显示，滑杆位置和右侧数字保持一致；
        // 内部仍存 0–4 索引，写入 HID 时再 +1 映射。
        LightBarSpeed.Minimum = 1;
        LightBarSpeed.Maximum = 5;
        LightBarSpeed.StepFrequency = 1;
        LogoSpeed.Minimum = 1;
        LogoSpeed.Maximum = 5;
        LogoSpeed.StepFrequency = 1;
        int lightBarSpeed = Math.Clamp(AppSettings.LightBarSpeed, 0, 4);
        int logoSpeed = Math.Clamp(AppSettings.LogoSpeed, 0, 4);
        LightBarSpeed.Value = lightBarSpeed + 1;
        LogoSpeed.Value = logoSpeed + 1;
        LightBarSpeedValue.Text = (lightBarSpeed + 1).ToString(CultureInfo.InvariantCulture);
        LogoSpeedValue.Text = (logoSpeed + 1).ToString(CultureInfo.InvariantCulture);

        _lightBarColor = ParseBodyColor(AppSettings.LightBarHex);
        _logoColor = ParseBodyColor(AppSettings.LogoHex);

        // EC Logo 只有单色 / 呼吸 / 多彩三种；旧配置里的波浪、对撞等回退到单色。
        _logoEffect = AppSettings.LogoEffect switch
        {
            2 => 2,
            20 => 20,
            _ => 1
        };
        AppSettings.LogoEffect = _logoEffect;

        // 早期版本把 Logo 关闭态的 EC 全 0 存进了设置，这里做一次自愈。
        if (_logoColor.R == 0 && _logoColor.G == 0 && _logoColor.B == 0)
        {
            _logoColor = Color.FromArgb(255, 255, 255, 255);
            AppSettings.LogoHex = "#FFFFFF";
        }

        if (_lightBarColor.R == 0 && _lightBarColor.G == 0 && _lightBarColor.B == 0)
        {
            _lightBarColor = Color.FromArgb(255, 0, 229, 208);
            AppSettings.LightBarHex = "#00E5D0";
        }
        _lightBarEffect = AppSettings.LightBarEffect;
        _logoEffect = AppSettings.LogoEffect;
        LightBarSwitch.IsOn = AppSettings.LightBarEnabled;
        LogoSwitch.IsOn = AppSettings.LogoEnabled;

        _initializing = false;

        UpdateBodySwatches(LightBarSwatches, AppSettings.LightBarHex);
        UpdateBodySwatches(LogoSwatches, AppSettings.LogoHex);
        UpdateEffectSelection(LightBarEffects, _lightBarEffect);
        UpdateEffectSelection(LogoEffects, _logoEffect);
        UpdateBodyControls();
        LightBarHsv.SetColor(_lightBarColor);
        LogoHsv.SetColor(_logoColor);
        KeyboardHsv.SetColor(_color);
        ColorHexText.Text = ToHex(_color);
        UpdateHubSubtitles();

        _bodyApplyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        _bodyApplyTimer.Tick += (_, _) =>
        {
            _bodyApplyTimer?.Stop();
            int zone = _pendingBodyZone;
            _pendingBodyZone = 0;
            if (zone != 0)
            {
                ApplyBodyLight(zone);
            }
        };


        _ = Task.Run(() =>
        {
            bool available = _bodyLights.EnsureOpen();
            string error = _bodyLights.LastError;
            Log($"body lights available={available}, error={error}, diag={_bodyLights.LastDiagnostic}");
            _queue.TryEnqueue(() =>
            {
                if (!available)
                {
                    LightBarSwitch.IsEnabled = false;
                    LogoSwitch.IsEnabled = false;
                    LightBarHint.Text = "未检测到灯带控制器 · " + error;
                    LogoHint.Text = "未检测到 Logo 控制器 · " + error;
                    LightBarControls.Opacity = 0.4;
                    LogoControls.Opacity = 0.4;
                }
            });
        });
    }

    // ── 灯效睡眠 ───────────────────────────────────────────────

    private void InitializeBodySleep()
    {
        // 旧版是灯带 / Logo 各自一份；升级后合并成一个全局选项。
        if (AppSettings.LightingSleepSeconds == 0)
        {
            int legacy = Math.Max(AppSettings.LightBarSleepSeconds, AppSettings.LogoSleepSeconds);
            if (legacy > 0)
            {
                AppSettings.LightingSleepSeconds = legacy;
            }
        }

        UpdateSleepUi();

        _bodySleepTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _bodySleepTimer.Tick -= BodySleep_Tick;
        _bodySleepTimer.Tick += BodySleep_Tick;
        _bodySleepTimer.Start();
    }

    private void UpdateSleepUi()
    {
        int seconds = AppSettings.LightingSleepSeconds;
        LightingSleepLabel.Text = SleepLabel(seconds);
        StyleSleepOptions(LightingSleepOptions, seconds);
    }

    private static string SleepLabel(int seconds) => seconds switch
    {
        10 => "10 秒",
        30 => "30 秒",
        60 => "1 分钟",
        300 => "5 分钟",
        600 => "10 分钟",
        1800 => "30 分钟",
        _ => "关闭"
    };

    private void StyleSleepOptions(StackPanel host, int seconds)
    {
        bool dark = ActualTheme == ElementTheme.Dark;
        Scheme scheme = MaterialColor.Current(dark);
        var selectedBackground = new SolidColorBrush(scheme.PrimaryContainer.ToColor());
        var selectedForeground = new SolidColorBrush(scheme.OnPrimaryContainer.ToColor());
        var idleForeground = new SolidColorBrush(scheme.OnSurface.ToColor());
        var transparent = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));

        foreach (object child in host.Children)
        {
            if (child is not Button button ||
                !int.TryParse(button.Tag as string, out int value))
            {
                continue;
            }

            bool selected = value == seconds;
            button.Background = selected ? selectedBackground : transparent;
            button.Foreground = selected ? selectedForeground : idleForeground;
        }
    }

    private void SleepOption_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } ||
            !int.TryParse(tag, out int seconds))
        {
            return;
        }

        AppSettings.LightingSleepSeconds = seconds;
        _lightBarSleepOff = false;
        _logoSleepOff = false;
        UpdateSleepUi();
        // 选完立刻关，不做退场动画，避免任何半透明拖影。
        LightingSleepFlyout.Hide();
    }

    /// <summary>
    /// 菜单入场采用 M3E expressive：右上角锚点放大 + 下坠回弹，圆角 22 收到 16。
    /// 几何走 spatial 弹簧，透明度走 effects 弹簧；关闭时仍立即 Hide，不产生拖影。
    /// </summary>
    private void SleepFlyout_Opened(object? sender, object e)
    {
        CancelSleepFlyoutAnimations();

        SleepMenuPanel.Opacity = 0;
        SleepMenuPanel.CornerRadius = new CornerRadius(22);

        CompositeTransform transform = _sleepMenuTransform ??= new CompositeTransform();
        transform.ScaleX = 0.92;
        transform.ScaleY = 0.92;
        transform.TranslateY = -8;
        SleepMenuPanel.RenderTransform = transform;
        SleepMenuPanel.RenderTransformOrigin = new Windows.Foundation.Point(1, 0);

        foreach (Button option in LightingSleepOptions.Children.OfType<Button>())
        {
            option.Opacity = 1;
        }

        _sleepFlyoutHandles.Add(Spring.Start(0.92, 1.0, 0.7, 620, v =>
        {
            transform.ScaleX = v;
            transform.ScaleY = v;
        }));
        _sleepFlyoutHandles.Add(Spring.Start(-8, 0, 0.68, 520,
            v => transform.TranslateY = v));
        _sleepFlyoutHandles.Add(Spring.Start(22, 16, 1.0, 800,
            v => SleepMenuPanel.CornerRadius = new CornerRadius(v)));
        _sleepFlyoutHandles.Add(Spring.Start(0, 1, 1.0, 1600,
            v => SleepMenuPanel.Opacity = v));
    }

    private void SleepFlyout_Closed(object? sender, object e)
    {
        CancelSleepFlyoutAnimations();

        SleepMenuPanel.Opacity = 1;
        SleepMenuPanel.CornerRadius = new CornerRadius(16);
        if (_sleepMenuTransform is not null)
        {
            _sleepMenuTransform.ScaleX = 1;
            _sleepMenuTransform.ScaleY = 1;
            _sleepMenuTransform.TranslateY = 0;
        }

        foreach (Button option in LightingSleepOptions.Children.OfType<Button>())
        {
            option.Opacity = 1;
        }
    }

    private void CancelSleepFlyoutAnimations()
    {
        foreach (Spring.Handle handle in _sleepFlyoutHandles)
        {
            handle.Cancel();
        }

        _sleepFlyoutHandles.Clear();
    }

    private void BodySleep_Tick(object? sender, object e)
    {
        if (!_loaded)
        {
            return;
        }

        // 键盘渲染循环在切页/隐藏后会停；这里用常驻的每秒定时器同时评估键盘，
        // 保证键盘、灯带、Logo 都按同一个全局睡眠时间关闭。
        EvaluatePolicy();

        double idle = LightingSystemState.GetIdleTime().TotalSeconds;
        int sleepSeconds = AppSettings.LightingSleepSeconds;
        bool batteryOff = AppSettings.LightingBatteryOff && LightingSystemState.IsOnBattery;

        EvaluateZoneSleep(IteZoneService.LightBarZone, AppSettings.LightBarEnabled,
            sleepSeconds, idle, batteryOff, ref _lightBarSleepOff);
        EvaluateZoneSleep(IteZoneService.LogoZone, AppSettings.LogoEnabled,
            sleepSeconds, idle, batteryOff, ref _logoSleepOff);
    }

    private void EvaluateZoneSleep(int zone, bool enabled, int sleepSeconds,
        double idleSeconds, bool batteryOff, ref bool sleepingOff)
    {
        if (!_bodyPolicyStarted)
        {
            _bodyPolicyStarted = true;
            _bodyPolicyStartedAt = _clock.Elapsed.TotalSeconds;
        }

        // 开机时系统可能已经空闲很久；灯带/Logo 也至少亮满一个睡眠周期再关。
        double activeAge = _clock.Elapsed.TotalSeconds - _bodyPolicyStartedAt;
        bool idleOff = sleepSeconds > 0 && idleSeconds >= sleepSeconds && activeAge >= sleepSeconds;
        bool shouldOff = enabled && (batteryOff || idleOff);

        if (shouldOff == sleepingOff)
        {
            return;
        }

        sleepingOff = shouldOff;

        if (!shouldOff)
        {
            ApplyBodyLight(zone);
            return;
        }

        if (_bodyLights is null)
        {
            return;
        }

        string reason = batteryOff
            ? idleOff ? "电池供电且长时间空闲" : "电池供电"
            : $"空闲 {idleSeconds:0}s";
        _ = Task.Run(() =>
        {
            _bodyLights.Apply(zone, false, 0, 0, 0, 0, 1, 0);
            Log($"body light off zone={zone} reason={reason}");
        });
    }

    private void LightBar_Toggled(object? sender, EventArgs e)
    {
        if (_initializing || _bodyLights is null)
        {
            return;
        }

        AppSettings.LightBarEnabled = LightBarSwitch.IsOn;
        _lightBarSleepOff = false;
        UpdateBodyControls();
        UpdateHubSubtitles();
        ApplyBodyLight(IteZoneService.LightBarZone);
    }

    private void Logo_Toggled(object? sender, EventArgs e)
    {
        if (_initializing || _bodyLights is null)
        {
            return;
        }

        AppSettings.LogoEnabled = LogoSwitch.IsOn;
        _logoSleepOff = false;
        UpdateBodyControls();
        UpdateHubSubtitles();
        ApplyBodyLight(IteZoneService.LogoZone);
    }

    private void LightBarColor_Click(object sender, RoutedEventArgs e)
    {
        if (_initializing || sender is not Button { Tag: string hex })
        {
            return;
        }

        _lightBarColor = ParseBodyColor(hex);
        AppSettings.LightBarHex = hex;
        UpdateBodySwatches(LightBarSwatches, hex);
        LightBarHsv.SetColor(_lightBarColor);
        UpdateHubSubtitles();
        if (LightBarSwitch.IsOn)
        {
            ScheduleBodyApply(IteZoneService.LightBarZone);
        }
    }

    private void LogoColor_Click(object sender, RoutedEventArgs e)
    {
        if (_initializing || sender is not Button { Tag: string hex })
        {
            return;
        }

        _logoColor = ParseBodyColor(hex);
        AppSettings.LogoHex = hex;
        UpdateBodySwatches(LogoSwatches, hex);
        LogoHsv.SetColor(_logoColor);
        UpdateHubSubtitles();
        if (LogoSwitch.IsOn)
        {
            ScheduleBodyApply(IteZoneService.LogoZone);
        }
    }

    private void LightBarHsv_ColorChanged(object? sender, EventArgs e)
    {
        if (_initializing)
        {
            return;
        }

        _lightBarColor = LightBarHsv.Color;
        string hex = HexOfBodyColor(_lightBarColor);
        AppSettings.LightBarHex = hex;
        UpdateBodySwatches(LightBarSwatches, hex);
        UpdateHubSubtitles();
        if (LightBarSwitch.IsOn)
        {
            ScheduleBodyApply(IteZoneService.LightBarZone);
        }
    }

    private void LogoHsv_ColorChanged(object? sender, EventArgs e)
    {
        if (_initializing)
        {
            return;
        }

        _logoColor = LogoHsv.Color;
        string hex = HexOfBodyColor(_logoColor);
        AppSettings.LogoHex = hex;
        UpdateBodySwatches(LogoSwatches, hex);
        UpdateHubSubtitles();
        if (LogoSwitch.IsOn)
        {
            ScheduleBodyApply(IteZoneService.LogoZone);
        }
    }

    private void LightBarBrightness_Changed(object? sender, M3SliderValueChangedEventArgs e)
    {
        int value = Math.Clamp((int)Math.Round(e.NewValue), 1, 100);
        LightBarBrightnessValue.Text = value.ToString(CultureInfo.InvariantCulture);
        if (_initializing)
        {
            return;
        }

        AppSettings.LightBarBrightness = value;
        if (LightBarSwitch.IsOn)
        {
            ScheduleBodyApply(IteZoneService.LightBarZone);
        }
    }

    private void LogoBrightness_Changed(object? sender, M3SliderValueChangedEventArgs e)
    {
        int value = Math.Clamp((int)Math.Round(e.NewValue), 1, 100);
        LogoBrightnessValue.Text = value.ToString(CultureInfo.InvariantCulture);
        if (_initializing)
        {
            return;
        }

        AppSettings.LogoBrightness = value;
        if (LogoSwitch.IsOn)
        {
            ScheduleBodyApply(IteZoneService.LogoZone);
        }
    }

    private void LightBarEffect_Click(object sender, RoutedEventArgs e)
    {
        if (_initializing || sender is not Button { Tag: string tag } ||
            !int.TryParse(tag, out int effect))
        {
            return;
        }

        _lightBarEffect = effect;
        AppSettings.LightBarEffect = effect;
        UpdateEffectSelection(LightBarEffects, effect);
        UpdateHubSubtitles();
        if (LightBarSwitch.IsOn)
        {
            ScheduleBodyApply(IteZoneService.LightBarZone);
        }
    }

    private void LogoEffect_Click(object sender, RoutedEventArgs e)
    {
        if (_initializing || sender is not Button { Tag: string tag } ||
            !int.TryParse(tag, out int effect))
        {
            return;
        }

        _logoEffect = effect;
        AppSettings.LogoEffect = effect;
        UpdateEffectSelection(LogoEffects, effect);
        UpdateHubSubtitles();
        if (LogoSwitch.IsOn)
        {
            ScheduleBodyApply(IteZoneService.LogoZone);
        }
    }

    private void LightBarSpeed_Changed(object? sender, M3SliderValueChangedEventArgs e)
    {
        int value = Math.Clamp((int)Math.Round(e.NewValue), 1, 5);
        LightBarSpeedValue.Text = value.ToString(CultureInfo.InvariantCulture);
        if (_initializing)
        {
            return;
        }

        AppSettings.LightBarSpeed = value - 1;
        if (LightBarSwitch.IsOn)
        {
            ScheduleBodyApply(IteZoneService.LightBarZone);
        }
    }

    private void LogoSpeed_Changed(object? sender, M3SliderValueChangedEventArgs e)
    {
        int value = Math.Clamp((int)Math.Round(e.NewValue), 1, 5);
        LogoSpeedValue.Text = value.ToString(CultureInfo.InvariantCulture);
        if (_initializing)
        {
            return;
        }

        AppSettings.LogoSpeed = value - 1;
        if (LogoSwitch.IsOn)
        {
            ScheduleBodyApply(IteZoneService.LogoZone);
        }
    }

    private void UpdateEffectSelection(StackPanel host, int selected)
    {
        bool dark = ActualTheme == ElementTheme.Dark;
        Scheme scheme = MaterialColor.Current(dark);
        var selectedBackground = new SolidColorBrush(scheme.PrimaryContainer.ToColor());
        var selectedForeground = new SolidColorBrush(scheme.OnPrimaryContainer.ToColor());
        var idleForeground = new SolidColorBrush(scheme.OnSurface.ToColor());
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        foreach (object child in host.Children)
        {
            if (child is not StackPanel row)
            {
                continue;
            }

            foreach (object item in row.Children)
            {
                if (item is not Button button ||
                    !int.TryParse(button.Tag as string, out int effect))
                {
                    continue;
                }

                bool isSelected = effect == selected;
                button.Background = isSelected ? selectedBackground : transparent;
                button.Foreground = isSelected ? selectedForeground : idleForeground;
            }
        }
    }

    private void ScheduleBodyApply(int zone)
    {
        if (zone == IteZoneService.LightBarZone)
        {
            _lightBarSleepOff = false;
        }
        else
        {
            _logoSleepOff = false;
        }

        _pendingBodyZone = zone;
        _bodyApplyTimer?.Stop();
        _bodyApplyTimer?.Start();
    }

    private void ApplyBodyLight(int zone)
    {
        if (_bodyLights is null)
        {
            return;
        }

        bool enabled;
        Color color;
        int brightness;
        int effect;
        int speed;
        if (zone == IteZoneService.LightBarZone)
        {
            enabled = AppSettings.LightBarEnabled;
            color = _lightBarColor;
            brightness = AppSettings.LightBarBrightness;
            effect = _lightBarEffect;
            speed = AppSettings.LightBarSpeed;
        }
        else
        {
            enabled = AppSettings.LogoEnabled;
            color = _logoColor;
            brightness = AppSettings.LogoBrightness;
            effect = _logoEffect;
            speed = AppSettings.LogoSpeed;
        }

        _ = Task.Run(() =>
        {
            bool ok = _bodyLights.Apply(zone, enabled, color.R, color.G, color.B, brightness,
                effect, speed);
            string error = _bodyLights.LastError;
            Log($"body light zone={zone} enabled={enabled} effect={effect} speed={speed} " +
                $"brightness={brightness} rgb={color.R:X2}{color.G:X2}{color.B:X2} " +
                $"packets={_bodyLights.LastPackets} ok={ok} error={error}");
            _queue.TryEnqueue(() =>
            {
                if (!ok)
                {
                    if (zone == IteZoneService.LightBarZone)
                    {
                        LightBarHint.Text = "写入失败 · " + error;
                    }
                    else
                    {
                        LogoHint.Text = "写入失败 · " + error;
                    }
                }
            });
        });
    }

    private void UpdateBodyControls()
    {
        LightBarControls.Opacity = LightBarSwitch.IsOn ? 1 : 0.45;
        LightBarControls.IsHitTestVisible = LightBarSwitch.IsOn;
        LogoControls.Opacity = LogoSwitch.IsOn ? 1 : 0.45;
        LogoControls.IsHitTestVisible = LogoSwitch.IsOn;

        // 彩虹呼吸 / 波浪 / 跑马由灯带硬件生成颜色；对撞使用用户颜色。
        bool barSupportsColor = LightBarSupportsColor(_lightBarEffect);
        LightBarColorSection.Opacity = barSupportsColor ? 1 : 0.38;
        LightBarColorSection.IsHitTestVisible = barSupportsColor && LightBarSwitch.IsOn;
        LightBarHint.Text = !barSupportsColor
            ? $"{BodyEffectName(_lightBarEffect)}由灯带硬件生成颜色，不能自选"
            : _lightBarEffect == 4
                ? "对撞会使用你选的单一颜色（已写入全部色槽）"
                : "机身前缘光带 · 可调颜色";

        bool logoSupportsColor = _logoEffect != 20;
        LogoColorSection.Opacity = logoSupportsColor ? 1 : 0.38;
        LogoColorSection.IsHitTestVisible = logoSupportsColor && LogoSwitch.IsOn;
        LogoHint.Text = _logoEffect switch
        {
            2 => "呼吸：EC 只支持 7 种固定色，自动取最接近",
            20 => "多彩由 Logo 硬件生成，不能自选颜色",
            _ => "顶盖 Logo 灯 · 单色可调"
        };
    }

    /// <summary>彩虹呼吸 / 波浪 / 跑马由硬件生成颜色；其余效果使用用户颜色。</summary>
    private static bool LightBarSupportsColor(int effect) => effect is not (20 or 3 or 9);

    private void UpdateBodySwatches(StackPanel host, string selectedHex)
    {
        foreach (object child in host.Children)
        {
            if (child is not Button button)
            {
                continue;
            }

            bool selected = string.Equals(button.Tag as string, selectedHex,
                StringComparison.OrdinalIgnoreCase);
            button.BorderThickness = new Thickness(selected ? 2 : 0);
            button.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.White);
            button.Opacity = selected ? 1 : 0.6;
        }
    }

    private static Color ParseBodyColor(string hex)
    {
        string value = (hex ?? string.Empty).Trim().TrimStart('#');
        if (value.Length == 6 &&
            byte.TryParse(value[..2], NumberStyles.HexNumber, null, out byte r) &&
            byte.TryParse(value[2..4], NumberStyles.HexNumber, null, out byte g) &&
            byte.TryParse(value[4..6], NumberStyles.HexNumber, null, out byte b))
        {
            return Color.FromArgb(255, r, g, b);
        }

        return Color.FromArgb(255, 0, 229, 208);
    }

    private static string HexOfBodyColor(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    private void ApplyBodyLightsOnStartup()
    {
        if (_bodyLights is null)
        {
            return;
        }

        // 只恢复用户明确开启过的 zone；默认关闭时不主动熄灭厂灯。
        if (AppSettings.LightBarEnabled)
        {
            ApplyBodyLight(IteZoneService.LightBarZone);
        }

        if (AppSettings.LogoEnabled)
        {
            ApplyBodyLight(IteZoneService.LogoZone);
        }
    }

    /// <summary>启动时自动接管键盘灯光；主窗口加载完成后调用。</summary>
    public void AutoStart()
    {
        _autoStartRequested = true;
        TryAutoStart();
    }

    private void TryAutoStart()
    {
        if (!_autoStartRequested || _autoStartDone || !_loaded || _shutdown || _powered)
        {
            return;
        }

        _autoStartDone = true;
        Log($"auto-start requested, alreadyOn={PowerSwitch.IsOn}");

        // 通知开机 prelight 停止推流并释放 HID，避免两边同时写键盘。
        PrelightService.SignalTakeover();

        // M3Switch.IsOn 的程序化赋值不会触发 Toggled，必须直接调用接管流程。
        PowerSwitch.IsOn = true;
        _ = StartAutoPowerAsync();
    }

    private async Task StartAutoPowerAsync()
    {
        // 给 prelight 一个帧周期退出并释放句柄，避免交接瞬间两边同时写 HID。
        await Task.Delay(120);

        // 刚登录时 HID / 官方服务可能还没就绪；失败后重试几次再放弃。
        for (int attempt = 0; attempt < 3 && !_shutdown; attempt++)
        {
            try
            {
                await PowerOnAsync();
                if (_powered)
                {
                    ApplyBodyLightsOnStartup();
                    return;
                }
            }
            catch (Exception ex)
            {
                Log("auto power-on exception: " + ex);
            }

            Log($"auto power-on retry {attempt + 1}");
            await Task.Delay(1500);
        }
    }

    private static void Log(string message)
    {
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(AppContext.BaseDirectory, "lighting.log"),
                $"{DateTime.Now:O} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_shutdown)
        {
            return;
        }

        SaveSettings();
        _loaded = false;
        _active = false;
        StopPolicyTimer();
        StopRenderLoop();
        _bodyApplyTimer?.Stop();
        _bodySleepTimer?.Stop();
        _powered = false;
        _policyOff = false;
        PowerSwitch.IsOn = false;
        FpsText.Text = "实际 0 FPS";
        StartCleanup();
    }

    /// <summary>
    /// 页面可见性。切走只记录状态，不停止渲染、不关灯、不恢复原厂灯效；
    /// 灯效在后台继续，_powered / _policyOff 仍然生效。
    /// 恢复原厂与停止 HID 只发生在页面 Unloaded、窗口关闭或程序退出时。
    /// </summary>
    public void SetActive(bool active)
    {
        if (_shutdown)
        {
            return;
        }

        _active = active;
        if (active)
        {
            if (_loaded)
            {
                ActivatePage();
            }

            return;
        }

        // 接管中继续在后台渲染（现有行为）；纯预览则停掉，避免不可见时空转。
        if (!_powered)
        {
            StopRenderLoop();
        }
    }

    private async void ActivatePage()
    {
        if (!_loaded || !_active || _shutdown)
        {
            return;
        }

        Task? cleanup = _cleanupTask;
        if (cleanup is not null)
        {
            try
            {
                await cleanup;
            }
            catch
            {
            }

            if (ReferenceEquals(_cleanupTask, cleanup))
            {
                _cleanupTask = null;
            }
        }

        if (!_loaded || !_active || _shutdown)
        {
            return;
        }

        StartPolicyTimer();
        DeviceChip.Text = _lights.IsConnected ? "已连接 · ITE8291" : "待接管";

        if (_powered && !_policyOff)
        {
            if (!_lights.IsConnected)
            {
                Connect();
            }

            StartRenderLoop();
        }
        else if (_powered)
        {
            // 自动关灯期间保持停止，等策略解除后再恢复。
            FpsText.Text = "实际 0 FPS";
        }
        else
        {
            // 未接管也启动渲染循环：只画帧缓冲，不连接、不写入 HID。
            StatusLine.Clear(StatusText);
            StartRenderLoop();
        }
    }

    private void StartCleanup()
    {
        if (_shutdown)
        {
            return;
        }

        _cleanupTask = Task.Run(async () =>
        {
            await _powerGate.WaitAsync();
            try
            {
                lock (_renderGate)
                {
                    _lights.RestoreOriginalLighting();
                }
            }
            finally
            {
                _powerGate.Release();
            }
        });

        _ = _cleanupTask.ContinueWith(_ => _queue.TryEnqueue(() =>
        {
            if (!_active && !_shutdown)
            {
                StatusLine.Clear(StatusText);
            }
        }), TaskScheduler.Default);
    }

    private void SubscribeWindowClosed()
    {
        if (App.CurrentWindow is { } window)
        {
            window.Closed -= OnMainWindowClosed;
            window.Closed += OnMainWindowClosed;
        }
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        if (_shutdown)
        {
            return;
        }

        _shutdown = true;
        _active = false;
        SaveSettings();
        StopPolicyTimer();
        StopRenderLoop();
        _powered = false;
        _policyOff = false;

        try
        {
            _cleanupTask?.Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
        }

        bool gateHeld = false;
        try
        {
            // 等正在执行的开关灯操作结束，避免退出瞬间又被切回自定义模式。
            gateHeld = _powerGate.Wait(TimeSpan.FromSeconds(4));
        }
        catch
        {
        }

        try
        {
            lock (_renderGate)
            {
                _lights.RestoreOriginalLighting();
            }
        }
        catch
        {
        }
        finally
        {
            if (gateHeld)
            {
                _powerGate.Release();
            }
        }
    }

    private void Connect()
    {
        if (_connecting || _shutdown)
        {
            return;
        }

        _connecting = true;
        _ = Task.Run(async () =>
        {
            bool ok = false;
            bool skip = false;
            string error = string.Empty;

            await _powerGate.WaitAsync();
            try
            {
                if (_shutdown)
                {
                    skip = true;
                }
                else
                {
                    ok = _lights.TryConnect();
                    error = _lights.LastError;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            finally
            {
                _powerGate.Release();
            }

            _queue.TryEnqueue(() =>
            {
                _connecting = false;
                if (skip || _shutdown)
                {
                    return;
                }

                DeviceChip.Text = ok ? "已连接 · ITE8291" : "未连接";
                if (!ok)
                {
                    StatusLine.Error(StatusText, $"连接失败：{error}");
                }
                else if (_powered && !_policyOff)
                {
                    StartRenderLoop();
                }
            });
        });
    }

    private void LoadSettingsToUi()
    {
        LightingSettings settings = LightingSettingsStore.Load();

        _effect = LightsService.IsKnownEffect(settings.Effect) ? settings.Effect : "static";
        _color = ParseHex(settings.Color, Color.FromArgb(255, 0, 229, 208));
        _customKeyColors = settings.CustomKeyColors.ToDictionary(
            pair => pair.Key,
            pair => ParseHex(pair.Value, _color));
        _lights.SetCustomColors(_customKeyColors);
        _speed = Math.Clamp(settings.Speed, 0.5, 2.0);
        _reverse = settings.Reverse;
        _randomColors = settings.RandomColors;
        _selectedFps = FrameRates.Contains(settings.Fps) ? settings.Fps : 30;
        _effectiveFps = _selectedFps;
        _idleMinutes = IdleMinuteValues.Contains(settings.IdleMinutes) ? settings.IdleMinutes : 0;
        _engine = settings.Engine is "hardware" ? "hardware" : "streamer";
        _hardwareEffect = LightsService.HardwareEffects.Any(effect => effect.Id == settings.HardwareEffect)
            ? settings.HardwareEffect
            : 3;
        _batteryFirmware = settings.BatteryPolicy != "streamer";
        _ceremony = settings.CeremonyEnabled;
        BatteryFirmwareSwitch.IsOn = _batteryFirmware;
        CeremonySwitch.IsOn = _ceremony;
        UpdateEngineUi();

        BrightnessSlider.Value = Math.Clamp(settings.Brightness, 5, 100);
        BrightnessValue.Text = ((int)Math.Round(BrightnessSlider.Value)).ToString(CultureInfo.InvariantCulture);

        SpeedSlider.Value = _speed;
        SpeedValue.Text = _speed.ToString("0.0#", CultureInfo.InvariantCulture) + "×";
        RandomColorSwitch.IsOn = _randomColors;
        UpdateBatteryOffUi();
    }

    private void SaveSettings()
    {
        if (_initializing || !_loaded)
        {
            return;
        }

        var settings = new LightingSettings
        {
            Effect = _effect,
            Color = ToHex(_color),
            Brightness = (int)Math.Round(BrightnessSlider.Value),
            Speed = _speed,
            Reverse = _reverse,
            RandomColors = _randomColors,
            Fps = _selectedFps,
            IdleMinutes = _idleMinutes,
            Engine = _engine,
            HardwareEffect = _hardwareEffect,
            BatteryPolicy = _batteryFirmware ? "hardware" : "streamer",
            CeremonyEnabled = _ceremony,
            CustomKeyColors = _customKeyColors.ToDictionary(
                pair => pair.Key,
                pair => ToHex(pair.Value)),
            // 旧字段保留写入，仅用于老版本兼容；实际策略读取 AppSettings。
            BatteryAutoOff = AppSettings.LightingBatteryOff
        };
        LightingSettingsStore.Save(settings);

        // SYSTEM 开机任务读不到用户目录，必须镜像到 ProgramData。
        PrelightService.Mirror(settings);
    }

    // ── 三个灯效区域的入口 / 二级页 ─────────────────────────────

    private void OpenDetail(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key })
        {
            ShowView(key);
        }
    }

    private void Back_Click(object sender, RoutedEventArgs e) => ShowView("hub");

    private void ShowView(string key)
    {
        bool hub = key == "hub";
        if (!hub && key is not ("keyboard" or "lightbar" or "logo"))
        {
            return;
        }

        if (key == _currentView)
        {
            return;
        }

        string previous = _currentView;
        _currentView = key;

        FrameworkElement? incoming = ViewFor(key);
        FrameworkElement? outgoing = ViewFor(previous);
        if (incoming is null)
        {
            return;
        }

        HubHeader.Visibility = hub ? Visibility.Visible : Visibility.Collapsed;
        DetailHeader.Visibility = hub ? Visibility.Collapsed : Visibility.Visible;

        if (!hub)
        {
            (DetailTitle.Text, DetailSubtitle.Text) = key switch
            {
                "keyboard" => ("键盘灯光", "逐键 RGB · 预览 / 接管 / 自动策略"),
                "lightbar" => ("海岸线灯带", "机身前缘光带 · ITE zone 2"),
                _ => ("品牌 Logo", "主板 EC PWM · 单色 / 呼吸 / 多彩")
            };
        }

        // 前进：新页从右侧进入，旧页向左退；返回：反过来。
        TransitionViews(outgoing, incoming, back: hub);
        UpdateHubSubtitles();
    }

    private FrameworkElement? ViewFor(string key) => key switch
    {
        "keyboard" => KeyboardScroll,
        "lightbar" => LightBarScroll,
        "logo" => LogoScroll,
        _ => HubScroll
    };

    private void TransitionViews(FrameworkElement? outgoing, FrameworkElement incoming, bool back)
    {
        _viewSpring?.Cancel();
        _opacitySpring?.Cancel();
        _outSpring?.Cancel();
        _outFade?.Cancel();

        // 上一次动画可能被打断，残留的页面先复位并收起。
        foreach (FrameworkElement view in new FrameworkElement[]
                 { HubScroll, KeyboardScroll, LightBarScroll, LogoScroll })
        {
            if (ReferenceEquals(view, incoming) || ReferenceEquals(view, outgoing))
            {
                continue;
            }

            view.Visibility = Visibility.Collapsed;
            view.Opacity = 1;
            view.IsHitTestVisible = true;
            if (view.RenderTransform is TranslateTransform stale)
            {
                stale.X = 0;
            }
        }

        double direction = back ? -1 : 1;

        if (outgoing is not null && !ReferenceEquals(outgoing, incoming))
        {
            FrameworkElement leaving = outgoing;
            leaving.Visibility = Visibility.Visible;
            leaving.IsHitTestVisible = false;
            TranslateTransform leavingTransform = EnsureTranslate(leaving);
            leavingTransform.X = 0;
            leaving.Opacity = 1;

            _outSpring = Spring.Start(0, -direction * 40, 0.72, 380,
                v => leavingTransform.X = v);
            _outFade = Spring.Start(1, 0, 1.0, 750,
                v => leaving.Opacity = v,
                () =>
                {
                    if (!ReferenceEquals(ViewFor(_currentView), leaving))
                    {
                        leaving.Visibility = Visibility.Collapsed;
                        leaving.Opacity = 1;
                        leaving.IsHitTestVisible = true;
                        leavingTransform.X = 0;
                    }
                });
        }

        incoming.Visibility = Visibility.Visible;
        incoming.IsHitTestVisible = true;
        TranslateTransform transform = EnsureTranslate(incoming);
        transform.X = direction * 46;
        incoming.Opacity = 0.45;

        _viewSpring = Spring.Start(direction * 46, 0, 0.62, 380, v => transform.X = v);
        _opacitySpring = Spring.Start(0.45, 1, 1.0, 900, v => incoming.Opacity = v);
    }

    private static TranslateTransform EnsureTranslate(FrameworkElement view)
    {
        if (view.RenderTransform is TranslateTransform transform)
        {
            return transform;
        }

        transform = new TranslateTransform();
        view.RenderTransform = transform;
        return transform;
    }

    private void UpdateHubSubtitles()
    {
        string takeover = !_powered ? "未接管" : _policyOff ? "已接管 · 睡眠中" : "已接管";
        string keyboardName = EffectiveEngine == "hardware"
            ? HardwareEffectName(_hardwareEffect)
            : EffectName(_effect);
        KeyboardHubSubtitle.Text = $"{keyboardName} · {ToHex(_color)} · {takeover}";
        KeyboardHubDot.Background = new SolidColorBrush(_color);

        LightBarHubSubtitle.Text =
            $"{BodyEffectName(_lightBarEffect)} · {HexOfBodyColor(_lightBarColor)} · " +
            (AppSettings.LightBarEnabled ? "开启" : "关闭");
        LightBarHubDot.Background = new SolidColorBrush(_lightBarColor);

        LogoHubSubtitle.Text = AppSettings.LogoEnabled
            ? $"{LogoEffectName(_logoEffect)} · {HexOfBodyColor(_logoColor)} · 开启"
            : $"{LogoEffectName(_logoEffect)} · 关闭";
        LogoHubDot.Background = new SolidColorBrush(_logoColor);

        UpdateBodyHero();
        UpdateBodyControls();
    }

    private void UpdateBodyHero()
    {
        if (LightBarHero is null || LogoHero is null)
        {
            return;
        }

        LightBarHeroTitle.Text = BodyEffectName(_lightBarEffect);
        LightBarHeroSubtitle.Text = $"海岸线灯带 · {HexOfBodyColor(_lightBarColor)}";
        LightBarHero.Background = HeroBrush(_lightBarColor);
        LightBarRgbText.Text = "RGB : " + HexOfBodyColor(_lightBarColor).TrimStart('#');
        ApplyHeroForeground(_lightBarColor, LightBarHeroTitle, LightBarHeroSubtitle, LightBarHeroIcon);

        LogoHeroTitle.Text = LogoEffectName(_logoEffect);
        LogoHeroSubtitle.Text = $"品牌 Logo · {HexOfBodyColor(_logoColor)}";
        LogoHero.Background = HeroBrush(_logoColor);
        LogoRgbText.Text = "RGB : " + HexOfBodyColor(_logoColor).TrimStart('#');
        ApplyHeroForeground(_logoColor, LogoHeroTitle, LogoHeroSubtitle, LogoHeroIcon);
    }

    private static void ApplyHeroForeground(Color color, TextBlock title, TextBlock subtitle,
        FontIcon icon)
    {
        // 白/浅色 Logo 上白字会看不见，按相对亮度切换深色文字。
        bool light = 0.299 * color.R + 0.587 * color.G + 0.114 * color.B > 165;
        var foreground = light
            ? Color.FromArgb(255, 28, 28, 30)
            : Color.FromArgb(255, 255, 255, 255);
        var soft = light
            ? Color.FromArgb(210, 40, 40, 44)
            : Color.FromArgb(204, 255, 255, 255);
        var iconColor = light
            ? Color.FromArgb(150, 40, 40, 44)
            : Color.FromArgb(150, 255, 255, 255);

        title.Foreground = new SolidColorBrush(foreground);
        subtitle.Foreground = new SolidColorBrush(soft);
        icon.Foreground = new SolidColorBrush(iconColor);
    }

    private static LinearGradientBrush HeroBrush(Color color)
    {
        var dark = Color.FromArgb(255,
            (byte)(color.R * 0.32),
            (byte)(color.G * 0.32),
            (byte)(color.B * 0.32));
        var brush = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = new Windows.Foundation.Point(1, 1)
        };
        brush.GradientStops.Add(new GradientStop { Color = color, Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = dark, Offset = 1 });
        return brush;
    }

    private static string LogoEffectName(int effect) => effect switch
    {
        2 => "呼吸",
        20 => "多彩",
        _ => "单色"
    };

    private static string BodyEffectName(int effect) => effect switch
    {
        2 => "呼吸",
        3 => "波浪",
        4 => "对撞",
        6 => "流星",
        9 => "跑马",
        10 => "闪烁",
        20 => "彩虹呼吸",
        _ => "常亮"
    };

    /// <summary>主题色切换后由主窗口重刷程序化画刷。</summary>
    public void ApplyThemeColors() => ApplyStyles();

    private void ApplyStyles()
    {
        if (!_loaded)
        {
            return;
        }

        bool dark = ActualTheme == ElementTheme.Dark;
        Scheme scheme = MaterialColor.Current(dark);

        Windows.UI.Color selected = scheme.PrimaryContainer.ToColor();
        Windows.UI.Color selectedForeground = scheme.OnPrimaryContainer.ToColor();
        Windows.UI.Color idle = scheme.SurfaceContainerHigh.ToColor();
        Windows.UI.Color idleForeground = scheme.OnSurfaceVariant.ToColor();

        foreach (Button button in _effectButtons)
        {
            bool on = button.Tag as string == _effect;
            button.Background = new SolidColorBrush(on ? selected : idle);
            button.Foreground = new SolidColorBrush(on ? selectedForeground : idleForeground);
            if (button is MorphButton morph)
            {
                morph.IsMorphedSelected = on;
            }
        }

        ColorHexText.Text = ToHex(_color);
        var ring = new SolidColorBrush(scheme.Primary.ToColor());
        foreach (Button swatch in _swatches)
        {
            bool swatchSelected = swatch.Tag as string == ToHex(_color);
            swatch.BorderThickness = new Thickness(swatchSelected ? 3 : 0);
            swatch.BorderBrush = ring;
        }

        CustomKeyboardSubtitle.Text = _effect == "custom" && _customKeyColors.Count > 0
            ? $"已上色 {_customKeyColors.Count} 键 · 已启用"
            : "逐键上色 · 左键上色，右键擦除";

        ApplySegmentStyles(scheme);
        ApplyEngineSegment(selectedForeground, idleForeground);
        UpdateHardwareEffectSelection(scheme);
        UpdateExtraIconBrushes(scheme);
        UpdateEngineUi();
        UpdateParameterAvailability();
        UpdatePreviewInfo();
        UpdateBatteryOffUi();

        if (_bodyInitialized)
        {
            UpdateEffectSelection(LightBarEffects, AppSettings.LightBarEffect);
            UpdateEffectSelection(LogoEffects, AppSettings.LogoEffect);
            UpdateBodySwatches(LightBarSwatches, AppSettings.LightBarHex);
            UpdateBodySwatches(LogoSwatches, AppSettings.LogoHex);
            UpdateHubSubtitles();
            UpdateSleepUi();
        }
    }

    private void UpdatePreviewInfo()
    {
        if (EffectiveEngine == "hardware")
        {
            string name = LightsService.HardwareEffects
                              .FirstOrDefault(effect => effect.Id == _hardwareEffect).Name
                          ?? "固件灯效";
            PreviewInfoText.Text = $"{name} · 固件灯效 · 预览为示意，实际由键盘 MCU 渲染";
            return;
        }

        if (_effect == "custom")
        {
            PreviewInfoText.Text =
                $"自定义键盘背光 · 已上色 {_customKeyColors.Count} 键 · 预览不会接管键盘；打开右上角开关后才会写入";
            return;
        }

        PreviewInfoText.Text =
            $"{EffectName(_effect)} · 主色 {ToHex(_color)} · 预览不会接管键盘；打开右上角开关后才会写入";
    }

    /// <summary>固件效果没有逐键帧，预览用最接近的推流效果示意。</summary>
    private static string PreviewEffectForHardware(int id) => id switch
    {
        2 => "breath",
        3 => "wave",
        4 => "sparkle",
        5 => "rainbow",
        6 => "ripple",
        9 => "wave",
        10 => "rain",
        13 => "ripple",
        14 => "current",
        17 => "sparkle",
        18 => "sparkle",
        19 => "rainbow",
        21 => "sparkle",
        33 => "ripple",
        52 => "wave",
        _ => "static"
    };

    private static string HardwareEffectName(int id)
    {
        foreach ((int effectId, string name, string _) in LightsService.HardwareEffects)
        {
            if (effectId == id)
            {
                return name;
            }
        }

        return "固件灯效";
    }

    private static string EffectName(string effect) => effect switch
    {
        "breath" => "呼吸",
        "rainbow" => "彩虹",
        "wave" => "波浪",
        "sparkle" => "星光",
        "flame" => "火焰",
        "rain" => "雨滴",
        "matrix" => "矩阵",
        "ripple" => "涟漪",
        "quicksand" => "流沙",
        "current" => "电流",
        "wheel" => "色轮",
        "lightning" => "闪电",
        "touch" => "双向电流",
        "devour" => "吞食",
        "flash" => "闪烁",
        "mix" => "混色",
        "thinking" => "思维",
        "colorfulwave" => "多彩波浪",
        "music" => "音乐",
        "custom" => "自定义键盘背光",
        _ => "静态"
    };

    private void ApplySegmentStyles(Scheme scheme)
    {
        var selectedForeground = new SolidColorBrush(scheme.OnPrimaryContainer.ToColor());
        var idleForeground = new SolidColorBrush(scheme.OnSurfaceVariant.ToColor());

        ApplyDirectionSegment(selectedForeground.Color, idleForeground.Color);
        ApplyFpsSegment(selectedForeground.Color, idleForeground.Color);

        // 不适用时开关显示为关，但保留用户的选择，切回支持的效果后恢复。
        RandomColorSwitch.IsOn = _randomColors && LightsService.SupportsRandomColors(_effect);
    }

    private void ApplyDirectionSegment(Windows.UI.Color selectedForeground, Windows.UI.Color idleForeground)
    {
        string selected = _reverse ? "reverse" : "forward";
        foreach (Button button in _directionButtons)
        {
            bool on = button.Tag as string == selected;
            ((SolidColorBrush)button.Foreground).Color =
                on ? selectedForeground : idleForeground;
        }

        bool first = !_directionPlaced;
        bool animate = _directionPlaced && _directionTag != selected;
        _directionTag = selected;
        PlaceDirectionIndicator(animate);
        _directionPlaced = true;
        if (first)
        {
            _queue.TryEnqueue(() => PlaceDirectionIndicator(false));
        }
    }

    private void DirectionSegment_LayoutUpdated(object? sender, object e)
    {
        if (DirectionSegmentHost.ActualWidth <= 0)
        {
            return;
        }

        DirectionSegmentHost.LayoutUpdated -= DirectionSegment_LayoutUpdated;
        PlaceDirectionIndicator(false);
    }

    private void PlaceDirectionIndicator(bool animate)
    {
        Button target = _reverse ? DirectionReverse : DirectionForward;
        SegmentPill.Move(DirectionIndicator, DirectionSegmentHost, target,
            DirectionIndicatorTransform, animate);
    }

    private void ApplyFpsSegment(Windows.UI.Color selectedForeground, Windows.UI.Color idleForeground)
    {
        string selected = _selectedFps.ToString(CultureInfo.InvariantCulture);
        Button? target = null;
        foreach (Button button in _fpsButtons)
        {
            bool on = button.Tag as string == selected;
            button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            button.Foreground = new SolidColorBrush(on ? selectedForeground : idleForeground);
            if (on)
            {
                target = button;
            }
        }

        if (target is not null)
        {
            SegmentPill.Move(FpsIndicator, FpsSegmentHost, target,
                FpsIndicatorTransform, animate: true);
        }
    }

    private static bool HardwareIsCircular(int id) =>
        id is 3 or 5 or 6 or 9 or 10 or 14 or 17 or 52;

    private static bool HardwareUsesColor(int id) => !HardwareIsCircular(id);

    private static bool HardwareUsesSpeed(int id) => id is not (1 or 21);

    private void UpdateParameterAvailability()
    {
        bool hardware = EffectiveEngine == "hardware";

        bool speedEnabled = hardware
            ? HardwareUsesSpeed(_hardwareEffect)
            : LightsService.IsDynamicEffect(_effect);
        SpeedSlider.IsEnabled = speedEnabled;
        SpeedValue.Opacity = speedEnabled ? 1 : 0.38;

        bool directionEnabled = hardware
            ? HardwareIsCircular(_hardwareEffect)
            : LightsService.SupportsDirection(_effect);
        DirectionForward.IsEnabled = directionEnabled;
        DirectionReverse.IsEnabled = directionEnabled;
        DirectionHint.Text = directionEnabled
            ? "控制扫过与流动方向"
            : "此效果不区分方向";

        bool randomEnabled = !hardware && LightsService.SupportsRandomColors(_effect);
        RandomColorSwitch.IsEnabled = randomEnabled;
        RandomColorSwitch.Opacity = randomEnabled ? 1 : 0.38;
        RandomHint.Text = hardware
            ? "固件灯效由键盘硬件生成颜色"
            : randomEnabled
                ? "每个键或每列使用独立色相"
                : "此效果不支持随机颜色";

        bool colorSupported = hardware
            ? HardwareUsesColor(_hardwareEffect)
            : LightsService.SupportsPrimaryColor(_effect);
        bool colorEnabled = colorSupported &&
                            !(randomEnabled && _randomColors);
        ColorRow.Opacity = colorEnabled ? 1 : 0.38;
        ColorRow.IsHitTestVisible = colorEnabled;
        KeyboardHsvPanel.Opacity = colorEnabled ? 1 : 0.38;
        KeyboardHsvPanel.IsHitTestVisible = colorEnabled;
        KeyboardHsv.IsEnabled = colorEnabled;

        foreach (Button swatch in _swatches)
        {
            swatch.IsTabStop = colorEnabled;
        }

        ColorHint.Text = !colorSupported
            ? hardware
                ? "此固件灯效由硬件生成颜色"
                : "此效果使用固定配色"
            : colorEnabled
                ? hardware ? "固件引擎使用该主色" : "用于单色与渐变效果"
                : "随机颜色已启用，主色暂不生效";
    }

    private void Effect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string tag ||
            !LightsService.IsKnownEffect(tag))
        {
            return;
        }

        _effect = tag;
        ApplyStyles();
        SaveSettings();
        StartRenderLoop();
    }

    /// <summary>参数变化后：推流引擎继续跑帧循环，固件引擎合并 200ms 后重下发。</summary>
    private void AfterParameterChanged()
    {
        if (_powered && !_policyOff && EffectiveEngine == "hardware")
        {
            ScheduleHardwareApply();
        }
        else
        {
            StartRenderLoop();
        }
    }

    private void Color_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string tag)
        {
            return;
        }

        _color = ParseHex(tag, _color);
        KeyboardHsv.SetColor(_color);
        ApplyStyles();
        SaveSettings();
        AfterParameterChanged();
    }

    private void KeyboardHsv_ColorChanged(object? sender, EventArgs e)
    {
        if (_initializing)
        {
            return;
        }

        _color = KeyboardHsv.Color;
        ApplyStyles();
        SaveSettings();
        AfterParameterChanged();
    }

    private void Speed_Changed(object? sender, M3SliderValueChangedEventArgs e)
    {
        SpeedValue.Text = e.NewValue.ToString("0.0#", CultureInfo.InvariantCulture) + "×";
        if (_initializing)
        {
            return;
        }

        _speed = e.NewValue;
        SaveSettings();
        AfterParameterChanged();
    }

    private void Brightness_Changed(object? sender, M3SliderValueChangedEventArgs e)
    {
        BrightnessValue.Text = ((int)Math.Round(e.NewValue)).ToString(CultureInfo.InvariantCulture);
        if (_initializing)
        {
            return;
        }

        SaveSettings();
        AfterParameterChanged();
    }

    private void Direction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string tag)
        {
            return;
        }

        _reverse = tag == "reverse";
        ApplyStyles();
        SaveSettings();
        AfterParameterChanged();
    }

    private void RandomColor_Toggled(object? sender, EventArgs e)
    {
        _randomColors = RandomColorSwitch.IsOn;
        ApplyStyles();
        SaveSettings();
        StartRenderLoop();
    }

    private void BatteryOff_Toggled(object? sender, EventArgs e)
    {
        if (_syncingBatteryOff)
        {
            return;
        }

        AppSettings.LightingBatteryOff = BatteryOffSwitch.IsOn;
        // 立即按当前电源状态评估，不用等下一秒定时器。
        BodySleep_Tick(null, EventArgs.Empty);
    }

    private void UpdateBatteryOffUi()
    {
        if (!_loaded)
        {
            return;
        }

        bool on = AppSettings.LightingBatteryOff;
        if (BatteryOffSwitch.IsOn == on)
        {
            return;
        }

        _syncingBatteryOff = true;
        BatteryOffSwitch.IsOn = on;
        _syncingBatteryOff = false;
    }

    private void Fps_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string tag ||
            !int.TryParse(tag, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fps) ||
            !FrameRates.Contains(fps))
        {
            return;
        }

        _selectedFps = fps;
        _effectiveFps = fps;
        _slowSubmits = 0;
        ApplyFrameInterval();
        ApplyStyles();
        SaveSettings();
        ResetFpsWindow();
        StartRenderLoop();
        StatusLine.Clear(StatusText);
    }

    private async void Power_Toggled(object? sender, EventArgs e)
    {
        if (_initializing || _shutdown)
        {
            return;
        }

        bool target = PowerSwitch.IsOn;
        Log($"toggled {target}");
        try
        {
            if (target)
            {
                await PowerOnAsync();
            }
            else
            {
                await PowerOffAsync();
            }
        }
        catch (Exception ex)
        {
            Log("toggled exception: " + ex);
            _powered = false;
            _policyOff = false;
            PowerSwitch.IsOn = false;
            StopRenderLoop();
            FpsText.Text = "实际 0 FPS";
            StatusLine.Error(StatusText, $"灯光操作失败：{ex.Message}");
            try
            {
                await Task.Run(() => _lights.RestoreOriginalLighting());
            }
            catch
            {
            }

            // 回到未接管的纯预览状态。
            StartRenderLoop();
        }
    }

    private async Task PowerOnAsync()
    {
        Log("PowerOnAsync enter");
        _powered = true;
        _policyOff = false;

        // 电池供电且启用“拔电切固件”时，从接管第一帧就交给 MCU，避免先跑一轮推流。
        _batteryEngineSwitched = _engine == "streamer" &&
                                 _batteryFirmware &&
                                 !AppSettings.LightingBatteryOff &&
                                 LightingSystemState.IsOnBattery;
        UpdateEngineUi();
        StatusLine.Clear(StatusText);

        await _powerGate.WaitAsync();
        bool gateReleased = false;
        bool ok;
        string engine = EffectiveEngine;
        int brightness = (int)Math.Round(BrightnessSlider.Value);

        try
        {
            ok = await Task.Run(() =>
            {
                try
                {
                    if (!_powered || _shutdown)
                    {
                        return false;
                    }

                    // 只有真正开灯时才暂停官方服务，关灯后立即恢复。
                    _lights.SuspendOfficialService();
                    if (!_lights.IsConnected && !_lights.TryConnect())
                    {
                        return false;
                    }

                    if (engine == "hardware")
                    {
                        // 固件引擎不需要进入 0x33 逐帧模式；直接下发 MCU 效果。
                        bool applied = _lights.IsConnected && _lights.ApplyHardwareEffect(
                            _hardwareEffect, brightness, _speed, _reverse, _color);
                        Log($"power-on hardware effect={_hardwareEffect} ok={applied} " +
                            $"err={_lights.LastError}");
                        return applied;
                    }

                    _lights.EnterCustomModePublic();

                    // EnterCustomMode 的成功回调不可靠；实际提交一帧才算真正接管。
                    // 登录后设备/官方服务可能尚未就绪，失败时由上层重试。
                    return _lights.IsConnected && _lights.SubmitCurrent();
                }
                finally
                {
                    // 在后台释放，退出流程等待此信号量时不会被 UI 续体卡死。
                    _powerGate.Release();
                    gateReleased = true;
                }
            });
        }
        finally
        {
            if (!gateReleased)
            {
                _powerGate.Release();
            }
        }

        if (!_powered || _shutdown)
        {
            return;
        }

        if (!ok)
        {
            Log("power-on failed: " + _lights.LastError);
            _powered = false;
            await Task.Run(() =>
            {
                // 与预览渲染互斥，避免回落时把预览帧误发给键盘。
                lock (_renderGate)
                {
                    _lights.RestoreOriginalLighting();
                }
            });
            PowerSwitch.IsOn = false;
            DeviceChip.Text = "未连接";
            StatusLine.Error(StatusText, $"开启失败：{_lights.LastError}");
            StartRenderLoop();
            return;
        }

        Log("power-on ok");
        _takeoverStartedAt = _clock.Elapsed.TotalSeconds;
        DeviceChip.Text = "已连接 · ITE8291";
        StatusLine.Clear(StatusText);
        UpdateHubSubtitles();
        EvaluatePolicy();

        // 迎宾已前移到开机 SYSTEM 任务；登录后的接管不再重播。
        if (!_policyOff)
        {
            StartRenderLoop();
        }
    }

    private async Task PowerOffAsync()
    {
        _powered = false;
        _policyOff = false;
        _policyReason = string.Empty;
        StopRenderLoop();
        FpsText.Text = "实际 0 FPS";
        StatusLine.Clear(StatusText);

        await _powerGate.WaitAsync();
        bool gateReleased = false;

        try
        {
            if (_powered || _shutdown)
            {
                return;
            }

            await Task.Run(() =>
            {
                try
                {
                    lock (_renderGate)
                    {
                        _lights.RestoreOriginalLighting();
                    }
                }
                finally
                {
                    _powerGate.Release();
                    gateReleased = true;
                }
            });

            DeviceChip.Text = "待接管";
            StatusLine.Clear(StatusText);
            UpdateHubSubtitles();
        }
        finally
        {
            if (!gateReleased)
            {
                _powerGate.Release();
            }
        }

        // 关闭接管后回到纯预览：页面仍可见时继续渲染，不写 HID。
        StartRenderLoop();
    }

    private void StartPolicyTimer()
    {
        _policyTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _policyTimer.Tick -= Policy_Tick;
        _policyTimer.Tick += Policy_Tick;
        _policyTimer.Start();
        EvaluatePolicy();
    }

    private void StopPolicyTimer()
    {
        _policyTimer?.Stop();
    }

    private void Policy_Tick(object? sender, object e)
    {
        EvaluatePolicy();
    }

    private void EvaluatePolicy()
    {
        if (_shutdown || !_powered)
        {
            if (!_powered && _policyOff)
            {
                _policyOff = false;
                _policyReason = string.Empty;
            }

            return;
        }

        bool onBattery = LightingSystemState.IsOnBattery;
        bool battery = AppSettings.LightingBatteryOff && onBattery;

        // 拔电自动切固件：只在没有启用“电池关灯”且用户没有手动选固件引擎时生效。
        if (!_policyOff && !AppSettings.LightingBatteryOff && _batteryFirmware && _engine == "streamer")
        {
            bool shouldSwitch = onBattery;
            if (shouldSwitch != _batteryEngineSwitched)
            {
                _batteryEngineSwitched = shouldSwitch;
                ApplyStyles();
                _ = SwitchEngineAsync();
            }
        }

        TimeSpan idle = LightingSystemState.GetIdleTime();
        int sleepSeconds = AppSettings.LightingSleepSeconds;
        // 开机/接管前系统可能已经空闲很久；至少给接管后的一个完整睡眠周期，
        // 否则刚开灯 1 秒就会被判定为空闲并熄灯。
        double takeoverAge = _clock.Elapsed.TotalSeconds - _takeoverStartedAt;
        bool idleOff = sleepSeconds > 0 &&
                       idle.TotalSeconds >= sleepSeconds &&
                       takeoverAge >= sleepSeconds;
        bool shouldOff = battery || idleOff;

        if (shouldOff == _policyOff)
        {
            return;
        }

        if (shouldOff)
        {
            ApplyPolicyOff(battery, idleOff);
        }
        else
        {
            ApplyPolicyRestore();
        }
    }

    private void ApplyPolicyOff(bool battery, bool idleOff)
    {
        _policyOff = true;
        int sleepSeconds = Math.Max(1, AppSettings.LightingSleepSeconds);
        string idleText = sleepSeconds >= 60
            ? $"{sleepSeconds / 60} 分钟"
            : $"{sleepSeconds} 秒";
        _policyReason = battery && idleOff
            ? "电池供电且长时间空闲"
            : battery
                ? "电池供电"
                : $"空闲超过 {idleText}";

        string resume = battery && idleOff
            ? "按键并插电后恢复"
            : battery
                ? "插电后恢复"
                : "按键后恢复";

        StopRenderLoop();
        FpsText.Text = "实际 0 FPS";
        StatusLine.Clear(StatusText);
        Log($"keyboard sleep off: {_policyReason} ({resume})");
        UpdateHubSubtitles();

        bool hardware = EffectiveEngine == "hardware";
        _ = Task.Run(() =>
        {
            lock (_renderGate)
            {
                if (hardware)
                {
                    _lights.TurnOffHardware();
                }
                else
                {
                    _lights.RenderOff();
                }
            }
        });
    }

    /// <summary>
    /// HID 写入失败后的自动恢复：暂停官方服务、重新打开设备、重新进入逐帧模式、
    /// 验证一帧；成功则继续渲染，连续失败才回退“未接管”。
    /// </summary>
    private async Task RecoverLightingAsync()
    {
        if (_recovering || _shutdown)
        {
            return;
        }

        _recovering = true;
        StopRenderLoop();
        FpsText.Text = "实际 0 FPS";
        DeviceChip.Text = "重连中…";

        try
        {
            for (int attempt = 0; attempt < 4 && !_shutdown && _powered; attempt++)
            {
                string engine = EffectiveEngine;
                int brightness = (int)Math.Round(BrightnessSlider.Value);
                bool ok = await Task.Run(() =>
                {
                    try
                    {
                        _lights.SuspendOfficialService();
                        if (!_lights.TryConnect())
                        {
                            return false;
                        }

                        if (engine == "hardware")
                        {
                            return _lights.ApplyHardwareEffect(
                                _hardwareEffect, brightness, _speed, _reverse, _color);
                        }

                        _lights.EnterCustomModePublic();
                        return _lights.SubmitCurrent();
                    }
                    catch
                    {
                        return false;
                    }
                });

                if (!_powered || _shutdown)
                {
                    return;
                }

                if (ok)
                {
                    Log($"lighting recovered (attempt {attempt + 1})");
                    _takeoverStartedAt = _clock.Elapsed.TotalSeconds;
                    DeviceChip.Text = "已连接 · ITE8291";
                    StatusLine.Clear(StatusText);
                    UpdateHubSubtitles();
                    StartRenderLoop();
                    return;
                }

                await Task.Delay(1200);
            }
        }
        finally
        {
            _recovering = false;
        }

        if (_shutdown || !_powered)
        {
            return;
        }

        // 重连失败：回退到真实未接管状态，不能继续显示“已接管”而键盘是黑的。
        _powered = false;
        _policyOff = false;
        PowerSwitch.IsOn = false;
        DeviceChip.Text = "未连接";
        FpsText.Text = "实际 0 FPS";
        UpdateHubSubtitles();
        StatusLine.Error(StatusText, $"HID 重连失败：{_lights.LastError}");
    }

    private void ApplyPolicyRestore()
    {
        _policyOff = false;
        _takeoverStartedAt = _clock.Elapsed.TotalSeconds;
        string reason = _policyReason;
        _policyReason = string.Empty;
        StatusLine.Clear(StatusText);
        Log($"keyboard sleep restore: {reason}");
        UpdateHubSubtitles();

        if (!_lights.IsConnected)
        {
            Connect();
        }

        if (EffectiveEngine == "hardware")
        {
            _ = ApplyHardwareAsync();
            SetFpsMode(true);
            UpdateEngineUi();
            return;
        }

        StartRenderLoop();
    }

    private void StartRenderLoop()
    {
        if (_shutdown)
        {
            return;
        }

        // 接管态：必须已连接 HID，自动关灯期间保持停止。
        // 预览态：只要求页面可见，不连接、不提交任何 HID 数据。
        bool takeover = _powered && !_policyOff;
        if (_powered && !takeover)
        {
            return;
        }

        if (takeover)
        {
            if (!_lights.IsConnected)
            {
                return;
            }

            // 固件引擎完全由键盘 MCU 运算，不需要逐帧定时器。
            // 迎宾期间临时切推流时必须继续跑定时器。
            if (EffectiveEngine == "hardware" && !_ceremonyForcedStreamer)
            {
                StopRenderLoop();
                SetFpsMode(true);
                return;
            }
        }
        else if (!_loaded || !_active)
        {
            return;
        }

        SetFpsMode(takeover);

        _renderTimer ??= new DispatcherTimer();
        ApplyFrameInterval();
        _renderTimer.Tick -= OnRenderTick;
        _renderTimer.Tick += OnRenderTick;
        if (_renderTimer.IsEnabled)
        {
            return;
        }

        _lastClockSeconds = _clock.Elapsed.TotalSeconds;
        ResetFpsWindow();
        _renderTimer.Start();
    }

    private void SetFpsMode(bool takeover)
    {
        if (takeover && EffectiveEngine == "hardware" && !_ceremonyForcedStreamer)
        {
            _fpsModeSet = true;
            _fpsTakeover = true;
            _measuredFps = 0;
            FpsText.Text = "固件引擎 · 0 CPU";
            return;
        }

        if (_fpsModeSet && _fpsTakeover == takeover)
        {
            // 同一模式下只刷新预览文案（发送频率可能刚改过）。
            if (!takeover)
            {
                FpsText.Text = $"预览 {_selectedFps} FPS";
            }

            return;
        }

        _fpsModeSet = true;
        _fpsTakeover = takeover;
        _measuredFps = 0;
        ResetFpsWindow();
        FpsText.Text = takeover ? "实际 0 FPS" : $"预览 {_selectedFps} FPS";
    }

    private void StopRenderLoop()
    {
        _renderTimer?.Stop();
        _lastClockSeconds = 0;
        _audio.Stop();
    }

    /// <summary>只有音乐律动需要系统音频；切到其他效果或页面隐藏时立即释放采集。</summary>
    private void EnsureAudioCapture(bool active)
    {
        if (!active)
        {
            _audio.Stop();
            _audioErrorShown = false;
            return;
        }

        if (_audio.IsRunning)
        {
            return;
        }

        _audio.Start();
        if (!_audio.IsRunning && !_audioErrorShown)
        {
            _audioErrorShown = true;
            StatusLine.Error(StatusText,
                string.IsNullOrWhiteSpace(_audio.LastError)
                    ? "音乐律动不可用：未找到系统音频设备"
                    : $"音乐律动不可用：{_audio.LastError}");
        }
    }

    private void ApplyFrameInterval()
    {
        if (_renderTimer is not null)
        {
            // 预览没有 HID 提交耗时，不受降档影响，始终按用户选择的频率跑。
            int fps = _fpsTakeover ? _effectiveFps : _selectedFps;
            _renderTimer.Interval = TimeSpan.FromMilliseconds(1000.0 / Math.Max(1, fps));
        }
    }

    private void ResetFpsWindow()
    {
        _fpsWindowStart = 0;
        _fpsFrames = 0;
        _slowSubmits = 0;
    }

    private void OnRenderTick(object? sender, object e)
    {
        if (_shutdown || _busy || !_loaded)
        {
            return;
        }

        bool takeover = _powered && !_policyOff;
        if (_powered && !takeover)
        {
            return;
        }

        if (takeover && !_lights.IsConnected)
        {
            return;
        }

        if (!takeover && !_active)
        {
            return;
        }

        double now = _clock.Elapsed.TotalSeconds;
        if (_ceremonyActive && now >= _ceremonyUntil)
        {
            bool wasForced = _ceremonyForcedStreamer;
            _ceremonyActive = false;
            _ceremonyForcedStreamer = false;
            if (!wasForced)
            {
                Log("ceremony end");
            }
        }

        double elapsed = _lastClockSeconds <= 0
            ? 1.0 / Math.Max(1, _effectiveFps)
            : now - _lastClockSeconds;
        _lastClockSeconds = now;
        _time += Math.Clamp(elapsed, 0.0, 0.5);

        bool hardware = EffectiveEngine == "hardware" && !_ceremonyForcedStreamer;
        bool ceremonyActive = takeover && _ceremonyActive;
        string effect = ceremonyActive
            ? "ceremony"
            : hardware ? PreviewEffectForHardware(_hardwareEffect) : _effect;
        Color color = _color;
        double speed = ceremonyActive ? 1.0 : _speed;
        bool reverse = _reverse;
        bool randomColors = !ceremonyActive && !hardware && _randomColors;
        double brightness = ceremonyActive ? 1.0 : BrightnessSlider.Value / 100.0;
        double time = ceremonyActive
            ? Math.Max(0.0, now - _ceremonyStartedAt)
            : _time;

        bool musicActive = !hardware && !ceremonyActive && _effect == "music";
        EnsureAudioCapture(musicActive);
        _lights.AudioLevel = musicActive ? _audio.Level : 0;
        if (musicActive)
        {
            _audio.CopySpectrum(_lights.AudioSpectrum);
        }
        else
        {
            Array.Clear(_lights.AudioSpectrum);
        }

        // 固件引擎接管时只更新页面预览，不发送任何 HID 帧。
        if (takeover && hardware)
        {
            if (_active)
            {
                lock (_renderGate)
                {
                    _lights.Render(effect, color, time, brightness,
                        new LightingEffectOptions(speed, reverse, randomColors));
                }
            }

            return;
        }

        if (!takeover)
        {
            // 接管瞬间可能还有旧模式残留，先校正 FPS 文案。
            if (_fpsTakeover)
            {
                SetFpsMode(false);
            }

            // 纯预览：只把这一帧写进帧缓冲供 KeyboardPreview 读取。
            // 不调用 SubmitCurrent / TryConnect / SuspendOfficialService，
            // 因此不会产生任何 HID 写入。渲染量很小，直接在 UI 线程完成，
            // 避免和预览控件的读取发生跨线程竞争。
            lock (_renderGate)
            {
                _lights.Render(effect, color, time, brightness,
                    new LightingEffectOptions(speed, reverse, randomColors));
            }

            UpdateMeasuredFps();
            return;
        }

        // 连接完成与 StartRenderLoop 之间可能有半帧窗口，这里校正为接管文案。
        if (!_fpsTakeover)
        {
            SetFpsMode(true);
        }

        _busy = true;

        _ = Task.Run(() =>
        {
            bool ok;
            double submitMs;

            lock (_renderGate)
            {
                // 自动关灯 / 手动关灯 / 退出可能在帧任务排队后发生；进入临界区再确认一次，
                // 避免熄灭之后又被排队中的旧帧重新点亮。
                bool shouldSubmit = _powered && !_policyOff && !_shutdown;
                if (shouldSubmit)
                {
                    _lights.Render(effect, color, time, brightness,
                        new LightingEffectOptions(speed, reverse, randomColors));

                    long start = Stopwatch.GetTimestamp();
                    ok = _lights.SubmitCurrent();
                    submitMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
                }
                else
                {
                    ok = true;
                    submitMs = 0;
                }
            }

            _queue.TryEnqueue(() => OnFrameSubmitted(ok, submitMs));
        });
    }

    private void OnFrameSubmitted(bool ok, double submitMs)
    {
        _busy = false;

        if (!_isRenderingNow())
        {
            return;
        }

        if (!ok)
        {
            Log($"frame submit failed: {_lights.LastError}");
            // 设备重枚举 / 休眠后句柄失效很常见；先自动重连，不要直接放弃接管。
            _ = RecoverLightingAsync();
            return;
        }

        UpdateMeasuredFps();
        CheckSubmitLatency(submitMs);
    }

    private bool _isRenderingNow() =>
        _powered && !_policyOff && !_shutdown;

    private void UpdateMeasuredFps()
    {
        long now = Stopwatch.GetTimestamp();
        if (_fpsWindowStart == 0)
        {
            _fpsWindowStart = now;
        }

        _fpsFrames++;
        double window = (now - _fpsWindowStart) / (double)Stopwatch.Frequency;
        if (window < 1.0)
        {
            return;
        }

        _measuredFps = _fpsFrames / window;
        FpsText.Text = _fpsTakeover
            ? $"实际 {_measuredFps:0} FPS"
            : $"预览 {_measuredFps:0} FPS";
        _fpsWindowStart = now;
        _fpsFrames = 0;
    }

    private void CheckSubmitLatency(double submitMs)
    {
        double budgetMs = 1000.0 / Math.Max(1, _effectiveFps);
        if (submitMs <= budgetMs)
        {
            _slowSubmits = 0;
            return;
        }

        _slowSubmits++;
        if (_slowSubmits < 3)
        {
            return;
        }

        int index = Array.IndexOf(FrameRates, _effectiveFps);
        if (index <= 0)
        {
            _slowSubmits = 0;
            return;
        }

        _effectiveFps = FrameRates[index - 1];
        _slowSubmits = 0;
        ApplyFrameInterval();
        StatusLine.Clear(StatusText);
        ResetFpsWindow();
    }

    private static Color ParseHex(string hex, Color fallback)
    {
        string text = hex.TrimStart('#');
        if (text.Length == 6 &&
            uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint value))
        {
            return Color.FromArgb(255,
                (byte)((value >> 16) & 0xFF),
                (byte)((value >> 8) & 0xFF),
                (byte)(value & 0xFF));
        }

        return fallback;
    }

    private static string ToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
}

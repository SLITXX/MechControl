using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MechControl.Controls;
using MechControl.Motion;
using MechControl.Services;
using MechControl.Theme;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;

namespace MechControl.Pages;

public sealed partial class SettingsPage : UserControl
{
    private const double TrackHandleWidth = 12.0;

    private readonly DispatcherQueue _queue;
    private readonly Dictionary<Button, Spring.Handle> _swatchScaleHandles = new();

    private static readonly string[] ThemePresetSeeds =
    {
        "#6750A4", "#0B57D0", "#00696D", "#006E1C",
        "#7D5700", "#8F4C38", "#B3261E", "#B90063"
    };

    private sealed class ThemeSwatchView
    {
        public string Hex = string.Empty;
        public Button Button = null!;
        public Border Content = null!;
        public Border Layer = null!;
        public Border FocusRing = null!;
        public Grid Quadrants = null!;
        public SolidColorBrush[] CellBrushes = new SolidColorBrush[4];
        public SolidColorBrush LayerBrush = new();
        public SolidColorBrush FocusBrush = new();
        public ScaleTransform PressScale = null!;
        public ScaleTransform PopScale = null!;
        public double Morph;
        public double PressProgress;
        public bool Selected;
        public bool Initialized;
        public bool ColorsInitialized;
        public Spring.Handle? PressHandle;
        public Spring.Handle? MorphHandle;
        public Spring.Handle? PopHandle;
    }

    private readonly List<ThemeSwatchView> _themeSwatches = new();
    private readonly SolidColorBrush _systemChipBg = new();
    private readonly SolidColorBrush _systemChipInk = new();
    private readonly SolidColorBrush _customChipBg = new();
    private readonly SolidColorBrush _customChipInk = new();
    private bool _themeSwatchesBuilt;
    private bool _themeCardOnLeft;
    private bool _themePlacementReady;
    private bool _themeFlightTargetLeft;
    private bool _themeWaitForBodyCollapse;
    private Border? _themeFlightPlaceholder;
    private Spring.Handle? _themeFlightHandle;
    private int _themeFlightVersion;
    private readonly Dictionary<FrameworkElement, Spring.Handle> _reflowHandles = new();
    private readonly Dictionary<FrameworkElement, TranslateTransform> _reflowTransforms = new();

    private readonly LinearGradientBrush _previewGradient = new();
    private readonly GradientStop _previewStopBase = new() { Offset = 0 };
    private readonly GradientStop _previewStopDark = new() { Offset = 1 };
    private readonly LinearGradientBrush _valueGradient = new();
    private readonly GradientStop _valueStopDark = new() { Offset = 0 };
    private readonly GradientStop _valueStopMid = new() { Offset = 0.5 };
    private readonly GradientStop _valueStopLight = new() { Offset = 1 };
    private readonly RadialGradientBrush _glowBrush = new();
    private readonly GradientStop _glowStopInner = new() { Offset = 0 };
    private readonly GradientStop _glowStopMid = new() { Offset = 0.55 };
    private readonly GradientStop _glowStopOuter = new() { Offset = 1 };

    private EcService? _ec;
    private ProfileStore? _profiles;
    private AutomationService? _automation;
    private ReapplyService? _reapply;
    private bool _syncingAutomation;
    private DispatcherTimer? _officialTimer;
    private bool _officialInitializing;

    private double _customHue = 264;
    private double _customSaturation = 0.62;
    private double _customLightness = 0.5;
    private Windows.UI.Color _customColor = Windows.UI.Color.FromArgb(255, 103, 80, 164);
    private bool _ready;
    private bool _syncingHex;
    private bool _hexValid = true;
    private bool _hexShowError;
    private bool _hexFocused;
    private bool _overlayOpen;
    private bool _hueDragging;
    private bool _valueDragging;
    private bool _hueHovered;
    private bool _valueHovered;

    private Spring.Handle? _overlaySpringHandle;
    private Spring.Handle? _huePositionHandle;
    private Spring.Handle? _valuePositionHandle;
    private Spring.Handle? _hueLayerHandle;
    private Spring.Handle? _valueLayerHandle;
    private Spring.Handle? _hueFocusHandle;
    private Spring.Handle? _valueFocusHandle;

    // 默认导出到桌面；SpecialFolder 会跟随 OneDrive 桌面重定向。
    private static string ExportPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        "profiles_export.json");

    public SettingsPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        InitializeCustomPanel();

        // 展开时立刻让位到右列；收起时也立刻飞左列，目标直接取收起后的最终位置。
        AutomationRouting.BodyExpanding += (_, _) => PlaceThemeCard(left: false, animate: true);
        AutomationRouting.BodyCollapsing += (_, _) => PlaceThemeCard(
            left: true, animate: true, targetYOffset: -AutomationRouting.BodyPanelHeight);
        AutomationRouting.BodyCollapsed += (_, _) =>
        {
            if (_themeWaitForBodyCollapse)
            {
                _themeWaitForBodyCollapse = false;
                UpdateLayout();
                FinishThemeFlight();
            }
        };
        SlotSegmentHost.SizeChanged += (_, _) => ApplySlotSelection();
        MainColumns.SizeChanged += (_, _) => SyncColumnWidths();
        ThemeSegmentHost.SizeChanged += (_, _) => ApplyThemeSelection();
        VersionValue.Text = AppInfo.VersionText;

        Loaded += (_, _) =>
        {
            SyncColumnWidths();
            Refresh();
            ApplyAccentSelection();
            RefreshCustomPanelTheme();
            InitializeOfficialTakeover();
            PlaceThemeCardNow(!AutomationRouting.IsBodyExpanded);
        };
        Unloaded += (_, _) =>
        {
            _officialTimer?.Stop();
            CancelColumnReflow();
            if (_themeFlightHandle is not null ||
                ThemeFlightLayer.Children.Contains(ThemeCard))
            {
                // 页面被收起时 Rendering 会停；直接落到目标列，避免下次打开卡在飞行层。
                FinishThemeFlight();
            }
        };
        ActualThemeChanged += (_, _) =>
        {
            ApplyThemeSelection();
            ApplyAccentSelection();
            ApplySlotSelection();
            RefreshCustomPanelTheme();
        };
    }

    // ── 官方控制中心接管 ────────────────────────────────────────

    private void InitializeOfficialTakeover()
    {
        _officialInitializing = true;
        OfficialTakeoverSwitch.IsOn = AppSettings.OfficialTakeover;
        _officialInitializing = false;
        UpdateOfficialStatus();

        _officialTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _officialTimer.Tick -= OfficialTimer_Tick;
        _officialTimer.Tick += OfficialTimer_Tick;
        _officialTimer.Start();
    }

    private void OfficialTimer_Tick(object? sender, object e) => UpdateOfficialStatus();

    private void UpdateOfficialStatus()
    {
        _ = Task.Run(() =>
        {
            if (AppSettings.OfficialTakeover)
            {
                OfficialControlCenterService.EnforceTakeover();
            }

            string status = OfficialControlCenterService.Status;
            _queue.TryEnqueue(() => OfficialStatusText.Text = status);
        });
    }

    private void OfficialTakeover_Toggled(object? sender, EventArgs e)
    {
        if (_officialInitializing)
        {
            return;
        }

        bool on = OfficialTakeoverSwitch.IsOn;
        AppSettings.OfficialTakeover = on;

        _ = Task.Run(() =>
        {
            if (on)
            {
                OfficialControlCenterService.Takeover(out _);
            }
            else
            {
                OfficialControlCenterService.Release(out _);
            }

            string status = OfficialControlCenterService.Status;
            _queue.TryEnqueue(() => OfficialStatusText.Text = status);
        });
    }

    /// <summary>两栏同步伸缩：根 Grid 拿到页面宽度后，各分一半给两个 ScrollViewer。</summary>
    private void SyncColumnWidths()
    {
        double width = MainColumns.ActualWidth;
        if (width <= 0 || double.IsNaN(width) || double.IsInfinity(width))
        {
            return;
        }

        double column = Math.Max(0, (width - 16) / 2);
        if (Math.Abs(LeftAutomationScroll.Width - column) > 0.5)
        {
            LeftAutomationScroll.Width = column;
            RightSettingsScroll.Width = column;
        }
    }

    /// <summary>供主窗口主题色切换后重刷程序化画刷。</summary>
    public void ApplyThemeColors()
    {
        ApplyThemeSelection();
        ApplyAccentSelection();
        ApplySlotSelection();
        AutomationRouting.RefreshThemeColors();
    }

    private void AccentSystemChip_Click(object sender, RoutedEventArgs e)
    {
        if (AppSettings.Accent == "system")
        {
            return;
        }

        AppSettings.Accent = "system";
        App.CurrentWindow?.RefreshPalette();
        ApplyAccentSelection();
    }

    private void ThemeSwatch_Click(string hex)
    {
        if (AppSettings.Accent == "custom" &&
            string.Equals(AppSettings.AccentHex, hex, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        AppSettings.AccentHex = hex;
        AppSettings.Accent = "custom";
        App.CurrentWindow?.RefreshPalette();
        ApplyAccentSelection();
    }

    private void AccentCustom_Click(object sender, RoutedEventArgs e)
    {
        // 先从当前实际生效的主题色起步：点过预设色块后再打开自定义，
        // 不能停在启动时缓存的旧 HEX。
        string current = CurrentAccentHex();
        if (current.Length == 0)
        {
            Rgba seed = MaterialColor.AccentSeed();
            current = $"#{seed.R:X2}{seed.G:X2}{seed.B:X2}";
        }

        SyncCustomPanel(current);
        OpenColorOverlay();
    }

    private void SyncCustomPanel(string hex)
    {
        if (!TryParseHex(hex, out Windows.UI.Color color))
        {
            return;
        }

        var hsl = ToHsl(color);
        if (hsl.S > 0.02)
        {
            _customHue = hsl.H;
        }

        _customSaturation = hsl.S;
        _customLightness = hsl.L;
        _customColor = color;

        _syncingHex = true;
        CustomHexBox.Text = "#" + HexOf(color);
        _syncingHex = false;

        ApplyPreview(color, false, false);
        SetHexValidation(true, false);
    }

    private void CustomPalette_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string hex)
        {
            SetHexInput(hex);
        }
    }

    private void CustomHex_TextChanged(object sender, TextChangedEventArgs e) =>
        UpdateCustomPreview(CustomHexBox.Text);

    // ── 面板初始化 ───────────────────────────────────────────────

    private void InitializeCustomPanel()
    {
        _previewGradient.StartPoint = new Windows.Foundation.Point(0, 0);
        _previewGradient.EndPoint = new Windows.Foundation.Point(1, 1);
        _previewGradient.GradientStops = new GradientStopCollection
        {
            _previewStopBase, _previewStopDark
        };
        CustomPreview.Background = _previewGradient;

        _valueGradient.StartPoint = new Windows.Foundation.Point(0, 0);
        _valueGradient.EndPoint = new Windows.Foundation.Point(1, 0);
        _valueGradient.GradientStops = new GradientStopCollection
        {
            _valueStopDark, _valueStopMid, _valueStopLight
        };
        ValueTrackBar.Background = _valueGradient;

        _glowBrush.GradientStops.Clear();
        _glowBrush.GradientStops.Add(_glowStopInner);
        _glowBrush.GradientStops.Add(_glowStopMid);
        _glowBrush.GradientStops.Add(_glowStopOuter);
        PreviewGlow.Fill = _glowBrush;

        AutomationProperties.SetName(CustomCloseButton, "关闭");
        AutomationProperties.SetName(HueHit, "色相");
        AutomationProperties.SetName(ValueHit, "明度");
        AutomationProperties.SetName(CustomHexBox, "HEX 主题色");

        HueTrackBar.SizeChanged += (_, _) => MoveHueHandle(_customHue, false);
        ValueTrackBar.SizeChanged += (_, _) => MoveValueHandle(_customLightness, false);
        ColorOverlay.SizeChanged += (_, e) =>
            CustomPanel.MaxHeight = Math.Max(320, e.NewSize.Height - 48);

        HueHit.PointerEntered += (_, _) =>
        {
            _hueHovered = true;
            if (!_hueDragging)
            {
                SetHueLayer(0.08);
            }
        };
        HueHit.PointerExited += (_, _) =>
        {
            _hueHovered = false;
            if (!_hueDragging)
            {
                SetHueLayer(0);
            }
        };
        HueHit.PointerPressed += HueHit_PointerPressed;
        HueHit.PointerMoved += HueHit_PointerMoved;
        HueHit.PointerReleased += (_, _) => EndHueDrag();
        HueHit.PointerCanceled += (_, _) => EndHueDrag();
        HueHit.PointerCaptureLost += (_, _) => EndHueDrag();

        ValueHit.PointerEntered += (_, _) =>
        {
            _valueHovered = true;
            if (!_valueDragging)
            {
                SetValueLayer(0.08);
            }
        };
        ValueHit.PointerExited += (_, _) =>
        {
            _valueHovered = false;
            if (!_valueDragging)
            {
                SetValueLayer(0);
            }
        };
        ValueHit.PointerPressed += ValueHit_PointerPressed;
        ValueHit.PointerMoved += ValueHit_PointerMoved;
        ValueHit.PointerReleased += (_, _) => EndValueDrag();
        ValueHit.PointerCanceled += (_, _) => EndValueDrag();
        ValueHit.PointerCaptureLost += (_, _) => EndValueDrag();

        foreach (var child in PresetGrid.Children)
        {
            if (child is Button swatch)
            {
                AttachSwatchMotion(swatch);
            }
        }

        PressFeedback.Attach(ApplyButton);
        PressFeedback.Attach(CancelCustomButton);
        PressFeedback.Attach(CustomCloseButton);

        Windows.UI.Color initial = TryParseHex(AppSettings.AccentHex, out Windows.UI.Color saved)
            ? saved
            : ParseHexColor("#6750A4");
        var hsl = ToHsl(initial);
        _customHue = hsl.S > 0.02 ? hsl.H : 264;
        _customSaturation = hsl.S;
        _customLightness = hsl.L;
        _customColor = initial;

        _syncingHex = true;
        CustomHexBox.Text = "#" + HexOf(initial);
        _syncingHex = false;

        ApplyPreview(initial, false, false);
        SetHexValidation(true, false);
        _ready = true;
    }

    private void AttachSwatchMotion(Button swatch)
    {
        // 色块自己驱动 RenderTransform，不要被全局 PressFeedback 再挂一条缩放弹簧。
        PressFeedback.Suppress(swatch);

        var scale = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
        swatch.RenderTransform = scale;
        swatch.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);

        if (swatch.Tag is string label)
        {
            AutomationProperties.SetName(swatch, "预设色 " + label.TrimStart('#'));
        }

        if (swatch.Tag is string hex && TryParseHex(hex, out Windows.UI.Color color) &&
            swatch.Content is Grid grid)
        {
            foreach (var child in grid.Children)
            {
                if (child is FontIcon icon)
                {
                    icon.Foreground = new SolidColorBrush(ContrastColor(color, color));
                }
            }
        }

        swatch.PointerEntered += (_, _) => AnimateSwatch(swatch, scale, 1.06, 0.8, 380);
        swatch.PointerExited += (_, _) => AnimateSwatch(swatch, scale, 1.0, 0.8, 380);
        swatch.PointerPressed += (_, _) => AnimateSwatch(swatch, scale, 0.95, 1.0, 800);
        swatch.PointerReleased += (_, _) =>
            AnimateSwatch(swatch, scale, swatch.IsPointerOver ? 1.06 : 1.0, 0.8, 380);
    }

    private void AnimateSwatch(Button swatch, ScaleTransform scale,
        double target, double zeta, double stiffness)
    {
        if (_swatchScaleHandles.TryGetValue(swatch, out Spring.Handle? old))
        {
            old?.Cancel();
        }

        _swatchScaleHandles[swatch] = Spring.Start(scale.ScaleX, target, zeta, stiffness, value =>
        {
            scale.ScaleX = value;
            scale.ScaleY = value;
        });
    }

    // ── 遮罩开合 ─────────────────────────────────────────────────

    private void OpenColorOverlay()
    {
        _overlaySpringHandle?.Cancel();

        bool reopening = ColorOverlay.Visibility == Visibility.Visible;
        _overlayOpen = true;
        ColorOverlay.Visibility = Visibility.Visible;

        XamlRoot? root = XamlRoot;
        if (root is not null)
        {
            CustomPanel.MaxHeight = Math.Max(320, root.Size.Height - 48);
        }

        // 遮罩透明度和面板 scale 共用一条归一化进度，ζ1.0/k700，颜色轴不过冲。
        double from = reopening ? OverlayProgress : 0.0;
        ApplyOverlayProgress(from);
        _overlaySpringHandle = Spring.Start(from, 1.0, 1.0, 700, ApplyOverlayProgress);

        _queue.TryEnqueue(() =>
        {
            if (!_overlayOpen)
            {
                return;
            }

            MoveHueHandle(_customHue, false);
            MoveValueHandle(_customLightness, false);

            // 焦点放在面板顶部，Esc 生效，同时避免 ScrollViewer 自动滚到最底部。
            CustomCloseButton.Focus(FocusState.Programmatic);
        });
    }

    private void CloseColorOverlay()
    {
        if (!_overlayOpen)
        {
            return;
        }

        _overlayOpen = false;
        _overlaySpringHandle?.Cancel();

        double from = OverlayProgress;
        _overlaySpringHandle = Spring.Start(from, 0.0, 1.0, 700, ApplyOverlayProgress, () =>
        {
            if (_overlayOpen)
            {
                return;
            }

            ColorOverlay.Visibility = Visibility.Collapsed;
            AccentCustomChip.Focus(FocusState.Programmatic);
        });
    }

    private double OverlayProgress =>
        Math.Clamp((CustomPanelScale.ScaleX - 0.94) / 0.06, 0, 1);

    private void ApplyOverlayProgress(double progress)
    {
        double scale = 0.94 + 0.06 * progress;
        CustomPanelScale.ScaleX = scale;
        CustomPanelScale.ScaleY = scale;
        OverlayScrim.Opacity = progress;
    }

    private void CustomPanel_Tapped(object sender, TappedRoutedEventArgs e) =>
        e.Handled = true;

    private void ColorOverlay_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (!e.Handled)
        {
            CloseColorOverlay();
        }
    }

    private void ColorOverlay_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            CloseColorOverlay();
            e.Handled = true;
        }
    }

    private void CustomCancel_Click(object sender, RoutedEventArgs e) =>
        CloseColorOverlay();

    private void CustomApply_Click(object sender, RoutedEventArgs e) =>
        ApplyCustomColor();

    private void ApplyCustomColor()
    {
        if (!TryParseHex(CustomHexBox.Text, out _))
        {
            SetHexValidation(false, true);
            ProfileStatusText.Text = "HEX 格式不正确，示例：6750A4";
            return;
        }

        string hex = NormalizeHex(CustomHexBox.Text);
        AppSettings.AccentHex = hex;
        AppSettings.Accent = "custom";
        CloseColorOverlay();
        ApplyAccentSelection();
        App.CurrentWindow?.RefreshPalette();
    }

    // ── 颜色状态与预览 ───────────────────────────────────────────

    private void SetHexInput(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            hex = "#6750A4";
        }

        string value = "#" + hex.Trim().TrimStart('#').ToUpperInvariant();
        if (string.Equals(CustomHexBox.Text, value, StringComparison.Ordinal))
        {
            UpdateCustomPreview(value);
            return;
        }

        CustomHexBox.Text = value;
    }

    private void UpdateCustomPreview(string hex)
    {
        if (!_ready || _syncingHex)
        {
            return;
        }

        if (TryParseHex(hex, out Windows.UI.Color color))
        {
            var hsl = ToHsl(color);
            if (hsl.S > 0.02)
            {
                _customHue = hsl.H;
            }

            _customSaturation = hsl.S;
            _customLightness = hsl.L;
            _customColor = color;

            ApplyPreview(color, true, true);
            SetHexValidation(true, false);
        }
        else
        {
            string raw = hex.Trim().TrimStart('#');
            SetHexValidation(false, raw.Length >= 6);
        }
    }

    private void ApplyPreview(Windows.UI.Color color, bool animateHue, bool animateValue)
    {
        _customColor = color;
        Windows.UI.Color dark = Darken(color);

        _previewStopBase.Color = color;
        _previewStopDark.Color = dark;

        Windows.UI.Color text = ContrastColor(color, dark);
        PreviewHexText.Foreground = new SolidColorBrush(text);
        PreviewHexText.Text = "#" + HexOf(color);
        PreviewSeedLabel.Foreground = new SolidColorBrush(text);

        // 56 圆盘使用对比色，内部再放当前色，避免深色渐变上看不清色块。
        Windows.UI.Color disc = text.R > 127
            ? Microsoft.UI.Colors.White
            : Windows.UI.Color.FromArgb(255, 20, 20, 20);
        PreviewSwatch.Background = new SolidColorBrush(disc);
        PreviewSwatchInner.Background = new SolidColorBrush(color);
        HexDot.Background = new SolidColorBrush(color);

        UpdateGlow(color);
        UpdateValueGradient();
        UpdatePresetSelection(color);

        MoveHueHandle(_customHue, animateHue);
        MoveValueHandle(_customLightness, animateValue);
    }

    private void UpdateGlow(Windows.UI.Color color)
    {
        bool dark = ActualTheme == ElementTheme.Dark;
        _glowStopInner.Color = WithAlpha(color, (byte)(dark ? 130 : 95));
        _glowStopMid.Color = WithAlpha(color, (byte)(dark ? 48 : 34));
        _glowStopOuter.Color = WithAlpha(color, 0);
        PreviewGlow.Opacity = dark ? 0.55 : 0.38;
    }

    private void UpdateValueGradient()
    {
        _valueStopDark.Color = Microsoft.UI.Colors.Black;
        _valueStopMid.Color = FromHsl(_customHue, _customSaturation, 0.5);
        _valueStopLight.Color = Microsoft.UI.Colors.White;
    }

    private void UpdatePresetSelection(Windows.UI.Color? color)
    {
        Scheme scheme = MaterialColor.Current(ActualTheme == ElementTheme.Dark);
        var ringBrush = new SolidColorBrush(scheme.OnSurface.ToColor());
        var clearBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        foreach (var child in PresetGrid.Children)
        {
            if (child is not Button swatch || swatch.Tag is not string hex)
            {
                continue;
            }

            bool on = color is not null &&
                      TryParseHex(hex, out Windows.UI.Color preset) &&
                      preset.R == color.Value.R &&
                      preset.G == color.Value.G &&
                      preset.B == color.Value.B;

            if (on)
            {
                if (swatch.BorderThickness.Left != 2)
                {
                    swatch.BorderThickness = new Thickness(2);
                }

                swatch.BorderBrush = ringBrush;
            }
            else if (swatch.BorderThickness.Left != 0)
            {
                swatch.BorderThickness = new Thickness(0);
                swatch.BorderBrush = clearBrush;
            }

            if (swatch.Content is Grid grid)
            {
                foreach (var element in grid.Children)
                {
                    if (element is FontIcon icon && icon.Opacity != (on ? 1 : 0))
                    {
                        icon.Opacity = on ? 1 : 0;
                    }
                }
            }
        }
    }

    // ── HEX 校验与焦点 ──────────────────────────────────────────

    private void SetHexValidation(bool valid, bool showError)
    {
        _hexValid = valid;
        _hexShowError = showError && !valid;
        UpdateHexFieldVisual();
    }

    private void UpdateHexFieldVisual()
    {
        if (_hexShowError)
        {
            HexFieldBorder.BorderThickness = new Thickness(2);
            HexFieldBorder.BorderBrush = GetThemeBrush("McErrorBrush");
        }
        else if (_hexFocused)
        {
            HexFieldBorder.BorderThickness = new Thickness(2);
            HexFieldBorder.BorderBrush = GetThemeBrush("McPrimaryBrush");
        }
        else
        {
            HexFieldBorder.BorderThickness = new Thickness(0);
            HexFieldBorder.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }

        HexErrorText.Opacity = _hexShowError ? 1 : 0;
        ApplyButton.IsEnabled = _hexValid;
    }

    private Brush GetThemeBrush(string key)
    {
        ResourceDictionary resources = Application.Current.Resources;
        string themeKey = ActualTheme == ElementTheme.Dark ? "Default" : "Light";

        if (resources.ThemeDictionaries.TryGetValue(themeKey, out object? themed) &&
            themed is ResourceDictionary dictionary &&
            dictionary.TryGetValue(key, out object? value) &&
            value is Brush brush)
        {
            return brush;
        }

        if (resources.ThemeDictionaries.TryGetValue("Default", out object? fallback) &&
            fallback is ResourceDictionary fallbackDictionary &&
            fallbackDictionary.TryGetValue(key, out object? fallbackValue) &&
            fallbackValue is Brush fallbackBrush)
        {
            return fallbackBrush;
        }

        return new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private void HexField_Tapped(object sender, TappedRoutedEventArgs e) =>
        CustomHexBox.Focus(FocusState.Pointer);

    private void CustomHexBox_GotFocus(object sender, RoutedEventArgs e)
    {
        _hexFocused = true;
        UpdateHexFieldVisual();
    }

    private void CustomHexBox_LostFocus(object sender, RoutedEventArgs e)
    {
        _hexFocused = false;

        // 输入过程中不急着飘红；离开输入框仍未补全时才显示错误态。
        if (!_hexValid && !string.IsNullOrWhiteSpace(CustomHexBox.Text))
        {
            _hexShowError = true;
        }

        UpdateHexFieldVisual();
    }

    private void CustomHex_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            CloseColorOverlay();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Enter && _hexValid)
        {
            ApplyCustomColor();
            e.Handled = true;
        }
    }

    private void HueHit_GotFocus(object sender, RoutedEventArgs e) =>
        AnimateOpacity(HueFocusRing, HueHit.FocusState == FocusState.Keyboard ? 1 : 0, ref _hueFocusHandle);

    private void HueHit_LostFocus(object sender, RoutedEventArgs e) =>
        AnimateOpacity(HueFocusRing, 0, ref _hueFocusHandle);

    private void ValueHit_GotFocus(object sender, RoutedEventArgs e) =>
        AnimateOpacity(ValueFocusRing, ValueHit.FocusState == FocusState.Keyboard ? 1 : 0, ref _valueFocusHandle);

    private void ValueHit_LostFocus(object sender, RoutedEventArgs e) =>
        AnimateOpacity(ValueFocusRing, 0, ref _valueFocusHandle);

    private void HueHit_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Home)
        {
            SetHueValue(0, true);
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.End)
        {
            SetHueValue(359.9, true);
            e.Handled = true;
            return;
        }

        double step = e.Key switch
        {
            VirtualKey.Left or VirtualKey.Down => -2,
            VirtualKey.Right or VirtualKey.Up => 2,
            VirtualKey.PageDown => -20,
            VirtualKey.PageUp => 20,
            _ => 0
        };

        if (step == 0)
        {
            return;
        }

        SetHueValue(_customHue + step, true);
        e.Handled = true;
    }

    private void ValueHit_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Home)
        {
            SetLightnessValue(0, true);
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.End)
        {
            SetLightnessValue(1, true);
            e.Handled = true;
            return;
        }

        double step = e.Key switch
        {
            VirtualKey.Left or VirtualKey.Down => -0.02,
            VirtualKey.Right or VirtualKey.Up => 0.02,
            VirtualKey.PageDown => -0.1,
            VirtualKey.PageUp => 0.1,
            _ => 0
        };

        if (step == 0)
        {
            return;
        }

        SetLightnessValue(_customLightness + step, true);
        e.Handled = true;
    }

    // ── 色相 / 明度轨道交互 ─────────────────────────────────────

    private void HueHit_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _hueDragging = true;
        HueHit.Focus(FocusState.Pointer);
        HueHit.CapturePointer(e.Pointer);
        SetHueLayer(0.14);
        UpdateHueFromPointer(e.GetCurrentPoint(HueTrackBar).Position.X, true);
        e.Handled = true;
    }

    private void HueHit_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_hueDragging)
        {
            return;
        }

        UpdateHueFromPointer(e.GetCurrentPoint(HueTrackBar).Position.X, false);
        e.Handled = true;
    }

    private void EndHueDrag()
    {
        if (!_hueDragging)
        {
            return;
        }

        _hueDragging = false;
        try
        {
            HueHit.ReleasePointerCaptures();
        }
        catch
        {
        }

        SetHueLayer(_hueHovered ? 0.08 : 0);
    }

    private void ValueHit_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _valueDragging = true;
        ValueHit.Focus(FocusState.Pointer);
        ValueHit.CapturePointer(e.Pointer);
        SetValueLayer(0.14);
        UpdateValueFromPointer(e.GetCurrentPoint(ValueTrackBar).Position.X, true);
        e.Handled = true;
    }

    private void ValueHit_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_valueDragging)
        {
            return;
        }

        UpdateValueFromPointer(e.GetCurrentPoint(ValueTrackBar).Position.X, false);
        e.Handled = true;
    }

    private void EndValueDrag()
    {
        if (!_valueDragging)
        {
            return;
        }

        _valueDragging = false;
        try
        {
            ValueHit.ReleasePointerCaptures();
        }
        catch
        {
        }

        SetValueLayer(_valueHovered ? 0.08 : 0);
    }

    private void UpdateHueFromPointer(double x, bool animate)
    {
        double width = HueTrackBar.ActualWidth;
        if (width <= 0)
        {
            return;
        }

        double travel = Math.Max(1, width - TrackHandleWidth);
        double ratio = Math.Clamp((x - TrackHandleWidth / 2) / travel, 0, 1);
        SetHueValue(ratio * 360, animate);
    }

    private void UpdateValueFromPointer(double x, bool animate)
    {
        double width = ValueTrackBar.ActualWidth;
        if (width <= 0)
        {
            return;
        }

        double travel = Math.Max(1, width - TrackHandleWidth);
        double ratio = Math.Clamp((x - TrackHandleWidth / 2) / travel, 0, 1);
        SetLightnessValue(ratio, animate);
    }

    private void SetHueValue(double hue, bool animate)
    {
        _customHue = Math.Clamp(hue, 0, 359.999);

        // 纯黑/纯白或灰色没有色相：拖色相时给一个可用的默认饱和度/明度。
        if (_customSaturation < 0.05)
        {
            _customSaturation = 0.62;
        }

        if (_customLightness < 0.06 || _customLightness > 0.94)
        {
            _customLightness = 0.5;
        }

        Windows.UI.Color color = FromHsl(_customHue, _customSaturation, _customLightness);
        ApplyPreview(color, animate, animate);
        SetHexTextSilent(HexOf(color));
        SetHexValidation(true, false);
    }

    private void SetLightnessValue(double lightness, bool animate)
    {
        _customLightness = Math.Clamp(lightness, 0, 1);
        Windows.UI.Color color = FromHsl(_customHue, _customSaturation, _customLightness);
        ApplyPreview(color, animate, animate);
        SetHexTextSilent(HexOf(color));
        SetHexValidation(true, false);
    }

    private void SetHueLayer(double target) =>
        AnimateOpacity(HueStateLayer, target, ref _hueLayerHandle);

    private void SetValueLayer(double target) =>
        AnimateOpacity(ValueStateLayer, target, ref _valueLayerHandle);

    private static void AnimateOpacity(FrameworkElement element, double target, ref Spring.Handle? handle)
    {
        handle?.Cancel();
        handle = Spring.Start(element.Opacity, target, 1.0, 1600, value => element.Opacity = value);
    }

    private void MoveHueHandle(double hue, bool animate)
    {
        double width = HueTrackBar.ActualWidth;
        if (width <= 0)
        {
            return;
        }

        double travel = Math.Max(0, width - TrackHandleWidth);
        double ratio = Math.Clamp(hue / 360.0, 0, 1);
        MoveHandle(HueHandleTransform, ratio * travel, animate, ref _huePositionHandle);
    }

    private void MoveValueHandle(double lightness, bool animate)
    {
        double width = ValueTrackBar.ActualWidth;
        if (width <= 0)
        {
            return;
        }

        double travel = Math.Max(0, width - TrackHandleWidth);
        double ratio = Math.Clamp(lightness, 0, 1);
        MoveHandle(ValueHandleTransform, ratio * travel, animate, ref _valuePositionHandle);
    }

    private static void MoveHandle(TranslateTransform transform, double target,
        bool animate, ref Spring.Handle? handle)
    {
        handle?.Cancel();
        if (!animate)
        {
            transform.X = target;
            handle = null;
            return;
        }

        // 位置轴 ζ0.7/k380，允许轻微液体过冲。
        handle = Spring.Start(transform.X, target, 0.7, 380, value => transform.X = value);
    }

    private void SetHexTextSilent(string hex)
    {
        string value = "#" + hex.Trim().TrimStart('#').ToUpperInvariant();
        if (string.Equals(CustomHexBox.Text, value, StringComparison.Ordinal))
        {
            return;
        }

        _syncingHex = true;
        CustomHexBox.Text = value;
        _syncingHex = false;
    }

    private void RefreshCustomPanelTheme()
    {
        if (!_ready)
        {
            return;
        }

        UpdateGlow(_customColor);
        UpdateValueGradient();
        UpdateHexFieldVisual();
        UpdatePresetSelection(_customColor);
    }

    // ── 颜色数学 ─────────────────────────────────────────────────

    private static (double H, double S, double L) ToHsl(Windows.UI.Color color)
    {
        double r = color.R / 255.0;
        double g = color.G / 255.0;
        double b = color.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double l = (max + min) / 2.0;
        double h = 0;
        double s = 0;

        if (max - min > 1e-9)
        {
            double d = max - min;
            s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);

            if (max == r)
            {
                h = (g - b) / d + (g < b ? 6 : 0);
            }
            else if (max == g)
            {
                h = (b - r) / d + 2;
            }
            else
            {
                h = (r - g) / d + 4;
            }

            h *= 60;
        }

        return (h, s, l);
    }

    private static Windows.UI.Color FromHsl(double hue, double saturation, double lightness)
    {
        double h = ((hue % 360.0) + 360.0) % 360.0;
        double s = Math.Clamp(saturation, 0, 1);
        double l = Math.Clamp(lightness, 0, 1);

        double c = (1 - Math.Abs(2 * l - 1)) * s;
        double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        double m = l - c / 2;

        (double r, double g, double b) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };

        return Windows.UI.Color.FromArgb(255,
            (byte)Math.Round(Math.Clamp(r + m, 0, 1) * 255),
            (byte)Math.Round(Math.Clamp(g + m, 0, 1) * 255),
            (byte)Math.Round(Math.Clamp(b + m, 0, 1) * 255));
    }

    private static Windows.UI.Color Darken(Windows.UI.Color color)
    {
        var hsl = ToHsl(color);
        return FromHsl(hsl.H, Math.Min(1, hsl.S * 1.06), hsl.L * 0.55);
    }

    /// <summary>在渐变两端选一个黑/白，使最差位置的对比度仍然最大。</summary>
    private static Windows.UI.Color ContrastColor(Windows.UI.Color a, Windows.UI.Color b)
    {
        double white = Math.Min(
            ContrastRatio(Microsoft.UI.Colors.White, a),
            ContrastRatio(Microsoft.UI.Colors.White, b));
        double black = Math.Min(
            ContrastRatio(Microsoft.UI.Colors.Black, a),
            ContrastRatio(Microsoft.UI.Colors.Black, b));
        return white >= black ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
    }

    private static double ContrastRatio(Windows.UI.Color a, Windows.UI.Color b)
    {
        double la = RelativeLuminance(a);
        double lb = RelativeLuminance(b);
        double high = Math.Max(la, lb);
        double low = Math.Min(la, lb);
        return (high + 0.05) / (low + 0.05);
    }

    private static double RelativeLuminance(Windows.UI.Color color)
    {
        static double Channel(byte value)
        {
            double s = value / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(color.R) +
               0.7152 * Channel(color.G) +
               0.0722 * Channel(color.B);
    }

    private static string HexOf(Windows.UI.Color color) =>
        $"{color.R:X2}{color.G:X2}{color.B:X2}";

    private static Windows.UI.Color WithAlpha(Windows.UI.Color color, byte alpha) =>
        Windows.UI.Color.FromArgb(alpha, color.R, color.G, color.B);

    private static bool TryParseHex(string hex, out Windows.UI.Color color)
    {
        color = Windows.UI.Color.FromArgb(255, 103, 80, 164);
        try
        {
            string value = hex.Trim().TrimStart('#');
            if (value.Length == 6 &&
                byte.TryParse(value[..2], System.Globalization.NumberStyles.HexNumber, null, out byte r) &&
                byte.TryParse(value[2..4], System.Globalization.NumberStyles.HexNumber, null, out byte g) &&
                byte.TryParse(value[4..6], System.Globalization.NumberStyles.HexNumber, null, out byte b))
            {
                color = Windows.UI.Color.FromArgb(255, r, g, b);
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private static string NormalizeHex(string hex) =>
        "#" + hex.Trim().TrimStart('#').ToUpperInvariant();

    private static Windows.UI.Color ParseHexColor(string hex)
    {
        try
        {
            string value = hex.TrimStart('#');
            if (value.Length == 6 &&
                byte.TryParse(value[..2], System.Globalization.NumberStyles.HexNumber, null, out byte r) &&
                byte.TryParse(value[2..4], System.Globalization.NumberStyles.HexNumber, null, out byte g) &&
                byte.TryParse(value[4..6], System.Globalization.NumberStyles.HexNumber, null, out byte b))
            {
                return Windows.UI.Color.FromArgb(255, r, g, b);
            }
        }
        catch
        {
        }

        return Windows.UI.Color.FromArgb(255, 103, 80, 164);
    }

    private void ApplyAccentSelection()
    {
        if (!_themeSwatchesBuilt)
        {
            BuildThemeSwatches();
        }

        bool dark = ActualTheme == ElementTheme.Dark;
        Scheme scheme = MaterialColor.Current(dark);
        string accentHex = CurrentAccentHex();
        bool systemSelected = AppSettings.Accent == "system";
        bool customSelected = AppSettings.Accent == "custom" &&
                              accentHex.Length > 0 && !IsPresetHex(accentHex);

        foreach (ThemeSwatchView view in _themeSwatches)
        {
            ApplySwatchColors(view, scheme, dark, view.ColorsInitialized);
            view.ColorsInitialized = true;

            bool selected = accentHex.Length > 0 &&
                            string.Equals(view.Hex, accentHex, StringComparison.OrdinalIgnoreCase);
            if (!view.Initialized)
            {
                view.Initialized = true;
                view.Selected = selected;
                view.Morph = selected ? 1.0 : 0.0;
                ApplyThemeSwatchShape(view);
            }
            else if (view.Selected != selected)
            {
                view.Selected = selected;
                AnimateThemeSwatchMorph(view, selected);
                if (selected)
                {
                    PopThemeSwatch(view);
                }
            }
        }

        UpdateThemeChip(AccentSystemChip, AccentSystemCheck, systemSelected, scheme,
            _systemChipBg, _systemChipInk);
        UpdateThemeChip(AccentCustomChip, AccentCustomCheck, customSelected, scheme,
            _customChipBg, _customChipInk);
        if (AccentCustomIcon is not null)
        {
            AccentCustomIcon.Foreground = _customChipInk;
        }

        if (_ready)
        {
            UpdatePresetSelection(_customColor);
        }
    }

    private void BuildThemeSwatches()
    {
        if (_themeSwatchesBuilt)
        {
            return;
        }

        _themeSwatchesBuilt = true;
        ThemeSwatchGrid.Children.Clear();
        _themeSwatches.Clear();

        var style = (Style)Resources["ThemeSwatchButtonStyle"];
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        for (int i = 0; i < ThemePresetSeeds.Length; i++)
        {
            string hex = ThemePresetSeeds[i];
            var swatch = new Button
            {
                Style = style,
                Tag = hex
            };
            PressFeedback.Suppress(swatch);
            AutomationProperties.SetName(swatch, "主题色 " + hex.TrimStart('#'));
            ToolTipService.SetToolTip(swatch, hex);

            var view = new ThemeSwatchView
            {
                Hex = hex,
                Button = swatch
            };

            view.PressScale = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
            swatch.RenderTransform = view.PressScale;
            swatch.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);

            var quadrants = new Grid();
            for (int r = 0; r < 2; r++)
            {
                quadrants.RowDefinitions.Add(new RowDefinition
                {
                    Height = new GridLength(1, GridUnitType.Star)
                });
            }

            for (int c = 0; c < 2; c++)
            {
                quadrants.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(1, GridUnitType.Star)
                });
            }

            for (int cell = 0; cell < 4; cell++)
            {
                var brush = new SolidColorBrush();
                view.CellBrushes[cell] = brush;
                var quadrant = new Border { Background = brush };
                Grid.SetRow(quadrant, cell / 2);
                Grid.SetColumn(quadrant, cell % 2);
                quadrants.Children.Add(quadrant);
            }

            view.Quadrants = quadrants;
            view.Content = new Border
            {
                Width = 44,
                Height = 44,
                CornerRadius = new CornerRadius(22),
                Background = transparent,
                Child = quadrants,
                IsHitTestVisible = false
            };
            view.PopScale = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
            view.Content.RenderTransform = view.PopScale;
            view.Content.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);

            view.Layer = new Border
            {
                Width = 56,
                Height = 56,
                CornerRadius = new CornerRadius(28),
                Background = view.LayerBrush,
                Opacity = 0,
                IsHitTestVisible = false
            };
            view.FocusRing = new Border
            {
                Width = 56,
                Height = 56,
                CornerRadius = new CornerRadius(28),
                BorderThickness = new Thickness(2),
                BorderBrush = view.FocusBrush,
                Opacity = 0,
                IsHitTestVisible = false
            };

            var root = new Grid
            {
                Width = 56,
                Height = 56,
                Background = transparent
            };
            root.Children.Add(view.Content);
            root.Children.Add(view.Layer);
            root.Children.Add(view.FocusRing);
            swatch.Content = root;

            swatch.PointerEntered += (_, _) => view.Layer.Opacity = 0.08;
            swatch.PointerExited += (_, _) => view.Layer.Opacity = 0.0;
            swatch.AddHandler(UIElement.PointerPressedEvent,
                new PointerEventHandler((_, _) =>
                {
                    view.Layer.Opacity = 0.12;
                    AnimateThemeSwatchPress(view, true);
                }), true);
            swatch.AddHandler(UIElement.PointerReleasedEvent,
                new PointerEventHandler((_, _) =>
                {
                    view.Layer.Opacity = swatch.IsPointerOver ? 0.08 : 0.0;
                    AnimateThemeSwatchPress(view, false);
                }), true);
            swatch.AddHandler(UIElement.PointerCanceledEvent,
                new PointerEventHandler((_, _) =>
                {
                    view.Layer.Opacity = 0.0;
                    AnimateThemeSwatchPress(view, false);
                }), true);
            swatch.AddHandler(UIElement.PointerCaptureLostEvent,
                new PointerEventHandler((_, _) =>
                {
                    view.Layer.Opacity = 0.0;
                    AnimateThemeSwatchPress(view, false);
                }), true);
            swatch.GotFocus += (_, _) =>
            {
                view.FocusRing.Opacity =
                    swatch.FocusState == FocusState.Keyboard ? 1.0 : 0.0;
            };
            swatch.LostFocus += (_, _) => view.FocusRing.Opacity = 0.0;
            swatch.Click += (_, _) => ThemeSwatch_Click(view.Hex);

            Grid.SetRow(swatch, i / 4);
            Grid.SetColumn(swatch, i % 4);
            ThemeSwatchGrid.Children.Add(swatch);
            _themeSwatches.Add(view);
        }
    }

    private static void ApplySwatchColors(ThemeSwatchView view, Scheme scheme, bool dark,
        bool animate)
    {
        Scheme seedScheme = MaterialColor.BuildScheme(
            MaterialColor.AccentSeedFromHex(view.Hex), dark);
        Windows.UI.Color[] colors =
        {
            seedScheme.Primary.ToColor(),
            seedScheme.Tertiary.ToColor(),
            seedScheme.Secondary.ToColor(),
            seedScheme.SurfaceContainerHighest.ToColor()
        };

        for (int i = 0; i < colors.Length; i++)
        {
            if (animate)
            {
                ThemeAnimator.To(view.CellBrushes[i], colors[i]);
            }
            else
            {
                view.CellBrushes[i].Color = colors[i];
            }
        }

        Windows.UI.Color onSurface = scheme.OnSurface.ToColor();
        if (animate)
        {
            ThemeAnimator.To(view.LayerBrush, onSurface);
            ThemeAnimator.To(view.FocusBrush, onSurface);
        }
        else
        {
            view.LayerBrush.Color = onSurface;
            view.FocusBrush.Color = onSurface;
        }
    }

    private static void UpdateThemeChip(Button chip, FontIcon check, bool selected,
        Scheme scheme, SolidColorBrush bg, SolidColorBrush ink)
    {
        Windows.UI.Color bgTarget =
            (selected ? scheme.SecondaryContainer : scheme.SurfaceContainerHigh).ToColor();
        Windows.UI.Color inkTarget =
            (selected ? scheme.OnSecondaryContainer : scheme.OnSurfaceVariant).ToColor();

        if (bg.Color.A == 0)
        {
            bg.Color = bgTarget;
        }
        else
        {
            ThemeAnimator.To(bg, bgTarget);
        }

        if (ink.Color.A == 0)
        {
            ink.Color = inkTarget;
        }
        else
        {
            ThemeAnimator.To(ink, inkTarget);
        }

        chip.Background = bg;
        chip.Foreground = ink;
        check.Foreground = ink;
        check.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string CurrentAccentHex()
    {
        switch (AppSettings.Accent)
        {
            case "system":
                return string.Empty;
            case "custom":
                return NormalizeHex(AppSettings.AccentHex);
            default:
                Rgba seed = MaterialColor.AccentSeedFromName(AppSettings.Accent);
                return $"#{seed.R:X2}{seed.G:X2}{seed.B:X2}";
        }
    }

    private static bool IsPresetHex(string hex)
    {
        foreach (string preset in ThemePresetSeeds)
        {
            if (string.Equals(preset, hex, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void AnimateThemeSwatchPress(ThemeSwatchView view, bool pressed)
    {
        view.PressHandle?.Cancel();
        view.PressHandle = Spring.Start(view.PressProgress, pressed ? 1.0 : 0.0,
            pressed ? 1.0 : 0.5, pressed ? 800 : 220, p =>
            {
                view.PressProgress = p;
                view.PressScale.ScaleX = 1.0 + 0.05 * p;
                view.PressScale.ScaleY = 1.0 - 0.06 * p;
            });
    }

    private void AnimateThemeSwatchMorph(ThemeSwatchView view, bool selected)
    {
        view.MorphHandle?.Cancel();
        view.MorphHandle = Spring.Start(view.Morph, selected ? 1.0 : 0.0, 0.6, 380, p =>
        {
            view.Morph = p;
            ApplyThemeSwatchShape(view);
        });
    }

    private static void ApplyThemeSwatchShape(ThemeSwatchView view)
    {
        double p = Math.Clamp(view.Morph, 0.0, 1.0);
        double outer = 28.0 - 10.0 * p;
        double inner = 22.0 - 12.0 * p;
        var outerRadius = new CornerRadius(outer);
        view.Layer.CornerRadius = outerRadius;
        view.FocusRing.CornerRadius = outerRadius;
        view.Content.CornerRadius = new CornerRadius(inner);
    }

    private void PopThemeSwatch(ThemeSwatchView view)
    {
        view.PopHandle?.Cancel();
        view.PopScale.ScaleX = 0.94;
        view.PopScale.ScaleY = 0.94;
        view.PopHandle = Spring.Start(0.94, 1.0, 0.45, 600, p =>
        {
            view.PopScale.ScaleX = p;
            view.PopScale.ScaleY = p;
        });
    }

    /// <summary>
    /// 跨列流体迁移：目标列先放隐形占位，卡片提升到顶层 Canvas 按真实坐标飞行，
    /// 位置轴允许过冲，缩放/透明度只取同一进度的 clamp 段。
    /// </summary>
    private void PlaceThemeCard(bool left, bool animate, double targetYOffset = 0)
    {
        if (!_themePlacementReady)
        {
            PlaceThemeCardNow(left);
            return;
        }

        if (_themeCardOnLeft == left && _themeFlightHandle is null)
        {
            return;
        }

        if (!animate)
        {
            PlaceThemeCardNow(left);
            return;
        }

        StartThemeCardFlight(left, targetYOffset);
    }

    private void PlaceThemeCardNow(bool left)
    {
        Grid expected = left ? ThemeCardHostLeft : ThemeCardHostRight;
        if (_themePlacementReady && _themeCardOnLeft == left &&
            expected.Children.Contains(ThemeCard) && _themeFlightHandle is null)
        {
            return;
        }

        _themeFlightVersion++;
        _themeFlightHandle?.Cancel();
        _themeFlightHandle = null;
        _themeWaitForBodyCollapse = false;
        CancelColumnReflow();
        ThemeFlightLayer.Children.Remove(ThemeCard);
        ThemeFlightLayer.Visibility = Visibility.Collapsed;

        if (_themeFlightPlaceholder is not null)
        {
            ThemeCardHostLeft.Children.Remove(_themeFlightPlaceholder);
            ThemeCardHostRight.Children.Remove(_themeFlightPlaceholder);
            _themeFlightPlaceholder = null;
        }

        ThemeCardHostLeft.Children.Remove(ThemeCard);
        ThemeCardHostRight.Children.Remove(ThemeCard);

        Grid target = left ? ThemeCardHostLeft : ThemeCardHostRight;
        Grid source = left ? ThemeCardHostRight : ThemeCardHostLeft;
        target.Children.Add(ThemeCard);
        target.Visibility = Visibility.Visible;
        source.Visibility = Visibility.Collapsed;

        ResetThemeCardVisual();
        _themeCardOnLeft = left;
        _themePlacementReady = true;
    }

    private void StartThemeCardFlight(bool left, double targetYOffset = 0)
    {
        // 打断续飞：卡片已经在飞行层时不结算到上一段终点，直接从当前视觉位置/缩放继续。
        bool airborne = ThemeFlightLayer.Children.Contains(ThemeCard);
        double startX;
        double startY;
        double startScale;
        double startOpacity;

        double width = ThemeCard.ActualWidth;
        double height = ThemeCard.ActualHeight;
        if (width <= 1 || height <= 1)
        {
            PlaceThemeCardNow(left);
            return;
        }

        if (airborne)
        {
            startX = Canvas.GetLeft(ThemeCard);
            startY = Canvas.GetTop(ThemeCard);
            if (double.IsNaN(startX))
            {
                startX = 0;
            }
            if (double.IsNaN(startY))
            {
                startY = 0;
            }
            startScale = ThemeCard.RenderTransform is ScaleTransform currentScale
                ? currentScale.ScaleX
                : 1.0;
            startOpacity = ThemeCard.Opacity;
        }
        else
        {
            var oldRect = ThemeCard.TransformToVisual(this).TransformBounds(
                new Windows.Foundation.Rect(0, 0, width, height));
            startX = oldRect.X;
            startY = oldRect.Y;
            startScale = 0.97;
            startOpacity = 0.72;
        }

        // 必须在任何重排/取消 FLIP 之前抓当前视觉位置，被打断的卡片才能从半途续走。
        List<(FrameworkElement Element, double Y)> reflowBefore = CaptureColumnCards();

        _themeFlightHandle?.Cancel();
        _themeFlightHandle = null;
        CancelColumnReflow();
        _themeWaitForBodyCollapse = left && targetYOffset < -1;

        if (_themeFlightPlaceholder is not null)
        {
            ThemeCardHostLeft.Children.Remove(_themeFlightPlaceholder);
            ThemeCardHostRight.Children.Remove(_themeFlightPlaceholder);
            _themeFlightPlaceholder = null;
        }

        Grid target = left ? ThemeCardHostLeft : ThemeCardHostRight;
        Grid source = left ? ThemeCardHostRight : ThemeCardHostLeft;

        ThemeCardHostLeft.Children.Remove(ThemeCard);
        ThemeCardHostRight.Children.Remove(ThemeCard);
        ThemeFlightLayer.Children.Remove(ThemeCard);
        source.Visibility = Visibility.Collapsed;
        target.Visibility = Visibility.Visible;

        var placeholder = new Border
        {
            Height = height,
            Opacity = 0,
            IsHitTestVisible = false
        };
        target.Children.Add(placeholder);
        _themeFlightPlaceholder = placeholder;
        _themeFlightTargetLeft = left;

        UpdateLayout();
        AnimateColumnReflow(reflowBefore);

        var targetPoint = target.TransformToVisual(this).TransformPoint(
            new Windows.Foundation.Point(0, 0));
        double targetX = targetPoint.X;
        double targetY = targetPoint.Y + targetYOffset;

        ThemeFlightLayer.Visibility = Visibility.Visible;
        ThemeFlightLayer.Children.Add(ThemeCard);
        Canvas.SetLeft(ThemeCard, startX);
        Canvas.SetTop(ThemeCard, startY);
        ThemeCard.Width = width;
        ThemeCard.Height = height;

        var scale = new ScaleTransform { ScaleX = startScale, ScaleY = startScale };
        ThemeCard.RenderTransform = scale;
        ThemeCard.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        ThemeCard.Opacity = startOpacity;

        double scaleFrom = startScale;
        double opacityFrom = startOpacity;
        int version = ++_themeFlightVersion;
        _themeFlightHandle = Spring.Start(0, 1, 0.7, 380, p =>
        {
            if (version != _themeFlightVersion)
            {
                return;
            }

            double clamped = Math.Clamp(p, 0, 1);
            Canvas.SetLeft(ThemeCard, startX + (targetX - startX) * p);
            Canvas.SetTop(ThemeCard, startY + (targetY - startY) * p);
            scale.ScaleX = scaleFrom + (1.0 - scaleFrom) * clamped;
            scale.ScaleY = scale.ScaleX;
            ThemeCard.Opacity = opacityFrom + (1.0 - opacityFrom) * clamped;
        }, () =>
        {
            if (version == _themeFlightVersion && !_themeWaitForBodyCollapse)
            {
                FinishThemeFlight();
            }
        });
    }

    private void FinishThemeFlight()
    {
        _themeFlightHandle?.Cancel();
        _themeFlightHandle = null;
        _themeFlightVersion++;
        _themeWaitForBodyCollapse = false;

        if (ThemeFlightLayer.Children.Contains(ThemeCard))
        {
            ThemeFlightLayer.Children.Remove(ThemeCard);
        }

        Grid target = _themeFlightTargetLeft ? ThemeCardHostLeft : ThemeCardHostRight;
        Grid source = _themeFlightTargetLeft ? ThemeCardHostRight : ThemeCardHostLeft;
        if (_themeFlightPlaceholder is not null)
        {
            target.Children.Remove(_themeFlightPlaceholder);
            _themeFlightPlaceholder = null;
        }

        target.Children.Add(ThemeCard);
        target.Visibility = Visibility.Visible;
        source.Visibility = Visibility.Collapsed;
        ThemeFlightLayer.Visibility = Visibility.Collapsed;
        ResetThemeCardVisual();
        _themeCardOnLeft = _themeFlightTargetLeft;
        _themePlacementReady = true;
    }

    private List<(FrameworkElement Element, double Y)> CaptureColumnCards()
    {
        var result = new List<(FrameworkElement, double)>();
        foreach (ScrollViewer scroll in new[] { RightSettingsScroll, LeftAutomationScroll })
        {
            if (scroll.Content is not Panel panel)
            {
                continue;
            }

            foreach (UIElement child in panel.Children)
            {
                if (ReferenceEquals(child, ThemeCardHostRight) ||
                    ReferenceEquals(child, ThemeCardHostLeft) ||
                    child is not FrameworkElement element)
                {
                    continue;
                }

                double y = element.TransformToVisual(this).TransformPoint(
                    new Windows.Foundation.Point(0, 0)).Y;
                result.Add((element, y));
            }
        }

        return result;
    }

    /// <summary>主题色卡迁移时，其它卡片用 FLIP 跟随；位置差走 ζ0.7/k380，允许轻微过冲。</summary>
    private void AnimateColumnReflow(List<(FrameworkElement Element, double Y)> before)
    {
        foreach (var (element, oldY) in before)
        {
            double newY = element.TransformToVisual(this).TransformPoint(
                new Windows.Foundation.Point(0, 0)).Y;
            double delta = oldY - newY;
            if (Math.Abs(delta) < 0.5)
            {
                continue;
            }

            CancelReflow(element);
            var translate = new TranslateTransform { Y = delta };
            element.RenderTransform = translate;
            _reflowTransforms[element] = translate;

            _reflowHandles[element] = Spring.Start(1.0, 0.0, 0.7, 380, p =>
            {
                translate.Y = delta * p;
            }, () =>
            {
                translate.Y = 0;
                if (ReferenceEquals(element.RenderTransform, translate))
                {
                    element.RenderTransform = null;
                }
                _reflowTransforms.Remove(element);
                _reflowHandles.Remove(element);
            });
        }
    }

    private void CancelColumnReflow()
    {
        foreach (var element in new List<FrameworkElement>(_reflowHandles.Keys))
        {
            CancelReflow(element);
        }
    }

    private void CancelReflow(FrameworkElement element)
    {
        if (_reflowHandles.Remove(element, out Spring.Handle? handle))
        {
            handle.Cancel();
        }

        if (_reflowTransforms.Remove(element, out TranslateTransform? translate))
        {
            translate.Y = 0;
        }

        element.RenderTransform = null;
    }

    private void ResetThemeCardVisual()
    {
        ThemeCard.ClearValue(FrameworkElement.WidthProperty);
        ThemeCard.ClearValue(FrameworkElement.HeightProperty);
        ThemeCard.Opacity = 1.0;
        ThemeCard.RenderTransform = null;
        Canvas.SetLeft(ThemeCard, 0);
        Canvas.SetTop(ThemeCard, 0);
    }

    public void Attach(EcService ec)
    {
        _ec = ec;
        Refresh();
    }

    /// <summary>由 MainWindow 注入自动化服务，页面只作为控制面板。</summary>
    public void AttachAutomation(ProfileStore profiles, AutomationService automation, ReapplyService reapply)
    {
        _profiles = profiles;
        _automation = automation;
        _reapply = reapply;
        AutomationRouting.Attach(profiles, automation);

        _syncingAutomation = true;
        StartupSwitch.IsOn = StartupService.IsEnabled;
        AutomationSwitch.IsOn = automation.Enabled;
        _syncingAutomation = false;

        ApplySlotSelection();
    }

    private void Startup_Toggled(object? sender, EventArgs e)
    {
        if (_syncingAutomation)
        {
            return;
        }

        bool on = StartupSwitch.IsOn;
        bool ok;
        string log;
        if (on)
        {
            ok = StartupService.Enable(out log);
        }
        else
        {
            ok = StartupService.Disable(out log);
        }

        if (!ok)
        {
            _syncingAutomation = true;
            StartupSwitch.IsOn = !on;
            _syncingAutomation = false;
        }

        ProfileStatusText.Text = ok
            ? (on ? "已开启开机自启" : "已关闭开机自启")
            : $"设置失败 · {log}";
    }

    private void Automation_Toggled(object? sender, EventArgs e)
    {
        if (_syncingAutomation || _automation is null)
        {
            return;
        }

        _automation.Enabled = AutomationSwitch.IsOn;
        ProfileStatusText.Text = AutomationSwitch.IsOn ? "自动化规则已开启" : "自动化规则已关闭";
    }

    private void Slot_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingAutomation || _profiles is null ||
            sender is not Button button || button.Tag is not string tag ||
            !int.TryParse(tag, out int index))
        {
            return;
        }

        _profiles.ActiveIndex = index;
        _profiles.Save();
        ApplySlotSelection();
        ProfileStatusText.Text = $"已切换到配置 {index + 1}，正在重放…";
        _ = Task.Run(() =>
        {
            _reapply?.ReapplyNow();
            _queue.TryEnqueue(() => ProfileStatusText.Text = $"配置 {index + 1} 已应用");
        });
    }

    private void SaveProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_profiles is null || _ec is not { IsOpen: true })
        {
            ProfileStatusText.Text = "EC 未连接，无法保存";
            return;
        }

        _ = Task.Run(() =>
        {
            bool ok = _profiles.Snapshot(_ec, out string log);
            if (ok)
            {
                _profiles.Save();
            }

            _queue.TryEnqueue(() =>
                ProfileStatusText.Text = ok
                    ? $"已保存到配置 {_profiles.ActiveIndex + 1}"
                    : $"保存失败 · {log}");
        });
    }

    private void ExportProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_profiles is null)
        {
            return;
        }

        bool ok = _profiles.Export(ExportPath, out string log);
        ProfileStatusText.Text = ok ? "已导出到桌面 profiles_export.json" : log;
    }

    private void ImportProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_profiles is null)
        {
            return;
        }

        bool ok = _profiles.Import(ExportPath, out string log);
        if (ok)
        {
            _profiles.Save();
            ApplySlotSelection();
        }

        ProfileStatusText.Text = ok ? "导入完成" : log;
    }

    private void ApplySlotSelection()
    {
        if (_profiles is null)
        {
            return;
        }

        bool dark = ActualTheme == ElementTheme.Dark;
        Scheme scheme = MaterialColor.Current(dark);
        Windows.UI.Color selectedForeground = scheme.OnPrimaryContainer.ToColor();
        Windows.UI.Color idleForeground = scheme.OnSurfaceVariant.ToColor();

        int active = _profiles.ActiveIndex;
        Button? target = null;
        foreach (var (button, index) in new[]
                 {
                     (Slot1, 0), (Slot2, 1), (Slot3, 2), (Slot4, 3), (Slot5, 4)
                 })
        {
            bool on = index == active;
            button.Foreground = new SolidColorBrush(on ? selectedForeground : idleForeground);
            if (on)
            {
                target = button;
            }
        }

        if (target is not null)
        {
            SegmentPill.Move(SlotIndicator, SlotSegmentHost, target,
                SlotIndicatorOffset, animate: true);
        }
    }

    private void Refresh()
    {
        _ = Task.Run(() =>
        {
            string model = ReadWmi("Win32_ComputerSystemProduct", "Name");
            string bios = ReadWmi("Win32_BIOS", "SMBIOSBIOSVersion");
            string cpu = ReadWmi("Win32_Processor", "Name");

            int? projectId = _ec is { IsOpen: true } ? _ec.ReadProjectId() : null;
            bool? plugged = _ec is { IsOpen: true } ? _ec.IsPluggedIn() : null;

            _queue.TryEnqueue(() =>
            {
                ModelValue.Text = string.IsNullOrEmpty(model) ? "--" : model;
                BiosValue.Text = string.IsNullOrEmpty(bios) ? "--" : bios;
                CpuValue.Text = string.IsNullOrEmpty(cpu) ? "--" : cpu.Trim();
                EcValue.Text = projectId is null ? "--" : $"project {projectId}";

                ApplyThemeSelection();
                PowerValue.Text = plugged switch
                {
                    true => "已插电",
                    false => "电池",
                    null => "--"
                };
            });
        });
    }

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string tag)
        {
            return;
        }

        AppSettings.Theme = tag;
        App.CurrentWindow?.ApplyTheme();
        ApplyThemeSelection();
    }

    private void ApplyThemeSelection()
    {
        bool dark = ActualTheme == ElementTheme.Dark;
        Scheme scheme = MaterialColor.Current(dark);

        ThemeModeStateText.Text = AppSettings.Theme switch
        {
            "dark" => "深色",
            "light" => "浅色",
            _ => dark ? "跟随系统 · 深色" : "跟随系统 · 浅色"
        };

        Windows.UI.Color selectedForeground = scheme.OnPrimaryContainer.ToColor();
        Windows.UI.Color idleForeground = scheme.OnSurfaceVariant.ToColor();

        Button? target = null;
        foreach (var (button, value) in new[] { (ThemeSystem, "system"), (ThemeDark, "dark"), (ThemeLight, "light") })
        {
            bool on = AppSettings.Theme == value;
            button.Foreground = new SolidColorBrush(on ? selectedForeground : idleForeground);
            if (on)
            {
                target = button;
            }
        }

        if (target is not null)
        {
            SegmentPill.Move(ThemeIndicator, ThemeSegmentHost, target,
                ThemeIndicatorOffset, animate: true);
        }
    }


    private static string ReadWmi(string className, string property)
    {
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(
                $"SELECT {property} FROM {className}");
            foreach (System.Management.ManagementObject item in searcher.Get())
            {
                return item[property]?.ToString() ?? string.Empty;
            }
        }
        catch
        {
        }

        return string.Empty;
    }
}

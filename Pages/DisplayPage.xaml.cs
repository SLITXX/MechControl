using System;
using System.Collections.Generic;
using System.IO;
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
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace MechControl.Pages;

/// <summary>
/// 显示设置页：刷新率、HDR、亮度、GPU 省电与色彩配置文件。
/// 显示相关能力全部走 Win32 / WMI / CM_ API，不经过 EC。
/// </summary>
public sealed partial class DisplayPage : UserControl
{
    private const uint EnumCurrentSettings = 0xFFFFFFFF;
    private const uint CdsUpdateRegistry = 0x00000001;
    private const uint DisplayDevicePrimary = 0x00000004;
    private const uint QdcOnlyActivePaths = 0x00000002;
    private const uint DmDisplayFrequency = 0x00400000;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareReadWrite = 0x00000003;
    private const uint OpenExisting = 3;
    private const uint IoctlVideoQueryDisplayBrightness = 0x00230498;
    private const uint IoctlVideoSetDisplayBrightness = 0x0023049C;

    private const int DeviceInfoGetSourceName = 1;
    private const int DeviceInfoGetAdvancedColorInfo = 9;
    private const int DeviceInfoGetAdvancedColorInfo2 = 15;
    private const int DeviceInfoSetHdrState = 16;

    private static readonly IntPtr InvalidHandle = new(-1);

    private readonly DispatcherQueue _queue;
    private readonly List<Button> _refreshButtons = new();
    private readonly List<int> _refreshRates = new();
    private readonly DispatcherTimer _brightnessTimer;

    private string _primaryDeviceName = string.Empty;
    private int _currentRefreshHz;
    private bool _refreshBusy;
    private bool _refreshPlaced;
    private int? _refreshPlacedHz;
    private bool _refreshTimedOut;
    private bool _refreshRestoreOk;
    private string _refreshRestoreDetail = string.Empty;

    private bool _hdrSupported;
    private bool _hdrEnabled;
    private bool _hdrBusy;
    private bool _syncing;

    private int _brightnessApplied = 80;
    private int _brightnessPending = 80;
    private int _brightnessGeneration;
    private bool _brightnessAvailable;
    private bool _brightnessWriting;
    private bool _brightnessDirty;
    private bool _syncingBrightness;

    private bool _loadStarted;

    private readonly ColorProfileService _colorProfileService = new();
    private readonly GpuPowerService _gpuPowerService = new();
    private readonly GpuModeService _gpuModeService = new();

    private readonly List<Button> _gpuButtons = new();
    private GpuPowerMode _gpuSelectedMode = GpuPowerMode.Auto;
    private GpuPowerMode _gpuSessionMode = GpuPowerMode.Auto;
    private bool _gpuBusy;
    private bool _gpuPlaced;
    private GpuPowerMode? _gpuPlacedMode;
    private bool _gpuHybridConfirmed;

    private readonly List<ColorProfileInfo> _colorProfiles = new();
    private ColorProfileInfo? _currentColorProfile;
    private string? _colorSelectedPath;
    private string? _colorAppliedPath;
    private bool _colorBusy;

    private readonly DispatcherTimer _colorTuningTimer;
    private List<DisplayColorPreset> _colorTuningPresets = new();
    private DisplayColorPreset _colorTuningPreset = new();
    private bool _colorTuningReady;
    private bool _colorTuningSyncing;
    private bool _colorTuningBusy;
    private bool _colorPanelExpanded;
    private bool _colorTuningActive;
    private Spring.Handle? _colorPanelHandle;
    private double _colorPanelProgress;
    private double _colorPanelTarget;

    /// <summary>后台一次性读取的结果，避免把十几个局部变量逐个传回 UI 线程。</summary>
    private sealed class DisplaySnapshot
    {
        public List<int> Rates { get; set; } = new();
        public int CurrentHz { get; set; }
        public string DeviceName { get; set; } = string.Empty;
        public bool HdrOk { get; set; }
        public bool HdrSupported { get; set; }
        public bool HdrEnabled { get; set; }
        public string HdrDetail { get; set; } = string.Empty;
        public bool BrightnessOk { get; set; }
        public int Brightness { get; set; }
        public string BrightnessSource { get; set; } = string.Empty;
        public List<ColorProfileInfo> Profiles { get; set; } = new();
        public ColorProfileInfo? CurrentProfile { get; set; }
        public string ColorDetail { get; set; } = string.Empty;
        public bool GpuModeRead { get; set; }
        public GpuMode? GpuMode { get; set; }
        public string GpuModeDetail { get; set; } = string.Empty;
        public GpuPowerStatus? GpuStatus { get; set; }
        public string GpuDetail { get; set; } = string.Empty;
    }

    public DisplayPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        GpuPowerSegmentRoot.SizeChanged += (_, _) => PlaceGpuIndicator(false);
        GpuPowerSegmentRoot.LayoutUpdated += GpuPowerSegment_LayoutUpdated;
        RefreshSegmentRoot.SizeChanged += (_, _) => PlaceRefreshIndicator(false);
        RefreshSegmentRoot.LayoutUpdated += RefreshSegment_LayoutUpdated;

        _brightnessTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(80)
        };
        _brightnessTimer.Tick += BrightnessTimer_Tick;

        // 自定义 CLR 属性不能在 XAML 里赋值。
        BrightnessSlider.Minimum = 5;
        BrightnessSlider.Maximum = 100;
        BrightnessSlider.StepFrequency = 1;
        BrightnessSlider.ValueChanged += Brightness_ValueChanged;

        ColorTempSlider.Minimum = 4000;
        ColorTempSlider.Maximum = 9000;
        ColorTempSlider.StepFrequency = 50;
        ColorSaturationSlider.Minimum = 0;
        ColorSaturationSlider.Maximum = 2;
        ColorSaturationSlider.StepFrequency = 0.05;
        ColorContrastSlider.Minimum = 0.5;
        ColorContrastSlider.Maximum = 1.5;
        ColorContrastSlider.StepFrequency = 0.05;
        ColorGammaSlider.Minimum = 0.7;
        ColorGammaSlider.Maximum = 1.3;
        ColorGammaSlider.StepFrequency = 0.05;
        ColorGainRSlider.Minimum = 0.5;
        ColorGainRSlider.Maximum = 1.5;
        ColorGainRSlider.StepFrequency = 0.02;
        ColorGainGSlider.Minimum = 0.5;
        ColorGainGSlider.Maximum = 1.5;
        ColorGainGSlider.StepFrequency = 0.02;
        ColorGainBSlider.Minimum = 0.5;
        ColorGainBSlider.Maximum = 1.5;
        ColorGainBSlider.StepFrequency = 0.02;

        BrightnessSlider.ValueFormatter = v => Math.Round(v).ToString("0");
        ColorTempSlider.ValueFormatter = v => $"{Math.Round(v):0} K";
        ColorSaturationSlider.ValueFormatter = v => v.ToString("0.00");
        ColorContrastSlider.ValueFormatter = v => v.ToString("0.00");
        ColorGammaSlider.ValueFormatter = v => v.ToString("0.00");
        ColorGainRSlider.ValueFormatter = v => v.ToString("0.00");
        ColorGainGSlider.ValueFormatter = v => v.ToString("0.00");
        ColorGainBSlider.ValueFormatter = v => v.ToString("0.00");

        _colorTuningTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(180)
        };
        _colorTuningTimer.Tick += ColorTuningTimer_Tick;

        Loaded += OnLoaded;
        Unloaded += (_, _) =>
        {
            _brightnessTimer.Stop();
            _colorTuningTimer.Stop();
        };
        ActualThemeChanged += (_, _) =>
        {
            UpdateRefreshSelection();
            UpdateGpuSelection();

            if (_colorProfiles.Count > 0)
            {
                RebuildColorProfileButtons();
            }

            if (_colorTuningReady)
            {
                UpdateColorTuningUi(DisplayColorTuningService.GetState());
            }
        };
    }

    /// <summary>保持所有页面统一的挂载接口；显示设置不依赖 EC。</summary>
    public void Attach(EcService ec)
    {
        _ = ec;
        if (IsLoaded)
        {
            LoadAll();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        LoadAll();
        LoadColorTuning();
    }

    private void LoadAll()
    {
        if (_loadStarted)
        {
            return;
        }

        _loadStarted = true;
        StatusLine.Clear(StatusText);

        _ = Task.Run(() =>
        {
            var snapshot = new DisplaySnapshot();

            try
            {
                snapshot.Rates = ReadRefreshRates(out int currentHz, out string deviceName);
                snapshot.CurrentHz = currentHz;
                snapshot.DeviceName = deviceName;
            }
            catch
            {
            }

            try
            {
                snapshot.HdrOk = TryReadHdrState(
                    out bool hdrSupported, out bool hdrEnabled, out string hdrDetail);
                snapshot.HdrSupported = hdrSupported;
                snapshot.HdrEnabled = hdrEnabled;
                snapshot.HdrDetail = hdrDetail;
            }
            catch
            {
                snapshot.HdrDetail = "HDR 查询异常";
            }

            try
            {
                snapshot.BrightnessOk = TryReadBrightness(
                    out int brightness, out string brightnessSource);
                snapshot.Brightness = brightness;
                snapshot.BrightnessSource = brightnessSource;
            }
            catch
            {
            }

            try
            {
                snapshot.Profiles = new List<ColorProfileInfo>(
                    _colorProfileService.ListBuiltInProfiles());
            }
            catch (Exception ex)
            {
                snapshot.ColorDetail = $"枚举配置文件失败 · {ex.GetType().Name}";
            }

            try
            {
                snapshot.CurrentProfile = _colorProfileService.GetCurrent();
            }
            catch (Exception ex)
            {
                snapshot.ColorDetail = $"读取当前配置失败 · {ex.GetType().Name}";
            }

            try
            {
                snapshot.GpuModeRead = _gpuModeService.Refresh(out string modeDetail);
                snapshot.GpuMode = _gpuModeService.Mode;
                snapshot.GpuModeDetail = modeDetail;
            }
            catch (Exception ex)
            {
                snapshot.GpuModeDetail = ex.Message;
            }

            try
            {
                snapshot.GpuStatus = _gpuPowerService.GetStatus();
            }
            catch (Exception ex)
            {
                snapshot.GpuDetail = ex.Message;
            }

            _queue.TryEnqueue(() => ApplyLoadedData(snapshot));
        });
    }

    private void ApplyLoadedData(DisplaySnapshot snapshot)
    {
        _primaryDeviceName = snapshot.DeviceName;

        _refreshRates.Clear();
        foreach (int hz in snapshot.Rates)
        {
            if (!_refreshRates.Contains(hz))
            {
                _refreshRates.Add(hz);
            }
        }

        if (snapshot.CurrentHz > 0 && !_refreshRates.Contains(snapshot.CurrentHz))
        {
            _refreshRates.Add(snapshot.CurrentHz);
        }

        _refreshRates.Sort();
        _currentRefreshHz = snapshot.CurrentHz > 0
            ? snapshot.CurrentHz
            : (_refreshRates.Count > 0 ? _refreshRates[0] : 0);

        BuildRefreshButtons();
        RefreshHint.Text = _refreshRates.Count == 0
            ? "无法读取主显示器的刷新率列表"
            : $"当前 {_currentRefreshHz} Hz · {_refreshRates.Count} 个可用频率";

        _hdrSupported = snapshot.HdrOk && snapshot.HdrSupported;
        _hdrEnabled = _hdrSupported && snapshot.HdrEnabled;

        _syncing = true;
        HdrSwitch.IsOn = _hdrEnabled;
        _syncing = false;
        HdrSwitch.IsEnabled = _hdrSupported;
        HdrSwitch.Opacity = _hdrSupported ? 1.0 : 0.4;
        HdrHint.Text = !snapshot.HdrOk
            ? $"无法读取 HDR 状态 · {snapshot.HdrDetail}"
            : snapshot.HdrSupported
                ? (_hdrEnabled ? "HDR 已开启" : "HDR 可开启")
                : "此显示器或显卡驱动未报告 HDR 能力";

        _brightnessAvailable = snapshot.BrightnessOk;
        BrightnessSlider.IsEnabled = snapshot.BrightnessOk;
        if (snapshot.BrightnessOk)
        {
            _brightnessApplied = Math.Clamp(snapshot.Brightness, 5, 100);
            _brightnessPending = _brightnessApplied;
            _syncingBrightness = true;
            BrightnessSlider.Value = _brightnessApplied;
            BrightnessValue.Text = _brightnessApplied.ToString();
            _syncingBrightness = false;
            BrightnessHint.Text = $"当前亮度 {_brightnessApplied} · 来源 {snapshot.BrightnessSource}";
        }
        else
        {
            BrightnessValue.Text = "--";
            BrightnessHint.Text = "当前设备未提供可调亮度";
        }

        BuildGpuPower(snapshot);
        BuildColorProfiles(snapshot.Profiles, snapshot.CurrentProfile);

        // 各卡片自带 Hint，底部不再重复“已读取”这类说明。
        StatusLine.Clear(StatusText);
    }

    // ── 刷新率 ────────────────────────────────────────────────────────────

    private void BuildRefreshButtons()
    {
        RefreshSegmentHost.Children.Clear();
        _refreshButtons.Clear();
        _refreshPlaced = false;
        RefreshIndicator.Visibility = Visibility.Collapsed;

        if (_refreshRates.Count == 0)
        {
            RefreshSegmentHost.Children.Add(new TextBlock
            {
                Text = "不可用",
                FontSize = 12,
                Opacity = 0.55,
                Margin = new Thickness(12, 0, 12, 0)
            });
            return;
        }

        foreach (int hz in _refreshRates)
        {
            var button = new Button
            {
                Content = hz.ToString(),
                Tag = hz,
                Width = 72,
                Style = (Style)Resources["SegmentButtonStyle"],
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Foreground = new SolidColorBrush()
            };
            // 分段槽位：状态层必须和滑块背景同尺寸，禁止按钮级按压缩放。
            PressFeedback.SetSuppress(button, true);
            button.Click += RefreshRate_Click;
            RefreshSegmentHost.Children.Add(button);
            _refreshButtons.Add(button);
        }

        UpdateRefreshSelection();
    }

    /// <summary>主题色切换后由主窗口重刷程序化画刷。</summary>
    public void ApplyThemeColors()
    {
        UpdateRefreshSelection();
        UpdateGpuSelection();
        RebuildColorProfileButtons();
    }

    private void UpdateRefreshSelection()
    {
        if (_refreshButtons.Count == 0)
        {
            return;
        }

        // 必须引用资源画刷实例，不能复制 Color：主题色切换是原地动画
        // 资源画刷，复制会拿到动画开始前的旧颜色，数字不会实时更新。
        Brush selectedForeground = GetBrush("McOnPrimaryContainerBrush");
        Brush idleForeground = GetBrush("McOnSurfaceBrush");

        foreach (Button button in _refreshButtons)
        {
            bool selected = button.Tag is int hz && hz == _currentRefreshHz;
            button.Foreground = selected ? selectedForeground : idleForeground;
        }

        bool first = !_refreshPlaced;
        bool animate = _refreshPlaced && _refreshPlacedHz != _currentRefreshHz;
        _refreshPlacedHz = _currentRefreshHz;
        PlaceRefreshIndicator(animate);
        _refreshPlaced = true;
        if (first)
        {
            _queue.TryEnqueue(() => PlaceRefreshIndicator(false));
        }
    }

    private void RefreshSegment_LayoutUpdated(object? sender, object e)
    {
        if (RefreshSegmentRoot.ActualWidth <= 0)
        {
            return;
        }

        RefreshSegmentRoot.LayoutUpdated -= RefreshSegment_LayoutUpdated;
        PlaceRefreshIndicator(false);
    }

    private void PlaceRefreshIndicator(bool animate)
    {
        Button? target = null;
        foreach (Button button in _refreshButtons)
        {
            if (button.Tag is int hz && hz == _currentRefreshHz)
            {
                target = button;
                break;
            }
        }

        if (target is null)
        {
            RefreshIndicator.Visibility = Visibility.Collapsed;
            return;
        }

        SegmentPill.Move(RefreshIndicator, RefreshSegmentRoot, target,
            RefreshIndicatorTransform, animate);
    }

    private async void RefreshRate_Click(object sender, RoutedEventArgs e)
    {
        if (_refreshBusy || sender is not Button { Tag: int hz } || hz == _currentRefreshHz)
        {
            return;
        }

        if (_currentRefreshHz <= 0)
        {
            StatusLine.Error(StatusText, "当前刷新率未知，无法安全切换");
            return;
        }

        if (string.IsNullOrEmpty(_primaryDeviceName))
        {
            StatusLine.Error(StatusText, "无法定位主显示器");
            return;
        }

        int originalHz = _currentRefreshHz;
        string deviceName = _primaryDeviceName;

        _refreshBusy = true;
        SetRefreshButtonsEnabled(false);
        StatusLine.Clear(StatusText);

        (bool applied, string applyDetail) = await Task.Run(() =>
        {
            bool ok = TryApplyRefresh(deviceName, hz, out string detail);
            return (ok, detail);
        });

        if (!applied)
        {
            (bool restored, string restoreDetail) = await Task.Run(() =>
            {
                bool ok = TryApplyRefresh(deviceName, originalHz, out string detail);
                return (ok, detail);
            });

            _refreshBusy = false;
            SetRefreshButtonsEnabled(true);
            if (restored)
            {
                StatusLine.Error(StatusText,
                    $"刷新率切换失败（{applyDetail}），已恢复 {originalHz} Hz");
            }
            else
            {
                StatusLine.Error(StatusText,
                    $"刷新率切换失败（{applyDetail}），且恢复失败（{restoreDetail}），请在系统设置中调整");
            }

            return;
        }

        _currentRefreshHz = hz;
        UpdateRefreshSelection();
        StatusLine.Clear(StatusText);

        try
        {
            await ShowRefreshConfirmationAsync(originalHz);
        }
        finally
        {
            _refreshBusy = false;
            SetRefreshButtonsEnabled(true);
        }
    }

    private async Task ShowRefreshConfirmationAsync(int originalHz)
    {
        int appliedHz = _currentRefreshHz;
        _refreshTimedOut = false;
        _refreshRestoreOk = true;
        _refreshRestoreDetail = string.Empty;

        var countdownText = new TextBlock
        {
            Text = "15 秒后自动恢复",
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        };

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock
        {
            Text = $"刷新率已切换到 {appliedHz} Hz。",
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(countdownText);

        Task<bool> decision = M3Dialog.ShowAsync(
            "保留此设置？", body, "保留此设置", "恢复", out Action dismiss);

        int remaining = 15;
        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };

        timer.Tick += (_, _) =>
        {
            remaining--;
            if (remaining > 0)
            {
                countdownText.Text = $"{remaining} 秒后自动恢复";
                return;
            }

            timer.Stop();
            _refreshTimedOut = true;
            _refreshRestoreOk = RevertRefresh(originalHz, out _refreshRestoreDetail);
            dismiss();
        };

        timer.Start();

        bool keep;
        try
        {
            keep = await decision;
        }
        catch (Exception ex)
        {
            timer.Stop();
            _refreshRestoreOk = RevertRefresh(originalHz, out _refreshRestoreDetail);
            if (_refreshRestoreOk)
            {
                StatusLine.Clear(StatusText);
            }
            else
            {
                StatusLine.Error(StatusText,
                    $"对话框不可用，恢复失败 · {_refreshRestoreDetail}（{ex.GetType().Name}）");
            }

            return;
        }

        timer.Stop();

        if (_refreshTimedOut)
        {
            if (_refreshRestoreOk)
            {
                StatusLine.Clear(StatusText);
            }
            else
            {
                StatusLine.Error(StatusText, $"超时，自动恢复失败 · {_refreshRestoreDetail}");
            }

            return;
        }

        if (keep)
        {
            StatusLine.Clear(StatusText);
            return;
        }

        _refreshRestoreOk = RevertRefresh(originalHz, out _refreshRestoreDetail);
        if (_refreshRestoreOk)
        {
            StatusLine.Clear(StatusText);
        }
        else
        {
            StatusLine.Error(StatusText, $"恢复失败 · {_refreshRestoreDetail}");
        }
    }

    private bool RevertRefresh(int originalHz, out string detail)
    {
        bool ok = TryApplyRefresh(_primaryDeviceName, originalHz, out detail);
        if (ok)
        {
            _currentRefreshHz = originalHz;
        }

        UpdateRefreshSelection();
        return ok;
    }

    private void SetRefreshButtonsEnabled(bool enabled)
    {
        foreach (Button button in _refreshButtons)
        {
            button.IsEnabled = enabled;
        }
    }

    private static bool TryApplyRefresh(string deviceName, int hz, out string detail)
    {
        detail = string.Empty;
        if (string.IsNullOrEmpty(deviceName))
        {
            detail = "无法定位主显示器";
            return false;
        }

        DevMode mode = NewDevMode();
        if (!EnumDisplaySettingsExW(deviceName, EnumCurrentSettings, ref mode, 0))
        {
            detail = "无法读取当前显示模式";
            return false;
        }

        mode.DmFields = DmDisplayFrequency;
        mode.DmDisplayFrequency = (uint)hz;

        int result = ChangeDisplaySettingsExW(
            deviceName, ref mode, IntPtr.Zero, CdsUpdateRegistry, IntPtr.Zero);

        if (result == 0)
        {
            return true;
        }

        detail = DescribeDisplayChange(result);
        return false;
    }

    private static string DescribeDisplayChange(int result) => result switch
    {
        1 => "需要重启才能生效",
        -1 => "显卡驱动拒绝该模式",
        -2 => "显示器不支持该刷新率",
        -3 => "设置未写入注册表",
        -4 => "显示设置标志无效",
        -5 => "显示设置参数无效",
        -6 => "双屏模式不支持该操作",
        _ => $"显示设置错误 {result}"
    };

    private static List<int> ReadRefreshRates(out int currentHz, out string deviceName)
    {
        currentHz = 0;
        deviceName = GetPrimaryDeviceName();
        var result = new List<int>();

        if (string.IsNullOrEmpty(deviceName))
        {
            return result;
        }

        DevMode current = NewDevMode();
        if (!EnumDisplaySettingsExW(deviceName, EnumCurrentSettings, ref current, 0))
        {
            return result;
        }

        currentHz = (int)current.DmDisplayFrequency;
        var unique = new HashSet<int>();

        for (uint index = 0; index < 4096; index++)
        {
            DevMode mode = NewDevMode();
            if (!EnumDisplaySettingsExW(deviceName, index, ref mode, 0))
            {
                break;
            }

            if (mode.DmPelsWidth != current.DmPelsWidth ||
                mode.DmPelsHeight != current.DmPelsHeight ||
                mode.DmBitsPerPel != current.DmBitsPerPel)
            {
                continue;
            }

            int hz = (int)mode.DmDisplayFrequency;
            if (hz is >= 24 and <= 480)
            {
                unique.Add(hz);
            }
        }

        if (currentHz is >= 24 and <= 480)
        {
            unique.Add(currentHz);
        }

        result.AddRange(unique);
        result.Sort();
        return result;
    }

    // ── HDR ──────────────────────────────────────────────────────────────

    private async void Hdr_Toggled(object? sender, EventArgs e)
    {
        if (_syncing || _hdrBusy || !_hdrSupported)
        {
            return;
        }

        bool target = HdrSwitch.IsOn;
        _hdrBusy = true;
        HdrSwitch.IsEnabled = false;
        StatusLine.Clear(StatusText);

        (bool ok, string detail) = await Task.Run(() => TrySetHdr(target));
        if (ok)
        {
            _hdrEnabled = target;
            _hdrBusy = false;
            HdrSwitch.IsEnabled = true;
            HdrHint.Text = target ? "HDR 已开启" : "HDR 已关闭";
            StatusLine.Clear(StatusText);

            // HDR 会接管 SDR 调色；刷新一次调色卡的状态与可用性。
            await Task.Delay(400);
            LoadColorTuning();
            return;
        }

        // 写入失败必须把开关拨回真实状态。
        _syncing = true;
        HdrSwitch.IsOn = _hdrEnabled;
        _syncing = false;
        _hdrBusy = false;
        HdrSwitch.IsEnabled = true;
        HdrHint.Text = string.IsNullOrEmpty(detail)
            ? "此显示器或显卡驱动不支持 HDR 切换"
            : $"此显示器或显卡驱动不支持 HDR 切换 · {detail}";
        StatusLine.Error(StatusText, "此显示器或显卡驱动不支持 HDR 切换");
    }

    private static (bool Ok, string Detail) TrySetHdr(bool enable)
    {
        string detail = string.Empty;
        if (!TryGetPrimaryTarget(out Luid adapterId, out uint targetId, out string targetDetail))
        {
            detail = targetDetail;
            return (false, detail);
        }

        // DISPLAYCONFIG_SET_HDR_STATE 是设备信息包，必须走 DisplayConfigSetDeviceInfo；
        // SetDisplayConfig 只接受路径 / 模式数组，不能提交这个结构。
        var packet = new DisplayConfigSetHdrState
        {
            Header = new DisplayConfigDeviceInfoHeader
            {
                Type = DeviceInfoSetHdrState,
                Size = (uint)Marshal.SizeOf<DisplayConfigSetHdrState>(),
                AdapterId = adapterId,
                Id = targetId
            },
            Flags = enable ? 1u : 0u
        };

        int result = DisplayConfigSetDeviceInfo(ref packet);
        if (result != 0)
        {
            detail = $"HDR 切换调用失败（{result}）";
            return (false, detail);
        }

        // API 已接受写入；HDR 模式切换由显示栈异步完成，不再立即回读，避免误判。
        return (true, string.Empty);
    }

    private static bool TryReadHdrState(out bool supported, out bool enabled, out string detail)
    {
        supported = false;
        enabled = false;
        detail = string.Empty;

        if (!TryGetPrimaryTarget(out Luid adapterId, out uint targetId, out string targetDetail))
        {
            detail = targetDetail;
            return false;
        }

        // Windows 11 24H2+：直接读 highDynamicRangeSupported / UserEnabled。
        var info2 = new DisplayConfigGetAdvancedColorInfo2
        {
            Header = new DisplayConfigDeviceInfoHeader
            {
                Type = DeviceInfoGetAdvancedColorInfo2,
                Size = (uint)Marshal.SizeOf<DisplayConfigGetAdvancedColorInfo2>(),
                AdapterId = adapterId,
                Id = targetId
            }
        };

        int result2 = DisplayConfigGetDeviceInfo(ref info2);
        if (result2 == 0)
        {
            // bit4 = highDynamicRangeSupported，bit5 = highDynamicRangeUserEnabled。
            supported = (info2.Flags & 0x10) != 0;
            enabled = (info2.Flags & 0x20) != 0;
            return true;
        }

        // 旧系统回退：advancedColorSupported / advancedColorEnabled。
        var info = new DisplayConfigGetAdvancedColorInfo
        {
            Header = new DisplayConfigDeviceInfoHeader
            {
                Type = DeviceInfoGetAdvancedColorInfo,
                Size = (uint)Marshal.SizeOf<DisplayConfigGetAdvancedColorInfo>(),
                AdapterId = adapterId,
                Id = targetId
            }
        };

        int result = DisplayConfigGetDeviceInfo(ref info);
        if (result == 0)
        {
            supported = (info.Flags & 0x1) != 0;
            enabled = (info.Flags & 0x2) != 0;
            return true;
        }

        detail = $"HDR 查询失败（{result2}/{result}）";
        return false;
    }

    private static bool TryGetPrimaryTarget(out Luid adapterId, out uint targetId, out string detail)
    {
        adapterId = default;
        targetId = 0;
        detail = string.Empty;

        string primaryName = GetPrimaryDeviceName();

        int result = GetDisplayConfigBufferSizes(
            QdcOnlyActivePaths, out uint pathCount, out uint modeCount);
        if (result != 0)
        {
            detail = $"显示配置查询失败（{result}）";
            return false;
        }

        if (pathCount == 0)
        {
            detail = "没有活动的显示路径";
            return false;
        }

        var paths = new DisplayConfigPathInfo[pathCount];
        var modes = new DisplayConfigModeInfo[modeCount];

        result = QueryDisplayConfig(
            QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
        if (result != 0)
        {
            detail = $"显示配置读取失败（{result}）";
            return false;
        }

        DisplayConfigPathInfo? fallback = null;

        for (int i = 0; i < pathCount; i++)
        {
            DisplayConfigPathInfo path = paths[i];
            if (path.TargetInfo.TargetAvailable == 0)
            {
                continue;
            }

            fallback ??= path;

            if (string.IsNullOrEmpty(primaryName))
            {
                continue;
            }

            var sourceName = new DisplayConfigSourceDeviceName
            {
                Header = new DisplayConfigDeviceInfoHeader
                {
                    Type = DeviceInfoGetSourceName,
                    Size = (uint)Marshal.SizeOf<DisplayConfigSourceDeviceName>(),
                    AdapterId = path.SourceInfo.AdapterId,
                    Id = path.SourceInfo.Id
                }
            };

            if (DisplayConfigGetDeviceInfo(ref sourceName) == 0 &&
                string.Equals(sourceName.ViewGdiDeviceName, primaryName,
                    StringComparison.OrdinalIgnoreCase))
            {
                adapterId = path.TargetInfo.AdapterId;
                targetId = path.TargetInfo.Id;
                return true;
            }
        }

        if (fallback is DisplayConfigPathInfo selected)
        {
            adapterId = selected.TargetInfo.AdapterId;
            targetId = selected.TargetInfo.Id;
            return true;
        }

        detail = "找不到可用的显示输出目标";
        return false;
    }

    // ── 亮度 ─────────────────────────────────────────────────────────────

    private void Brightness_ValueChanged(object? sender, M3SliderValueChangedEventArgs e)
    {
        int value = (int)Math.Round(e.NewValue);
        BrightnessValue.Text = value.ToString();

        if (_syncingBrightness || !_brightnessAvailable)
        {
            return;
        }

        _brightnessPending = value;
        _brightnessGeneration++;
        _brightnessDirty = true;

        // 节流而不是防抖：拖动过程中每 80ms 写一次最新值；
        // 不能每次 ValueChanged 都 Stop/Start，否则连续拖动永远等不到一次 tick。
        if (!_brightnessTimer.IsEnabled)
        {
            _brightnessTimer.Start();
        }
    }

    private void BrightnessTimer_Tick(object? sender, object e)
    {
        if (_brightnessWriting)
        {
            // 单写入在途；保持计时器运行，完成后立即消费最新值。
            return;
        }

        if (!_brightnessDirty)
        {
            _brightnessTimer.Stop();
            return;
        }

        _brightnessDirty = false;
        _brightnessWriting = true;
        int value = _brightnessPending;
        int generation = _brightnessGeneration;

        _ = Task.Run(() =>
        {
            bool ok = TrySetBrightness(value, out string detail);
            _queue.TryEnqueue(() =>
            {
                _brightnessWriting = false;
                if (ok)
                {
                    _brightnessApplied = value;
                }

                // 用户已经继续拖动时，旧任务的结果不再回写 UI；
                // 但硬件可能已经应用了旧值，保留 _brightnessApplied 供失败回退。
                if (generation == _brightnessGeneration)
                {
                    if (ok)
                    {
                        StatusLine.Clear(StatusText);
                    }
                    else
                    {
                        _syncingBrightness = true;
                        BrightnessSlider.Value = _brightnessApplied;
                        BrightnessValue.Text = _brightnessApplied.ToString();
                        _syncingBrightness = false;
                        StatusLine.Error(StatusText,
                            $"亮度写入失败，已恢复 {_brightnessApplied} · {detail}");
                    }
                }

                if (_brightnessDirty)
                {
                    if (!_brightnessTimer.IsEnabled)
                    {
                        _brightnessTimer.Start();
                    }
                }
                else
                {
                    _brightnessTimer.Stop();
                }
            });
        });
    }

    private static bool TryReadBrightness(out int value, out string source)
    {
        if (TryReadBrightnessNative(out value))
        {
            source = "LCD";
            return true;
        }

        if (TryReadBrightnessWmi(out value))
        {
            source = "WMI";
            return true;
        }

        source = string.Empty;
        return false;
    }

    private static bool TrySetBrightness(int value, out string detail)
    {
        value = Math.Clamp(value, 5, 100);

        if (TrySetBrightnessNative(value))
        {
            detail = $"亮度已设为 {value}（LCD）";
            return true;
        }

        bool wmi = TrySetBrightnessWmi(value, out string wmiDetail);
        if (wmi)
        {
            detail = $"亮度已设为 {value}（WMI）";
            return true;
        }

        detail = string.IsNullOrEmpty(wmiDetail)
            ? "LCD 与 WMI 亮度写入均失败"
            : $"LCD 与 WMI 亮度写入均失败 · {wmiDetail}";
        return false;
    }

    private static bool TryReadBrightnessNative(out int value)
    {
        value = 0;
        IntPtr handle = CreateFileW(
            @"\\.\LCD",
            GenericRead | GenericWrite,
            FileShareReadWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (handle == InvalidHandle || handle == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            bool ok = DeviceIoControl(
                handle,
                IoctlVideoQueryDisplayBrightness,
                IntPtr.Zero,
                0,
                out DisplayBrightness brightness,
                3,
                out uint returned,
                IntPtr.Zero);

            if (!ok || returned < 3)
            {
                return false;
            }

            bool acPower = GetSystemPowerStatus(out SystemPowerStatus power) &&
                           power.AcLineStatus == 1;

            int chosen = acPower ? brightness.AcBrightness : brightness.DcBrightness;
            if (chosen <= 0)
            {
                chosen = Math.Max(brightness.AcBrightness, brightness.DcBrightness);
            }

            if (chosen <= 0)
            {
                return false;
            }

            value = Math.Clamp(chosen, 5, 100);
            return true;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static bool TrySetBrightnessNative(int value)
    {
        IntPtr handle = CreateFileW(
            @"\\.\LCD",
            GenericRead | GenericWrite,
            FileShareReadWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (handle == InvalidHandle || handle == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var brightness = new DisplayBrightness
            {
                DisplayPolicy = 3,
                AcBrightness = (byte)value,
                DcBrightness = (byte)value
            };

            return DeviceIoControl(
                handle,
                IoctlVideoSetDisplayBrightness,
                ref brightness,
                3,
                IntPtr.Zero,
                0,
                out _,
                IntPtr.Zero);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static bool TryReadBrightnessWmi(out int value)
    {
        value = 0;
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\wmi",
                "SELECT CurrentBrightness FROM WmiMonitorBrightness");

            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    object? raw = item["CurrentBrightness"];
                    if (raw is null)
                    {
                        continue;
                    }

                    int current = Convert.ToInt32(raw);
                    if (current > 0)
                    {
                        value = Math.Clamp(current, 5, 100);
                        return true;
                    }
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private static bool TrySetBrightnessWmi(int value, out string detail)
    {
        detail = string.Empty;

        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\wmi",
                "SELECT * FROM WmiMonitorBrightnessMethods");

            bool any = false;
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                {
                    item.InvokeMethod("WmiSetBrightness", new object[]
                    {
                        0u,
                        (byte)value
                    });
                    any = true;
                }
            }

            if (any)
            {
                detail = $"亮度已设为 {value}（WMI）";
                return true;
            }

            detail = "未找到 WMI 亮度接口";
            return false;
        }
        catch (Exception ex)
        {
            detail = $"WMI 亮度写入失败 · {ex.GetType().Name}";
            return false;
        }
    }

    // ── GPU 省电 ─────────────────────────────────────────────────────────

    /// <summary>
    /// 只有混合模式才允许热切换；独显直连 / 核显模式或模式读取失败时整组禁用。
    /// </summary>
    private void BuildGpuPower(DisplaySnapshot snapshot)
    {
        GpuPowerSegmentHost.Children.Clear();
        _gpuButtons.Clear();

        GpuPowerStatus? status = snapshot.GpuStatus;
        _gpuHybridConfirmed = snapshot.GpuModeRead && snapshot.GpuMode == GpuMode.Hybrid;
        bool available = _gpuHybridConfirmed && status is { Found: true };

        _gpuSessionMode = status is { Disabled: true } ? GpuPowerMode.Saving : GpuPowerMode.Auto;
        _gpuSelectedMode = _gpuSessionMode;

        (string Label, GpuPowerMode Mode)[] items =
        {
            ("省电", GpuPowerMode.Saving),
            ("性能", GpuPowerMode.Performance),
            ("跟随系统", GpuPowerMode.Auto)
        };

        foreach ((string label, GpuPowerMode mode) in items)
        {
            var button = new Button
            {
                Content = label,
                Tag = mode,
                Width = 96,
                Style = (Style)Resources["SegmentButtonStyle"],
                IsEnabled = available,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Foreground = new SolidColorBrush()
            };
            PressFeedback.SetSuppress(button, true);
            button.Click += GpuPower_Click;
            GpuPowerSegmentHost.Children.Add(button);
            _gpuButtons.Add(button);
        }

        UpdateGpuSelection();

        if (!_gpuHybridConfirmed)
        {
            GpuPowerHint.Text = !snapshot.GpuModeRead
                ? $"无法读取显卡模式，已禁用 GPU 省电 · {snapshot.GpuModeDetail}"
                : snapshot.GpuMode == GpuMode.Discrete
                    ? "当前为独显直连，不能禁用独立显卡；请先在显卡模式页切换到混合模式并重启"
                    : "当前为核显模式，独立显卡已不参与显示输出";
            return;
        }

        if (status is null || !status.Found)
        {
            GpuPowerHint.Text = string.IsNullOrEmpty(snapshot.GpuDetail)
                ? "未检测到可切换的 NVIDIA 独立显卡"
                : $"未检测到可切换的 NVIDIA 独立显卡 · {snapshot.GpuDetail}";
            return;
        }

        GpuPowerHint.Text = status.Disabled
            ? $"当前：{status.DisplayName} · 已禁用（省电）"
            : $"当前：{status.DisplayName} · 已启用（性能）";
    }

    private void UpdateGpuSelection()
    {
        if (_gpuButtons.Count == 0)
        {
            return;
        }

        // 同刷新率分段：引用资源画刷，跟随主题色动画实时更新。
        Brush selectedForeground = GetBrush("McOnPrimaryContainerBrush");
        Brush idleForeground = GetBrush("McOnSurfaceBrush");

        foreach (Button button in _gpuButtons)
        {
            bool selected = button.Tag is GpuPowerMode mode && mode == _gpuSelectedMode;
            button.Foreground = selected ? selectedForeground : idleForeground;
        }

        bool first = !_gpuPlaced;
        bool animate = _gpuPlaced && _gpuPlacedMode != _gpuSelectedMode;
        _gpuPlacedMode = _gpuSelectedMode;
        PlaceGpuIndicator(animate);
        _gpuPlaced = true;
        if (first)
        {
            _queue.TryEnqueue(() => PlaceGpuIndicator(false));
        }
    }

    private void GpuPowerSegment_LayoutUpdated(object? sender, object e)
    {
        if (GpuPowerSegmentRoot.ActualWidth <= 0)
        {
            return;
        }

        GpuPowerSegmentRoot.LayoutUpdated -= GpuPowerSegment_LayoutUpdated;
        PlaceGpuIndicator(false);
    }

    private void PlaceGpuIndicator(bool animate)
    {
        Button? target = null;
        foreach (Button button in _gpuButtons)
        {
            if (button.Tag is GpuPowerMode mode && mode == _gpuSelectedMode)
            {
                target = button;
                break;
            }
        }

        if (target is null)
        {
            GpuPowerIndicator.Visibility = Visibility.Collapsed;
            return;
        }

        SegmentPill.Move(GpuPowerIndicator, GpuPowerSegmentRoot, target,
            GpuPowerIndicatorTransform, animate);
    }

    private void SetGpuButtonsEnabled(bool enabled)
    {
        foreach (Button button in _gpuButtons)
        {
            button.IsEnabled = enabled && _gpuHybridConfirmed;
        }
    }

    private async void GpuPower_Click(object sender, RoutedEventArgs e)
    {
        if (_gpuBusy || !_gpuHybridConfirmed || this.XamlRoot is null ||
            sender is not Button { Tag: GpuPowerMode mode } ||
            mode == _gpuSelectedMode)
        {
            return;
        }

        if (mode == GpuPowerMode.Saving)
        {
            try
            {
                if (!await M3Dialog.ShowAsync(
                        "禁用独立显卡？",
                        "禁用后外接显示器可能短暂黑屏，游戏与渲染会改用核显。" +
                        "可随时切回性能模式，重启后设备自动恢复启用。",
                        "禁用", "取消"))
                {
                    return;
                }
            }
            catch
            {
                return;
            }
        }

        GpuPowerMode previous = _gpuSelectedMode;
        _gpuBusy = true;
        _gpuSelectedMode = mode;
        SetGpuButtonsEnabled(false);
        UpdateGpuSelection();
        StatusLine.Clear(StatusText);

        GpuPowerResult result = await Task.Run(() => _gpuPowerService.SetMode(mode));

        _gpuBusy = false;
        SetGpuButtonsEnabled(true);

        if (!result.Success)
        {
            // 失败必须回滚到操作前的选中档位，并显示 System.Management / CONFIGRET 原因。
            _gpuSelectedMode = previous;
            UpdateGpuSelection();
            GpuPowerHint.Text = $"切换失败：{result.Message}";
            StatusLine.Error(StatusText, "GPU 省电切换失败，已回滚");
            return;
        }

        _gpuSessionMode = result.Disabled
            ? GpuPowerMode.Saving
            : mode == GpuPowerMode.Auto
                ? GpuPowerMode.Auto
                : GpuPowerMode.Performance;
        _gpuSelectedMode = _gpuSessionMode;
        UpdateGpuSelection();
        GpuPowerHint.Text = result.Message;
        StatusLine.Clear(StatusText);
    }

    // ── 色彩配置文件 ─────────────────────────────────────────────────────

    private void BuildColorProfiles(List<ColorProfileInfo> profiles, ColorProfileInfo? current)
    {
        _colorProfiles.Clear();
        _colorProfiles.AddRange(profiles);
        _currentColorProfile = current;
        _colorAppliedPath = current?.Path;

        if (_colorSelectedPath is null ||
            !_colorProfiles.Any(p => PathEquals(p.Path, _colorSelectedPath)))
        {
            _colorSelectedPath = _colorAppliedPath ?? _colorProfiles.FirstOrDefault()?.Path;
        }

        RebuildColorProfileButtons();

        ColorProfileHint.Text = current is null
            ? "未检测到当前默认配置文件；选择一项后点击应用"
            : $"当前：{current.Name} · {current.FileName}";
    }

    private void RebuildColorProfileButtons()
    {
        ColorProfileHost.Children.Clear();

        if (_colorProfiles.Count == 0)
        {
            ColorProfileHint.Text = "未找到内置 sRGB / DCI-P3 / Adobe RGB 配置文件";
            ColorProfileApplyButton.IsEnabled = false;
            return;
        }

        Brush currentBackground = GetBrush("McPrimaryContainerBrush");
        Brush currentForeground = GetBrush("McOnPrimaryContainerBrush");
        Brush selectedBackground = GetBrush("McSecondaryContainerBrush");
        Brush normalBackground = GetBrush("McSurfaceContainerHighBrush");
        Brush normalForeground = GetBrush("McOnSurfaceBrush");
        Brush selectedBorder = GetBrush("McPrimaryBrush");

        foreach (ColorProfileInfo profile in _colorProfiles)
        {
            bool isCurrent = _currentColorProfile is not null &&
                             PathEquals(_currentColorProfile.Path, profile.Path);
            bool isSelected = _colorSelectedPath is not null &&
                              PathEquals(_colorSelectedPath, profile.Path);

            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star)
            });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new FontIcon
            {
                Glyph = "\uE790",
                FontSize = 16,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.75
            };
            Grid.SetColumn(icon, 0);

            var name = new TextBlock
            {
                Text = profile.Name,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(12, 0, 0, 0)
            };
            Grid.SetColumn(name, 1);

            var badge = new TextBlock
            {
                Text = isCurrent ? "CURRENT" : string.Empty,
                FontSize = 11,
                Opacity = 0.7,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0)
            };
            Grid.SetColumn(badge, 2);

            content.Children.Add(icon);
            content.Children.Add(name);
            content.Children.Add(badge);

            var button = new Button
            {
                Content = content,
                Tag = profile.Path,
                Style = (Style)Resources["ProfileButtonStyle"],
                Background = isCurrent
                    ? currentBackground
                    : isSelected
                        ? selectedBackground
                        : normalBackground,
                Foreground = isCurrent ? currentForeground : normalForeground,
                BorderThickness = isSelected ? new Thickness(2) : new Thickness(0),
                BorderBrush = isSelected
                    ? selectedBorder
                    : new SolidColorBrush(Microsoft.UI.Colors.Transparent)
            };

            ToolTipService.SetToolTip(button, profile.Path);
            button.Click += ColorProfile_Click;
            PressFeedback.Attach(button, 1.02, 0.97);
            ColorProfileHost.Children.Add(button);
        }

        UpdateColorApplyButton();
    }

    private void UpdateColorApplyButton()
    {
        bool alreadyApplied = _colorSelectedPath is not null &&
                              _colorAppliedPath is not null &&
                              PathEquals(_colorSelectedPath, _colorAppliedPath);

        ColorProfileApplyButton.IsEnabled =
            !_colorBusy && _colorSelectedPath is not null && !alreadyApplied;
    }

    private void ColorProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_colorBusy || sender is not Button { Tag: string path })
        {
            return;
        }

        _colorSelectedPath = path;
        RebuildColorProfileButtons();

        ColorProfileInfo? profile = _colorProfiles.FirstOrDefault(
            p => PathEquals(p.Path, path));

        ColorProfileHint.Text = profile is null
            ? path
            : $"已选择 {profile.Name} · {profile.FileName}；点击「应用所选配置」写入";
    }

    private async void ColorProfileApply_Click(object sender, RoutedEventArgs e)
    {
        if (_colorBusy || _colorSelectedPath is null)
        {
            return;
        }

        string targetPath = _colorSelectedPath;
        string? rollbackPath = _colorAppliedPath ?? _colorProfiles.FirstOrDefault()?.Path;

        _colorBusy = true;
        UpdateColorApplyButton();
        StatusLine.Clear(StatusText);

        ColorProfileApplyResult result = await Task.Run(
            () => _colorProfileService.Apply(targetPath));

        // 系统级失败且确实是权限问题时，先提示「需要系统级颜色引擎」，再询问是否回退当前用户。
        if (!result.Success && result.RequiresElevation && this.XamlRoot is not null)
        {
            bool applyForUser = false;

            try
            {
                applyForUser = await M3Dialog.ShowAsync(
                    "需要系统级颜色引擎",
                    $"{result.Message}\n\n" +
                    "是否改为应用到当前用户？WCS 会写入 HKCU 的颜色关联，" +
                    "只影响当前账户，不会修改系统级配置。",
                    "应用到当前用户", "取消");
            }
            catch
            {
            }

            if (applyForUser)
            {
                result = await Task.Run(
                    () => _colorProfileService.ApplyForCurrentUser(targetPath));
            }
        }

        _colorBusy = false;

        if (!result.Success)
        {
            // 失败回滚选中态到当前已应用项，不保留假的高亮。
            _colorSelectedPath = rollbackPath;
            RebuildColorProfileButtons();
            ColorProfileHint.Text = result.Message;
            StatusLine.Error(StatusText, result.RequiresElevation
                ? "需要系统级颜色引擎"
                : "颜色配置应用失败");
            return;
        }

        _colorAppliedPath = targetPath;
        _currentColorProfile = _colorProfiles.FirstOrDefault(
                                   p => PathEquals(p.Path, targetPath))
                               ?? new ColorProfileInfo(result.ProfileName, targetPath, false);
        _colorSelectedPath = targetPath;

        (bool rampOk, string rampLog) = await Task.Run(() =>
        {
            bool applied = _colorProfileService.TryApplyRamp(targetPath, out string log);
            return (applied, log);
        });

        DisplayTuningState tuning = DisplayColorTuningService.GetState();
        if (tuning.Enabled)
        {
            // 调色与 ICC 都写同一条 Gamma Ramp：以用户开启的调色为准。
            DisplayColorTuningService.SetEnabled(true, out _);
        }

        RebuildColorProfileButtons();
        ColorProfileHint.Text = tuning.Enabled
            ? $"{result.Message} · 色彩增强已启用，以调色为准"
            : rampOk
                ? $"{result.Message} · 已即时写入 GPU LUT"
                : $"{result.Message} · {rampLog}";
        StatusLine.Clear(StatusText);
    }

    // ── 屏幕色彩增强 ─────────────────────────────────────────────────────

    private void LoadColorTuning()
    {
        DisplayTuningState state = DisplayColorTuningService.GetState();
        _colorTuningPresets = state.Presets.ToList();
        _colorTuningPreset = state.Active.Clone();

        _colorTuningSyncing = true;
        ColorPresetBox.ItemsSource = null;
        ColorPresetBox.ItemsSource = _colorTuningPresets;
        ColorPresetBox.DisplayMemberPath = "Name";
        ColorPresetBox.SelectedItem = _colorTuningPresets
            .FirstOrDefault(preset => preset.Id == state.ActivePresetId);
        ColorTuningSwitch.IsOn = state.Enabled;
        ApplyPresetToSliders(_colorTuningPreset);
        _colorTuningSyncing = false;

        _colorTuningReady = true;
        UpdateColorTuningUi(state);
    }

    private void ApplyPresetToSliders(DisplayColorPreset preset)
    {
        _colorTuningSyncing = true;
        ColorTempSlider.Value = preset.ColorTempK;
        ColorSaturationSlider.Value = preset.Saturation;
        ColorContrastSlider.Value = preset.Contrast;
        ColorGammaSlider.Value = preset.Gamma;
        ColorGainRSlider.Value = preset.GainR;
        ColorGainGSlider.Value = preset.GainG;
        ColorGainBSlider.Value = preset.GainB;
        _colorTuningSyncing = false;
        UpdateColorTuningLabels();
    }

    private void UpdateColorTuningLabels()
    {
        ColorTempValue.Text = ((int)Math.Round(ColorTempSlider.Value)).ToString() + "K";
        ColorSaturationValue.Text = Math.Round(ColorSaturationSlider.Value * 100).ToString("0");
        ColorContrastValue.Text = Math.Round(ColorContrastSlider.Value * 100).ToString("0");
        ColorGammaValue.Text = ColorGammaSlider.Value.ToString("0.00");
        ColorGainRValue.Text = Math.Round(ColorGainRSlider.Value * 100).ToString("0");
        ColorGainGValue.Text = Math.Round(ColorGainGSlider.Value * 100).ToString("0");
        ColorGainBValue.Text = Math.Round(ColorGainBSlider.Value * 100).ToString("0");
    }

    private void UpdateColorTuningUi(DisplayTuningState state)
    {
        bool active = state.Enabled && !state.HdrActive;
        bool becameActive = active && !_colorTuningActive;
        _colorTuningActive = active;

        ColorPresetBox.IsEnabled = active;
        ColorTuningSwitch.IsEnabled = !state.HdrActive;
        ColorTuningPanelToggle.Visibility = active ? Visibility.Visible : Visibility.Collapsed;

        if (!active)
        {
            CollapseColorPanel(animate: false);
        }
        else if (becameActive && !_colorPanelExpanded)
        {
            ExpandColorPanel(animate: true);
        }

        ColorTuningHint.Text = state.HdrActive
            ? "HDR 运行中，SDR 调色被系统接管"
            : state.Enabled
                ? $"当前：{state.Active.Name}"
                : "关闭时恢复原厂直出";
    }

    private void ColorTuningPanelToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!_colorTuningActive)
        {
            return;
        }

        if (_colorPanelExpanded)
        {
            CollapseColorPanel(animate: true);
        }
        else
        {
            ExpandColorPanel(animate: true);
        }
    }

    private void ExpandColorPanel(bool animate)
    {
        _colorPanelExpanded = true;
        ColorTuningPanelToggle.Visibility = Visibility.Visible;
        ColorTuningPanel.Visibility = Visibility.Visible;
        ColorTuningPanel.Height = double.NaN;
        ColorTuningPanel.Opacity = 1;
        ColorTuningPanel.UpdateLayout();

        double measured = ColorTuningPanel.ActualHeight;
        if (measured <= 0)
        {
            measured = ColorTuningPanelContent.DesiredSize.Height;
        }

        if (measured <= 1)
        {
            _queue.TryEnqueue(() =>
            {
                if (_colorPanelExpanded)
                {
                    ExpandColorPanel(animate: false);
                }
            });
            return;
        }

        _colorPanelTarget = measured;
        double from = Math.Clamp(_colorPanelProgress, 0, 1);
        _colorPanelProgress = from;
        ColorTuningPanel.Height = from * _colorPanelTarget;
        ColorTuningPanel.Opacity = from;

        _colorPanelHandle?.Cancel();
        if (!animate)
        {
            _colorPanelProgress = 1;
            ColorTuningPanel.Height = double.NaN;
            ColorTuningPanel.Opacity = 1;
            SetPanelChevron(1);
            return;
        }

        _colorPanelHandle = Spring.Start(from, 1, 1.0, 600, value =>
        {
            _colorPanelProgress = value;
            ColorTuningPanel.Height = Math.Max(0, value * _colorPanelTarget);
            ColorTuningPanel.Opacity = Math.Clamp(value, 0, 1);
            SetPanelChevron(Math.Clamp(value, 0, 1));
        }, () =>
        {
            _colorPanelProgress = 1;
            ColorTuningPanel.Height = double.NaN;
            ColorTuningPanel.Opacity = 1;
            SetPanelChevron(1);
        });
    }

    private void CollapseColorPanel(bool animate)
    {
        if (!_colorPanelExpanded && _colorPanelProgress <= 0)
        {
            ColorTuningPanel.Height = 0;
            ColorTuningPanel.Opacity = 0;
            ColorTuningPanel.Visibility = Visibility.Collapsed;
            SetPanelChevron(0);
            return;
        }

        _colorPanelExpanded = false;
        _colorPanelHandle?.Cancel();

        if (!animate)
        {
            _colorPanelProgress = 0;
            ColorTuningPanel.Height = 0;
            ColorTuningPanel.Opacity = 0;
            ColorTuningPanel.Visibility = Visibility.Collapsed;
            SetPanelChevron(0);
            return;
        }

        double from = _colorPanelProgress;
        double target = _colorPanelTarget;
        _colorPanelHandle = Spring.Start(from, 0, 1.0, 600, value =>
        {
            _colorPanelProgress = value;
            ColorTuningPanel.Height = Math.Max(0, value * target);
            ColorTuningPanel.Opacity = Math.Clamp(value, 0, 1);
            SetPanelChevron(Math.Clamp(value, 0, 1));
        }, () =>
        {
            _colorPanelProgress = 0;
            ColorTuningPanel.Height = 0;
            ColorTuningPanel.Opacity = 0;
            ColorTuningPanel.Visibility = Visibility.Collapsed;
            SetPanelChevron(0);
        });
    }

    private void SetPanelChevron(double progress)
    {
        ColorTuningChevronTransform.Angle = Math.Clamp(progress, 0, 1) * 180;
        string name = progress >= 0.5 ? "收起调色参数" : "展开调色参数";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ColorTuningPanelToggle, name);
        ToolTipService.SetToolTip(ColorTuningPanelToggle, name);
    }

    private void ColorTuning_Toggled(object? sender, EventArgs e)
    {
        if (!_colorTuningReady || _colorTuningSyncing)
        {
            return;
        }

        bool target = ColorTuningSwitch.IsOn;
        bool ok = DisplayColorTuningService.SetEnabled(target, out string log);
        if (!ok)
        {
            _colorTuningSyncing = true;
            ColorTuningSwitch.IsOn = !target;
            _colorTuningSyncing = false;
            StatusLine.Error(StatusText, log);
            return;
        }

        StatusLine.Clear(StatusText);
        LoadColorTuning();
    }

    private void ColorPresetBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_colorTuningReady || _colorTuningSyncing || _colorTuningBusy ||
            ColorPresetBox.SelectedItem is not DisplayColorPreset preset)
        {
            return;
        }

        _colorTuningBusy = true;
        try
        {
            bool ok = DisplayColorTuningService.SelectPreset(preset.Id, out string log);
            if (!ok)
            {
                StatusLine.Error(StatusText, log);
                return;
            }

            DisplayTuningState state = DisplayColorTuningService.GetState();
            _colorTuningPreset = state.Active.Clone();
            ApplyPresetToSliders(_colorTuningPreset);
            UpdateColorTuningUi(state);
            StatusLine.Clear(StatusText);
        }
        finally
        {
            _colorTuningBusy = false;
        }
    }

    private void ColorTuningSlider_Changed(object? sender, M3SliderValueChangedEventArgs e)
    {
        if (!_colorTuningReady || _colorTuningSyncing)
        {
            return;
        }

        UpdateColorTuningLabels();
        _colorTuningTimer.Stop();
        _colorTuningTimer.Start();
    }

    private void ColorTuningTimer_Tick(object? sender, object e)
    {
        _colorTuningTimer.Stop();
        if (!_colorTuningReady || _colorTuningSyncing)
        {
            return;
        }

        _colorTuningPreset.ColorTempK = (int)Math.Round(ColorTempSlider.Value);
        _colorTuningPreset.Saturation = ColorSaturationSlider.Value;
        _colorTuningPreset.Contrast = ColorContrastSlider.Value;
        _colorTuningPreset.Gamma = ColorGammaSlider.Value;
        _colorTuningPreset.GainR = ColorGainRSlider.Value;
        _colorTuningPreset.GainG = ColorGainGSlider.Value;
        _colorTuningPreset.GainB = ColorGainBSlider.Value;

        bool ok = DisplayColorTuningService.UpdateCustom(
            _colorTuningPreset.Clone(), out string log);
        if (!ok)
        {
            StatusLine.Error(StatusText, log);
            return;
        }

        DisplayColorPreset? custom = _colorTuningPresets
            .FirstOrDefault(preset => preset.Id == "preset_custom");
        if (custom is not null)
        {
            custom.ColorTempK = _colorTuningPreset.ColorTempK;
            custom.Saturation = _colorTuningPreset.Saturation;
            custom.Contrast = _colorTuningPreset.Contrast;
            custom.Gamma = _colorTuningPreset.Gamma;
            custom.GainR = _colorTuningPreset.GainR;
            custom.GainG = _colorTuningPreset.GainG;
            custom.GainB = _colorTuningPreset.GainB;

            _colorTuningSyncing = true;
            ColorPresetBox.SelectedItem = custom;
            _colorTuningSyncing = false;
            _colorTuningPreset = custom.Clone();
        }

        UpdateColorTuningUi(DisplayColorTuningService.GetState());
        StatusLine.Clear(StatusText);
    }

    private async void ColorTuningImport_Click(object sender, RoutedEventArgs e)
    {
        Windows.Storage.StorageFile? file = await PickFileAsync(".json");
        if (file is null)
        {
            return;
        }

        try
        {
            string content = await Windows.Storage.FileIO.ReadTextAsync(file);
            DisplayColorPreset preset = DisplayColorTuningService.ImportJson(
                content, file.Name, out string log);
            if (string.IsNullOrEmpty(preset.Id))
            {
                StatusLine.Error(StatusText, log);
                return;
            }

            LoadColorTuning();
            StatusLine.Clear(StatusText);
        }
        catch (Exception ex)
        {
            StatusLine.Error(StatusText, $"导入失败：{ex.Message}");
        }
    }

    private void ColorTuningReset_Click(object sender, RoutedEventArgs e)
    {
        DisplayTuningState state = DisplayColorTuningService.GetState();
        bool ok = DisplayColorTuningService.ResetPreset(state.ActivePresetId, out string log);
        if (!ok)
        {
            StatusLine.Error(StatusText, log);
            return;
        }

        LoadColorTuning();
        StatusLine.Clear(StatusText);
    }

    private async void ColorProfileImport_Click(object sender, RoutedEventArgs e)
    {
        Windows.Storage.StorageFile? file = await PickFileAsync(".icc", ".icm");
        if (file is null)
        {
            return;
        }

        ColorProfileApplyResult result = await Task.Run(
            () => _colorProfileService.Apply(file.Path));
        if (!result.Success && result.RequiresElevation)
        {
            result = await Task.Run(
                () => _colorProfileService.ApplyForCurrentUser(file.Path));
        }

        if (!result.Success)
        {
            StatusLine.Error(StatusText, result.Message);
            return;
        }

        await Task.Run(() => _colorProfileService.TryApplyRamp(file.Path, out _));
        ReloadColorProfiles();
        ColorProfileHint.Text = result.Message;
        StatusLine.Clear(StatusText);
    }

    private async void ColorProfileNative_Click(object sender, RoutedEventArgs e)
    {
        (bool nativeOk, string nativeLog) = await Task.Run(() =>
        {
            bool reset = _colorProfileService.ResetToNative(true, out string log);
            return (reset, log);
        });
        bool ok = nativeOk;
        string detail = ok ? "已恢复系统默认" : nativeLog;

        DisplayColorTuningService.SetEnabled(false, out _);
        LoadColorTuning();
        ReloadColorProfiles();

        if (ok)
        {
            ColorProfileHint.Text = detail;
            StatusLine.Clear(StatusText);
        }
        else
        {
            ColorProfileHint.Text = detail;
            StatusLine.Error(StatusText, detail);
        }
    }

    private void ReloadColorProfiles()
    {
        try
        {
            var profiles = new List<ColorProfileInfo>(_colorProfileService.ListBuiltInProfiles());
            foreach (ColorProfileInfo installed in _colorProfileService.ListInstalledProfiles())
            {
                if (!profiles.Any(profile => PathEquals(profile.Path, installed.Path)))
                {
                    profiles.Add(installed);
                }
            }

            _colorAppliedPath = null;
            _colorSelectedPath = null;
            BuildColorProfiles(profiles, _colorProfileService.GetCurrent());
        }
        catch (Exception ex)
        {
            StatusLine.Error(StatusText, $"刷新配置文件失败：{ex.Message}");
        }
    }

    private static async Task<Windows.Storage.StorageFile?> PickFileAsync(
        params string[] extensions)
    {
        if (App.CurrentWindow is null)
        {
            return null;
        }

        var picker = new Windows.Storage.Pickers.FileOpenPicker
        {
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary
        };
        foreach (string extension in extensions)
        {
            picker.FileTypeFilter.Add(extension);
        }

        IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.CurrentWindow);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        return await picker.PickSingleFileAsync();
    }

    private static bool PathEquals(string? left, string? right) =>
        !string.IsNullOrEmpty(left) &&
        !string.IsNullOrEmpty(right) &&
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    // ── 原生辅助 ─────────────────────────────────────────────────────────

    private Brush GetBrush(string key)
    {
        // Mc* 画刷写在 Application.Resources.ThemeDictionaries 里，必须按当前主题取。
        var resources = Application.Current.Resources;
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

        return new SolidColorBrush(Microsoft.UI.Colors.White);
    }

    private static DevMode NewDevMode() => new()
    {
        DmSize = (ushort)Marshal.SizeOf<DevMode>()
    };

    private static string GetPrimaryDeviceName()
    {
        for (uint index = 0; index < 16; index++)
        {
            var device = new DisplayDevice
            {
                Cb = (uint)Marshal.SizeOf<DisplayDevice>()
            };

            if (!EnumDisplayDevicesW(null, index, ref device, 0))
            {
                break;
            }

            if ((device.StateFlags & DisplayDevicePrimary) != 0)
            {
                return device.DeviceName;
            }
        }

        var first = new DisplayDevice
        {
            Cb = (uint)Marshal.SizeOf<DisplayDevice>()
        };

        return EnumDisplayDevicesW(null, 0, ref first, 0)
            ? first.DeviceName
            : string.Empty;
    }

    // ── P/Invoke 结构体 ──────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DmDeviceName;

        public ushort DmSpecVersion;
        public ushort DmDriverVersion;
        public ushort DmSize;
        public ushort DmDriverExtra;
        public uint DmFields;

        public int DmPositionX;
        public int DmPositionY;
        public uint DmDisplayOrientation;
        public uint DmDisplayFixedOutput;

        public short DmColor;
        public short DmDuplex;
        public short DmYResolution;
        public short DmTTOption;
        public short DmCollate;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DmFormName;

        public ushort DmLogPixels;
        public uint DmBitsPerPel;
        public uint DmPelsWidth;
        public uint DmPelsHeight;
        public uint DmDisplayFlags;
        public uint DmDisplayFrequency;
        public uint DmICMMethod;
        public uint DmICMIntent;
        public uint DmMediaType;
        public uint DmDitherType;
        public uint DmReserved1;
        public uint DmReserved2;
        public uint DmPanningWidth;
        public uint DmPanningHeight;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public uint Cb;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;

        public uint StateFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceId;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigDeviceInfoHeader
    {
        public int Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigRational
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfig2DRegion
    {
        public uint Cx;
        public uint Cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigVideoSignalInfo
    {
        public ulong PixelRate;
        public DisplayConfigRational HSyncFreq;
        public DisplayConfigRational VSyncFreq;
        public DisplayConfig2DRegion ActiveSize;
        public DisplayConfig2DRegion TotalSize;
        public uint VideoStandard;
        public uint ScanLineOrdering;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigTargetMode
    {
        public DisplayConfigVideoSignalInfo TargetVideoSignalInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigModeInfo
    {
        public uint InfoType;
        public uint Id;
        public Luid AdapterId;
        public DisplayConfigTargetMode Mode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathSourceInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathTargetInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public DisplayConfigRational RefreshRate;
        public uint ScanLineOrdering;
        public int TargetAvailable;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathInfo
    {
        public DisplayConfigPathSourceInfo SourceInfo;
        public DisplayConfigPathTargetInfo TargetInfo;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayConfigSourceDeviceName
    {
        public DisplayConfigDeviceInfoHeader Header;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string ViewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigGetAdvancedColorInfo
    {
        public DisplayConfigDeviceInfoHeader Header;
        public uint Flags;
        public uint ColorEncoding;
        public uint BitsPerColorChannel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigGetAdvancedColorInfo2
    {
        public DisplayConfigDeviceInfoHeader Header;
        public uint Flags;
        public uint ColorEncoding;
        public uint BitsPerColorChannel;
        public uint ActiveColorMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigSetHdrState
    {
        public DisplayConfigDeviceInfoHeader Header;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayBrightness
    {
        public byte DisplayPolicy;
        public byte AcBrightness;
        public byte DcBrightness;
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

    // ── P/Invoke ─────────────────────────────────────────────────────────

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevicesW(
        string? lpDevice, uint iDevNum, ref DisplayDevice lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettingsExW(
        string? lpszDeviceName, uint iModeNum, ref DevMode lpDevMode, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(
        string? lpszDeviceName, ref DevMode lpDevMode, IntPtr hwnd,
        uint dwflags, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(
        uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] DisplayConfigPathInfo[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] DisplayConfigModeInfo[] modeInfoArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(
        ref DisplayConfigSourceDeviceName requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(
        ref DisplayConfigGetAdvancedColorInfo requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(
        ref DisplayConfigGetAdvancedColorInfo2 requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigSetDeviceInfo(
        ref DisplayConfigSetHdrState setPacket);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        IntPtr device,
        uint ioControlCode,
        IntPtr inBuffer,
        uint inBufferSize,
        out DisplayBrightness outBuffer,
        uint outBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        IntPtr device,
        uint ioControlCode,
        ref DisplayBrightness inBuffer,
        uint inBufferSize,
        IntPtr outBuffer,
        uint outBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}

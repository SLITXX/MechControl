using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Threading.Tasks;
using MechControl.Controls;
using MechControl.Motion;
using MechControl.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MechControl.Pages;

/// <summary>
/// 显卡模式页：读写 UEFI 固件变量，切换后需重启。
/// 三张卡的 hover / pressed / 选中反馈全部由 ModeCard 自带实现。
/// </summary>
public sealed partial class GpuModePage : UserControl
{
    private readonly DispatcherQueue _queue;
    private readonly GpuModeService _gpuMode = new();
    private ProfileStore? _profiles;

    private GpuMode? _pendingMode;  // 固件变量里当前的值（已写入、等待重启）
    private GpuMode? _runningMode;  // 本次开机实际生效的模式
    private bool _busy;
    private bool _attached;
    private bool _stackedLayout;
    private DeviceSnapshot? _devices;
    private bool _devicesLoading;
    private readonly Dictionary<ModeCard, Spring.Handle> _widthSprings = new();

    /// <summary>WMI 读到的显卡型号与驱动版本；Error 非空表示查询失败。</summary>
    private sealed record DeviceSnapshot(
        string? IntelName,
        string? NvidiaName,
        string? NvidiaDriver,
        string? Error);

    private ModeCard[] Cards => new[] { CardHybrid, CardDiscrete, CardIntegrated };

    public GpuModePage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        Loaded += OnLoaded;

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

    /// <summary>与其他页面保持统一挂载签名；显卡模式本身不依赖 EC。</summary>
    public void Attach(EcService ec)
    {
        _ = ec;
        _attached = true;
        Refresh();
        LoadGpuDevices();
    }

    /// <summary>强调色切换后重刷链路图的程序化画刷。</summary>
    public void ApplyThemeColors() => RoutingDiagram.RefreshThemeColors();

    /// <summary>MainWindow 创建配置槽后回填，用于把显卡模式写回活动槽。</summary>
    public void AttachProfiles(ProfileStore profiles) => _profiles = profiles;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_attached)
        {
            Refresh();
        }

        LoadGpuDevices();
    }

    private void Refresh()
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        StatusLine.Clear(StatusText);

        _ = Task.Run(() =>
        {
            bool ok;
            string error;
            GpuMode? mode;

            try
            {
                ok = _gpuMode.Refresh(out error);
                mode = _gpuMode.Mode;
            }
            catch (Exception ex)
            {
                ok = false;
                error = ex.Message;
                mode = null;
            }

            _queue.TryEnqueue(() =>
            {
                _busy = false;

                if (ok && mode is GpuMode read)
                {
                    _pendingMode = read;
                    _runningMode ??= read;
                    SetCardsEnabled(true);
                    ApplyState();
                    StatusLine.Clear(StatusText);
                    return;
                }

                _pendingMode = null;
                _runningMode = null;
                SetCardsEnabled(false);
                ApplyState();
                StatusLine.Error(StatusText, string.IsNullOrEmpty(error)
                    ? "无法读取显卡模式变量"
                    : $"无法读取显卡模式变量：{error}");
            });
        });
    }

    private async void Card_Click(object? sender, EventArgs e)
    {
        if (_busy || !_gpuMode.CanWrite || XamlRoot is null ||
            sender is not ModeCard card ||
            card.Tag is not string tag ||
            !Enum.TryParse(tag, out GpuMode target) ||
            target == _pendingMode)
        {
            return;
        }

        _busy = true;
        GpuMode previous = _pendingMode ?? target;
        bool wrote = false;

        try
        {
            if (!await M3Dialog.ShowAsync(
                    $"切换到「{GpuModeService.ToDisplayName(target)}」？",
                    "切换后需要重启，且切换过程中不要断电。确认切换？",
                    "确认切换", "取消"))
            {
                _busy = false;
                return;
            }

            // 乐观选中；写入失败回滚到写入前的模式。
            _pendingMode = target;
            ApplyState();
            StatusLine.Clear(StatusText);

            (bool ok, string log) = await Task.Run(() =>
            {
                bool result = _gpuMode.SetMode(target, out string message);
                return (result, message);
            });

            _busy = false;

            if (!ok)
            {
                _pendingMode = previous;
                ApplyState();
                StatusLine.Error(StatusText, $"写入失败：{log}");
                return;
            }

            wrote = true;
            _profiles?.UpdateActive(slot => slot.GpuMode = (int)target);
            ApplyState();
            StatusLine.Clear(StatusText);
            await ShowRestartDialogAsync();
        }
        catch (Exception ex)
        {
            _busy = false;

            if (!wrote)
            {
                _pendingMode = previous;
                ApplyState();
            }

            StatusLine.Error(StatusText, $"操作失败：{ex.Message}");
        }
    }

    /// <summary>写入成功后询问是否立即重启。</summary>
    private async Task ShowRestartDialogAsync()
    {
        if (XamlRoot is null)
        {
            return;
        }

        if (!await M3Dialog.ShowAsync(
                "已写入",
                "显卡模式已写入，重启后生效。重启过程中请勿断电。",
                "立即重启", "稍后"))
        {
            return;
        }

        try
        {
            Process.Start("shutdown", "/r /t 0");
            StatusLine.Clear(StatusText);
        }
        catch (Exception ex)
        {
            StatusLine.Error(StatusText, $"无法启动重启命令：{ex.Message}");
        }
    }

    /// <summary>读取失败时三张卡全部置灰并禁止点击。</summary>
    private void SetCardsEnabled(bool enabled)
    {
        ModeCard[] cards = { CardHybrid, CardDiscrete, CardIntegrated };
        foreach (ModeCard card in cards)
        {
            card.IsEnabled = enabled;
            card.Opacity = enabled ? 1.0 : 0.38;
        }
    }

    private void ApplyState()
    {
        CardHybrid.IsSelected = _pendingMode == GpuMode.Hybrid;
        CardDiscrete.IsSelected = _pendingMode == GpuMode.Discrete;
        CardIntegrated.IsSelected = _pendingMode == GpuMode.Integrated;

        CardHybrid.BadgeLabel = BadgeFor(GpuMode.Hybrid);
        CardDiscrete.BadgeLabel = BadgeFor(GpuMode.Discrete);
        CardIntegrated.BadgeLabel = BadgeFor(GpuMode.Integrated);

        // 链路图跟随固件里当前写入的模式；读取失败时为 null，整条链路灰掉。
        RoutingDiagram.SetMode(_pendingMode);

        bool hasPending = _pendingMode is GpuMode pending &&
                          _runningMode is GpuMode running &&
                          pending != running;

        FirmwareModeValue.Text = _pendingMode is GpuMode firmware
            ? GpuModeService.ToDisplayName(firmware)
            : "--";
        PendingModeValue.Text = hasPending && _pendingMode is GpuMode waiting
            ? GpuModeService.ToDisplayName(waiting)
            : "无";
        RestartNowButton.Visibility = hasPending ? Visibility.Visible : Visibility.Collapsed;

        AnimateWeights(null);
    }

    /// <summary>「立即重启」沿用写入成功后的同一套确认与重启逻辑。</summary>
    private async void RestartNow_Click(object sender, RoutedEventArgs e) =>
        await ShowRestartDialogAsync();

    /// <summary>窗口变窄时把右栏整体挪到左栏下方，不要求精细断点。</summary>
    private void BodyGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool stacked = e.NewSize.Width < 900;
        if (stacked == _stackedLayout)
        {
            return;
        }

        _stackedLayout = stacked;

        if (stacked)
        {
            BodyGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            BodyGrid.ColumnDefinitions[1].Width = new GridLength(0);
            BodyGrid.ColumnSpacing = 0;
            Grid.SetColumn(RightColumn, 0);
            Grid.SetRow(RightColumn, 1);
            return;
        }

        BodyGrid.ColumnDefinitions[0].Width = new GridLength(2, GridUnitType.Star);
        BodyGrid.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
        BodyGrid.ColumnSpacing = 12;
        Grid.SetColumn(RightColumn, 1);
        Grid.SetRow(RightColumn, 0);
    }

    private void LoadGpuDevices()
    {
        if (_devices is not null || _devicesLoading)
        {
            return;
        }

        _devicesLoading = true;

        _ = Task.Run(() =>
        {
            DeviceSnapshot snapshot;

            try
            {
                snapshot = QueryGpuDevices();
            }
            catch (Exception ex)
            {
                snapshot = new DeviceSnapshot(null, null, null, ex.Message);
            }

            _queue.TryEnqueue(() =>
            {
                _devicesLoading = false;
                _devices = snapshot;
                ApplyDeviceSnapshot(snapshot);
            });
        });
    }

    /// <summary>WMI 查询显卡型号与 NVIDIA 驱动版本；不依赖 EC 服务。</summary>
    private static DeviceSnapshot QueryGpuDevices()
    {
        string? intelName = null;
        string? nvidiaName = null;
        string? nvidiaDriver = null;

        using var searcher = new ManagementObjectSearcher(
            "SELECT Name, DriverVersion, PNPDeviceID FROM Win32_VideoController");
        using ManagementObjectCollection results = searcher.Get();

        foreach (ManagementBaseObject item in results)
        {
            string name = (item["Name"]?.ToString() ?? string.Empty).Trim();
            string pnpId = (item["PNPDeviceID"]?.ToString() ?? string.Empty).Trim();
            string driver = (item["DriverVersion"]?.ToString() ?? string.Empty).Trim();

            bool isIntel = pnpId.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase) ||
                           name.Contains("Intel", StringComparison.OrdinalIgnoreCase);
            bool isNvidia = pnpId.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);

            if (isIntel && intelName is null)
            {
                intelName = name;
            }
            else if (isNvidia)
            {
                nvidiaName ??= name;

                if (nvidiaDriver is null && driver.Length > 0)
                {
                    nvidiaDriver = driver;
                }
            }
        }

        return new DeviceSnapshot(intelName, nvidiaName, nvidiaDriver, null);
    }

    private void ApplyDeviceSnapshot(DeviceSnapshot snapshot)
    {
        bool failed = snapshot.Error is not null;

        IntelGpuValue.Text = snapshot.IntelName ?? (failed ? "读取失败" : "未检测到");
        NvidiaGpuValue.Text = snapshot.NvidiaName ?? (failed ? "读取失败" : "未检测到");
        NvidiaDriverValue.Text = snapshot.NvidiaDriver ??
                                 (snapshot.NvidiaName is null ? "—" : "未知");
    }

    /// <summary>
    /// 同一张卡只显示一个角标：已生效 CURRENT，已写入待重启 AFTER RESTART。
    /// 写入后旧模式仍在本会话中运行，因此旧卡继续显示 CURRENT。
    /// </summary>
    private string BadgeFor(GpuMode mode)
    {
        if (_pendingMode == mode && _runningMode == mode)
        {
            return "CURRENT";
        }

        if (_pendingMode == mode)
        {
            return "AFTER RESTART";
        }

        if (_runningMode == mode)
        {
            return "CURRENT";
        }

        return string.Empty;
    }
}

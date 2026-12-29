using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MechControl.Controls;
using MechControl.Motion;
using MechControl.Services;
using MechControl.Theme;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MechControl.Pages;

/// <summary>
/// 驱动页：本机异常设备体检、Windows Update 驱动更新、已安装驱动清单。
/// SetupAPI / WMI / WUA 全部放在后台线程，UI 更新统一回 DispatcherQueue；
/// 安装完成后只提示重启，不自动重启系统。
/// </summary>
public sealed partial class DriverPage : UserControl
{
    private const int MaxInstalledGroups = 6;
    private const int MaxDriversPerGroup = 6;

    private readonly DriverUpdateService _updateService = new();
    private readonly HashSet<int> _selected = new();

    private DriverAuditResult? _audit;
    private DriverUpdateScanResult? _scan;
    private bool _started;
    private bool _scanBusy;
    private bool _operationBusy;
    private WaveProgress? _wave;

    public DriverPage()
    {
        InitializeComponent();

        PressFeedback.Attach(RecheckButton, 1.04, 0.96);
        PressFeedback.Attach(InstallButton, 1.04, 0.96);

        Loaded += (_, _) => BeginScan();
        ActualThemeChanged += (_, _) => Rerender();
    }

    /// <summary>
    /// 与其它页面保持一致的接线方式。驱动页本身不读写 EC，
    /// 首次 Attach 时触发一次体检。
    /// </summary>
    public void Attach(EcService ec)
    {
        _ = ec;
        if (IsLoaded)
        {
            BeginScan();
        }
    }

    /// <summary>主题色运行时切换后重建代码生成的列表配色。</summary>
    public void ApplyThemeColors() => Rerender();

    private void BeginScan()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        _ = RefreshAllAsync();
    }

    private void Recheck_Click(object sender, RoutedEventArgs e)
    {
        _ = RefreshAllAsync();
    }

    // ── 检查 ──

    private async Task RefreshAllAsync()
    {
        if (_scanBusy || _operationBusy)
        {
            return;
        }

        _scanBusy = true;
        _selected.Clear();
        RecheckButton.IsEnabled = false;
        InstallButton.IsEnabled = false;

        ProblemList.Children.Clear();
        ProblemEmpty.Text = "正在检查异常设备…";
        ProblemEmpty.Visibility = Visibility.Visible;
        ProblemError.Visibility = Visibility.Collapsed;

        UpdateList.Children.Clear();
        UpdateEmpty.Text = "正在检查 Windows Update…";
        UpdateEmpty.Visibility = Visibility.Visible;
        UpdateError.Visibility = Visibility.Collapsed;
        OperationText.Text = "正在检查可用驱动更新…";

        ProblemCount.Text = "--";
        UpdateCount.Text = "--";
        StatusLine.Clear(StatusText);

        try
        {
            // 两项检查并行：SetupAPI/WMI 通常很快，WUA 在线搜索可能较慢。
            Task<DriverAuditResult> auditTask = Task.Run(DriverAuditService.Read);
            Task<DriverUpdateScanResult> scanTask = Task.Run(_updateService.Search);

            DriverAuditResult audit = await auditTask;
            ApplyAudit(audit);

            DriverUpdateScanResult scan = await scanTask;
            ApplyScan(scan);
        }
        catch (Exception ex)
        {
            StatusLine.Error(StatusText, $"驱动检查失败 · {ex.GetType().Name}");
        }
        finally
        {
            _scanBusy = false;
            RecheckButton.IsEnabled = !_operationBusy;
            InstallButton.IsEnabled = !_operationBusy && _selected.Count > 0;
            if (!_operationBusy)
            {
                OperationText.Text = _selected.Count > 0
                    ? $"已选择 {_selected.Count} 项驱动更新"
                    : "选择需要安装的更新后开始";
            }
        }
    }

    private void ApplyAudit(DriverAuditResult audit)
    {
        _audit = audit;
        ProblemCount.Text = audit.ProblemDevices.Count.ToString("0");
        RenderProblems();
        RenderInstalled();

        if (string.IsNullOrWhiteSpace(audit.Error))
        {
            ProblemError.Visibility = Visibility.Collapsed;
        }
        else
        {
            ProblemError.Text = $"设备检查不完整 · {audit.Error}";
            ProblemError.Visibility = Visibility.Visible;
        }

        StatusLine.Clear(StatusText);
    }

    private void ApplyScan(DriverUpdateScanResult scan)
    {
        _scan = scan;
        _selected.Clear();

        UpdateCount.Text = scan.Error is null ? scan.Updates.Count.ToString("0") : "--";
        LastCheckText.Text = scan.CheckedAt.ToString("MM-dd HH:mm");

        RenderUpdates();
        UpdateStatusSummary();
    }

    private void UpdateStatusSummary()
    {
        if (_audit is null || _scan is null)
        {
            return;
        }

        // 异常设备数、更新数已分别显示在各卡片里，底部不再重复汇总。
        StatusLine.Clear(StatusText);
    }

    // ── 异常设备 ──

    private void RenderProblems()
    {
        ProblemList.Children.Clear();
        if (_audit is null)
        {
            return;
        }

        IReadOnlyList<ProblemDevice> problems = _audit.ProblemDevices;
        ProblemEmpty.Text = "没有发现缺失或异常设备";
        ProblemEmpty.Visibility = problems.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        bool first = true;
        foreach (ProblemDevice device in problems)
        {
            if (!first)
            {
                ProblemList.Children.Add(CreateSeparator());
            }

            first = false;
            ProblemList.Children.Add(CreateProblemRow(device));
        }
    }

    private UIElement CreateProblemRow(ProblemDevice device)
    {
        var grid = new Grid
        {
            ColumnSpacing = 12,
            Padding = new Thickness(0, 8, 0, 8)
        };
        grid.ColumnDefinitions.Add(
            new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(
            new ColumnDefinition { Width = GridLength.Auto });

        var text = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center
        };
        text.Children.Add(new TextBlock
        {
            Text = device.DeviceName,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        text.Children.Add(new TextBlock
        {
            Text = device.ClassName,
            FontSize = 11,
            Opacity = 0.45
        });
        grid.Children.Add(text);

        Scheme scheme = CurrentScheme();
        var badge = new Border
        {
            Background = new SolidColorBrush(scheme.ErrorContainer.ToColor()),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 4, 10, 4),
            MaxWidth = 300,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = device.StatusText,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Right,
                Foreground = new SolidColorBrush(scheme.OnErrorContainer.ToColor())
            }
        };

        Grid.SetColumn(badge, 1);
        grid.Children.Add(badge);
        return grid;
    }

    // ── 可用更新 ──

    private void RenderUpdates()
    {
        UpdateList.Children.Clear();
        if (_scan is null)
        {
            return;
        }

        IReadOnlyList<DriverUpdateInfo> updates = _scan.Updates;

        UpdateEmpty.Text = _scan.Error is null
            ? "没有可用的驱动更新"
            : "Windows Update 未返回可用的驱动更新";
        UpdateEmpty.Visibility = updates.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (_scan.Error is null)
        {
            UpdateError.Visibility = Visibility.Collapsed;
        }
        else
        {
            UpdateError.Text = _scan.Error;
            UpdateError.Visibility = Visibility.Visible;
        }

        bool first = true;
        foreach (DriverUpdateInfo update in updates)
        {
            if (!first)
            {
                UpdateList.Children.Add(CreateSeparator());
            }

            first = false;
            UpdateList.Children.Add(CreateUpdateRow(update));
        }

        InstallButton.IsEnabled = !_operationBusy && !_scanBusy && _selected.Count > 0;
        if (!_operationBusy && _selected.Count == 0)
        {
            OperationText.Text = "选择需要安装的更新后开始";
        }
    }

    private UIElement CreateUpdateRow(DriverUpdateInfo update)
    {
        Scheme scheme = CurrentScheme();
        Windows.UI.Color hoverColor = Color.FromArgb(0, 0, 0, 0);
        Windows.UI.Color activeColor = Color.FromArgb(20,
            scheme.OnSurface.R, scheme.OnSurface.G, scheme.OnSurface.B);
        var hoverBrush = new SolidColorBrush(hoverColor);

        var row = new Border
        {
            Background = hoverBrush,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(8, 6, 8, 6)
        };
        row.PointerEntered += (_, _) => hoverBrush.Color = activeColor;
        row.PointerExited += (_, _) => hoverBrush.Color = Color.FromArgb(0, 0, 0, 0);

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(
            new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(
            new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(
            new ColumnDefinition { Width = GridLength.Auto });

        var check = new CheckBox
        {
            Tag = update.Index,
            IsChecked = _selected.Contains(update.Index),
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        check.Checked += UpdateCheck_Changed;
        check.Unchecked += UpdateCheck_Changed;
        grid.Children.Add(check);

        var text = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center
        };
        text.Children.Add(new TextBlock
        {
            Text = update.Title,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        text.Children.Add(new TextBlock
        {
            Text = BuildUpdateMeta(update),
            FontSize = 12,
            Opacity = 0.55,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var size = new TextBlock
        {
            Text = FormatSize(update.SizeBytes),
            FontSize = 12,
            Opacity = 0.45,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        Grid.SetColumn(size, 2);
        grid.Children.Add(size);

        row.Child = grid;
        return row;
    }

    private static string BuildUpdateMeta(DriverUpdateInfo update)
    {
        var parts = new List<string>(4);

        if (update.Manufacturer.Length > 0)
        {
            parts.Add(update.Manufacturer);
        }

        if (update.DriverDate is DateTime date)
        {
            parts.Add(date.ToString("yyyy-MM-dd"));
        }

        if (update.KbArticle.Length > 0)
        {
            parts.Add(update.KbArticle);
        }

        if (update.IsDownloaded)
        {
            parts.Add("已下载");
        }

        return parts.Count > 0
            ? string.Join(" · ", parts)
            : "Windows Update 驱动";
    }

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0)
        {
            return string.Empty;
        }

        double megabytes = bytes / 1024.0 / 1024.0;
        return megabytes >= 1
            ? $"{megabytes:0.0} MB"
            : $"{bytes / 1024.0:0} KB";
    }

    private void UpdateCheck_Changed(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox check || check.Tag is not int index)
        {
            return;
        }

        if (check.IsChecked == true)
        {
            _selected.Add(index);
        }
        else
        {
            _selected.Remove(index);
        }

        InstallButton.IsEnabled = !_operationBusy && !_scanBusy && _selected.Count > 0;

        if (!_operationBusy)
        {
            OperationText.Text = _selected.Count > 0
                ? $"已选择 {_selected.Count} 项驱动更新"
                : "选择需要安装的更新后开始";
        }
    }

    // ── 已安装驱动 ──

    private void RenderInstalled()
    {
        InstalledList.Children.Clear();
        if (_audit is null)
        {
            return;
        }

        IReadOnlyList<InstalledDriver> drivers = _audit.InstalledDrivers;
        InstalledCountText.Text = drivers.Count > 0 ? $"{drivers.Count} 项" : "--";
        InstalledEmpty.Text = "未能读取已安装驱动列表";
        InstalledEmpty.Visibility = drivers.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        IEnumerable<IGrouping<string, InstalledDriver>> groups = drivers
            .GroupBy(driver => string.IsNullOrWhiteSpace(driver.DeviceClass)
                ? "其他"
                : driver.DeviceClass)
            .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
            .Take(MaxInstalledGroups);

        foreach (IGrouping<string, InstalledDriver> group in groups)
        {
            var block = new StackPanel { Spacing = 6 };
            block.Children.Add(new TextBlock
            {
                Text = $"{group.Key} · {group.Count()}",
                FontSize = 11,
                Opacity = 0.45
            });

            foreach (InstalledDriver driver in group.Take(MaxDriversPerGroup))
            {
                block.Children.Add(CreateInstalledRow(driver));
            }

            InstalledList.Children.Add(block);
        }
    }

    private static UIElement CreateInstalledRow(InstalledDriver driver)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(
            new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(
            new ColumnDefinition { Width = new GridLength(130) });
        grid.ColumnDefinitions.Add(
            new ColumnDefinition { Width = new GridLength(92) });

        var name = new TextBlock
        {
            Text = driver.DeviceName,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        grid.Children.Add(name);

        var version = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(driver.DriverVersion) ? "--" : driver.DriverVersion,
            FontSize = 12,
            Opacity = 0.55,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(version, 1);
        grid.Children.Add(version);

        var date = new TextBlock
        {
            Text = driver.DriverDate is DateTime value
                ? value.ToString("yyyy-MM-dd")
                : "--",
            FontSize = 11,
            Opacity = 0.45,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(date, 2);
        grid.Children.Add(date);

        return grid;
    }

    // ── 下载并安装 ──

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_operationBusy || _scanBusy)
        {
            return;
        }

        if (_scan is null || _selected.Count == 0)
        {
            OperationText.Text = "请先选择要安装的驱动更新";
            return;
        }

        List<int> selected = _selected.OrderBy(index => index).ToList();
        _operationBusy = true;
        RecheckButton.IsEnabled = false;
        InstallButton.IsEnabled = false;
        ShowWave();

        var downloadProgress = new Progress<DriverProgress>(
            progress => UpdateWave(0.0, 0.5, progress));
        var installProgress = new Progress<DriverProgress>(
            progress => UpdateWave(0.5, 0.5, progress));

        bool installedAny = false;

        try
        {
            OperationText.Text = "正在下载驱动更新…";
            DriverOperationResult download = await Task.Run(
                () => _updateService.Download(selected, downloadProgress));

            List<int> installable = download.Items
                .Where(item => item.Success)
                .Select(item => item.Index)
                .ToList();

            if (installable.Count == 0)
            {
                OperationText.Text = download.Message;
                StatusLine.Error(StatusText, download.Message);
                return;
            }

            DriverOperationResult install = await Task.Run(
                () => _updateService.Install(installable, installProgress));

            installedAny = install.Items.Any(item => item.Success);
            if (_wave is not null)
            {
                _wave.Value = 1.0;
            }

            OperationText.Text = install.Message;
            StatusLine.Clear(StatusText);
            _selected.Clear();
        }
        catch (Exception ex)
        {
            OperationText.Text = "驱动更新操作失败";
            StatusLine.Error(StatusText, $"驱动更新操作失败 · {ex.GetType().Name}");
        }
        finally
        {
            _operationBusy = false;
            HideWave();
            RecheckButton.IsEnabled = !_scanBusy;
            InstallButton.IsEnabled = !_scanBusy && _selected.Count > 0;
        }

        if (installedAny)
        {
            // 重新体检并刷新可用更新；WUA 会返回安装后的新状态。
            await RefreshAllAsync();
        }
    }

    private void UpdateWave(double offset, double span, DriverProgress progress)
    {
        if (_wave is not null)
        {
            _wave.Value = offset + Math.Clamp(progress.Fraction, 0.0, 1.0) * span;
        }

        OperationText.Text = progress.Stage;
    }

    private static string BuildInstallSummary(
        DriverOperationResult download, DriverOperationResult install)
    {
        int installed = install.Items.Count(item => item.Success);
        int failedDownload = download.Items.Count(item => !item.Success);

        string summary = $"驱动更新完成 · 安装成功 {installed}/{install.Items.Count}";
        if (failedDownload > 0)
        {
            summary += $" · 下载失败 {failedDownload}";
        }

        if (install.RebootRequired)
        {
            summary += " · 需要重启后生效（本页不会自动重启）";
        }

        return summary;
    }

    private void ShowWave()
    {
        Scheme scheme = CurrentScheme();
        var wave = new WaveProgress
        {
            Height = 12,
            Value = 0,
            TrackColor = scheme.SecondaryContainer.ToColor(),
            ActiveColor = scheme.Primary.ToColor()
        };

        OperationProgressHost.Children.Clear();
        OperationProgressHost.Children.Add(wave);
        OperationProgressHost.Visibility = Visibility.Visible;
        _wave = wave;
    }

    private void HideWave()
    {
        _wave = null;
        OperationProgressHost.Children.Clear();
        OperationProgressHost.Visibility = Visibility.Collapsed;
    }

    // ── 主题与通用 ──

    private void Rerender()
    {
        if (_audit is not null)
        {
            RenderProblems();
            RenderInstalled();
        }

        if (_scan is not null)
        {
            RenderUpdates();
        }

        if (_wave is not null)
        {
            Scheme scheme = CurrentScheme();
            _wave.TrackColor = scheme.SecondaryContainer.ToColor();
            _wave.ActiveColor = scheme.Primary.ToColor();
        }
    }

    private Scheme CurrentScheme() =>
        MaterialColor.Current(ActualTheme == ElementTheme.Dark);

    private UIElement CreateSeparator()
    {
        Scheme scheme = CurrentScheme();
        return new Border
        {
            Height = 1,
            Background = new SolidColorBrush(scheme.OutlineVariant.ToColor()),
            Opacity = 0.4,
            Margin = new Thickness(0, 2, 0, 2)
        };
    }
}

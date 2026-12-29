using System;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MechControl.Controls;
using MechControl.Motion;
using MechControl.Services;
using MechControl.Theme;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;

namespace MechControl.Pages;

public sealed partial class DashboardPage : UserControl
{
    private readonly DispatcherQueue _queue;
    private readonly SolidColorBrush _cpuTempBrush = new();
    private readonly SolidColorBrush _gpuTempBrush = new();
    private readonly SolidColorBrush _refreshBrush = new();
    private readonly SolidColorBrush _refreshForegroundBrush = new();
    private readonly RotatingFan _fanRotation;
    private readonly ScaleTransform _refreshPressScale = new();
    private Spring.Handle? _refreshWeightHandle;
    private Spring.Handle? _refreshYHandle;
    private DispatcherTimer? _refreshPressTimer;
    private double _refreshWeight;
    private double _headerActionsRestWidth;
    private bool _refreshPressing;
    private bool _headerActionsReady;
    private EcService? _ec;
    private SensorService? _sensors;
    private DispatcherTimer? _timer;
    private Storyboard? _cpuGlow;
    private Storyboard? _gpuGlow;
    private bool _refreshing;
    private bool _sensorOffline;
    private Spring.Handle? _refreshWidthHandle;
    private Spring.Handle? _refreshRadiusHandle;
    private bool _refreshAnimating;
    private bool _refreshFinishing;
    private bool _refreshCompleted;
    private bool _refreshRenderingHooked;
    private long _refreshAnimStart;
    private long _refreshFinishStart;
    private long _refreshLastTick;
    private double _refreshMorphPos;
    private double _refreshMorphVel;
    private double _refreshMorphTarget = 1;
    private int _refreshPrevCycle;
    private DateTime _refreshStartedUtc;
    private int _sensorFailureCount;
    private DateTime _lastAutoRetryUtc;
    private int _sensorGeneration;
    private DateTime _lastDriveReadUtc;
    private DateTime _lastSlowLogUtc;
    private int? _lastFan1;
    private int? _lastFan2;
    private int? _lastMode;
    private bool? _lastPlugged;
    private (double CUsed, double CTotal, double DUsed, double DTotal) _drives;

    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasCpuSample;
    private float _fastCpuLoad;
    private float _fastMemLoad;
    private double _fastMemUsedGb;
    private double _fastMemTotalGb;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileTime
    {
        public uint Low;
        public uint High;

        public ulong ToUlong() => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out NativeFileTime idle, out NativeFileTime kernel,
        out NativeFileTime user);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    public DashboardPage()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        _fanRotation = new RotatingFan(FanIcon, 0.02);
        // 刷新/重试按钮的底色和前景用程序化画刷，才能随离线态插值换色。
        SensorRefreshButton.Background = _refreshBrush;
        RefreshIcon.Foreground = _refreshForegroundBrush;
        SensorStatusText.Foreground = _refreshForegroundBrush;

        // 刷新按钮自己接管按压：真实宽度 +10 把左右两侧挤开，纵向 0.94、圆角 15→8。
        PressFeedback.Suppress(SensorRefreshButton);
        _refreshPressScale.ScaleX = 1;
        _refreshPressScale.ScaleY = 1;
        SensorRefreshButton.RenderTransform = _refreshPressScale;
        SensorRefreshButton.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        SensorRefreshButton.AddHandler(UIElement.PointerPressedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => RefreshPressStarted()), true);
        SensorRefreshButton.AddHandler(UIElement.PointerReleasedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => RefreshPressEnded()), true);
        SensorRefreshButton.AddHandler(UIElement.PointerCanceledEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => RefreshPressEnded()), true);
        SensorRefreshButton.AddHandler(UIElement.PointerCaptureLostEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => RefreshPressEnded()), true);

        DashboardHeader.SizeChanged += (_, _) => UpdateHeaderActionsPosition();
        HeaderActions.SizeChanged += (_, _) => UpdateHeaderActionsPosition();
        DashboardHeader.LayoutUpdated += HeaderLayoutUpdated;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>用户点“重试”时由主窗口重新创建传感器。</summary>
    public event EventHandler? RetrySensorsRequested;

    public void Attach(EcService ec, SensorService? sensors)
    {
        _ec = ec;
        _sensors = sensors;
        _sensorGeneration++;
        ApplyColors();

        // 先用预热缓存立即出数，再发起实时读取。
        ShowCachedSnapshot();

        if (sensors is not null && Visibility == Visibility.Visible && _timer is not null)
        {
            Refresh();
        }
    }

    private void ShowCachedSnapshot()
    {
        if (_sensors?.LastSnapshot is SensorSnapshot cached && _timer is not null)
        {
            Apply(_lastFan1, _lastFan2, _lastMode, _lastPlugged, cached, fromCache: true);
        }
    }

    private const double RefreshCompactWidth = 32;
    private const double RefreshOfflineWidth = 168;

    private void SensorRefresh_Click(object sender, RoutedEventArgs e)
    {
        // MyFinder 同款：点击瞬间横向撑开、纵向压扁，再回弹。
        SqueezeRefreshButton();

        if (_sensorOffline)
        {
            RetrySensorsRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        StartRefreshAnimation();
        Refresh();
    }

    private void SqueezeRefreshButton()
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(SensorRefreshButton);
            var size = SensorRefreshButton.ActualSize;
            visual.CenterPoint = new Vector3(size.X / 2f, size.Y / 2f, 0f);
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(
                new Vector2(0.2f, 0f), new Vector2(0f, 1f));
            var squeeze = compositor.CreateVector3KeyFrameAnimation();
            squeeze.InsertKeyFrame(0f, new Vector3(1f, 1f, 1f));
            squeeze.InsertKeyFrame(0.35f, new Vector3(1.2f, 0.9f, 1f), ease);
            squeeze.InsertKeyFrame(1f, new Vector3(1f, 1f, 1f), ease);
            squeeze.Duration = TimeSpan.FromMilliseconds(180);
            visual.StopAnimation("Scale");
            visual.StartAnimation("Scale", squeeze);
        }
        catch
        {
        }
    }

    private void AnimateRefreshRadius(double target, double zeta, double stiffness)
    {
        _refreshRadiusHandle?.Cancel();
        _refreshRadiusHandle = Spring.Start(SensorRefreshButton.CornerRadius.TopLeft, target, zeta, stiffness,
            v => SensorRefreshButton.CornerRadius = new CornerRadius(v));
    }

    private void RefreshPressStarted()
    {
        // MyFinder：按下时宽度 +10，真实布局把左右两侧挤开；纵向压到 0.94，圆角 15→8。
        AnimateRefreshRadius(8, 1.0, 800);
        AnimateRefreshYScale(0.94, 0.7, 800);
        BeginRefreshWidthPress();
    }

    private void RefreshPressEnded()
    {
        AnimateRefreshRadius(15, 0.8, 380);
        AnimateRefreshYScale(1.0, 0.55, 380);
    }

    private void BeginRefreshWidthPress()
    {
        if (_sensorOffline)
        {
            return;
        }

        _refreshPressing = true;
        _refreshPressTimer?.Stop();
        _refreshPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _refreshPressTimer.Tick += (_, _) =>
        {
            _refreshPressTimer?.Stop();
            _refreshPressTimer = null;
            AnimateRefreshWeight(0.0);
        };
        _refreshPressTimer.Start();
        AnimateRefreshWeight(1.0);
    }

    private void AnimateRefreshWeight(double target)
    {
        _refreshWeightHandle?.Cancel();
        // 和 MyFinder 一致：左边固定，宽度 +10，右侧胶囊被真实推开 +10。
        // k1400 保证 220ms 保持期内能长满 +10；k600 只能到 0.6，挤压不明显。
        _refreshWeightHandle = Spring.Start(_refreshWeight, target, 1.0, 1400, p =>
        {
            _refreshWeight = p;
            double t = Math.Clamp(p, 0, 1);
            SensorRefreshButton.Width = RefreshCompactWidth + 10 * t;
        }, () =>
        {
            if (target < 0.5)
            {
                _refreshWeight = 0;
                _refreshPressing = false;
                SensorRefreshButton.Width = RefreshCompactWidth;
                UpdateHeaderActionsPosition(force: true);
            }
        });
    }

    private void AnimateRefreshYScale(double target, double zeta, double stiffness)
    {
        _refreshYHandle?.Cancel();
        _refreshYHandle = Spring.Start(_refreshPressScale.ScaleY, target, zeta, stiffness,
            v => _refreshPressScale.ScaleY = v);
    }

    private void HeaderLayoutUpdated(object? sender, object e)
    {
        if (DashboardHeader.ActualWidth > 1 && HeaderActions.ActualWidth > 1)
        {
            UpdateHeaderActionsPosition(force: true);
            DashboardHeader.LayoutUpdated -= HeaderLayoutUpdated;
        }
    }

    private void UpdateHeaderActionsPosition(bool force = false)
    {
        double headerWidth = DashboardHeader.ActualWidth;
        if (headerWidth <= 1)
        {
            return;
        }

        if (!_refreshPressing || force)
        {
            double width = HeaderActions.ActualWidth;
            if (width > 1)
            {
                _headerActionsRestWidth = width;
            }
        }

        if (_headerActionsRestWidth <= 1)
        {
            return;
        }

        // 左侧锚定，右边缘留 16 DIP 余量给按下的 +10 外扩，避免右侧胶囊被窗口裁切。
        double left = Math.Max(0, headerWidth - _headerActionsRestWidth - 16);
        HeaderActions.Margin = new Thickness(left, 0, 0, 0);
        HeaderActions.Opacity = 1;
        _headerActionsReady = true;
    }

    private const double RefreshLoaderSize = 20;
    private const double RefreshShapeSeconds = 0.650;
    private const double RefreshMinMs = 450;
    private const double RefreshTimeoutMs = 6000;

    /// <summary>
    /// 点击刷新后，图标换成 M3E 7 形状 loader：每 650ms 换形、
    /// SpringForce stiffness 200 / damping 0.6，并持续旋转。
    /// </summary>
    private void StartRefreshAnimation()
    {
        if (_refreshAnimating)
        {
            return;
        }

        _refreshAnimating = true;
        _refreshFinishing = false;
        _refreshCompleted = false;
        _refreshAnimStart = Environment.TickCount64;
        _refreshLastTick = _refreshAnimStart;
        _refreshMorphPos = 0;
        _refreshMorphVel = 0;
        _refreshMorphTarget = 1;
        _refreshPrevCycle = 0;

        RefreshIcon.Visibility = Visibility.Collapsed;
        RefreshIcon.Opacity = 0;
        RefreshLoader.Visibility = Visibility.Visible;
        RefreshLoader.Opacity = 1;
        UpdateRefreshLoaderShape(0, 0);

        if (!_refreshRenderingHooked)
        {
            CompositionTarget.Rendering += OnRefreshRendering;
            _refreshRenderingHooked = true;
        }
    }

    /// <summary>刷新完成或超时后，loader 与刷新图标 140ms 交叉淡化。</summary>
    private void BeginRefreshFinish()
    {
        if (!_refreshAnimating || _refreshFinishing)
        {
            return;
        }

        _refreshFinishing = true;
        _refreshFinishStart = Environment.TickCount64;
        RefreshIcon.Visibility = Visibility.Visible;
        RefreshIcon.Opacity = 0;
    }

    private void OnRefreshRendering(object? sender, object args)
    {
        long now = Environment.TickCount64;

        if (_refreshFinishing)
        {
            double t = Math.Clamp((now - _refreshFinishStart) / 140.0, 0, 1);
            double eased = 1 - Math.Pow(1 - t, 3);
            RefreshLoader.Opacity = 1 - eased;
            RefreshIcon.Opacity = eased;
            if (t >= 1)
            {
                StopRefreshAnimation();
                return;
            }
        }
        else
        {
            long elapsedMs = now - _refreshAnimStart;
            if ((_refreshCompleted && elapsedMs >= RefreshMinMs) || elapsedMs >= RefreshTimeoutMs)
            {
                BeginRefreshFinish();
                return;
            }
        }

        double dt = Math.Clamp((now - _refreshLastTick) / 1000.0, 0, 0.05);
        if (dt <= 0)
        {
            return;
        }

        _refreshLastTick = now;
        double elapsed = (now - _refreshAnimStart) / 1000.0;
        int cycle = (int)(elapsed / RefreshShapeSeconds);
        if (cycle > _refreshPrevCycle)
        {
            _refreshMorphTarget += cycle - _refreshPrevCycle;
            _refreshPrevCycle = cycle;
        }

        double fraction = (elapsed % RefreshShapeSeconds) / RefreshShapeSeconds;
        const double stiffness = 200.0;
        const double dampingRatio = 0.6;
        double damping = 2.0 * dampingRatio * Math.Sqrt(stiffness);
        double accel = -stiffness * (_refreshMorphPos - _refreshMorphTarget) - damping * _refreshMorphVel;
        _refreshMorphVel += accel * dt;
        _refreshMorphPos += _refreshMorphVel * dt;

        double baseMorph = _refreshMorphTarget - 1;
        double perShape = _refreshMorphPos - baseMorph;
        double rotation = (140.0 * baseMorph + 50.0 * fraction + 90.0 * perShape) % 360.0;
        if (rotation < 0)
        {
            rotation += 360.0;
        }

        UpdateRefreshLoaderShape(_refreshMorphPos, rotation);
    }

    private void UpdateRefreshLoaderShape(double morph, double rotation)
    {
        double indexValue = Math.Floor(morph);
        int index = (int)indexValue;
        int from = ((index % M3eLoadingShapes.ShapeCount) + M3eLoadingShapes.ShapeCount) %
                   M3eLoadingShapes.ShapeCount;
        int to = (from + 1) % M3eLoadingShapes.ShapeCount;
        double t = Math.Clamp(morph - indexValue, 0, 1);

        double scale = RefreshLoaderSize * 0.79 / 2.0;
        double center = RefreshLoaderSize / 2.0;
        var points = new PointCollection();
        for (int i = 0; i < M3eLoadingShapes.PointCount; i++)
        {
            double x = M3eLoadingShapes.Shapes[from][i, 0] +
                       (M3eLoadingShapes.Shapes[to][i, 0] - M3eLoadingShapes.Shapes[from][i, 0]) * t;
            double y = M3eLoadingShapes.Shapes[from][i, 1] +
                       (M3eLoadingShapes.Shapes[to][i, 1] - M3eLoadingShapes.Shapes[from][i, 1]) * t;
            points.Add(new Windows.Foundation.Point(center + x * scale, center + y * scale));
        }

        RefreshLoader.Points = points;
        RefreshLoaderRotate.Angle = rotation;
    }

    private void StopRefreshAnimation()
    {
        if (_refreshRenderingHooked)
        {
            CompositionTarget.Rendering -= OnRefreshRendering;
            _refreshRenderingHooked = false;
        }

        _refreshAnimating = false;
        _refreshFinishing = false;
        RefreshLoader.Visibility = Visibility.Collapsed;
        RefreshLoader.Opacity = 1;
        RefreshIcon.Visibility = Visibility.Visible;
        RefreshIcon.Opacity = 1;
    }

    /// <summary>
    /// 同一个按钮两种形态：32 圆 = 刷新；168 胶囊 = 「传感器离线 · 重试」。
    /// 宽度用尺寸轴临界阻尼弹簧，文字透明度跟宽度共用同一条进度。
    /// </summary>
    private void SetSensorOfflineUi(bool offline)
    {
        if (_sensorOffline == offline)
        {
            return;
        }

        _sensorOffline = offline;
        ApplyRefreshColors();
        ToolTipService.SetToolTip(SensorRefreshButton,
            offline ? "传感器无数据，点击重新加载" : "刷新传感器数据");

        _refreshWidthHandle?.Cancel();
        _refreshWidthHandle = Spring.Start(SensorRefreshButton.Width,
            offline ? RefreshOfflineWidth : RefreshCompactWidth, 1.0, 600,
            v =>
            {
                SensorRefreshButton.Width = Math.Max(RefreshCompactWidth, v);
                double progress = Math.Clamp(
                    (v - RefreshCompactWidth) / (RefreshOfflineWidth - RefreshCompactWidth), 0, 1);
                SensorStatusText.Opacity = progress;
                SensorStatusText.Visibility = progress > 0.01
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            });
    }

    private void ApplyRefreshColors()
    {
        bool dark = ActualTheme == ElementTheme.Dark;
        Scheme scheme = MaterialColor.Current(dark);
        ThemeAnimator.To(_refreshBrush,
            (_sensorOffline ? scheme.TertiaryContainer : scheme.SecondaryContainer).ToColor());
        ThemeAnimator.To(_refreshForegroundBrush,
            (_sensorOffline ? scheme.OnTertiaryContainer : scheme.OnSecondaryContainer).ToColor());
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateHeaderActionsPosition(force: true);
        if (!_headerActionsReady)
        {
            _queue.TryEnqueue(() => UpdateHeaderActionsPosition(force: true));
        }

        ApplyColors();
        UpdateFastStats();
        Refresh();

        _timer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick -= OnTick;
        _timer.Tick += OnTick;
        _timer.Start();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _timer?.Stop();
        _refreshPressTimer?.Stop();
        _refreshPressTimer = null;
        _refreshWeightHandle?.Cancel();
        _refreshWeightHandle = null;
        _refreshYHandle?.Cancel();
        _refreshYHandle = null;
        _refreshPressing = false;
        _refreshWeight = 0;
        if (!_sensorOffline)
        {
            SensorRefreshButton.Width = RefreshCompactWidth;
        }
        HeaderActionsTransform.X = 0;
        _refreshPressScale.ScaleY = 1;
        SensorRefreshButton.CornerRadius = new CornerRadius(15);
        StopRefreshAnimation();
        StopGlow(CpuOverheatGlow, ref _cpuGlow);
        StopGlow(GpuOverheatGlow, ref _gpuGlow);
        _fanRotation.Suspend();
    }

    /// <summary>页面被切走时停止定时器，避免隐藏页持续读传感器。</summary>
    public void SetActive(bool active)
    {
        if (active)
        {
            if (_timer is not null)
            {
                _timer.Start();
                UpdateFastStats();
                ShowCachedSnapshot();
                Refresh();
            }
        }
        else
        {
            _timer?.Stop();
            StopGlow(CpuOverheatGlow, ref _cpuGlow);
            StopGlow(GpuOverheatGlow, ref _gpuGlow);
            _fanRotation.Suspend();
        }
    }

    /// <summary>
    /// CPU 使用率 / 内存用 Windows 轻量 API 每秒更新，不等 LHM 的 370ms CPU 刷新。
    /// </summary>
    private void UpdateFastStats()
    {
        if (GetSystemTimes(out NativeFileTime idle, out NativeFileTime kernel,
                out NativeFileTime user))
        {
            ulong i = idle.ToUlong();
            ulong k = kernel.ToUlong();
            ulong u = user.ToUlong();
            if (_hasCpuSample)
            {
                ulong di = i - _prevIdle;
                ulong dk = k - _prevKernel;
                ulong du = u - _prevUser;
                ulong total = dk + du;
                if (total > 0)
                {
                    _fastCpuLoad = (float)Math.Clamp(
                        100.0 * (dk - di + du) / total, 0, 100);
                }
            }

            _prevIdle = i;
            _prevKernel = k;
            _prevUser = u;
            _hasCpuSample = true;
        }

        var mem = new MemoryStatusEx
        {
            Length = (uint)Marshal.SizeOf<MemoryStatusEx>()
        };
        if (GlobalMemoryStatusEx(ref mem))
        {
            _fastMemLoad = mem.MemoryLoad;
            _fastMemTotalGb = mem.TotalPhys / 1024.0 / 1024 / 1024;
            _fastMemUsedGb = (mem.TotalPhys - mem.AvailPhys) / 1024.0 / 1024 / 1024;
        }

        CpuLoadValue.Text = Math.Round(_fastCpuLoad).ToString("0");
        CpuLoadWave.Value = Math.Clamp(_fastCpuLoad / 100.0, 0, 1);
        MemUsedValue.Text = $"{_fastMemUsedGb:0.#}";
        MemTotalValue.Text = $"/ {_fastMemTotalGb:0.#} GB";
        MemLoadValue.Text = $"使用率 {Math.Round(_fastMemLoad)}";
        MemWave.Value = Math.Clamp(_fastMemLoad / 100.0, 0, 1);
    }

    private void OnTick(object? sender, object e)
    {
        UpdateFastStats();

        // 后台读取如果卡在 EC / LHM 原生调用里，_refreshing 会永远为 true；
        // 5 秒没回来就强制解锁，连续失败再自动要求主窗口重建传感器。
        if (_refreshing && (DateTime.UtcNow - _refreshStartedUtc).TotalSeconds > 5)
        {
            App.LogLifecycle("dashboard refresh timed out; forcing retry");
            _refreshing = false;
            _sensorFailureCount++;
            TryAutoRetrySensors();
        }

        Refresh();
    }

    private void TryAutoRetrySensors()
    {
        if (_sensorFailureCount < 3)
        {
            return;
        }

        if ((DateTime.UtcNow - _lastAutoRetryUtc).TotalSeconds < 15)
        {
            return;
        }

        _lastAutoRetryUtc = DateTime.UtcNow;
        _sensorFailureCount = 0;
        App.LogLifecycle("dashboard auto retry sensors");
        RetrySensorsRequested?.Invoke(this, EventArgs.Empty);
    }

    public void ApplyThemeColors() => ApplyColors();

    private void ApplyColors()
    {
        bool dark = ActualTheme == ElementTheme.Dark;
        Scheme scheme = MaterialColor.Current(dark);

        Color line = scheme.Primary.ToColor();
        Color fill = Color.FromArgb(46, line.R, line.G, line.B);
        // M3：active = primary，track = secondary container。
        Color track = scheme.SecondaryContainer.ToColor();

        foreach (WaveProgress wave in new[] { CpuLoadWave, CpuPowerWave, GpuLoadWave, GpuPowerWave,
                                              MemWave, Fan1Wave, Fan2Wave, DriveCWave, DriveDWave })
        {
            wave.TrackColor = track;
            wave.ActiveColor = line;
        }

        foreach (Sparkline spark in new[] { CpuSpark, GpuSpark })
        {
            spark.LineColor = line;
            spark.FillColor = fill;
        }

        CpuTempValue.Foreground = _cpuTempBrush;
        GpuTempValue.Foreground = _gpuTempBrush;
        _cpuTempBrush.Color = scheme.Primary.ToColor();
        _gpuTempBrush.Color = scheme.Primary.ToColor();
        ApplyRefreshColors();
    }

    private void Refresh()
    {
        if (_refreshing)
        {
            return;
        }

        _refreshing = true;
        _refreshStartedUtc = DateTime.UtcNow;
        int generation = _sensorGeneration;

        _ = Task.Run(() =>
        {
            int? fan1 = null, fan2 = null, mode = null;
            bool? plugged = null;
            try
            {
                var ecWatch = Stopwatch.StartNew();
                if (_ec is { IsOpen: true })
                {
                    fan1 = _ec.ReadFanRpm(second: false);
                    fan2 = _ec.ReadFanRpm(second: true);
                    mode = _ec.ReadPerformanceMode();
                    plugged = _ec.IsPluggedIn();
                }

                ecWatch.Stop();

                SensorSnapshot? sensors = null;
                var sensorWatch = Stopwatch.StartNew();
                try
                {
                    sensors = _sensors?.Read();
                }
                catch (Exception ex)
                {
                    // 原生传感器库失败时不要静默吞掉，留一条现场日志供崩溃/性能问题排查。
                    App.LogLifecycle($"dashboard sensor read failed: {ex.GetType().Name}: {ex.Message}");
                    sensors = null;
                }

                sensorWatch.Stop();
                if ((ecWatch.ElapsedMilliseconds > 200 || sensorWatch.ElapsedMilliseconds > 250) &&
                    (DateTime.UtcNow - _lastSlowLogUtc).TotalSeconds >= 10)
                {
                    _lastSlowLogUtc = DateTime.UtcNow;
                    App.LogLifecycle(
                        $"dashboard read slow: ec={ecWatch.ElapsedMilliseconds}ms sensor={sensorWatch.ElapsedMilliseconds}ms {_sensors?.LastTiming}");
                }

                // 磁盘容量不参与每秒刷新，5 秒取一次，减少 DriveInfo 枚举开销。
                if ((DateTime.UtcNow - _lastDriveReadUtc).TotalSeconds >= 5)
                {
                    _drives = ReadDrives();
                    _lastDriveReadUtc = DateTime.UtcNow;
                }

                _queue.TryEnqueue(() =>
                {
                    if (generation != _sensorGeneration)
                    {
                        // 这一轮读的是已被重建/丢弃的旧 SensorService，不要覆盖新数据。
                        _refreshing = false;
                        return;
                    }

                    Apply(fan1, fan2, mode, plugged, sensors);
                });
            }
            catch
            {
                _queue.TryEnqueue(() =>
                {
                    _refreshing = false;
                    _sensorFailureCount++;
                    TryAutoRetrySensors();
                });
            }
        });
    }

    private static (double, double, double, double) ReadDrives()
    {
        double cUsed = 0, cTotal = 0, dUsed = 0, dTotal = 0;
        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                {
                    continue;
                }

                double total = drive.TotalSize / 1024.0 / 1024 / 1024;
                double used = (drive.TotalSize - drive.AvailableFreeSpace) / 1024.0 / 1024 / 1024;

                string name = drive.Name.TrimEnd('\\');
                if (name.Equals("C:", StringComparison.OrdinalIgnoreCase))
                {
                    cUsed = used;
                    cTotal = total;
                }
                else if (name.Equals("D:", StringComparison.OrdinalIgnoreCase))
                {
                    dUsed = used;
                    dTotal = total;
                }
            }
        }
        catch
        {
        }

        return (cUsed, cTotal, dUsed, dTotal);
    }

    private void Apply(int? fan1, int? fan2, int? mode, bool? plugged, SensorSnapshot? sensors,
        bool fromCache = false)
    {
        _lastFan1 = fan1;
        _lastFan2 = fan2;
        _lastMode = mode;
        _lastPlugged = plugged;

        bool sensorOffline = sensors is null ||
            (sensors.CpuTemp is null && sensors.CpuLoad is null && sensors.CpuPower is null);
        SetSensorOfflineUi(sensorOffline);

        if (!fromCache)
        {
            _refreshCompleted = true;
            if (sensorOffline)
            {
                _sensorFailureCount++;
                TryAutoRetrySensors();
            }
            else
            {
                _sensorFailureCount = 0;
                _lastAutoRetryUtc = DateTime.MinValue;
            }
        }

        Fan1Value.Text = fan1 is null ? "--" : $"{fan1} RPM";
        Fan2Value.Text = fan2 is null ? "--" : $"{fan2} RPM";

        ModeChip.Text = mode switch
        {
            0 => "办公",
            1 => "均衡",
            2 => "狂暴",
            _ => "--"
        };

        PowerChip.Text = plugged switch
        {
            true => "已插电",
            false => "电池",
            null => "--"
        };

        CpuTempValue.Text = Format(sensors?.CpuTemp);
        CpuPowerValue.Text = sensors?.CpuPower is float cp ? $"{Math.Round(cp)} W" : "--";
        CpuFreqValue.Text = sensors?.CpuClock is float cc ? $"{Math.Round(cc)} MHz" : "--";

        GpuTempValue.Text = Format(sensors?.GpuTemp);
        GpuPowerValue.Text = sensors?.GpuPower is float gp ? $"{Math.Round(gp)} W" : "--";
        GpuLoadValue.Text = sensors?.GpuLoad is float gl ? $"{Math.Round(gl)}" : "--";
        GpuFreqValue.Text = sensors?.GpuClock is float gc ? $"{Math.Round(gc)} MHz" : "--";

        ApplyTempVisuals(_cpuTempBrush, sensors?.CpuTemp, CpuOverheatGlow, ref _cpuGlow);
        ApplyTempVisuals(_gpuTempBrush, sensors?.GpuTemp, GpuOverheatGlow, ref _gpuGlow);
        _fanRotation.Rpm = Math.Max(fan1 ?? 0, fan2 ?? 0);

        double cpuLoad = _fastCpuLoad / 100.0;
        double cpuPower = Norm(sensors?.CpuPower, 150);
        double gpuLoad = Norm(sensors?.GpuLoad, 100);
        double gpuPower = Norm(sensors?.GpuPower, 175);
        double fan1Norm = Norm(fan1, 5000);
        double fan2Norm = Norm(fan2, 5000);

        CpuPowerWave.Value = cpuPower;
        GpuLoadWave.Value = gpuLoad;
        GpuPowerWave.Value = gpuPower;
        Fan1Wave.Value = fan1Norm;
        Fan2Wave.Value = fan2Norm;

        CpuSpark.Push(Math.Clamp(Norm(sensors?.CpuTemp, 100) * 0.6 + cpuLoad * 0.4, 0, 1));
        GpuSpark.Push(Math.Clamp(Norm(sensors?.GpuTemp, 100) * 0.6 + gpuLoad * 0.4, 0, 1));

        UpdateDrive(DriveCValue, DriveCWave, _drives.CUsed, _drives.CTotal);
        UpdateDrive(DriveDValue, DriveDWave, _drives.DUsed, _drives.DTotal);

        if (!fromCache)
        {
            _refreshing = false;
        }
    }

    private static void UpdateDrive(TextBlock label, WaveProgress wave, double used, double total)
    {
        if (total <= 0)
        {
            label.Text = "--";
            wave.Value = 0;
            return;
        }

        label.Text = $"{used:0} / {total:0} GB";
        wave.Value = Math.Clamp(used / total, 0, 1);
    }

    private static double Norm(double? value, double max) =>
        Math.Clamp((value ?? 0) / max, 0.0, 1.0);

    private static string Format(float? value) =>
        value is float v ? Math.Round(v).ToString("0") : "--";

    /// <summary>温度色：40 以下 primary，40–65 过渡到 tertiary，65–95 过渡到 error。</summary>
    private void ApplyTempVisuals(SolidColorBrush brush, float? temp,
        Border glow, ref Storyboard? storyboard)
    {
        Scheme scheme = MaterialColor.Current(ActualTheme == ElementTheme.Dark);
        Color primary = scheme.Primary.ToColor();
        Color tertiary = scheme.Tertiary.ToColor();
        Color error = scheme.Error.ToColor();

        Color targetColor = temp is float value
            ? TemperatureColor(value, primary, tertiary, error)
            : primary;

        ThemeAnimator.To(brush, targetColor, 1600);

        if (temp is float high && high > 90)
        {
            StartGlow(glow, ref storyboard);
        }
        else
        {
            StopGlow(glow, ref storyboard);
        }
    }

    private static Color TemperatureColor(double temp, Color primary, Color tertiary, Color error)
    {
        if (temp <= 40)
        {
            return primary;
        }

        if (temp <= 65)
        {
            return Lerp(primary, tertiary, (temp - 40) / 25.0);
        }

        if (temp <= 95)
        {
            return Lerp(tertiary, error, (temp - 65) / 30.0);
        }

        return error;
    }

    private static Color Lerp(Color from, Color to, double progress)
    {
        double p = Math.Clamp(progress, 0, 1);
        return Color.FromArgb(
            (byte)(from.A + (to.A - from.A) * p),
            (byte)(from.R + (to.R - from.R) * p),
            (byte)(from.G + (to.G - from.G) * p),
            (byte)(from.B + (to.B - from.B) * p));
    }

    /// <summary>超过 90 °C：叠加一层 0.04 振幅、3 秒周期的呼吸；不要闪烁。</summary>
    private static void StartGlow(Border glow, ref Storyboard? storyboard)
    {
        if (storyboard is not null)
        {
            return;
        }

        var animation = new DoubleAnimation
        {
            From = 0,
            To = 0.04,
            Duration = new Duration(TimeSpan.FromSeconds(1.5)),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EnableDependentAnimation = true,
        };

        Storyboard.SetTarget(animation, glow);
        Storyboard.SetTargetProperty(animation, "Opacity");

        var board = new Storyboard();
        board.Children.Add(animation);
        storyboard = board;
        board.Begin();
    }

    private static void StopGlow(Border glow, ref Storyboard? storyboard)
    {
        storyboard?.Stop();
        storyboard = null;
        glow.Opacity = 0;
    }
}

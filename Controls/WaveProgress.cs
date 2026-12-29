using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace MechControl.Controls;

/// <summary>
/// M3 Expressive 波浪进度条（determinate / wavy）。
///
/// 两组互不重叠：
///   • 已完成：一根很粗的圆头波浪线
///   • 未完成：留出 gap 后，一条细的扁平圆头轨道线
/// 接近满值但未满时，剩余轨道太短看不清，在轨道终点画一个 M3 stop indicator 小圆点。
///
/// 几何按容器高度缩放：
///   线宽 = 高度 × 0.58（粗波浪）
///   振幅 = (高度 − 线宽) / 2
///   波长 = 高度 × 4
///   轨道线宽 = 高度 × 0.30
/// 数值与振幅走临界阻尼弹簧，波浪相位按波长推进。
/// </summary>
public sealed partial class WaveProgress : UserControl
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(WaveProgress),
        new PropertyMetadata(0.0, OnValueChanged));

    public static readonly DependencyProperty TrackColorProperty = DependencyProperty.Register(
        nameof(TrackColor), typeof(Color), typeof(WaveProgress),
        new PropertyMetadata(Color.FromArgb(255, 60, 60, 60), OnColorChanged));

    public static readonly DependencyProperty ActiveColorProperty = DependencyProperty.Register(
        nameof(ActiveColor), typeof(Color), typeof(WaveProgress),
        new PropertyMetadata(Colors.White, OnColorChanged));

    /// <summary>绝对振幅（px）。≤0 时按高度自动缩放。</summary>
    public static readonly DependencyProperty AmplitudeProperty = DependencyProperty.Register(
        nameof(Amplitude), typeof(double), typeof(WaveProgress),
        new PropertyMetadata(0.0, OnGeometryChanged));

    /// <summary>绝对波长（px）。≤0 时按高度自动缩放。</summary>
    public static readonly DependencyProperty WaveLengthProperty = DependencyProperty.Register(
        nameof(WaveLength), typeof(double), typeof(WaveProgress),
        new PropertyMetadata(0.0, OnGeometryChanged));

    private const double WaveSpeedRadiansPerSecond = Math.PI * 2.0;
    private const double ValueStiffness = 380.0;
    private const double AmplitudeStiffness = 260.0;
    private const double SubStep = 1.0 / 240.0;

    private readonly SolidColorBrush _trackBrush = new();
    private readonly SolidColorBrush _activeBrush = new();

    // 几何对象只创建一次，逐帧只改点和属性。之前每帧 new PathGeometry/PathFigure/
    // PolyLineSegment，会在 UI 线程反复走 WinRT 激活并加 GC 内存压力；实测崩溃转储
    // 就是停在 Redraw 的 ActivateInstanceUnsafe 里（0xc0000409 / CFG 失败）。
    private readonly PathGeometry _waveGeometry = new();
    private readonly PathFigure _waveFigure = new() { IsClosed = false, IsFilled = false };
    private readonly PolyLineSegment _waveSegment = new();
    private readonly PathGeometry _trackGeometry = new();
    private readonly PathFigure _trackFigure = new() { IsClosed = false, IsFilled = false };
    private readonly LineSegment _trackSegment = new();

    private static readonly List<WeakReference<WaveProgress>> s_instances = new();
    private static bool s_shellVisible = true;

    private double _phase;
    private double _targetValue;
    private double _displayValue;
    private double _valueVelocity;
    private double _amplitudeFactor;
    private double _amplitudeVelocity;
    private double _dotScale;
    private double _dotVelocity;
    private double _dotTarget;
    private long _lastTimestamp;
    private bool _running;

    public WaveProgress()
    {
        InitializeComponent();

        TrackPath.Stroke = _trackBrush;
        WavePath.Stroke = _activeBrush;
        StopDot.Fill = _activeBrush;

        _waveFigure.Segments.Add(_waveSegment);
        _waveGeometry.Figures.Add(_waveFigure);
        WavePath.Data = _waveGeometry;
        _trackFigure.Segments.Add(_trackSegment);
        _trackGeometry.Figures.Add(_trackFigure);
        TrackPath.Data = _trackGeometry;

        s_instances.Add(new WeakReference<WaveProgress>(this));

        SizeChanged += (_, _) => Redraw();
        Loaded += (_, _) => Start();
        Unloaded += (_, _) => Stop();
    }

    /// <summary>
    /// 主窗口隐藏到托盘时停掉逐帧重绘：窗口隐藏不会让 XAML 控件 Unloaded，
    /// 不主动停的话所有波浪仍会 60fps 空转并持续分配几何。
    /// </summary>
    public static void SetShellVisible(bool visible)
    {
        s_shellVisible = visible;
        for (int index = s_instances.Count - 1; index >= 0; --index)
        {
            if (!s_instances[index].TryGetTarget(out WaveProgress? wave))
            {
                s_instances.RemoveAt(index);
                continue;
            }

            if (visible)
            {
                if (wave.IsLoaded)
                {
                    wave.Start();
                }
            }
            else
            {
                wave.Stop();
            }
        }
    }

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public Color TrackColor
    {
        get => (Color)GetValue(TrackColorProperty);
        set => SetValue(TrackColorProperty, value);
    }

    public Color ActiveColor
    {
        get => (Color)GetValue(ActiveColorProperty);
        set => SetValue(ActiveColorProperty, value);
    }

    public double Amplitude
    {
        get => (double)GetValue(AmplitudeProperty);
        set => SetValue(AmplitudeProperty, value);
    }

    public double WaveLength
    {
        get => (double)GetValue(WaveLengthProperty);
        set => SetValue(WaveLengthProperty, value);
    }

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var wave = (WaveProgress)d;
        wave._targetValue = Math.Clamp((double)e.NewValue, 0.0, 1.0);

        if (!wave._running)
        {
            wave._displayValue = wave._targetValue;
            wave._valueVelocity = 0;
            wave._amplitudeFactor = TargetAmplitude(wave._targetValue);
            wave.Redraw();
        }
    }

    private static void OnColorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((WaveProgress)d).ApplyColors();

    private static void OnGeometryChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((WaveProgress)d).Redraw();

    /// <summary>M3 默认行为：≤10% 与 ≥95% 时波浪压平。</summary>
    private static double TargetAmplitude(double value) =>
        value <= 0.10 || value >= 0.95 ? 0.0 : 1.0;

    private void ApplyColors()
    {
        _trackBrush.Color = TrackColor;
        _activeBrush.Color = ActiveColor;
        Redraw();
    }

    private void Start()
    {
        if (_running || !s_shellVisible)
        {
            return;
        }

        _running = true;
        _displayValue = _targetValue;
        _valueVelocity = 0;
        _amplitudeFactor = TargetAmplitude(_targetValue);
        _amplitudeVelocity = 0;
        _lastTimestamp = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnRendering;
        Redraw();
    }

    private void Stop()
    {
        if (!_running)
        {
            return;
        }

        _running = false;
        CompositionTarget.Rendering -= OnRendering;

        _displayValue = _targetValue;
        _valueVelocity = 0;
        _amplitudeFactor = TargetAmplitude(_targetValue);
        _amplitudeVelocity = 0;
        _dotScale = _dotTarget;
        _dotVelocity = 0;
        Redraw();
    }

    private void OnRendering(object? sender, object args)
    {
        long now = Stopwatch.GetTimestamp();
        double delta = (now - _lastTimestamp) / (double)Stopwatch.Frequency;
        _lastTimestamp = now;

        if (delta <= 0 || delta > 0.05)
        {
            delta = 1.0 / 60.0;
        }

        _phase += delta * WaveSpeedRadiansPerSecond * 0.75;
        if (_phase > Math.PI * 2.0)
        {
            _phase -= Math.PI * 2.0;
        }

        double targetAmplitude = TargetAmplitude(_displayValue);
        Integrate(ref _displayValue, ref _valueVelocity, _targetValue, ValueStiffness, delta);
        Integrate(ref _amplitudeFactor, ref _amplitudeVelocity, targetAmplitude, AmplitudeStiffness, delta);
        IntegrateDot(delta);

        Redraw();
    }

    private static void Integrate(
        ref double value, ref double velocity, double target, double stiffness, double delta)
    {
        double damping = 2.0 * Math.Sqrt(stiffness);
        double remaining = delta;

        while (remaining > 0)
        {
            double step = Math.Min(remaining, SubStep);
            double acceleration = -stiffness * (value - target) - damping * velocity;
            velocity += acceleration * step;
            value += velocity * step;
            remaining -= step;
        }

        if (Math.Abs(value - target) < 5e-4 && Math.Abs(velocity) < 5e-3)
        {
            value = target;
            velocity = 0;
        }
    }

    /// <summary>终点圆点走 ζ0.6 弹簧：出现时液态放大并轻微过冲，消失时缩回。</summary>
    private void IntegrateDot(double delta)
    {
        const double stiffness = 420.0;
        const double dampingRatio = 0.6;
        double damping = 2.0 * dampingRatio * Math.Sqrt(stiffness);
        double remaining = delta;

        while (remaining > 0)
        {
            double step = Math.Min(remaining, SubStep);
            double acceleration = -stiffness * (_dotScale - _dotTarget) - damping * _dotVelocity;
            _dotVelocity += acceleration * step;
            _dotScale += _dotVelocity * step;
            remaining -= step;
        }

        if (_dotScale < 0)
        {
            _dotScale = 0;
            _dotVelocity = 0;
        }
    }

    private void Redraw()
    {
        double width = Host.ActualWidth;
        double height = Host.ActualHeight;

        if (width <= 0 || height <= 0)
        {
            return;
        }

        double thickness = Math.Max(3.0, height * 0.58);
        double maxAmplitude = Math.Max(0.0, (height - thickness) / 2);
        double amplitudeValue = Amplitude > 0 ? Math.Min(Amplitude, maxAmplitude) : maxAmplitude;
        double amplitude = amplitudeValue * Math.Clamp(_amplitudeFactor, 0.0, 1.0);
        double wavelength = WaveLength > 0 ? Math.Max(8.0, WaveLength) : Math.Max(16.0, height * 4.0);
        // 未完成部分与已完成部分保持同样粗细，只有“波浪 / 直线”的形态差异。
        double trackThickness = thickness;

        double centerY = height / 2.0;
        double activeEnd = Math.Clamp(width * _displayValue, 0.0, width);

        WavePath.StrokeThickness = thickness;
        TrackPath.StrokeThickness = trackThickness;

        // ── 已完成：一根粗波浪线，两端圆头 ──
        double waveStart = thickness / 2.0;
        double waveEnd = activeEnd - thickness / 2.0;

        if (waveEnd > waveStart + 0.5)
        {
            _waveFigure.StartPoint = new Point(waveStart, centerY);
            var points = _waveSegment.Points;
            points.Clear();
            double step = Math.Clamp(wavelength / 24.0, 1.0, 3.0);

            for (double x = waveStart + step; x < waveEnd; x += step)
            {
                double y = centerY + amplitude *
                    Math.Sin(Math.PI * 2.0 * x / wavelength + _phase);
                points.Add(new Point(x, y));
            }

            points.Add(new Point(
                waveEnd,
                centerY + amplitude * Math.Sin(Math.PI * 2.0 * waveEnd / wavelength + _phase)));
            WavePath.Visibility = Visibility.Visible;
        }
        else if (activeEnd > 0.5)
        {
            // 进度极低时退化成一个圆头小段。
            _waveFigure.StartPoint = new Point(waveStart, centerY);
            _waveSegment.Points.Clear();
            _waveSegment.Points.Add(new Point(waveStart + 0.01, centerY));
            WavePath.Visibility = Visibility.Visible;
        }
        else
        {
            WavePath.Visibility = Visibility.Collapsed;
        }

        // ── 未完成：与活动段之间留 gap，再画一条同粗细的圆头轨道线 ──
        // 进度为 0 时不能整条消失，直接从最左端画满整条轨道。
        double gap = height * 0.7;
        double trackStart = activeEnd > 0.5 ? activeEnd + gap : trackThickness / 2.0;
        double trackEnd = width - trackThickness / 2.0;

        if (trackStart < trackEnd - trackThickness)
        {
            _trackFigure.StartPoint = new Point(trackStart, centerY);
            _trackSegment.Point = new Point(trackEnd, centerY);
            TrackPath.Visibility = Visibility.Visible;
        }
        else
        {
            TrackPath.Visibility = Visibility.Collapsed;
        }

        // ── M3 stop indicator：剩余轨道短到看不清时，在终点补一个圆点 ──
        // 让“没满”仍然可见，不会因为剩余轨道太短而看起来像满格。
        double trackLength = trackEnd - trackStart;
        bool nearFull = _displayValue is > 0.9 and < 0.999;
        bool shortTrack = _displayValue is > 0.5 and < 0.999 &&
                          trackLength < Math.Max(16.0, thickness * 3.0);
        bool showStopDot = nearFull || shortTrack;
        _dotTarget = showStopDot ? 1 : 0;
        if (!_running)
        {
            _dotScale = _dotTarget;
            _dotVelocity = 0;
        }

        if (showStopDot || _dotScale > 0.01)
        {
            // M3 StopSize 上限 4dp；厚轨道按 0.6×粗细缩小。
            // 圆点圆心与轨道末端圆帽圆心重合，到圆弧和上下边界的
            // 间隙都等于 (轨道粗细 − 圆点直径) / 2。
            double dotSize = Math.Min(4.0, trackThickness * 0.6);
            StopDot.Width = dotSize;
            StopDot.Height = dotSize;
            Canvas.SetLeft(StopDot, Math.Max(0.0, trackEnd - dotSize / 2.0));
            Canvas.SetTop(StopDot, centerY - dotSize / 2.0);
        }

        StopDotScale.ScaleX = _dotScale;
        StopDotScale.ScaleY = _dotScale;
        StopDot.Visibility = _dotScale > 0.01 ? Visibility.Visible : Visibility.Collapsed;
    }
}

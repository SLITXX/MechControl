using System;
using System.Collections.Generic;
using MechControl.Motion;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace MechControl.Controls;

/// <summary>
/// 轻量趋势折线。外部传入 0–1 归一化值，最近 60 个点。
/// 新点插入时整条线从右侧轻微推进，头点半径随负载缩放；
/// 首次显示用右侧向左的裁剪揭示做画入。
/// </summary>
public sealed partial class Sparkline : UserControl
{
    private const int MaxPoints = 60;
    private readonly List<double> _values = new();
    private readonly TranslateTransform _hostShift = new();
    private readonly ScaleTransform _headScale = new()
    {
        CenterX = 3,
        CenterY = 3,
        ScaleX = 0.8,
        ScaleY = 0.8,
    };

    private Spring.Handle? _advanceHandle;
    private Spring.Handle? _headScaleHandle;
    private Spring.Handle? _revealHandle;
    private double _headScaleValue = 0.8;
    private bool _revealPending = true;
    private bool _revealed;

    public static readonly DependencyProperty LineColorProperty = DependencyProperty.Register(
        nameof(LineColor), typeof(Color), typeof(Sparkline),
        new PropertyMetadata(Colors.Gray, OnColorChanged));

    public static readonly DependencyProperty FillColorProperty = DependencyProperty.Register(
        nameof(FillColor), typeof(Color), typeof(Sparkline),
        new PropertyMetadata(Colors.Transparent, OnColorChanged));

    public Sparkline()
    {
        InitializeComponent();
        Host.RenderTransform = _hostShift;
        HeadDot.RenderTransform = _headScale;
        SizeChanged += (_, _) => Redraw();
        Loaded += (_, _) =>
        {
            _revealPending = true;
            if (_values.Count >= 2)
            {
                StartReveal();
            }
        };
    }

    public Color LineColor
    {
        get => (Color)GetValue(LineColorProperty);
        set => SetValue(LineColorProperty, value);
    }

    public Color FillColor
    {
        get => (Color)GetValue(FillColorProperty);
        set => SetValue(FillColorProperty, value);
    }

    public void Push(double value)
    {
        _values.Add(Math.Clamp(value, 0.0, 1.0));
        if (_values.Count > MaxPoints)
        {
            _values.RemoveAt(0);
        }

        Redraw();
        AnimateAdvance();
        if (_revealPending)
        {
            StartReveal();
        }
    }

    private static void OnColorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((Sparkline)d).Redraw();

    private void Redraw()
    {
        double width = Host.ActualWidth;
        double height = Host.ActualHeight;
        if (width <= 2 || height <= 2)
        {
            return;
        }

        var lineBrush = new SolidColorBrush(LineColor);
        LinePath.Stroke = lineBrush;
        HeadDot.Fill = lineBrush;

        if (_values.Count < 2)
        {
            LinePath.Data = null;
            FillPath.Data = null;
            HeadDot.Opacity = 0;
            return;
        }

        double stepX = width / (MaxPoints - 1);
        double startX = width - (_values.Count - 1) * stepX;

        var lineFigure = new PathFigure { StartPoint = new Point(startX, ToY(_values[0], height)) };
        var lineSegment = new PolyLineSegment();
        for (int i = 1; i < _values.Count; i++)
        {
            lineSegment.Points.Add(new Point(startX + i * stepX, ToY(_values[i], height)));
        }

        lineFigure.Segments.Add(lineSegment);

        var lineGeometry = new PathGeometry();
        lineGeometry.Figures.Add(lineFigure);
        LinePath.Data = lineGeometry;

        var fillFigure = new PathFigure { StartPoint = new Point(startX, height) };
        var fillSegment = new PolyLineSegment();
        for (int i = 0; i < _values.Count; i++)
        {
            fillSegment.Points.Add(new Point(startX + i * stepX, ToY(_values[i], height)));
        }

        fillSegment.Points.Add(new Point(startX + (_values.Count - 1) * stepX, height));
        fillFigure.Segments.Add(fillSegment);
        fillFigure.IsClosed = true;

        var fillGeometry = new PathGeometry();
        fillGeometry.Figures.Add(fillFigure);

        FillPath.Data = fillGeometry;
        FillPath.Fill = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops =
            {
                new GradientStop { Color = FillColor, Offset = 0 },
                new GradientStop { Color = Color.FromArgb(0, FillColor.R, FillColor.G, FillColor.B), Offset = 1 },
            },
        };

        // 头点：跟随最新点，半径随负载缩放。
        double headY = ToY(_values[^1], height);
        Canvas.SetLeft(HeadDot, width - 3);
        Canvas.SetTop(HeadDot, headY - 3);
        HeadDot.Opacity = 1;
        AnimateHead(_values[^1]);
    }

    /// <summary>新点插入时整条线从右侧 3px 弹回，制造“头点向前推进”的轻微过冲。</summary>
    private void AnimateAdvance()
    {
        _advanceHandle?.Cancel();
        double from = _hostShift.X > 0.5 ? _hostShift.X : 3;
        _hostShift.X = from;
        _advanceHandle = Spring.Start(from, 0, 0.7, 380, v => _hostShift.X = v);
    }

    private void AnimateHead(double value)
    {
        double target = 0.7 + 0.5 * Math.Clamp(value, 0, 1);
        _headScaleHandle?.Cancel();
        _headScaleHandle = Spring.Start(_headScaleValue, target, 1.0, 800, v =>
        {
            _headScaleValue = v;
            _headScale.ScaleX = v;
            _headScale.ScaleY = v;
        });
    }

    /// <summary>首次进入时从右向左裁剪揭示，约 300 ms。</summary>
    private void StartReveal()
    {
        if (_revealed || !_revealPending || _values.Count < 2)
        {
            return;
        }

        double width = Host.ActualWidth;
        double height = Host.ActualHeight;
        if (width <= 2 || height <= 2)
        {
            return;
        }

        _revealed = true;
        _revealPending = false;

        var clip = new RectangleGeometry
        {
            Rect = new Rect(width, 0, 0, height)
        };
        Host.Clip = clip;

        _revealHandle?.Cancel();
        _revealHandle = Spring.Start(0, 1, 1.0, 900, p =>
        {
            clip.Rect = new Rect(width * (1 - p), 0, width * p, height);
        }, () => Host.Clip = null);
    }

    private static double ToY(double value, double height)
    {
        const double padding = 3;
        return height - padding - value * (height - padding * 2);
    }
}

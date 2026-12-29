using System;
using MechControl.Motion;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace MechControl.Controls;

/// <summary>
/// 16 档风扇曲线编辑器。X 轴为档位，Y 轴为 duty。
/// 节点可上下拖动，duty 限制在 0–MaxDuty；第 0 档固定为 0。
/// CPU/GPU 切换时逐点 morph；拖动时后续节点平滑跟随，松手磁吸回弹。
/// </summary>
public sealed partial class FanCurveEditor : UserControl
{
    private const int Steps = 16;
    private readonly byte[] _duty = new byte[Steps];
    private readonly byte[] _temperatures = new byte[Steps];
    private readonly double[] _displayDuty = new double[Steps];
    private readonly Ellipse[] _nodes = new Ellipse[Steps];
    private readonly TextBlock[] _labels = new TextBlock[Steps];
    private readonly Line[] _gridLines = new Line[5];
    private readonly SolidColorBrush _lineBrush = new(Colors.LightSkyBlue);
    private readonly SolidColorBrush _gridBrush = new(Colors.Gray);
    private readonly SolidColorBrush _nodeBrush = new(Colors.Gray);
    private readonly SolidColorBrush _labelBrush = new(Colors.Gray);

    private Microsoft.UI.Xaml.Shapes.Path? _curve;
    private Border? _badge;
    private TextBlock? _badgeText;
    private Spring.Handle? _morphHandle;
    private Spring.Handle? _releaseHandle;
    private int _dragIndex = -1;
    private bool _initialized;
    private Color _lineColor = Colors.LightSkyBlue;
    private Color _gridColor = Colors.Gray;
    private Color _labelColor = Colors.Gray;

    public FanCurveEditor()
    {
        InitializeComponent();
        BuildVisuals();
        SizeChanged += (_, _) => Render();
        Surface.PointerPressed += OnPointerPressed;
        Surface.PointerMoved += OnPointerMoved;
        Surface.PointerReleased += OnPointerReleased;
        Surface.PointerCanceled += OnPointerReleased;
    }

    public event EventHandler? DutyChanged;

    // 与 EcService.MaxFanDutyValue 一致。之前写死 180，导致 EC 里的 200
    // 被编辑器夹成 180，界面和拖动 badge 都只能看到 180。
    public int MaxDuty { get; set; } = 200;

    public byte[] Duty => _duty;

    private void BuildVisuals()
    {
        FontFamily? font = Application.Current.Resources.TryGetValue("AppFontFamily", out object? value)
            ? value as FontFamily
            : null;

        for (int i = 0; i < _gridLines.Length; i++)
        {
            var line = new Line
            {
                Stroke = _gridBrush,
                StrokeThickness = 1,
            };
            _gridLines[i] = line;
            Surface.Children.Add(line);
        }

        _curve = new Microsoft.UI.Xaml.Shapes.Path
        {
            Stroke = _lineBrush,
            StrokeThickness = 2.2,
            StrokeLineJoin = PenLineJoin.Round,
        };
        Surface.Children.Add(_curve);

        for (int i = 0; i < Steps; i++)
        {
            var node = new Ellipse
            {
                Width = 14,
                Height = 14,
                Fill = _nodeBrush,
                Stroke = _lineBrush,
                StrokeThickness = 1.5,
            };
            _nodes[i] = node;
            Surface.Children.Add(node);

            var label = new TextBlock
            {
                FontSize = 10,
                Foreground = _labelBrush,
                Opacity = 0.6,
            };
            if (font is not null)
            {
                label.FontFamily = font;
            }

            _labels[i] = label;
            Surface.Children.Add(label);
        }

        _badgeText = new TextBlock
        {
            FontSize = 11,
            Foreground = new SolidColorBrush(Colors.White),
        };
        _badge = new Border
        {
            Background = new SolidColorBrush(Colors.Black),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 3, 8, 3),
            Opacity = 0.85,
            Visibility = Visibility.Collapsed,
            Child = _badgeText,
        };
        Surface.Children.Add(_badge);
    }

    public void SetCurve(byte[] duty, byte[] temperatures, bool animate = false)
    {
        double[]? from = animate && _initialized ? (double[])_displayDuty.Clone() : null;

        for (int i = 0; i < Steps; i++)
        {
            byte raw = i < duty.Length ? duty[i] : (byte)0;
            // EC 表里可能读到 255 之类的无效值，统一夹到可编辑范围。
            _duty[i] = (byte)Math.Clamp((int)raw, 0, MaxDuty);
            _temperatures[i] = i < temperatures.Length ? temperatures[i] : (byte)0;
        }

        _duty[0] = 0;

        if (from is null)
        {
            for (int i = 0; i < Steps; i++)
            {
                _displayDuty[i] = _duty[i];
            }

            _initialized = true;
            Render();
            return;
        }

        // 尺寸轴临界阻尼，不撑破容器；CPU/GPU 切换时逐点插值。
        _morphHandle?.Cancel();
        _morphHandle = Spring.Start(0, 1, 1.0, 600, p =>
        {
            for (int i = 0; i < Steps; i++)
            {
                _displayDuty[i] = from[i] + (_duty[i] - from[i]) * p;
            }

            Render();
        }, () =>
        {
            for (int i = 0; i < Steps; i++)
            {
                _displayDuty[i] = _duty[i];
            }

            Render();
        });
    }

    public void SetColors(Color line, Color grid, Color label)
    {
        _lineColor = line;
        _gridColor = grid;
        _labelColor = label;

        _lineBrush.Color = line;
        _gridBrush.Color = Color.FromArgb(28, grid.R, grid.G, grid.B);
        _nodeBrush.Color = grid;
        _labelBrush.Color = label;
        Render();
    }

    private double PlotWidth => Math.Max(0, Host.ActualWidth - 32);
    private double PlotHeight => Math.Max(0, Host.ActualHeight - 68);

    private Point NodePoint(int index)
    {
        double x = 16 + PlotWidth * index / (Steps - 1);
        double clamped = Math.Clamp(_displayDuty[index], 0, MaxDuty);
        double y = 12 + PlotHeight * (1.0 - clamped / Math.Max(1, MaxDuty));
        // 节点半径 9，保证不越过容器顶部。
        y = Math.Max(y, 10);
        return new Point(x, y);
    }

    private void Render()
    {
        double width = Host.ActualWidth;
        double height = Host.ActualHeight;
        if (width < 40 || height < 40 || _curve is null)
        {
            return;
        }

        for (int g = 0; g < _gridLines.Length; g++)
        {
            double y = 12 + PlotHeight * g / 4.0;
            Line line = _gridLines[g];
            line.X1 = 16;
            line.X2 = 16 + PlotWidth;
            line.Y1 = y;
            line.Y2 = y;
        }

        var figure = new PathFigure { StartPoint = NodePoint(0) };
        var segment = new PolyLineSegment();
        for (int i = 1; i < Steps; i++)
        {
            segment.Points.Add(NodePoint(i));
        }

        figure.Segments.Add(segment);

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        _curve.Data = geometry;

        for (int i = 0; i < Steps; i++)
        {
            Point point = NodePoint(i);
            double size = i == _dragIndex ? 18 : 14;

            Ellipse node = _nodes[i];
            node.Width = size;
            node.Height = size;
            node.Fill = i == _dragIndex ? _lineBrush : _nodeBrush;
            Canvas.SetLeft(node, point.X - size / 2);
            Canvas.SetTop(node, point.Y - size / 2);

            TextBlock label = _labels[i];
            label.Text = _temperatures[i] is 0 or 255 ? "—" : _temperatures[i].ToString();
            Canvas.SetLeft(label, point.X - 6);
            Canvas.SetTop(label, 12 + PlotHeight + 8);
        }

        if (_badge is not null && _badgeText is not null)
        {
            if (_dragIndex > 0)
            {
                Point point = NodePoint(_dragIndex);
                _badgeText.Text = _duty[_dragIndex].ToString();
                _badge.Visibility = Visibility.Visible;
                Canvas.SetLeft(_badge, point.X - 16);
                Canvas.SetTop(_badge, Math.Max(0, point.Y - 30));
            }
            else
            {
                _badge.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        Point position = e.GetCurrentPoint(Surface).Position;
        int closest = -1;
        double bestDistance = 28;

        for (int i = 1; i < Steps; i++)
        {
            Point node = NodePoint(i);
            double distance = Math.Abs(node.X - position.X);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                closest = i;
            }
        }

        if (closest > 0)
        {
            _morphHandle?.Cancel();
            _releaseHandle?.Cancel();
            _dragIndex = closest;
            Surface.CapturePointer(e.Pointer);
            Render();
            e.Handled = true;
        }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragIndex <= 0)
        {
            return;
        }

        Point position = e.GetCurrentPoint(Surface).Position;
        double normalized = 1.0 - (position.Y - 12) / Math.Max(1, PlotHeight);
        int value = (int)Math.Round(Math.Clamp(normalized, 0, 1) * MaxDuty);

        // 单调不减：drag 到低于前一点时钳制。
        int lowerBound = _duty[_dragIndex - 1];
        _duty[_dragIndex] = (byte)Math.Clamp(value, lowerBound, MaxDuty);

        for (int i = _dragIndex + 1; i < Steps; i++)
        {
            if (_duty[i] < _duty[_dragIndex])
            {
                _duty[i] = _duty[_dragIndex];
            }
        }

        // 被拖节点立即跟手；受约束的后续节点做指数跟随，不要整排跳变。
        _displayDuty[_dragIndex] = _duty[_dragIndex];
        for (int i = _dragIndex + 1; i < Steps; i++)
        {
            double delta = _duty[i] - _displayDuty[i];
            _displayDuty[i] = Math.Abs(delta) < 0.05
                ? _duty[i]
                : _displayDuty[i] + delta * 0.35;
        }

        Render();
        DutyChanged?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragIndex < 0)
        {
            return;
        }

        _dragIndex = -1;
        Surface.ReleasePointerCapture(e.Pointer);

        // 松手磁吸：显示值用欠阻尼弹簧回到精确 duty，产生轻微回弹。
        var from = (double[])_displayDuty.Clone();
        _releaseHandle?.Cancel();
        _releaseHandle = Spring.Start(0, 1, 0.55, 380, p =>
        {
            for (int i = 0; i < Steps; i++)
            {
                _displayDuty[i] = from[i] + (_duty[i] - from[i]) * p;
            }

            Render();
        }, () =>
        {
            for (int i = 0; i < Steps; i++)
            {
                _displayDuty[i] = _duty[i];
            }

            Render();
        });

        e.Handled = true;
    }
}

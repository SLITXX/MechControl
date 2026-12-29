using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MechControl.Controls;

/// <summary>
/// 官方灯效页的 HSV 取色条：上条选色相（0–360°），下条选明度（0–100%）。
/// 饱和度固定 100%，和官方 HSV 两段滑杆一致。
/// </summary>
public sealed partial class HsvColorBar : UserControl
{
    private const double ThumbSize = 20;
    private const double TrackHeight = 26;

    private double _hue;
    private double _value = 1;
    private bool _draggingHue;
    private bool _draggingValue;

    public HsvColorBar()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateVisual();
        SizeChanged += (_, _) => UpdateVisual();

        HueHost.PointerPressed += Hue_PointerPressed;
        HueHost.PointerMoved += Hue_PointerMoved;
        HueHost.PointerReleased += Hue_PointerReleased;
        HueHost.PointerCanceled += Hue_PointerReleased;
        HueHost.PointerCaptureLost += Hue_PointerReleased;

        ValueHost.PointerPressed += Value_PointerPressed;
        ValueHost.PointerMoved += Value_PointerMoved;
        ValueHost.PointerReleased += Value_PointerReleased;
        ValueHost.PointerCanceled += Value_PointerReleased;
        ValueHost.PointerCaptureLost += Value_PointerReleased;
    }

    /// <summary>拖动色相或明度时触发。</summary>
    public event EventHandler? ColorChanged;

    public Color Color => HsvToColor(_hue, _value);

    public void SetColor(Color color)
    {
        RgbToHsv(color, out _hue, out _value);
        UpdateVisual();
    }

    private void Hue_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _draggingHue = true;
        HueHost.CapturePointer(e.Pointer);
        UpdateHue(e.GetCurrentPoint(HueHost).Position.X);
        e.Handled = true;
    }

    private void Hue_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_draggingHue)
        {
            UpdateHue(e.GetCurrentPoint(HueHost).Position.X);
            e.Handled = true;
        }
    }

    private void Hue_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingHue)
        {
            return;
        }

        _draggingHue = false;
        try
        {
            HueHost.ReleasePointerCapture(e.Pointer);
        }
        catch
        {
        }
    }

    private void Value_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _draggingValue = true;
        ValueHost.CapturePointer(e.Pointer);
        UpdateValue(e.GetCurrentPoint(ValueHost).Position.X);
        e.Handled = true;
    }

    private void Value_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_draggingValue)
        {
            UpdateValue(e.GetCurrentPoint(ValueHost).Position.X);
            e.Handled = true;
        }
    }

    private void Value_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingValue)
        {
            return;
        }

        _draggingValue = false;
        try
        {
            ValueHost.ReleasePointerCapture(e.Pointer);
        }
        catch
        {
        }
    }

    private void UpdateHue(double x)
    {
        double width = Math.Max(1, HueHost.ActualWidth);
        _hue = Math.Clamp(x / width, 0, 1) * 360.0;
        UpdateVisual();
        ColorChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateValue(double x)
    {
        double width = Math.Max(1, ValueHost.ActualWidth);
        _value = Math.Clamp(x / width, 0, 1);
        UpdateVisual();
        ColorChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateVisual()
    {
        double width = Math.Max(0, HueHost.ActualWidth);
        double hueX = width * (_hue / 360.0);
        Canvas.SetLeft(HueThumb, Math.Clamp(hueX - ThumbSize / 2, 0, Math.Max(0, width - ThumbSize)));
        Canvas.SetTop(HueThumb, (TrackHeight - ThumbSize) / 2);

        double valueX = width * _value;
        Canvas.SetLeft(ValueThumb, Math.Clamp(valueX - ThumbSize / 2, 0, Math.Max(0, width - ThumbSize)));
        Canvas.SetTop(ValueThumb, (TrackHeight - ThumbSize) / 2);

        var brush = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = new Windows.Foundation.Point(1, 0)
        };
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 0, 0, 0), Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = HsvToColor(_hue, 1), Offset = 1 });
        ValueTrack.Background = brush;
    }

    private static Color HsvToColor(double hue, double value)
    {
        hue = (hue % 360 + 360) % 360;
        value = Math.Clamp(value, 0, 1);

        double c = value;
        double x = c * (1 - Math.Abs(hue / 60.0 % 2 - 1));
        double m = value - c;
        (double r, double g, double b) = hue switch
        {
            < 60 => (c, x, 0d),
            < 120 => (x, c, 0d),
            < 180 => (0d, c, x),
            < 240 => (0d, x, c),
            < 300 => (x, 0d, c),
            _ => (c, 0d, x)
        };

        return Color.FromArgb(255,
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255));
    }

    private static void RgbToHsv(Color color, out double hue, out double value)
    {
        double r = color.R / 255.0;
        double g = color.G / 255.0;
        double b = color.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;

        value = max;
        if (delta <= double.Epsilon)
        {
            hue = 0;
            return;
        }

        if (max == r)
        {
            hue = 60 * (((g - b) / delta) % 6);
        }
        else if (max == g)
        {
            hue = 60 * ((b - r) / delta + 2);
        }
        else
        {
            hue = 60 * ((r - g) / delta + 4);
        }

        if (hue < 0)
        {
            hue += 360;
        }
    }
}

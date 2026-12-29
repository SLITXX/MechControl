using System;
using System.Collections.Generic;
using System.Globalization;
using MechControl.Motion;
using MechControl.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace MechControl.Controls;

/// <summary>官方自定义键盘背光：按 KeyMap 逐键涂抹颜色。</summary>
public sealed partial class KeyboardPainter : UserControl
{
    private const double Gap = 3;

    private readonly Dictionary<string, Color> _colors = new();
    private readonly List<(Rectangle Key, string Name)> _keys = new();
    private Color _selectedColor = Color.FromArgb(255, 0, 229, 208);
    private bool _painting;
    private bool _eraseMode;
    private double _cellSize = 24;
    private Brush? _emptyFill;
    private Brush? _emptyStroke;
    private Brush? _selectedRing;

    public KeyboardPainter()
    {
        InitializeComponent();
        BuildKeys();
        SizeChanged += (_, _) => LayoutKeys();
        Loaded += (_, _) => LayoutKeys();
        PointerReleased += (_, _) => _painting = false;
        PointerExited += (_, _) => _painting = false;

        foreach (Button swatch in new[]
                 {
                     SwatchCyan, SwatchBlue, SwatchPurple, SwatchPink,
                     SwatchOrange, SwatchGreen, SwatchWhite
                 })
        {
            PressFeedback.Attach(swatch, 0.94, 0.94);
        }

        PressFeedback.Attach(ClearButton, 0.96, 0.96);
        Hsv.SetColor(_selectedColor);
        UpdateColorUi();
    }

    /// <summary>已上色的键名与颜色。</summary>
    public IReadOnlyDictionary<string, Color> Colors => new Dictionary<string, Color>(_colors);

    public void SetColors(IReadOnlyDictionary<string, Color> colors)
    {
        _colors.Clear();
        foreach ((string name, Color color) in colors)
        {
            _colors[name] = color;
        }

        RefreshAll();
    }

    private void BuildKeys()
    {
        _emptyFill = GetBrush("McSurfaceContainerHighestBrush",
            Color.FromArgb(255, 48, 48, 56));
        _emptyStroke = GetBrush("McOutlineVariantBrush",
            Color.FromArgb(255, 78, 78, 88));
        _selectedRing = GetBrush("McOnSurfaceBrush",
            Color.FromArgb(255, 240, 240, 245));

        foreach (LightsService.KeySlot slot in LightsService.KeyMap)
        {
            var key = new Rectangle
            {
                Fill = _emptyFill,
                Stroke = _emptyStroke,
                StrokeThickness = 1,
                RadiusX = 5,
                RadiusY = 5,
                Tag = slot.Name
            };

            AutomationProperties.SetName(key, slot.Name);
            ToolTipService.SetToolTip(key, slot.Name);
            key.PointerPressed += Key_PointerPressed;
            key.PointerEntered += Key_PointerEntered;
            Surface.Children.Add(key);
            _keys.Add((key, slot.Name));
        }
    }

    private void LayoutKeys()
    {
        double width = BoardHost.ActualWidth;
        double height = BoardHost.ActualHeight;
        if (width < 40 || height < 40)
        {
            return;
        }

        double unit = Math.Max(8, Math.Min(
            width / KeyboardLayout.TotalWidth,
            height / KeyboardLayout.TotalHeight));
        _cellSize = unit;

        double contentWidth = KeyboardLayout.TotalWidth * unit;
        double contentHeight = KeyboardLayout.TotalHeight * unit;
        double offsetX = (width - contentWidth) / 2;
        double offsetY = (height - contentHeight) / 2;

        foreach ((Rectangle key, string name) in _keys)
        {
            VisualKey visual = KeyboardLayout.Get(name);
            double keyWidth = Math.Max(4, visual.W * unit - Gap);
            double keyHeight = Math.Max(4, visual.H * unit - Gap);
            Canvas.SetLeft(key, offsetX + visual.X * unit + Gap / 2);
            Canvas.SetTop(key, offsetY + visual.Y * unit + Gap / 2);
            key.Width = keyWidth;
            key.Height = keyHeight;
            key.RadiusX = Math.Max(2, Math.Min(keyWidth, keyHeight) * 0.22);
            key.RadiusY = Math.Max(2, Math.Min(keyWidth, keyHeight) * 0.22);
        }
    }

    private void Key_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Rectangle key || key.Tag is not string name)
        {
            return;
        }

        _eraseMode = e.GetCurrentPoint(key).Properties.IsRightButtonPressed;
        _painting = true;
        PaintKey(key, name);
        e.Handled = true;
    }

    private void Key_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!_painting || sender is not Rectangle key || key.Tag is not string name)
        {
            return;
        }

        PaintKey(key, name);
    }

    private void PaintKey(Rectangle key, string name)
    {
        if (_eraseMode)
        {
            _colors.Remove(name);
        }
        else
        {
            _colors[name] = _selectedColor;
        }

        RefreshKey(key, name);
    }

    private void RefreshKey(Rectangle key, string name)
    {
        key.Fill = _colors.TryGetValue(name, out Color color)
            ? new SolidColorBrush(color)
            : _emptyFill;
        CountText.Text = $"已上色 {_colors.Count} 键";
    }

    private void RefreshAll()
    {
        foreach ((Rectangle key, string name) in _keys)
        {
            key.Fill = _colors.TryGetValue(name, out Color color)
                ? new SolidColorBrush(color)
                : _emptyFill;
        }

        CountText.Text = $"已上色 {_colors.Count} 键";
    }

    private void Swatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag })
        {
            return;
        }

        _selectedColor = ParseHex(tag, _selectedColor);
        Hsv.SetColor(_selectedColor);
        UpdateColorUi();
    }

    private void Hsv_ColorChanged(object? sender, EventArgs e)
    {
        _selectedColor = Hsv.Color;
        UpdateColorUi();
    }

    private void UpdateColorUi()
    {
        HexText.Text = ToHex(_selectedColor);
        foreach (Button swatch in new[]
                 {
                     SwatchCyan, SwatchBlue, SwatchPurple, SwatchPink,
                     SwatchOrange, SwatchGreen, SwatchWhite
                 })
        {
            bool selected = swatch.Tag is string tag &&
                            tag.Equals(ToHex(_selectedColor), StringComparison.OrdinalIgnoreCase);
            swatch.BorderThickness = selected ? new Thickness(3) : new Thickness(0);
            swatch.BorderBrush = selected ? _selectedRing : null;
        }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        _colors.Clear();
        RefreshAll();
    }

    private static Brush GetBrush(string key, Color fallback)
    {
        if (Application.Current.Resources.TryGetValue(key, out object value) &&
            value is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(fallback);
    }

    private static Color ParseHex(string value, Color fallback)
    {
        if (value.Length != 7 || value[0] != '#' ||
            !int.TryParse(value[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb))
        {
            return fallback;
        }

        return Color.FromArgb(255,
            (byte)((rgb >> 16) & 0xFF),
            (byte)((rgb >> 8) & 0xFF),
            (byte)(rgb & 0xFF));
    }

    private static string ToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
}

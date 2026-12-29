using System;
using System.Collections.Generic;
using System.Diagnostics;
using MechControl.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace MechControl.Controls;

/// <summary>
/// 键盘逐键实时预览：按 KeyboardLayout 的 102 键几何画出宽键/高键/小键盘，
/// 每帧从 LightsService 的帧缓冲取色，与真正发送到键盘的数据同源。
/// </summary>
public sealed partial class KeyboardPreview : UserControl
{
    private readonly List<Rectangle> _keys = new();
    private readonly List<LightsService.KeySlot> _slots = new();
    private Func<byte[]>? _frameSource;
    private long _lastTimestamp;
    private bool _running;
    private double _cellSize = 20;
    private double _gap = 3;

    public KeyboardPreview()
    {
        InitializeComponent();
        BuildKeys();
        SizeChanged += (_, _) => LayoutKeys();
        Loaded += (_, _) => Start();
        Unloaded += (_, _) => Stop();
    }

    /// <summary>绑定帧数据源（通常是 LightsService.CurrentFrame）。</summary>
    public void SetSource(Func<byte[]> source)
    {
        _frameSource = source;
        Render();
    }

    private void BuildKeys()
    {
        foreach (LightsService.KeySlot slot in LightsService.KeyMap)
        {
            _slots.Add(slot);
            var key = new Rectangle
            {
                RadiusX = 3,
                RadiusY = 3,
                Fill = new SolidColorBrush(Color.FromArgb(255, 48, 48, 56))
            };
            _keys.Add(key);
            Surface.Children.Add(key);
        }
    }

    private void LayoutKeys()
    {
        double width = Host.ActualWidth;
        double height = Host.ActualHeight;
        if (width < 40 || height < 20)
        {
            return;
        }

        double unit = Math.Max(6, Math.Min(
            width / KeyboardLayout.TotalWidth,
            height / KeyboardLayout.TotalHeight));
        _cellSize = unit;

        double contentWidth = KeyboardLayout.TotalWidth * unit;
        double contentHeight = KeyboardLayout.TotalHeight * unit;
        double offsetX = (width - contentWidth) / 2;
        double offsetY = (height - contentHeight) / 2;

        for (int i = 0; i < _keys.Count; i++)
        {
            LightsService.KeySlot slot = _slots[i];
            VisualKey visual = KeyboardLayout.Get(slot.Name);
            double keyWidth = Math.Max(4, visual.W * unit - _gap);
            double keyHeight = Math.Max(4, visual.H * unit - _gap);
            Canvas.SetLeft(_keys[i], offsetX + visual.X * unit + _gap / 2);
            Canvas.SetTop(_keys[i], offsetY + visual.Y * unit + _gap / 2);
            _keys[i].Width = keyWidth;
            _keys[i].Height = keyHeight;
            _keys[i].RadiusX = Math.Max(2, Math.Min(keyWidth, keyHeight) * 0.22);
            _keys[i].RadiusY = Math.Max(2, Math.Min(keyWidth, keyHeight) * 0.22);
        }
    }

    private void Start()
    {
        if (_running)
        {
            return;
        }

        _running = true;
        _lastTimestamp = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnRendering;
    }

    private void Stop()
    {
        if (!_running)
        {
            return;
        }

        _running = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, object args)
    {
        long now = Stopwatch.GetTimestamp();
        double delta = (now - _lastTimestamp) / (double)Stopwatch.Frequency;

        // 先判断再推进基准时间：否则高刷新率下每次回调的间隔都小于阈值，
        // 会一直被跳过，预览看起来像冻住。
        if (delta < 1.0 / 75.0)
        {
            return;
        }

        _lastTimestamp = now;
        Render();
    }

    private void Render()
    {
        byte[]? frame = _frameSource?.Invoke();
        if (frame is null)
        {
            return;
        }

        for (int i = 0; i < _keys.Count; i++)
        {
            int offset = _slots[i].Offset;
            if (offset < 0 || offset + 2 >= frame.Length)
            {
                continue;
            }

            byte r = frame[offset];
            byte g = frame[offset + 1];
            byte b = frame[offset + 2];

            // 未点亮的键保留一层极暗的底色，让键盘轮廓可见。
            byte rr = (byte)(24 + r * 0.85);
            byte gg = (byte)(24 + g * 0.85);
            byte bb = (byte)(28 + b * 0.85);

            if (_keys[i].Fill is SolidColorBrush brush)
            {
                brush.Color = Color.FromArgb(255, rr, gg, bb);
            }
        }
    }
}

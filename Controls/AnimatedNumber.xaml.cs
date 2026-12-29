using System;
using System.Diagnostics;
using MechControl.Motion;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace MechControl.Controls;

/// <summary>
/// 数字滚动换数：旧值上移淡出、新值从下方 8px 弹入。
/// 位置轴 ζ0.72/k380，透明度 ζ1.0/k1600（effects，不过冲）。
/// 高频刷新时不打断正在播放的滚动，只更新目标文字；空闲时做 1px 微动。
/// </summary>
public sealed partial class AnimatedNumber : UserControl
{
    private const double RollOutShift = -14;
    private const double RollInShift = 8;
    private const double MinRollIntervalSeconds = 0.35;

    private string _text = "--";
    private bool _loaded;
    private bool _rolling;
    private long _lastRollTimestamp;
    private Spring.Handle? _yHandle;
    private Spring.Handle? _opacityHandle;
    private Spring.Handle? _microHandle;

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(AnimatedNumber),
        new PropertyMetadata("--", OnTextChanged));

    public static readonly DependencyProperty TextAlignmentProperty = DependencyProperty.Register(
        nameof(TextAlignment), typeof(TextAlignment), typeof(AnimatedNumber),
        new PropertyMetadata(TextAlignment.Left, OnTextAlignmentChanged));

    public AnimatedNumber()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _loaded = true;
            SetInstant(_text);
        };
        Unloaded += (_, _) => CancelAnimations();
        ClipHost.SizeChanged += (_, _) => UpdateClip();
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public TextAlignment TextAlignment
    {
        get => (TextAlignment)GetValue(TextAlignmentProperty);
        set => SetValue(TextAlignmentProperty, value);
    }

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((AnimatedNumber)d).ApplyText(e.NewValue as string ?? string.Empty);

    private static void OnTextAlignmentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((AnimatedNumber)d).UpdateClip();

    private void ApplyText(string value)
    {
        string old = _text;
        if (old == value)
        {
            return;
        }

        _text = value;

        if (!_loaded)
        {
            SetInstant(value);
            return;
        }

        if (old is "--" || value is "--")
        {
            SetInstant(value);
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double sinceLast = _lastRollTimestamp == 0
            ? double.MaxValue
            : (now - _lastRollTimestamp) / (double)Stopwatch.Frequency;

        if (_rolling)
        {
            // 正在滚动：只更新目标文字，不打断当前动画。
            InText.Text = value;
            return;
        }

        if (sinceLast < MinRollIntervalSeconds)
        {
            // 高频刷新：直接换数，只做 1px 微动。
            SetInstant(value);
            MicroShift();
            return;
        }

        StartRoll(old, value);
    }

    private void StartRoll(string oldValue, string newValue)
    {
        CancelAnimations();
        _rolling = true;
        _lastRollTimestamp = Stopwatch.GetTimestamp();

        OutText.Text = oldValue;
        InText.Text = newValue;
        OutText.Opacity = 1;
        InText.Opacity = 0;
        OutShift.Y = 0;
        InShift.Y = RollInShift;
        RootShift.Y = 0;

        _yHandle = Spring.Start(0, 1, 0.72, 380, p =>
        {
            OutShift.Y = RollOutShift * p;
            InShift.Y = RollInShift * (1 - p);
        });

        _opacityHandle = Spring.Start(0, 1, 1.0, 1600, p =>
        {
            OutText.Opacity = 1 - p;
            InText.Opacity = p;
        }, FinalizeRoll);
    }

    private void FinalizeRoll()
    {
        _yHandle?.Cancel();
        _yHandle = null;
        _opacityHandle = null;
        _rolling = false;

        OutText.Text = string.Empty;
        OutText.Opacity = 0;
        InText.Opacity = 1;
        OutShift.Y = 0;
        InShift.Y = 0;
        RootShift.Y = 0;
    }

    private void SetInstant(string value)
    {
        CancelAnimations();
        _rolling = false;
        OutText.Text = string.Empty;
        OutText.Opacity = 0;
        InText.Text = value;
        InText.Opacity = 1;
        OutShift.Y = 0;
        InShift.Y = 0;
        RootShift.Y = 0;
    }

    private void MicroShift()
    {
        _microHandle?.Cancel();
        RootShift.Y = -1;
        _microHandle = Spring.Start(-1, 0, 0.7, 500, v => RootShift.Y = v);
    }

    private void CancelAnimations()
    {
        _yHandle?.Cancel();
        _opacityHandle?.Cancel();
        _microHandle?.Cancel();
        _yHandle = null;
        _opacityHandle = null;
        _microHandle = null;
    }

    private void UpdateClip()
    {
        double width = ClipHost.ActualWidth;
        double height = ClipHost.ActualHeight;
        if (width <= 0 || height <= 0)
        {
            ClipHost.Clip = null;
            return;
        }

        ClipHost.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, width, height)
        };
    }
}

using System;
using MechControl.Motion;
using MechControl.Theme;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace MechControl.Controls;

/// <summary>
/// M3E 开关：轨道 52×32，handle 未选中 16 / 选中 24 / 按下 28，
/// 尺寸与位移走不同阻尼；命中区 52×48；state layer 40×40。
/// </summary>
public sealed partial class M3Switch : UserControl
{
    private const double TrackWidth = 52;
    private const double Padding = 4;

    private bool _isOn;
    private bool _pressed;
    private readonly SolidColorBrush _trackBrush = new();
    private readonly SolidColorBrush _thumbBrush = new();
    private readonly SolidColorBrush _stateBrush = new();
    private bool _hovered;
    private Spring.Handle? _thumbSizeHandle;
    private Spring.Handle? _thumbXHandle;
    private Spring.Handle? _stateHandle;
    private Spring.Handle? _focusHandle;

    public M3Switch()
    {
        InitializeComponent();
        Track.Background = _trackBrush;
        Thumb.Background = _thumbBrush;
        StateLayer.Background = _stateBrush;
        ApplyColors();
        ApplyThumbGeometry(animate: false);

        HitArea.Tapped += OnTapped;
        HitArea.PointerPressed += OnPointerPressed;
        HitArea.PointerReleased += OnPointerReleased;
        HitArea.PointerCanceled += OnPointerReleased;
        HitArea.PointerCaptureLost += OnPointerReleased;
        HitArea.PointerEntered += OnPointerEntered;
        HitArea.PointerExited += OnPointerExited;
        KeyDown += OnKeyDown;
        GotFocus += (_, _) => UpdateFocusRing();
        LostFocus += (_, _) => UpdateFocusRing();

        Loaded += (_, _) =>
        {
            ApplyColors();
            ApplyThumbGeometry(animate: false);
        };
        ActualThemeChanged += (_, _) => ApplyColors();
    }

    public event EventHandler? Toggled;

    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (_isOn == value)
            {
                return;
            }

            _isOn = value;
            ApplyThumbGeometry(animate: true);
            ApplyColors();
        }
    }

    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        IsOn = !_isOn;
        Toggled?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Space or VirtualKey.Enter)
        {
            IsOn = !_isOn;
            Toggled?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _pressed = true;
        Focus(FocusState.Pointer);
        HitArea.CapturePointer(e.Pointer);
        ApplyThumbGeometry(animate: true);
        UpdateStateLayer();
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_pressed)
        {
            return;
        }

        _pressed = false;
        try
        {
            HitArea.ReleasePointerCapture(e.Pointer);
        }
        catch
        {
        }

        ApplyThumbGeometry(animate: true);
        UpdateStateLayer();
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _hovered = true;
        UpdateStateLayer();
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _hovered = false;
        UpdateStateLayer();
    }

    private void UpdateStateLayer()
    {
        double target = _pressed ? 0.14 : _hovered ? 0.08 : FocusState == FocusState.Keyboard ? 0.10 : 0.0;
        ThemeAnimator.To(_stateBrush, ThemeColor());
        // 透明度单独走 effects 弹簧，避免与颜色互相覆盖；连续进出时取消旧弹簧。
        _stateHandle?.Cancel();
        _stateHandle = Spring.Start(StateLayer.Opacity, target, 1.0, 1600,
            v => StateLayer.Opacity = v);
        UpdateFocusRing();
    }

    private void UpdateFocusRing()
    {
        bool keyboard = FocusState == FocusState.Keyboard;
        _focusHandle?.Cancel();
        _focusHandle = Spring.Start(FocusRing.Opacity, keyboard ? 1 : 0, 1.0, 1600,
            v => FocusRing.Opacity = v);
    }

    /// <summary>ActualTheme 为 Default 时退回应用主题，避免按浅色取色。</summary>
    private bool IsDark =>
        ActualTheme == ElementTheme.Dark ||
        (ActualTheme == ElementTheme.Default &&
         Application.Current.RequestedTheme == ApplicationTheme.Dark);

    private Windows.UI.Color ThemeColor()
    {
        Scheme scheme = MaterialColor.Current(IsDark);
        Windows.UI.Color c = scheme.OnSurface.ToColor();
        c.A = 255;
        return c;
    }

    private void ApplyThumbGeometry(bool animate)
    {
        double targetWidth = _pressed ? 28 : _isOn ? 24 : 16;
        double maxX = TrackWidth - Padding * 2 - targetWidth;
        double targetX = _isOn ? maxX : 0;

        if (!animate)
        {
            Thumb.Width = targetWidth;
            Thumb.Height = targetWidth;
            Thumb.CornerRadius = new CornerRadius(targetWidth / 2);
            ThumbOffset.X = targetX;
            return;
        }

        _thumbSizeHandle?.Cancel();
        _thumbXHandle?.Cancel();

        double fromWidth = Thumb.Width;
        double fromX = ThumbOffset.X;

        // 尺寸轴临界阻尼；位置轴 ζ0.55 允许轻微过冲，做出 M3 开关的滑动回弹。
        _thumbSizeHandle = Spring.Start(fromWidth, targetWidth, 1.0, 520, width =>
        {
            Thumb.Width = width;
            Thumb.Height = width;
            Thumb.CornerRadius = new CornerRadius(width / 2);
        });

        _thumbXHandle = Spring.Start(fromX, targetX, 0.55, 300, x =>
        {
            ThumbOffset.X = Math.Clamp(x, 0, maxX);
        });
    }

    /// <summary>主题色切换后由主窗口重刷程序化画刷。</summary>
    public void RefreshThemeColors()
    {
        ApplyColors();
        ApplyThumbGeometry(animate: false);
    }

    private void ApplyColors()
    {
        Scheme scheme = MaterialColor.Current(IsDark);

        Track.BorderBrush = new SolidColorBrush(scheme.Outline.ToColor());
        Track.BorderThickness = new Thickness(_isOn ? 0 : 2);

        ThemeAnimator.To(_trackBrush, _isOn
            ? scheme.Primary.ToColor()
            : scheme.SurfaceContainerHighest.ToColor());

        ThemeAnimator.To(_thumbBrush, _isOn
            ? scheme.OnPrimary.ToColor()
            : scheme.Outline.ToColor());
    }
}

using System;
using System.Globalization;
using MechControl.Motion;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace MechControl.Controls;

/// <summary>M3Slider 数值变化参数。</summary>
public sealed class M3SliderValueChangedEventArgs : EventArgs
{
    public M3SliderValueChangedEventArgs(double oldValue, double newValue)
    {
        OldValue = oldValue;
        NewValue = newValue;
    }

    public double OldValue { get; }

    public double NewValue { get; }
}

/// <summary>
/// Material 3 Expressive 滑杆。
/// 横排 XS：轨道高 16 / 全圆角 8，手柄 4×44、按下厚度 2，
/// 末端 4dp 停止点距轨道末端 6dp，手柄两侧各留 6dp。
/// 竖排 L：轨道宽 56 / 圆角 16，手柄为横向细线 68×4，按下厚度 2，
/// state layer 68×68，32dp 图标位于轨道内部并跟随手柄在填充侧。
/// 位置 ζ0.55/k450，厚度与尺寸 ζ1.0/k800。
/// </summary>
public sealed partial class M3Slider : UserControl
{
    private const double HorizontalInset = 22.0;
    private const double HorizontalStateLayerSize = 44.0;
    private const double HorizontalTrackThickness = 16.0;
    private const double HorizontalTrackCorner = 8.0;
    private const double HorizontalHandleLength = 44.0;
    private const double HandleTrackGap = 6.0;
    private const double StopIndicatorSize = 4.0;
    private const double StopIndicatorTrailingSpace = 6.0;

    private const double VerticalInset = 34.0;
    private const double VerticalStateLayerSize = 68.0;
    private const double VerticalTrackWidth = 56.0;
    private const double VerticalTrackCorner = 16.0;
    private const double VerticalHandleLength = 68.0;

    private const double HandleThickness = 4.0;
    private const double HandlePressedThickness = 2.0;
    private const double TrackIconSize = 32.0;
    private const double TrackIconOffset = 28.0;
    private const double IconSwitchRatio = 0.15;

    private double _minimum;
    private double _maximum = 1.0;
    private double _value;
    private double _stepFrequency;

    private Microsoft.UI.Xaml.Controls.Orientation _orientation =
        Microsoft.UI.Xaml.Controls.Orientation.Horizontal;
    private string _glyph = string.Empty;
    private bool? _glyphOnFilled;

    private bool _pressed;
    private bool _dragging;
    private bool _hasLayout;
    private double _displayRatio;

    private Spring.Handle? _positionHandle;
    private Spring.Handle? _widthHandle;
    private Spring.Handle? _heightHandle;
    private Spring.Handle? _focusHandle;
    private Spring.Handle? _valueOpacityHandle;
    private Spring.Handle? _valueScaleHandle;
    private DispatcherTimer? _valueHideTimer;
    private bool _valueVisible;
    private Func<double, string>? _valueFormatter;

    public M3Slider()
    {
        InitializeComponent();

        Host.SizeChanged += OnHostSizeChanged;
        Host.PointerPressed += OnPointerPressed;
        Host.PointerMoved += OnPointerMoved;
        Host.PointerReleased += OnPointerReleased;
        Host.PointerCanceled += OnPointerReleased;
        Host.PointerCaptureLost += OnPointerCaptureLost;

        KeyDown += OnKeyDown;
        GotFocus += (_, _) => UpdateFocusRing(true);
        LostFocus += (_, _) => UpdateFocusRing(true);
        IsEnabledChanged += (_, _) => ApplyEnabledState();
        ActualThemeChanged += (_, _) =>
        {
            _glyphOnFilled = null;
            if (IsVertical)
            {
                ApplyGeometry(_displayRatio);
            }
        };

        Loaded += OnLoaded;
        UpdateValueText();
    }

    /// <summary>数值变化事件；拖拽、点击跳转、键盘与代码赋值都会触发。</summary>
    public event EventHandler<M3SliderValueChangedEventArgs>? ValueChanged;

    /// <summary>滑杆方向；默认 Horizontal。纵向使用时由页面指定 Width / Height。</summary>
    public Microsoft.UI.Xaml.Controls.Orientation Orientation
    {
        get => _orientation;
        set
        {
            if (_orientation == value)
            {
                return;
            }

            _orientation = value;
            ApplyOrientation();
        }
    }

    /// <summary>纵向轨道内图标；横向模式自动隐藏。</summary>
    public string Glyph
    {
        get => _glyph;
        set
        {
            _glyph = value ?? string.Empty;
            UpdateGlyph();
        }
    }

    public double Minimum
    {
        get => _minimum;
        set
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value == _minimum)
            {
                return;
            }

            _minimum = value;
            if (_maximum < _minimum)
            {
                _maximum = _minimum;
            }

            OnRangeChanged();
        }
    }

    public double Maximum
    {
        get => _maximum;
        set
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value == _maximum)
            {
                return;
            }

            _maximum = value;
            if (_minimum > _maximum)
            {
                _minimum = _maximum;
            }

            OnRangeChanged();
        }
    }

    /// <summary>当前值，始终落在 [Minimum, Maximum] 内。</summary>
    public double Value
    {
        get => _value;
        set => SetValueInternal(Coerce(value), fireEvent: true);
    }

    /// <summary>用户交互时的步长；0 表示连续值（键盘仍按 1% 步进）。</summary>
    public double StepFrequency
    {
        get => _stepFrequency;
        set
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return;
            }

            _stepFrequency = Math.Max(0, value);
        }
    }

    /// <summary>
    /// 数值指示器的格式化函数。默认显示整数；页面可按单位设置，
    /// 例如 v => $"{v:0} K" / v => $"{v:0.0}×" / v => $"+{v:0} MHz"。
    /// </summary>
    public Func<double, string>? ValueFormatter
    {
        get => _valueFormatter;
        set
        {
            _valueFormatter = value;
            UpdateValueText();
        }
    }

    private bool IsVertical =>
        _orientation == Microsoft.UI.Xaml.Controls.Orientation.Vertical;

    private double Ratio => _maximum > _minimum
        ? Math.Clamp((_value - _minimum) / (_maximum - _minimum), 0.0, 1.0)
        : 0.0;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_hasLayout)
        {
            _hasLayout = true;
            _displayRatio = Ratio;
        }

        ApplyGeometry(_displayRatio);
        UpdateThumbSize(animate: false);
        UpdateFocusRing(animate: false);
    }

    private void OnHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_hasLayout)
        {
            _hasLayout = true;
            _displayRatio = Ratio;
        }

        ApplyGeometry(_displayRatio);
    }

    private void ApplyOrientation()
    {
        _positionHandle?.Cancel();
        _widthHandle?.Cancel();
        _heightHandle?.Cancel();

        double stateSize = IsVertical ? VerticalStateLayerSize : HorizontalStateLayerSize;

        ThumbVisual.Width = stateSize;
        ThumbVisual.Height = stateSize;

        FocusRing.Width = stateSize;
        FocusRing.Height = stateSize;
        FocusRing.CornerRadius = new CornerRadius(stateSize / 2.0);

        _glyphOnFilled = null;
        UpdateGlyph();
        UpdateThumbSize(animate: false);

        _displayRatio = Ratio;
        ApplyGeometry(_displayRatio);
    }

    private void UpdateGlyph()
    {
        bool visible = IsVertical && !string.IsNullOrEmpty(_glyph);
        TrackGlyph.Glyph = _glyph;
        TrackGlyph.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        _glyphOnFilled = null;

        // Glyph 可能在布局完成后才赋值，立即补一次定位，避免图标停在画布左上角。
        if (visible)
        {
            ApplyGeometry(_displayRatio);
        }
    }

    private void OnRangeChanged()
    {
        double coerced = Coerce(_value);
        if (Math.Abs(coerced - _value) > 1e-9)
        {
            SetValueInternal(coerced, fireEvent: true);
            return;
        }

        SetRatioTarget(Ratio, animate: true);
    }

    private double Coerce(double value)
    {
        if (double.IsNaN(value))
        {
            return _minimum;
        }

        return Math.Clamp(value, _minimum, _maximum);
    }

    private void SetValueInternal(double newValue, bool fireEvent)
    {
        if (Math.Abs(newValue - _value) < 1e-9)
        {
            return;
        }

        double oldValue = _value;
        _value = newValue;
        UpdateValueText();
        SetRatioTarget(Ratio, animate: true);

        if (fireEvent)
        {
            ValueChanged?.Invoke(this, new M3SliderValueChangedEventArgs(oldValue, newValue));
        }
    }

    private void ApplyGeometry(double ratio)
    {
        double width = Host.ActualWidth;
        double height = Host.ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        double clamped = Math.Clamp(ratio, 0.0, 1.0);

        if (IsVertical)
        {
            ApplyVerticalGeometry(width, height, clamped);
        }
        else
        {
            ApplyHorizontalGeometry(width, height, clamped);
        }
    }

    private void ApplyHorizontalGeometry(double width, double height, double ratio)
    {
        double usable = Math.Max(0, width - HorizontalInset * 2);
        double trackLeft = HorizontalInset;
        double trackEnd = trackLeft + usable;
        double center = trackLeft + usable * ratio;
        double trackTop = Math.Max(0, (height - HorizontalTrackThickness) / 2);
        double layerTop = Math.Max(0, (height - HorizontalStateLayerSize) / 2);

        // M3E：手柄两侧各留 6dp，轨道不能穿过手柄。
        double activeEnd = Math.Max(trackLeft, center - HandleTrackGap);
        double inactiveStart = Math.Min(trackEnd, center + HandleTrackGap);

        Canvas.SetLeft(TrackActive, trackLeft);
        Canvas.SetTop(TrackActive, trackTop);
        TrackActive.Width = Math.Max(0, activeEnd - trackLeft);
        TrackActive.Height = HorizontalTrackThickness;
        TrackActive.CornerRadius = new CornerRadius(HorizontalTrackCorner);

        Canvas.SetLeft(TrackRemaining, inactiveStart);
        Canvas.SetTop(TrackRemaining, trackTop);
        TrackRemaining.Width = Math.Max(0, trackEnd - inactiveStart);
        TrackRemaining.Height = HorizontalTrackThickness;
        TrackRemaining.CornerRadius = new CornerRadius(HorizontalTrackCorner);

        StopIndicator.Visibility = Visibility.Visible;
        Canvas.SetLeft(StopIndicator,
            trackEnd - StopIndicatorTrailingSpace - StopIndicatorSize);
        Canvas.SetTop(StopIndicator,
            Math.Max(0, (height - StopIndicatorSize) / 2));

        Canvas.SetLeft(ThumbVisual, center - HorizontalStateLayerSize / 2.0);
        Canvas.SetTop(ThumbVisual, layerTop);

        PositionValueIndicator(center, layerTop, width);

        // 横向 XS 没有轨道内图标。
        TrackGlyph.Visibility = Visibility.Collapsed;
        _glyphOnFilled = null;
    }

    private void UpdateValueText()
    {
        if (ValueText is null)
        {
            return;
        }

        ValueText.Text = _valueFormatter?.Invoke(_value) ??
                         Math.Round(_value).ToString("0", CultureInfo.InvariantCulture);
        if (_valueVisible)
        {
            ApplyGeometry(_displayRatio);
        }
    }

    private void PositionValueIndicator(double center, double layerTop, double hostWidth)
    {
        if (!_valueVisible)
        {
            return;
        }

        ValueIndicator.Measure(new Windows.Foundation.Size(
            double.PositiveInfinity, double.PositiveInfinity));
        double labelWidth = Math.Max(44, Math.Ceiling(ValueIndicator.DesiredSize.Width));
        ValueIndicator.Width = labelWidth;
        double left = Math.Clamp(center - labelWidth / 2.0, 0,
            Math.Max(0, hostWidth - labelWidth));
        double top = layerTop - 12 - 28;
        Canvas.SetLeft(ValueIndicator, left);
        Canvas.SetTop(ValueIndicator, top);
        Canvas.SetZIndex(ValueIndicator, 20);
    }

    private void PositionValueIndicatorVertical(double hostWidth, double centerY)
    {
        if (!_valueVisible)
        {
            return;
        }

        ValueIndicator.Measure(new Windows.Foundation.Size(
            double.PositiveInfinity, double.PositiveInfinity));
        double labelWidth = Math.Max(44, Math.Ceiling(ValueIndicator.DesiredSize.Width));
        ValueIndicator.Width = labelWidth;
        double left = (hostWidth + VerticalTrackWidth) / 2.0 + 12;
        left = Math.Clamp(left, 0, Math.Max(0, hostWidth - labelWidth));
        double top = centerY - 14;
        Canvas.SetLeft(ValueIndicator, left);
        Canvas.SetTop(ValueIndicator, top);
        Canvas.SetZIndex(ValueIndicator, 20);
    }

    private void ShowValueIndicator()
    {
        UpdateValueText();
        bool first = !_valueVisible;
        _valueVisible = true;
        ValueIndicator.Visibility = Visibility.Visible;
        if (first)
        {
            ValueIndicator.Opacity = 0;
            ValueIndicatorScale.ScaleX = 0.92;
            ValueIndicatorScale.ScaleY = 0.92;
        }

        ApplyGeometry(_displayRatio);
        if (first)
        {
            StartValueIndicatorSprings(1.0);
        }

        RestartValueHideTimer(900);
    }

    private void HideValueIndicator()
    {
        if (!_valueVisible)
        {
            return;
        }

        _valueVisible = false;
        _valueOpacityHandle?.Cancel();
        _valueScaleHandle?.Cancel();
        _valueOpacityHandle = Spring.Start(ValueIndicator.Opacity, 0, 1.0, 1600,
            value => ValueIndicator.Opacity = value,
            () =>
            {
                if (!_valueVisible)
                {
                    ValueIndicator.Visibility = Visibility.Collapsed;
                }
            });
        _valueScaleHandle = Spring.Start(ValueIndicatorScale.ScaleX, 0.92, 0.7, 620,
            value =>
            {
                ValueIndicatorScale.ScaleX = value;
                ValueIndicatorScale.ScaleY = value;
            });
    }

    private void StartValueIndicatorSprings(double target)
    {
        _valueOpacityHandle?.Cancel();
        _valueScaleHandle?.Cancel();
        _valueOpacityHandle = Spring.Start(ValueIndicator.Opacity, target, 1.0, 1600,
            value => ValueIndicator.Opacity = value);
        _valueScaleHandle = Spring.Start(ValueIndicatorScale.ScaleX, target, 0.7, 620,
            value =>
            {
                ValueIndicatorScale.ScaleX = value;
                ValueIndicatorScale.ScaleY = value;
            });
    }

    private void RestartValueHideTimer(int milliseconds)
    {
        if (_valueHideTimer is null)
        {
            _valueHideTimer = new DispatcherTimer();
            _valueHideTimer.Tick += (_, _) =>
            {
                _valueHideTimer?.Stop();
                HideValueIndicator();
            };
        }

        _valueHideTimer.Stop();
        _valueHideTimer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        _valueHideTimer.Start();
    }

    private void ApplyVerticalGeometry(double width, double height, double ratio)
    {
        StopIndicator.Visibility = Visibility.Collapsed;
        double trackLength = Math.Max(0, height - VerticalInset * 2);
        double trackLeft = (width - VerticalTrackWidth) / 2.0;

        Canvas.SetLeft(TrackRemaining, trackLeft);
        Canvas.SetTop(TrackRemaining, VerticalInset);
        TrackRemaining.Width = VerticalTrackWidth;
        TrackRemaining.Height = trackLength;
        TrackRemaining.CornerRadius = new CornerRadius(VerticalTrackCorner);

        double activeHeight = trackLength * ratio;
        Canvas.SetLeft(TrackActive, trackLeft);
        Canvas.SetTop(TrackActive, VerticalInset + trackLength - activeHeight);
        TrackActive.Width = VerticalTrackWidth;
        TrackActive.Height = activeHeight;
        TrackActive.CornerRadius = new CornerRadius(VerticalTrackCorner);

        double centerY = VerticalInset + trackLength * (1.0 - ratio);
        Canvas.SetLeft(ThumbVisual, (width - VerticalStateLayerSize) / 2.0);
        Canvas.SetTop(ThumbVisual, centerY - VerticalStateLayerSize / 2.0);

        PositionValueIndicatorVertical(width, centerY);
        UpdateTrackIcon(width, ratio, centerY, trackLength);
    }

    private void UpdateTrackIcon(double width, double ratio, double centerY, double trackLength)
    {
        if (string.IsNullOrEmpty(_glyph))
        {
            TrackGlyph.Visibility = Visibility.Collapsed;
            return;
        }

        TrackGlyph.Visibility = Visibility.Visible;

        // ratio > 0.15 时图标在手柄下方（填充侧），否则在上方（未填充侧）。
        double iconCenter = centerY + (ratio > IconSwitchRatio ? TrackIconOffset : -TrackIconOffset);
        double minCenter = VerticalInset + TrackIconSize / 2.0;
        double maxCenter = VerticalInset + trackLength - TrackIconSize / 2.0;
        iconCenter = maxCenter >= minCenter
            ? Math.Clamp(iconCenter, minCenter, maxCenter)
            : (minCenter + maxCenter) / 2.0;

        Canvas.SetLeft(TrackGlyph, (width - TrackIconSize) / 2.0);
        Canvas.SetTop(TrackGlyph, iconCenter - TrackIconSize / 2.0);

        ApplyGlyphForeground(ratio > IconSwitchRatio);
    }

    private void ApplyGlyphForeground(bool onFilled)
    {
        if (_glyphOnFilled == onFilled)
        {
            return;
        }

        _glyphOnFilled = onFilled;
        TrackGlyph.Foreground = GetBrush(onFilled ? "McOnPrimaryBrush" : "McOnSecondaryContainerBrush");
    }

    private Brush GetBrush(string key)
    {
        ResourceDictionary resources = Application.Current.Resources;
        string themeKey = ActualTheme == ElementTheme.Dark ? "Default" : "Light";

        if (resources.ThemeDictionaries.TryGetValue(themeKey, out object? themed) &&
            themed is ResourceDictionary dictionary &&
            dictionary.TryGetValue(key, out object? value) &&
            value is Brush brush)
        {
            return brush;
        }

        if (resources.ThemeDictionaries.TryGetValue("Default", out object? fallback) &&
            fallback is ResourceDictionary fallbackDictionary &&
            fallbackDictionary.TryGetValue(key, out object? fallbackValue) &&
            fallbackValue is Brush fallbackBrush)
        {
            return fallbackBrush;
        }

        return new SolidColorBrush(Microsoft.UI.Colors.White);
    }

    private void SetRatioTarget(double target, bool animate)
    {
        _positionHandle?.Cancel();

        if (!animate || Host.ActualWidth <= 0 || Host.ActualHeight <= 0)
        {
            _displayRatio = target;
            ApplyGeometry(target);
            return;
        }

        double from = _displayRatio;
        _positionHandle = Spring.Start(from, target, 0.55, 450, value =>
        {
            _displayRatio = value;
            ApplyGeometry(value);
        });
    }

    private void UpdateThumbSize(bool animate)
    {
        double targetWidth;
        double targetHeight;

        if (IsVertical)
        {
            targetWidth = VerticalHandleLength;
            targetHeight = _pressed ? HandlePressedThickness : HandleThickness;
        }
        else
        {
            targetWidth = _pressed ? HandlePressedThickness : HandleThickness;
            targetHeight = HorizontalHandleLength;
        }

        _widthHandle?.Cancel();
        _heightHandle?.Cancel();

        if (!animate)
        {
            ApplyThumbWidth(targetWidth);
            ApplyThumbHeight(targetHeight);
            return;
        }

        // 厚度与尺寸轴临界阻尼，按下收缩必须有过渡。
        _widthHandle = Spring.Start(Thumb.Width, targetWidth, 1.0, 800, ApplyThumbWidth);
        _heightHandle = Spring.Start(Thumb.Height, targetHeight, 1.0, 800, ApplyThumbHeight);
    }

    private void ApplyThumbWidth(double width)
    {
        Thumb.Width = width;
        if (!IsVertical)
        {
            Thumb.CornerRadius = new CornerRadius(Math.Max(0.5, width / 2.0));
        }
    }

    private void ApplyThumbHeight(double height)
    {
        Thumb.Height = height;
        if (IsVertical)
        {
            Thumb.CornerRadius = new CornerRadius(Math.Max(0.5, height / 2.0));
        }
    }

    /// <summary>M3E 滑杆没有 hover/pressed 圆形高光；只有键盘焦点显示外环。</summary>
    private void UpdateFocusRing(bool animate)
    {
        double focusTarget = IsEnabled && FocusState == FocusState.Keyboard ? 1.0 : 0.0;

        _focusHandle?.Cancel();

        if (!animate)
        {
            FocusRing.Opacity = focusTarget;
            return;
        }

        _focusHandle = Spring.Start(FocusRing.Opacity, focusTarget, 1.0, 1600,
            value => FocusRing.Opacity = value);
    }

    private void ApplyEnabledState()
    {
        if (!IsEnabled)
        {
            _pressed = false;
            _dragging = false;
            _valueHideTimer?.Stop();
            HideValueIndicator();
        }

        Opacity = IsEnabled ? 1.0 : 0.38;
        UpdateThumbSize(animate: true);
        UpdateFocusRing(animate: true);
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!IsEnabled)
        {
            return;
        }

        Focus(FocusState.Pointer);
        _pressed = true;
        _dragging = true;
        Host.CapturePointer(e.Pointer);

        Windows.Foundation.Point point = e.GetCurrentPoint(Host).Position;
        UpdateFromPointer(point.X, point.Y);
        ShowValueIndicator();
        UpdateThumbSize(animate: true);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || !IsEnabled)
        {
            return;
        }

        Windows.Foundation.Point point = e.GetCurrentPoint(Host).Position;
        UpdateFromPointer(point.X, point.Y);
        ShowValueIndicator();
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        EndPress();
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        EndPress();
    }

    private void EndPress()
    {
        if (!_pressed)
        {
            return;
        }

        _pressed = false;
        _dragging = false;

        try
        {
            Host.ReleasePointerCaptures();
        }
        catch
        {
        }

        UpdateThumbSize(animate: true);
        if (_valueVisible)
        {
            RestartValueHideTimer(650);
        }
    }

    private void UpdateFromPointer(double x, double y)
    {
        double ratio;

        if (IsVertical)
        {
            double trackLength = Math.Max(1.0, Host.ActualHeight - VerticalInset * 2);
            ratio = Math.Clamp((VerticalInset + trackLength - y) / trackLength, 0.0, 1.0);
        }
        else
        {
            double usable = Math.Max(1.0, Host.ActualWidth - HorizontalInset * 2);
            ratio = Math.Clamp((x - HorizontalInset) / usable, 0.0, 1.0);
        }

        SetUserValue(_minimum + ratio * (_maximum - _minimum));
    }

    private void SetUserValue(double rawValue)
    {
        double step = _stepFrequency;
        if (step > 0)
        {
            double steps = Math.Round((rawValue - _minimum) / step);
            rawValue = _minimum + steps * step;
        }

        SetValueInternal(Coerce(Math.Round(rawValue, 10)), fireEvent: true);
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!IsEnabled)
        {
            return;
        }

        double step = _stepFrequency > 0
            ? _stepFrequency
            : Math.Max((_maximum - _minimum) / 100.0, 1e-6);

        double? target = e.Key switch
        {
            VirtualKey.Left or VirtualKey.Down => _value - step,
            VirtualKey.Right or VirtualKey.Up => _value + step,
            VirtualKey.PageDown => _value - step * 10,
            VirtualKey.PageUp => _value + step * 10,
            VirtualKey.Home => _minimum,
            VirtualKey.End => _maximum,
            _ => null
        };

        if (target is null)
        {
            return;
        }

        SetUserValue(target.Value);
        ShowValueIndicator();
        e.Handled = true;
    }
}

using System;
using MechControl.Motion;
using MechControl.Theme;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace MechControl.Controls;

/// <summary>
/// 性能模式卡：选中态做形状聚焦（圆角 16→20 + 内描边环 + 主色容器），
/// hover 抬升 1.02，按下 0.96 果冻，宽度由外部做权重让位。
/// </summary>
public sealed partial class ModeCard : UserControl
{
    private bool _selected;
    private bool _hovered;
    private bool _pressed;
    private bool _keyboardFocused;
    private readonly SolidColorBrush _background = new();
    private readonly SolidColorBrush _ringBrush = new();
    private readonly SolidColorBrush _hoverBrush = new();
    private readonly SolidColorBrush _titleBrush = new();
    private readonly SolidColorBrush _subtitleBrush = new();
    private readonly SolidColorBrush _glyphBrush = new();
    private readonly SolidColorBrush _badgeBrush = new();
    private readonly SolidColorBrush _badgeTextBrush = new();
    private double _cornerRadius = 16;

    // 同一属性只允许一条弹簧：IsSelected 连续切换时，
    // 旧弹簧必须取消，否则最后收敛的那条会把状态写回旧值。
    private Spring.Handle? _ringHandle;
    private Spring.Handle? _hoverHandle;
    private Spring.Handle? _radiusHandle;
    private Spring.Handle? _scaleXHandle;
    private Spring.Handle? _scaleYHandle;
    private Spring.Handle? _glyphRotateHandle;
    private Spring.Handle? _glyphScaleHandle;

    public ModeCard()
    {
        InitializeComponent();
        Root.Background = _background;
        FocusRing.BorderBrush = _ringBrush;
        HoverLayer.Background = _hoverBrush;
        TitleText.Foreground = _titleBrush;
        SubtitleText.Foreground = _subtitleBrush;
        GlyphIcon.Foreground = _glyphBrush;
        Badge.Background = _badgeBrush;
        BadgeText.Foreground = _badgeTextBrush;

        Root.PointerEntered += OnEntered;
        Root.PointerExited += OnExited;
        Root.PointerPressed += OnPressed;
        Root.PointerReleased += OnReleased;
        Root.PointerCaptureLost += OnReleased;
        Root.Tapped += OnTapped;
        GotFocus += (_, _) =>
        {
            _keyboardFocused = FocusState == FocusState.Keyboard;
            ApplyVisuals(animate: true);
        };
        LostFocus += (_, _) =>
        {
            _keyboardFocused = false;
            ApplyVisuals(animate: true);
        };
        KeyDown += OnKeyDown;

        Loaded += (_, _) => ApplyVisuals(animate: false);
        ActualThemeChanged += (_, _) => ApplyVisuals(animate: false);
    }

    public event EventHandler? Clicked;

    /// <summary>hover 变化，供外部做权重让位。</summary>
    public event EventHandler<bool>? HoverChanged;

    public string Title
    {
        get => TitleText.Text;
        set => TitleText.Text = value;
    }

    public string Subtitle
    {
        get => SubtitleText.Text;
        set => SubtitleText.Text = value;
    }

    public string Glyph
    {
        get => GlyphIcon.Glyph;
        set => GlyphIcon.Glyph = value;
    }

    public string BadgeLabel
    {
        get => BadgeText.Text;
        set
        {
            BadgeText.Text = value;
            Badge.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    public bool IsSelected
    {
        get => _selected;
        set
        {
            if (_selected == value)
            {
                return;
            }

            _selected = value;
            ApplyVisuals(animate: true);
        }
    }

    /// <summary>切换模式时给图标一次语义动作：办公轻摆、均衡回正、狂暴脉冲、自定义齿轮转一圈。</summary>
    public void PlayGlyphAction()
    {
        if (GlyphIcon.RenderTransform is not CompositeTransform transform)
        {
            transform = new CompositeTransform();
            GlyphIcon.RenderTransform = transform;
            GlyphIcon.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        }

        int mode = Tag is string tag && int.TryParse(tag, out int parsed) ? parsed : 1;

        _glyphRotateHandle?.Cancel();
        _glyphScaleHandle?.Cancel();

        double targetRotation;
        double targetScale;
        double zeta;
        double stiffness;

        switch (mode)
        {
            case 0:
                // 办公：叶子轻摆
                transform.Rotation = -14;
                targetRotation = 0;
                transform.ScaleX = transform.ScaleY = 1.08;
                targetScale = 1.0;
                zeta = 0.5;
                stiffness = 320;
                break;
            case 2:
                // 狂暴：脉冲
                targetRotation = 0;
                transform.ScaleX = transform.ScaleY = 0.82;
                targetScale = 1.0;
                zeta = 0.4;
                stiffness = 520;
                break;
            case 3:
                // 自定义：齿轮转一圈
                transform.Rotation = 0;
                targetRotation = 360;
                targetScale = 1.0;
                zeta = 1.0;
                stiffness = 90;
                break;
            default:
                // 均衡：从轻微偏转回正
                transform.Rotation = 9;
                targetRotation = 0;
                transform.ScaleX = transform.ScaleY = 1.0;
                targetScale = 1.0;
                zeta = 0.6;
                stiffness = 380;
                break;
        }

        _glyphRotateHandle = Spring.Start(transform.Rotation, targetRotation, zeta, stiffness,
            v => transform.Rotation = v);

        if (Math.Abs(transform.ScaleX - targetScale) > 0.001)
        {
            _glyphScaleHandle = Spring.Start(transform.ScaleX, targetScale, zeta, stiffness, v =>
            {
                transform.ScaleX = v;
                transform.ScaleY = v;
            });
        }
    }

    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        Clicked?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is Windows.System.VirtualKey.Space or Windows.System.VirtualKey.Enter)
        {
            Clicked?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }

    private void OnEntered(object sender, PointerRoutedEventArgs e)
    {
        _hovered = true;
        HoverChanged?.Invoke(this, true);
        ApplyVisuals(animate: true);

        if (!_pressed)
        {
            // 悬浮也做果冻抬升：X1.03 / Y1.02，位置轴允许轻微过冲。
            AnimateScale(1.03, 1.02, 0.6, 320);
        }
    }

    private void OnExited(object sender, PointerRoutedEventArgs e)
    {
        _hovered = false;
        HoverChanged?.Invoke(this, false);
        ApplyVisuals(animate: true);

        if (!_pressed)
        {
            AnimateScale(1.0, 1.0, 0.8, 400);
        }
    }

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        _pressed = true;
        Root.CapturePointer(e.Pointer);
        // 果冻按压：非等比挤压，按下不过冲。
        AnimatePress(1.045, 0.955, 1.0, 800);
        ApplyVisuals(animate: true);
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_pressed)
        {
            return;
        }

        _pressed = false;
        try
        {
            Root.ReleasePointerCapture(e.Pointer);
        }
        catch
        {
        }

        // 释放过冲回弹
        AnimatePress(1.0, 1.0, 0.55, 380);
        ApplyVisuals(animate: true);
    }

    private void AnimatePress(double x, double y, double zeta, double stiffness) =>
        AnimateScale(x, y, zeta, stiffness);

    private void AnimateScale(double target, double zeta, double stiffness) =>
        AnimateScale(target, target, zeta, stiffness);

    private void AnimateScale(double x, double y, double zeta, double stiffness)
    {
        if (Root.RenderTransform is not ScaleTransform scale)
        {
            scale = new ScaleTransform();
            Root.RenderTransform = scale;
            Root.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        }

        _scaleXHandle?.Cancel();
        _scaleYHandle?.Cancel();
        _scaleXHandle = Spring.Start(scale.ScaleX, x, zeta, stiffness, v => scale.ScaleX = v);
        _scaleYHandle = Spring.Start(scale.ScaleY, y, zeta, stiffness, v => scale.ScaleY = v);
    }

    /// <summary>主题色切换后由主窗口重刷程序化画刷。</summary>
    public void RefreshThemeColors() => ApplyVisuals(animate: false);

    private void ApplyVisuals(bool animate)
    {
        bool dark = ActualTheme == ElementTheme.Dark;
        Scheme scheme = MaterialColor.Current(dark);

        Windows.UI.Color targetBackground = _selected
            ? scheme.PrimaryContainer.ToColor()
            : scheme.SurfaceContainer.ToColor();

        Windows.UI.Color targetRing = _selected || _keyboardFocused
            ? scheme.Primary.ToColor()
            : Microsoft.UI.Colors.Transparent;

        Windows.UI.Color hover = scheme.OnSurface.ToColor();
        double hoverOpacity = _pressed ? 0.14 : _hovered ? 0.08 : 0.0;

        Windows.UI.Color titleColor = _selected
            ? scheme.OnPrimaryContainer.ToColor()
            : scheme.OnSurface.ToColor();
        Windows.UI.Color subtitleColor = _selected
            ? scheme.OnPrimaryContainer.ToColor()
            : scheme.OnSurfaceVariant.ToColor();
        Windows.UI.Color badgeColor = _selected
            ? scheme.OnPrimaryContainer.ToColor()
            : scheme.SecondaryContainer.ToColor();
        Windows.UI.Color badgeTextColor = _selected
            ? scheme.PrimaryContainer.ToColor()
            : scheme.OnSecondaryContainer.ToColor();

        double targetRadius = _selected ? 20 : _hovered ? 18 : 16;

        if (!animate)
        {
            _background.Color = targetBackground;
            _ringBrush.Color = targetRing;
            _titleBrush.Color = titleColor;
            _subtitleBrush.Color = subtitleColor;
            _glyphBrush.Color = titleColor;
            _badgeBrush.Color = badgeColor;
            _badgeTextBrush.Color = badgeTextColor;
            FocusRing.Opacity = _selected || _keyboardFocused ? 1 : 0;
            // 主题刷新/首次加载时保留当前 hover / pressed 强度，不要凭空熄灭。
            HoverLayer.Opacity = hoverOpacity;
            _cornerRadius = targetRadius;
            ApplyRadius(targetRadius);
            return;
        }

        ThemeAnimator.To(_background, targetBackground);
        ThemeAnimator.To(_ringBrush, targetRing);
        ThemeAnimator.To(_titleBrush, titleColor);
        ThemeAnimator.To(_subtitleBrush, subtitleColor);
        ThemeAnimator.To(_glyphBrush, titleColor);
        ThemeAnimator.To(_badgeBrush, badgeColor);
        ThemeAnimator.To(_badgeTextBrush, badgeTextColor);

        _ringHandle?.Cancel();
        _ringHandle = Spring.Start(FocusRing.Opacity, _selected || _keyboardFocused ? 1 : 0, 1.0, 1600,
            v => FocusRing.Opacity = v);

        _hoverHandle?.Cancel();
        _hoverHandle = Spring.Start(HoverLayer.Opacity, hoverOpacity, 1.0, 1600, v => HoverLayer.Opacity = v);
        _hoverBrush.Color = hover;

        // 圆角 morph 逐帧插值。
        double from = _cornerRadius;
        _radiusHandle?.Cancel();
        _radiusHandle = Spring.Start(0, 1, 0.9, 700, p =>
        {
            double r = from + (targetRadius - from) * p;
            _cornerRadius = r;
            ApplyRadius(r);
        });

    }

    private void ApplyRadius(double radius)
    {
        Root.CornerRadius = new CornerRadius(radius);
        HoverLayer.CornerRadius = new CornerRadius(radius);
        // FocusRing 在 Root 内部缩进 4，圆角必须减 4，才能保持内外同心。
        FocusRing.CornerRadius = new CornerRadius(Math.Max(0, radius - 4));
    }
}

using MechControl.Motion;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace MechControl.Controls;

/// <summary>
/// M3E 形变按钮：默认胶囊（圆角 = 高度/2），按下后 morph 成圆角矩形（默认 12dp），
/// 释放回弹。圆角逐帧插值，不改变布局。
/// </summary>
public sealed class MorphButton : Button
{
    private double _currentRadius;
    private bool _pressed;
    private bool _selected;

    public MorphButton()
    {
        Loaded += (_, _) => SetRadiusImmediate(_selected && KeepMorphedWhenSelected ? PressedRadius : IdleRadius);
        SizeChanged += (_, _) =>
        {
            if (!_pressed && !_selected)
            {
                SetRadiusImmediate(IdleRadius);
            }
        };
    }

    /// <summary>静息圆角。0 表示胶囊（高度/2）；大于 0 时使用固定圆角。</summary>
    public double IdleCornerRadius { get; set; }

    /// <summary>按下/选中时的圆角。0 表示按高度自动查表（<48→8 / 48–63→12 / ≥64→16）。</summary>
    public double MorphRadius { get; set; }

    private double PressedRadius => MorphRadius > 0
        ? MorphRadius
        : ActualHeight switch
        {
            >= 64 => 16,
            >= 48 => 12,
            _ => 8
        };

    /// <summary>选中态是否保持形变后的形状。</summary>
    public bool KeepMorphedWhenSelected { get; set; }

    public bool IsMorphedSelected
    {
        get => _selected;
        set
        {
            if (_selected == value)
            {
                return;
            }

            _selected = value;
            if (KeepMorphedWhenSelected && !_pressed)
            {
                AnimateRadius(value ? PressedRadius : IdleRadius);
            }
        }
    }

    private double IdleRadius => IdleCornerRadius > 0
        ? IdleCornerRadius
        : (ActualHeight > 0 ? ActualHeight / 2 : 20);

    protected override void OnPointerPressed(PointerRoutedEventArgs e)
    {
        base.OnPointerPressed(e);
        _pressed = true;
        AnimateRadius(PressedRadius);
    }

    protected override void OnPointerReleased(PointerRoutedEventArgs e)
    {
        base.OnPointerReleased(e);
        Release();
    }

    protected override void OnPointerCanceled(PointerRoutedEventArgs e)
    {
        base.OnPointerCanceled(e);
        Release();
    }

    protected override void OnPointerCaptureLost(PointerRoutedEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        Release();
    }

    private void Release()
    {
        if (!_pressed)
        {
            return;
        }

        _pressed = false;
        double target = KeepMorphedWhenSelected && _selected ? PressedRadius : IdleRadius;
        AnimateRadius(target);
    }

    private void SetRadiusImmediate(double radius)
    {
        _currentRadius = radius;
        CornerRadius = new CornerRadius(radius);
    }

    private void AnimateRadius(double target)
    {
        double from = _currentRadius;
        // 目标 = 空闲形状时用释放参数（0.8/380），进入形变时用临界阻尼（1.0/800）。
        bool releasing = Math.Abs(target - IdleRadius) < 0.5;
        double zeta = releasing ? 0.8 : 1.0;
        double stiffness = releasing ? 380 : 800;

        Spring.Start(0, 1, zeta, stiffness, p =>
        {
            _currentRadius = from + (target - from) * p;
            CornerRadius = new CornerRadius(_currentRadius);
        });
    }
}

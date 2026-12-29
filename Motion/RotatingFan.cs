using System;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace MechControl.Motion;

/// <summary>
/// 按真实转速旋转的风扇图标。
/// 角速度 = rpm / 60 × 360 × visualScale；
/// 起转/停转用 ζ0.9 的角速度弹簧做惯性，0 RPM 收敛后自动解绑渲染回调。
/// </summary>
public sealed class RotatingFan : IDisposable
{
    private const double Zeta = 0.9;
    private const double Stiffness = 50;
    private const double MaxFrameDelta = 0.05;

    private readonly RotateTransform _rotate;
    private readonly double _visualScale;

    private double _rpm;
    private double _targetVelocity;
    private double _velocity;
    private double _velocityRate;
    private double _angle;
    private long _lastTimestamp;
    private bool _attached;
    private bool _disposed;

    public RotatingFan(UIElement element, double visualScale = 0.02)
    {
        ArgumentNullException.ThrowIfNull(element);
        _visualScale = visualScale;
        element.RenderTransformOrigin = new Point(0.5, 0.5);

        if (element.RenderTransform is RotateTransform existing)
        {
            _rotate = existing;
        }
        else if (element.RenderTransform is TransformGroup group)
        {
            _rotate = new RotateTransform();
            group.Children.Add(_rotate);
        }
        else
        {
            _rotate = new RotateTransform();
            element.RenderTransform = _rotate;
        }
    }

    /// <summary>实际风扇转速。设置为 0 时会按惯性减速停住。</summary>
    public double Rpm
    {
        get => _rpm;
        set
        {
            _rpm = Math.Max(0, value);
            _targetVelocity = _rpm / 60.0 * 360.0 * _visualScale;

            if (_targetVelocity > 0.001 || Math.Abs(_velocity) > 0.001)
            {
                EnsureAttached();
            }
        }
    }

    private void EnsureAttached()
    {
        if (_attached || _disposed)
        {
            return;
        }

        _lastTimestamp = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnRendering;
        _attached = true;
    }

    private void OnRendering(object? sender, object args)
    {
        long now = Stopwatch.GetTimestamp();
        double delta = (now - _lastTimestamp) / (double)Stopwatch.Frequency;
        _lastTimestamp = now;

        if (delta <= 0 || delta > MaxFrameDelta)
        {
            delta = 1.0 / 60.0;
        }

        double damping = 2.0 * Zeta * Math.Sqrt(Stiffness);
        double acceleration = Stiffness * (_targetVelocity - _velocity) - damping * _velocityRate;
        _velocityRate += acceleration * delta;
        _velocity += _velocityRate * delta;

        _angle = (_angle + _velocity * delta) % 360.0;
        _rotate.Angle = _angle;

        if (_targetVelocity <= 0.001 &&
            Math.Abs(_velocity) < 0.5 &&
            Math.Abs(_velocityRate) < 0.5)
        {
            _velocity = 0;
            _velocityRate = 0;
            Detach();
        }
    }

    /// <summary>页面隐藏时停止渲染，保留当前角度。</summary>
    public void Suspend()
    {
        _velocity = 0;
        _velocityRate = 0;
        Detach();
    }

    private void Detach()
    {
        if (!_attached)
        {
            return;
        }

        _attached = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    public void Dispose()
    {
        _disposed = true;
        Detach();
    }
}

using System;
using System.Diagnostics;
using Microsoft.UI.Xaml.Media;

namespace MechControl.Motion;

/// <summary>
/// 逐帧弹簧积分。半隐式欧拉，固定 1/240 s 子步，与刷新率解耦。
/// 收敛后自动注销 CompositionTarget.Rendering，不空转。
/// </summary>
public sealed class Spring
{
    /// <summary>动画句柄：新动画开始前取消旧句柄，避免多条弹簧同时写同一属性。</summary>
    public sealed class Handle
    {
        internal bool Cancelled;
        public void Cancel() => Cancelled = true;
    }

    private const double SubStep = 1.0 / 240.0;
    private const double MaxFrameDelta = 0.05;

    private readonly double _target;
    private readonly double _start;
    private readonly double _zeta;
    private readonly double _stiffness;
    private readonly Action<double> _apply;
    private readonly Action? _completed;

    private double _value;
    private double _velocity;
    private long _lastTimestamp;
    private bool _attached;
    private Handle? _handle;

    private Spring(double from, double to, double zeta, double stiffness,
        Action<double> apply, Action? completed)
    {
        _value = from;
        _start = from;
        _target = to;
        _zeta = zeta;
        _stiffness = stiffness;
        _apply = apply;
        _completed = completed;
    }

    public static Handle Start(double from, double to, double zeta, double stiffness,
        Action<double> apply, Action? completed = null)
    {
        var handle = new Handle();
        var spring = new Spring(from, to, zeta, stiffness, apply, completed)
        {
            _handle = handle
        };
        spring.Attach();
        return handle;
    }

    private void Attach()
    {
        _lastTimestamp = Stopwatch.GetTimestamp();
        _attached = true;
        CompositionTarget.Rendering += OnRendering;
    }

    private void OnRendering(object? sender, object args)
    {
        if (_handle is { Cancelled: true })
        {
            Detach();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double delta = (now - _lastTimestamp) / (double)Stopwatch.Frequency;
        _lastTimestamp = now;

        if (delta <= 0 || delta > MaxFrameDelta)
        {
            delta = 1.0 / 60.0;
        }

        double damping = 2.0 * _zeta * Math.Sqrt(_stiffness);
        double remaining = delta;

        while (remaining > 0)
        {
            double step = Math.Min(remaining, SubStep);
            double acceleration = -_stiffness * (_value - _target) - damping * _velocity;
            _velocity += acceleration * step;
            _value += _velocity * step;
            remaining -= step;
        }

        _apply(_value);

        // 相对收敛判据：小振幅动画（按压 1.045、state layer 0.08）也能完整播放。
        double amplitude = Math.Abs(_target - _start);
        double positionEpsilon = Math.Max(1e-4, amplitude * 0.002);
        double velocityEpsilon = Math.Max(1e-4, positionEpsilon * Math.Sqrt(_stiffness));

        if (Math.Abs(_value - _target) < positionEpsilon && Math.Abs(_velocity) < velocityEpsilon)
        {
            _apply(_target);
            Detach();
            _completed?.Invoke();
        }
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
}

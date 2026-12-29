using System;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace MechControl.Motion;

/// <summary>
/// 分段切换的统一液态指示器。
/// 几何：背景块 = 目标槽位（宽高与按钮完全一致），边距由容器 Padding 控制。
/// 动效：只动 X 一条弹簧（ζ0.62 / k520，允许轻微过冲）；宽度直接贴住槽位，
/// 不做宽度弹簧、不做缩放。重复调用是幂等的：主题刷新、重新布局、快速连点
/// 都不会让胶囊变窄或停在中间，动画结束一定与按钮同宽同位。
/// 布局尚未测量时自动等下一次 LayoutUpdated，不会把指示器留在 XAML 初始位置。
/// </summary>
public static class SegmentPill
{
    private sealed class State
    {
        public FrameworkElement Host = null!;
        public Button? Target;
        public TranslateTransform? Offset;
        public Spring.Handle? Handle;
        public EventHandler<object>? Retry;
        public bool Animate;
    }

    private static readonly ConditionalWeakTable<Border, State> States = new();
    private static readonly ConditionalWeakTable<Border, object> Placed = new();

    /// <summary>背景块的 X 与宽度；宽度永远等于目标槽宽。</summary>
    public static (double X, double Width) ComputeGeometry(Button target, FrameworkElement host)
    {
        Point origin = target.TransformToVisual(host).TransformPoint(new Point(0, 0));
        return (origin.X, target.ActualWidth);
    }

    public static void Move(
        Border pill,
        FrameworkElement host,
        Button target,
        TranslateTransform offset,
        bool animate)
    {
        State state = States.GetOrCreateValue(pill);
        state.Host = host;
        state.Target = target;
        state.Offset = offset;
        state.Animate = animate;

        if (target.ActualWidth <= 0 || host.ActualWidth <= 0)
        {
            if (state.Retry is null)
            {
                state.Retry = (_, _) => Retry(pill, state);
                host.LayoutUpdated += state.Retry;
            }

            return;
        }

        DetachRetry(state);
        Apply(pill, state);
    }

    private static void Retry(Border pill, State state)
    {
        if (state.Target is not { ActualWidth: > 0 } || state.Host.ActualWidth <= 0)
        {
            return;
        }

        DetachRetry(state);
        Apply(pill, state);
    }

    private static void DetachRetry(State state)
    {
        if (state.Retry is null)
        {
            return;
        }

        state.Host.LayoutUpdated -= state.Retry;
        state.Retry = null;
    }

    private static void Apply(Border pill, State state)
    {
        Button target = state.Target!;
        (double x, double width) = ComputeGeometry(target, state.Host);
        pill.Visibility = Visibility.Visible;

        // 宽度不参与动画：立刻等于槽宽，杜绝“动画结束比按钮窄/宽”。
        pill.Width = width;

        bool first = !Placed.TryGetValue(pill, out _);
        if (first)
        {
            Placed.Add(pill, new object());
        }

        state.Handle?.Cancel();
        state.Handle = null;

        TranslateTransform offset = state.Offset!;
        if (!state.Animate || first || Math.Abs(offset.X - x) < 0.01)
        {
            offset.X = x;
            return;
        }

        state.Handle = Spring.Start(offset.X, x, 0.62, 520, v => offset.X = v);
    }
}

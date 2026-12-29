using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace MechControl.Motion;

/// <summary>
/// M3E 指腹挤压 + 悬停抬升：
/// hover 1.012；按下 X1.045 / Y0.955（ζ=1.0 不过冲）；释放 ζ=0.55 过冲回弹。
/// 同一元素只注册一次；自定义了自己 RenderTransform 的按钮先 Suppress。
/// </summary>
public static class PressFeedback
{
    private sealed class State
    {
        public State(FrameworkElement element, ScaleTransform scale)
        {
            Element = element;
            Scale = scale;
        }

        public FrameworkElement Element { get; }
        public ScaleTransform Scale { get; }
        public double PressedX { get; init; } = 1.045;
        public double PressedY { get; init; } = 0.955;
        public double HoverScale { get; init; } = 1.012;
        public bool Hovered;
        public bool Pressed;
        public bool Suppressed;
        public Spring.Handle? HandleX;
        public Spring.Handle? HandleY;
    }

    private static readonly ConditionalWeakTable<FrameworkElement, State> Registry = new();

    /// <summary>
    /// 声明该按钮不参与全局按压缩放（分段控件的槽位按钮）。
    /// 独立滑块背景不动，按钮一旦缩放，状态层高光就会比背景小一圈。
    /// </summary>
    public static readonly DependencyProperty SuppressProperty =
        DependencyProperty.RegisterAttached("Suppress", typeof(bool), typeof(PressFeedback),
            new PropertyMetadata(false));

    public static void SetSuppress(DependencyObject element, bool value) =>
        element.SetValue(SuppressProperty, value);

    public static bool GetSuppress(DependencyObject element) =>
        (bool)element.GetValue(SuppressProperty);

    /// <summary>声明该元素自己接管 RenderTransform，全局挂载时不要覆盖。</summary>
    public static void Suppress(FrameworkElement element)
    {
        if (Registry.TryGetValue(element, out State? state))
        {
            state.Suppressed = true;
            return;
        }

        Registry.Add(element, new State(element, new ScaleTransform()) { Suppressed = true });
    }

    public static void Attach(FrameworkElement element,
        double pressedX = 1.045, double pressedY = 0.955)
    {
        // XAML 标记了 Suppress 的按钮（分段槽位）永远不挂缩放。
        if (GetSuppress(element))
        {
            Suppress(element);
            return;
        }

        if (Registry.TryGetValue(element, out _))
        {
            // 已经挂过或已被元素自己接管，保持现状，避免两条弹簧抢同一属性。
            return;
        }

        ScaleTransform scale = element.RenderTransform as ScaleTransform ?? new ScaleTransform();
        element.RenderTransform = scale;
        element.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);

        var state = new State(element, scale)
        {
            PressedX = pressedX,
            PressedY = pressedY
        };
        Registry.Add(element, state);

        // ButtonBase 会在类处理阶段标记 PointerPressed/Released 为 Handled，
        // 普通 += 收不到事件，按压反馈会完全失效；必须 handledEventsToo: true。
        element.AddHandler(UIElement.PointerEnteredEvent,
            new PointerEventHandler((_, _) =>
            {
                state.Hovered = true;
                if (!state.Pressed)
                {
                    AnimateScale(state, state.HoverScale, state.HoverScale, 0.8, 420);
                }
            }), true);

        element.AddHandler(UIElement.PointerExitedEvent,
            new PointerEventHandler((_, _) =>
            {
                state.Hovered = false;
                if (!state.Pressed)
                {
                    AnimateScale(state, 1.0, 1.0, 0.8, 420);
                }
            }), true);

        element.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler((_, e) =>
            {
                state.Pressed = true;
                element.CapturePointer(e.Pointer);
                // 果冻挤压：非等比，按下临界阻尼不过冲。
                AnimateScale(state, pressedX, pressedY, 1.0, 800);
            }), true);

        void Release()
        {
            if (!state.Pressed)
            {
                return;
            }

            state.Pressed = false;
            element.ReleasePointerCaptures();
            double target = state.Hovered ? state.HoverScale : 1.0;
            // 释放过冲回弹。
            AnimateScale(state, target, target, 0.55, 380);
        }

        element.AddHandler(UIElement.PointerReleasedEvent,
            new PointerEventHandler((_, _) => Release()), true);
        element.AddHandler(UIElement.PointerCanceledEvent,
            new PointerEventHandler((_, _) => Release()), true);
        element.AddHandler(UIElement.PointerCaptureLostEvent,
            new PointerEventHandler((_, _) => Release()), true);
    }

    /// <summary>给整棵可视树里的按钮补挂反馈；已挂过的自动跳过。</summary>
    public static void AttachAll(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);

            if (child is Button or ToggleButton && !GetSuppress(child) &&
                (!Registry.TryGetValue((FrameworkElement)child, out State? existing) ||
                 !existing.Suppressed))
            {
                Attach((FrameworkElement)child);
            }

            AttachAll(child);
        }
    }

    private static void AnimateScale(State state,
        double targetX, double targetY, double zeta, double stiffness)
    {
        state.HandleX?.Cancel();
        state.HandleY?.Cancel();
        state.HandleX = Spring.Start(state.Scale.ScaleX, targetX, zeta, stiffness,
            v => state.Scale.ScaleX = v);
        state.HandleY = Spring.Start(state.Scale.ScaleY, targetY, zeta, stiffness,
            v => state.Scale.ScaleY = v);
    }
}

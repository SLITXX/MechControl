using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MechControl.Motion;

/// <summary>
/// 主题色过渡：颜色与透明度一律 effects 弹簧（ζ=1.0），禁止过冲。
/// 每个画刷单独保存句柄，连续换色时先取消旧弹簧，避免两条动画抢同一颜色。
/// </summary>
public static class ThemeAnimator
{
    private sealed class AnimationState
    {
        public Spring.Handle? Handle;
    }

    private static readonly ConditionalWeakTable<SolidColorBrush, AnimationState> States = new();

    public static void To(SolidColorBrush brush, Color target, double stiffness = 1600)
    {
        try
        {
            // 画刷只能在创建它的 UI 线程上修改。
            if (!brush.DispatcherQueue.HasThreadAccess)
            {
                return;
            }

            Color from = brush.Color;
            if (from.R == target.R && from.G == target.G && from.B == target.B && from.A == target.A)
            {
                return;
            }

            AnimationState state = States.GetOrCreateValue(brush);
            state.Handle?.Cancel();
            state.Handle = Spring.Start(0, 1, 1.0, stiffness, p =>
            {
                try
                {
                    brush.Color = Color.FromArgb(
                        (byte)(from.A + (target.A - from.A) * p),
                        (byte)(from.R + (target.R - from.R) * p),
                        (byte)(from.G + (target.G - from.G) * p),
                        (byte)(from.B + (target.B - from.B) * p));
                }
                catch
                {
                    // 元素已卸载或画刷已冻结时静默停止。
                }
            });
        }
        catch
        {
        }
    }
}

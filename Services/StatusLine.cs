using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MechControl.Services;

/// <summary>
/// 页面底部状态行：只显示失败 / 阻断信息，常规成功日志不再占用底部空间。
/// 清空时必须 Collapsed——空 TextBlock 仍会被 StackPanel.Spacing 计入间距。
/// </summary>
internal static class StatusLine
{
    public static void Error(TextBlock target, string message)
    {
        target.Text = message;
        target.Visibility = Visibility.Visible;
    }

    public static void Clear(TextBlock target)
    {
        target.Text = string.Empty;
        target.Visibility = Visibility.Collapsed;
    }
}

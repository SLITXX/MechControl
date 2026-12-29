using System;
using System.Threading.Tasks;

namespace MechControl.Controls;

/// <summary>全局 M3E 对话框入口：走 MainWindow 里的 M3DialogHost。</summary>
public static class M3Dialog
{
    public static Task<bool> ShowAsync(string title, object content,
        string primaryText, string closeText)
    {
        return ShowAsync(title, content, primaryText, closeText, out _);
    }

    public static Task<bool> ShowAsync(string title, object content,
        string primaryText, string closeText, out Action dismiss)
    {
        MainWindow? window = App.CurrentWindow;
        if (window is null)
        {
            dismiss = static () => { };
            return Task.FromResult(false);
        }

        return window.AppDialogHost.ShowAsync(title, content, primaryText, closeText, out dismiss);
    }
}

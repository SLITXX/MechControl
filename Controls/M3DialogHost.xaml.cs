using System;
using System.Threading.Tasks;
using MechControl.Motion;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace MechControl.Controls;

/// <summary>
/// 应用内 M3E 对话框：遮罩淡入 + 面板 0.94→1 弹簧入场，Esc/遮罩取消。
/// 全窗口覆盖，不弹系统 ContentDialog，避免 Fluent 默认动效与圆角。
/// </summary>
public sealed partial class M3DialogHost : UserControl
{
    private TaskCompletionSource<bool>? _completion;
    private Control? _previousFocus;
    private Spring.Handle? _scrimHandle;
    private Spring.Handle? _scaleHandle;
    private Spring.Handle? _fadeHandle;
    private int _generation;

    public M3DialogHost()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, new KeyEventHandler(OnKeyDown), true);
    }

    public bool IsOpen => _completion is not null;

    public Task<bool> ShowAsync(string title, object content,
        string primaryText, string closeText, out Action dismiss)
    {
        // 连续调用时先结算上一条，保证同一时间只有一个结果。
        TaskCompletionSource<bool>? previous = _completion;
        _completion = null;
        previous?.TrySetResult(false);

        var completion = new TaskCompletionSource<bool>();
        _completion = completion;
        _previousFocus = XamlRoot is not null
            ? FocusManager.GetFocusedElement(XamlRoot) as Control
            : null;

        int generation = ++_generation;
        Root.IsHitTestVisible = true;
        TitleText.Text = title;
        BodyHost.Content = NormalizeContent(content);
        PrimaryButton.Content = primaryText;
        CloseButton.Content = closeText;

        Root.Visibility = Visibility.Visible;
        Scrim.Opacity = 0;
        PanelScale.ScaleX = 0.94;
        PanelScale.ScaleY = 0.94;
        Panel.Opacity = 0;

        _scrimHandle?.Cancel();
        _scaleHandle?.Cancel();
        _fadeHandle?.Cancel();
        _scrimHandle = Spring.Start(0, 1, 1.0, 1600, v => Scrim.Opacity = v);
        _scaleHandle = Spring.Start(0.94, 1.0, 0.7, 620, v =>
        {
            PanelScale.ScaleX = v;
            PanelScale.ScaleY = v;
        });
        _fadeHandle = Spring.Start(0, 1, 1.0, 1600, v => Panel.Opacity = v);

        dismiss = () => Close(generation, false);

        DispatcherQueue.TryEnqueue(() =>
        {
            if (generation == _generation && IsOpen)
            {
                PrimaryButton.Focus(FocusState.Programmatic);
            }
        });

        return completion.Task;
    }

    private static object NormalizeContent(object content)
    {
        if (content is string text)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = 13,
                Opacity = 0.82,
                TextWrapping = TextWrapping.Wrap
            };
        }

        return content;
    }

    private void Primary_Click(object sender, RoutedEventArgs e) => Close(_generation, true);

    private void Close_Click(object sender, RoutedEventArgs e) => Close(_generation, false);

    private void Scrim_Tapped(object sender, TappedRoutedEventArgs e) => Close(_generation, false);

    private void Panel_Tapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && IsOpen)
        {
            Close(_generation, false);
            e.Handled = true;
        }
    }

    private void Close(int generation, bool result)
    {
        if (generation != _generation)
        {
            return;
        }

        TaskCompletionSource<bool>? completion = _completion;
        if (completion is null)
        {
            return;
        }

        _completion = null;
        completion.TrySetResult(result);

        // 退出：遮罩淡出、面板轻微回缩；用 generation 防止旧回调收起新对话框。
        _scrimHandle?.Cancel();
        _scaleHandle?.Cancel();
        _fadeHandle?.Cancel();
        _scrimHandle = Spring.Start(Scrim.Opacity, 0, 1.0, 1600, v => Scrim.Opacity = v);
        _scaleHandle = Spring.Start(PanelScale.ScaleX, 0.96, 0.8, 500, v =>
        {
            PanelScale.ScaleX = v;
            PanelScale.ScaleY = v;
        });
        _fadeHandle = Spring.Start(Panel.Opacity, 0, 1.0, 1600, v => Panel.Opacity = v,
            () =>
            {
                if (generation != _generation || _completion is not null)
                {
                    return;
                }

                Root.Visibility = Visibility.Collapsed;
                _previousFocus?.Focus(FocusState.Programmatic);
            });

        Root.IsHitTestVisible = false;
    }
}

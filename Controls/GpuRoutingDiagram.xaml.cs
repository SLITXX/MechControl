using System;
using MechControl.Motion;
using MechControl.Services;
using MechControl.Theme;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MechControl.Controls;

/// <summary>
/// 显卡切换链路图：核显 / 独显 → MUX → 内屏。
/// 当前模式走 primary，未参与的一路灰掉；混合模式下独显支路用 secondary 虚线。
/// 颜色变化走 effects 弹簧（ζ=1.0），不做几何动画。
/// </summary>
public sealed partial class GpuRoutingDiagram : UserControl
{
    private enum NodeState
    {
        Muted,
        Secondary,
        Primary
    }

    private enum WireState
    {
        Muted,
        Secondary,
        Primary
    }

    /// <summary>一个节点的三支画刷；集中创建，颜色变化时只改 Color。</summary>
    private sealed class NodeVisual
    {
        public SolidColorBrush Background { get; } = new();
        public SolidColorBrush Foreground { get; } = new();
        public SolidColorBrush Border { get; } = new();
    }

    private readonly NodeVisual _igpu = new();
    private readonly NodeVisual _dgpu = new();
    private readonly NodeVisual _mux = new();
    private readonly NodeVisual _screen = new();

    private readonly SolidColorBrush _igpuWire = new();
    private readonly SolidColorBrush _dgpuWire = new();
    private readonly SolidColorBrush _trunkWire = new();
    private readonly SolidColorBrush _linkWire = new();

    private GpuMode? _mode;

    public GpuRoutingDiagram()
    {
        InitializeComponent();

        IgpuNode.Background = _igpu.Background;
        IgpuNode.BorderBrush = _igpu.Border;
        IgpuIcon.Foreground = _igpu.Foreground;
        IgpuText.Foreground = _igpu.Foreground;

        DgpuNode.Background = _dgpu.Background;
        DgpuNode.BorderBrush = _dgpu.Border;
        DgpuIcon.Foreground = _dgpu.Foreground;
        DgpuText.Foreground = _dgpu.Foreground;

        MuxNode.Background = _mux.Background;
        MuxNode.BorderBrush = _mux.Border;
        MuxIcon.Foreground = _mux.Foreground;
        MuxText.Foreground = _mux.Foreground;

        ScreenNode.Background = _screen.Background;
        ScreenNode.BorderBrush = _screen.Border;
        ScreenIcon.Foreground = _screen.Foreground;
        ScreenText.Foreground = _screen.Foreground;

        IgpuWire.Stroke = _igpuWire;
        DgpuWire.Stroke = _dgpuWire;
        TrunkWire.Stroke = _trunkWire;
        LinkWire.Background = _linkWire;

        Loaded += (_, _) =>
        {
            UpdateWireGeometry();
            ApplyVisuals(animate: false);
        };
        ActualThemeChanged += (_, _) => ApplyVisuals(animate: false);
    }

    /// <summary>强调色切换后由页面调用，重算节点与连线的程序化颜色。</summary>
    public void RefreshThemeColors() => ApplyVisuals(animate: true);

    /// <summary>由页面在读取 / 写入后调用；null 表示读取失败、链路未知。</summary>
    public void SetMode(GpuMode? mode)
    {
        if (_mode == mode)
        {
            return;
        }

        _mode = mode;
        ApplyVisuals(animate: IsLoaded);
    }

    /// <summary>连接线是 Line，不参与 Grid 布局，按实际宽度重算端点。</summary>
    private void LeftWires_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateWireGeometry();
    }

    private void UpdateWireGeometry()
    {
        double width = LeftWires.ActualWidth;
        if (width < 4)
        {
            return;
        }

        // 行高固定 56 / 24 / 56：两个源节点中心在 y=28 与 y=108，MUX 中心在 y=68。
        double x = width - 1.25;
        const double topY = 28;
        const double bottomY = 108;

        IgpuWire.X1 = 0;
        IgpuWire.Y1 = topY;
        IgpuWire.X2 = x;
        IgpuWire.Y2 = topY;

        DgpuWire.X1 = 0;
        DgpuWire.Y1 = bottomY;
        DgpuWire.X2 = x;
        DgpuWire.Y2 = bottomY;

        TrunkWire.X1 = x;
        TrunkWire.Y1 = topY;
        TrunkWire.X2 = x;
        TrunkWire.Y2 = bottomY;
    }

    private void ApplyVisuals(bool animate)
    {
        Scheme scheme = MaterialColor.Current(ActualTheme == ElementTheme.Dark);

        NodeState igpuState;
        NodeState dgpuState;
        WireState igpuWireState;
        WireState dgpuWireState;
        bool dashed;

        switch (_mode)
        {
            case GpuMode.Hybrid:
                igpuState = NodeState.Primary;
                dgpuState = NodeState.Secondary;
                igpuWireState = WireState.Primary;
                dgpuWireState = WireState.Secondary;
                dashed = true;
                PathCaption.Text = "当前路径：核显 → MUX → 内屏；独显按需渲染，画面经 MUX 输出。";
                break;

            case GpuMode.Discrete:
                igpuState = NodeState.Muted;
                dgpuState = NodeState.Primary;
                igpuWireState = WireState.Muted;
                dgpuWireState = WireState.Primary;
                dashed = false;
                PathCaption.Text = "当前路径：独显 → MUX → 内屏；核显被绕过，游戏延迟最低。";
                break;

            case GpuMode.Integrated:
                igpuState = NodeState.Primary;
                dgpuState = NodeState.Muted;
                igpuWireState = WireState.Primary;
                dgpuWireState = WireState.Muted;
                dashed = false;
                PathCaption.Text = "当前路径：核显 → MUX → 内屏；独显已关闭，续航最长。";
                break;

            default:
                igpuState = NodeState.Muted;
                dgpuState = NodeState.Muted;
                igpuWireState = WireState.Muted;
                dgpuWireState = WireState.Muted;
                dashed = false;
                PathCaption.Text = "无法读取固件模式，链路状态未知。";
                break;
        }

        bool pathActive = _mode is not null;
        NodeState muxState = pathActive ? NodeState.Primary : NodeState.Muted;
        NodeState screenState = pathActive ? NodeState.Primary : NodeState.Muted;
        WireState trunkState = pathActive ? WireState.Primary : WireState.Muted;
        WireState linkState = pathActive ? WireState.Primary : WireState.Muted;

        ApplyNode(_igpu, IgpuNode, IgpuIcon, IgpuText, igpuState, scheme, animate);
        ApplyNode(_dgpu, DgpuNode, DgpuIcon, DgpuText, dgpuState, scheme, animate);
        ApplyNode(_mux, MuxNode, MuxIcon, MuxText, muxState, scheme, animate);
        ApplyNode(_screen, ScreenNode, ScreenIcon, ScreenText, screenState, scheme, animate);

        ApplyColor(_igpuWire, WireColor(igpuWireState, scheme), animate);
        ApplyColor(_dgpuWire, WireColor(dgpuWireState, scheme), animate);
        ApplyColor(_trunkWire, WireColor(trunkState, scheme), animate);
        ApplyColor(_linkWire, WireColor(linkState, scheme), animate);

        DgpuWire.StrokeDashArray = dashed
            ? new DoubleCollection { 1.5, 1.8 }
            : new DoubleCollection();
    }

    private static void ApplyNode(
        NodeVisual visual,
        Border node,
        FontIcon icon,
        TextBlock text,
        NodeState state,
        Scheme scheme,
        bool animate)
    {
        Color background = state switch
        {
            NodeState.Primary => scheme.PrimaryContainer.ToColor(),
            NodeState.Secondary => scheme.SecondaryContainer.ToColor(),
            _ => scheme.SurfaceContainerHigh.ToColor()
        };

        Color foreground = state switch
        {
            NodeState.Primary => scheme.OnPrimaryContainer.ToColor(),
            NodeState.Secondary => scheme.OnSecondaryContainer.ToColor(),
            _ => scheme.OnSurfaceVariant.ToColor()
        };

        Color border = state switch
        {
            NodeState.Primary => scheme.Primary.ToColor(),
            NodeState.Secondary => scheme.Secondary.ToColor(),
            _ => scheme.OutlineVariant.ToColor()
        };

        ApplyColor(visual.Background, background, animate);
        ApplyColor(visual.Foreground, foreground, animate);
        ApplyColor(visual.Border, border, animate);

        node.Opacity = state == NodeState.Muted ? 0.8 : 1.0;
        icon.Foreground = visual.Foreground;
        text.Foreground = visual.Foreground;
    }

    private static Color WireColor(WireState state, Scheme scheme) => state switch
    {
        WireState.Primary => scheme.Primary.ToColor(),
        WireState.Secondary => scheme.Secondary.ToColor(),
        _ => scheme.OutlineVariant.ToColor()
    };

    private static void ApplyColor(SolidColorBrush brush, Color target, bool animate)
    {
        if (animate)
        {
            ThemeAnimator.To(brush, target);
            return;
        }

        brush.Color = target;
    }
}

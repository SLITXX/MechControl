using System;
using System.Collections.Generic;
using System.Linq;
using MechControl.Motion;
using MechControl.Services;
using MechControl.Theme;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using ShapesPath = Microsoft.UI.Xaml.Shapes.Path;

namespace MechControl.Controls;

/// <summary>
/// 自动化路由：左侧触发事件、右侧配置槽，用贝塞尔连线表达“什么时候自动切到哪个配置”。
/// 连线可在事件与配置之间拖动改接；端点点按切换该条规则启用/停用。
/// </summary>
public sealed partial class AutomationRoutingView : UserControl
{
    private const double ProfileRowHeight = 96;
    private const double ProfileSpacing = 8;
    // 事件行和配置卡共用同一套行高/间距，事件中心线与前四张配置卡严格对齐。
    private const double TriggerRowHeight = ProfileRowHeight;
    private const double TriggerSpacing = ProfileSpacing;
    private const double DiagramHeight = 512;

    private static readonly (AutomationTrigger Trigger, string Name, string Glyph)[] TriggerDefs =
    {
        (AutomationTrigger.PluggedIn, "插电", ""),
        (AutomationTrigger.OnBattery, "用电池", ""),
        (AutomationTrigger.Resume, "唤醒", ""),
        (AutomationTrigger.Unlock, "解锁", "")
    };

    private sealed class TriggerRow
    {
        public required AutomationTrigger Trigger;
        public required Button Root;
        public required Button DotButton;
        public required TextBlock Subtitle;
        public required Border Dot;
    }

    private sealed class ProfileCard
    {
        public required int Index;
        public required Button Root;
        public required Border Dot;
    }

    private sealed class LineVisual
    {
        public required AutomationTrigger Trigger;
        public int TargetIndex;
        public required ShapesPath Path;
        public required ShapesPath Hit;
        public required PathFigure Figure;
        public required BezierSegment Segment;
        public required PathFigure HitFigure;
        public required BezierSegment HitSegment;
        public double StartY;
        public double EndY;
        public bool Enabled;
        public Spring.Handle? MoveSpring;
        public Spring.Handle? OpacitySpring;
    }

    private readonly List<TriggerRow> _triggerRows = new();
    private readonly List<ProfileCard> _profileCards = new();
    private readonly Dictionary<AutomationTrigger, LineVisual> _lines = new();

    private ProfileStore? _profiles;
    private AutomationService? _automation;

    private AutomationTrigger? _selectedTrigger;
    private AutomationTrigger? _hoverTrigger;
    private int? _hoverProfile;

    private AutomationTrigger? _dragTrigger;
    private uint _dragPointerId;
    private Point _pressPoint;
    private bool _dragging;
    private ShapesPath? _ghostPath;
    private int _dropProfile = -1;

    private bool _suppressRulesChanged;
    private bool _attached;
    private bool _revealed;
    private Spring.Handle? _revealHandle;
    private bool _bodyExpanded;
    private double _bodyProgress;
    private double _bodyTarget;
    private Spring.Handle? _bodyHandle;

    public AutomationRoutingView()
    {
        InitializeComponent();

        PressFeedback.Attach(DisconnectButton, 1.04, 0.96);
        PressFeedback.Attach(BodyToggle, 1.04, 0.96);
        SetBodyChevron(0);

        // 拖动统一由 RouteGrid 捕获：事件行的 Button 自己也会抢指针，
        // 在行上监听 PointerMoved 会收不到后续移动。
        RouteGrid.AddHandler(UIElement.PointerMovedEvent,
            new PointerEventHandler(TriggerRow_PointerMoved), true);
        RouteGrid.AddHandler(UIElement.PointerReleasedEvent,
            new PointerEventHandler(TriggerRow_PointerReleased), true);
        RouteGrid.AddHandler(UIElement.PointerCanceledEvent,
            new PointerEventHandler((_, _) => EndDrag()), true);
        RouteGrid.AddHandler(UIElement.PointerCaptureLostEvent,
            new PointerEventHandler((_, _) => EndDrag()), true);

        // 点空白取消选中，避免选过事件后每次点配置都被当成改接。
        RouteGrid.PointerPressed += (_, _) =>
        {
            if (_selectedTrigger is null)
            {
                return;
            }

            _selectedTrigger = null;
            UpdateSelectionUI();
            UpdateLineStyles();
        };

        LineLayer.SizeChanged += (_, _) =>
        {
            RedrawAllLines();
            if (!_revealed)
            {
                StartReveal();
            }
        };

        ActualThemeChanged += (_, _) => RefreshAll();
    }

    /// <summary>强调色切换后重刷程序化颜色（端点、卡片、连线、角标）。</summary>
    public void RefreshThemeColors() => RefreshAll();

    /// <summary>设置页在 MainWindow 创建完全部服务后注入。</summary>
    public void Attach(ProfileStore profiles, AutomationService automation)
    {
        if (_attached && ReferenceEquals(_automation, automation))
        {
            if (!ReferenceEquals(_profiles, profiles))
            {
                if (_profiles is not null)
                {
                    _profiles.Changed -= OnProfilesChanged;
                }

                _profiles = profiles;
                _profiles.Changed += OnProfilesChanged;
            }

            RefreshAll();
            return;
        }

        if (_automation is not null)
        {
            _automation.RulesChanged -= OnRulesChanged;
            _automation.EnabledChanged -= OnEnabledChanged;
        }

        if (_profiles is not null)
        {
            _profiles.Changed -= OnProfilesChanged;
        }

        _profiles = profiles;
        _profiles.Changed += OnProfilesChanged;
        _automation = automation;
        _automation.RulesChanged += OnRulesChanged;
        _automation.EnabledChanged += OnEnabledChanged;
        _attached = true;

        RefreshAll();
    }

    private void OnProfilesChanged(object? sender, EventArgs e)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            RefreshAll();
        }
        else
        {
            DispatcherQueue.TryEnqueue(RefreshAll);
        }
    }

    private void OnRulesChanged(object? sender, EventArgs e)
    {
        if (_suppressRulesChanged)
        {
            return;
        }

        RefreshAll();
    }

    private void OnEnabledChanged(object? sender, EventArgs e) => RefreshAll();

    // ---------------------------------------------------------------- 构建

    private void RefreshAll()
    {
        if (_profiles is null || _automation is null)
        {
            return;
        }

        List<ProfileSlot> profiles = _profiles.Profiles.ToList();
        if (profiles.Count == 0)
        {
            return;
        }

        int active = _profiles.ActiveIndex;
        IReadOnlyList<AutomationRule> rules = _automation.Rules;

        TriggerList.Children.Clear();
        _triggerRows.Clear();
        for (int i = 0; i < TriggerDefs.Length; i++)
        {
            TriggerRow row = CreateTriggerRow(TriggerDefs[i], rules, profiles, active);
            _triggerRows.Add(row);
            TriggerList.Children.Add(row.Root);
        }

        ProfileList.Children.Clear();
        _profileCards.Clear();
        for (int i = 0; i < profiles.Count; i++)
        {
            ProfileCard card = CreateProfileCard(i, profiles[i], active, rules);
            _profileCards.Add(card);
            ProfileList.Children.Add(card.Root);
        }

        LineLayer.Children.Clear();
        _lines.Clear();
        CreateLines(rules, profiles.Count, active);

        OffBanner.Visibility = _automation.Enabled ? Visibility.Collapsed : Visibility.Visible;
        UpdateSelectionUI();
    }

    private TriggerRow CreateTriggerRow((AutomationTrigger Trigger, string Name, string Glyph) def,
        IReadOnlyList<AutomationRule> rules, IReadOnlyList<ProfileSlot> profiles, int active)
    {
        (bool dark, Scheme scheme) = CurrentScheme();
        AutomationRule? rule = FindProfileRule(rules, def.Trigger);

        var root = new Button
        {
            Height = TriggerRowHeight,
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(10, 0, 8, 0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Tag = def.Trigger
        };
        AutomationProperties.SetName(root, $"选择{def.Name}事件");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new FontIcon
        {
            Glyph = def.Glyph,
            FontSize = 14,
            Foreground = new SolidColorBrush(scheme.OnSurfaceVariant.ToColor()),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0)
        };
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        var stack = new StackPanel
        {
            Spacing = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        stack.Children.Add(Text(def.Name, 13, scheme.OnSurface.ToColor(), semiBold: true));

        var subtitle = Text(SubtitleFor(def.Trigger, rule, profiles, active), 10,
            scheme.OnSurfaceVariant.ToColor());
        subtitle.TextTrimming = TextTrimming.CharacterEllipsis;
        stack.Children.Add(subtitle);
        Grid.SetColumn(stack, 1);
        grid.Children.Add(stack);

        Border dot = CreateDot(rule is null
            ? scheme.OutlineVariant.ToColor()
            : rule.Enabled ? scheme.Primary.ToColor() : scheme.Outline.ToColor());
        dot.IsHitTestVisible = false;

        var dotButton = new Button
        {
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = dot,
            Tag = def.Trigger,
            Margin = new Thickness(6, 0, 0, 0)
        };
        AutomationProperties.SetName(dotButton, $"切换{def.Name}规则");
        ToolTipService.SetToolTip(dotButton, "点击切换这条规则启用/停用");
        dotButton.Click += Dot_Click;
        PressFeedback.Attach(dotButton, 0.9, 0.9);
        Grid.SetColumn(dotButton, 2);
        grid.Children.Add(dotButton);

        root.Content = grid;
        root.Click += (_, _) =>
        {
            // 拖动松手也会触发 Click；拖动本身已经在释放时处理过改接。
            if (!_dragging)
            {
                _selectedTrigger = def.Trigger;
                UpdateSelectionUI();
                UpdateLineStyles();
            }
        };
        root.PointerEntered += (_, _) =>
        {
            _hoverTrigger = def.Trigger;
            ApplyTriggerBackground(def.Trigger);
            UpdateLineStyles();
        };
        root.PointerExited += (_, _) =>
        {
            if (_hoverTrigger == def.Trigger)
            {
                _hoverTrigger = null;
            }

            ApplyTriggerBackground(def.Trigger);
            UpdateLineStyles();
        };
        root.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler(TriggerRow_PointerPressed), true);

        return new TriggerRow
        {
            Trigger = def.Trigger,
            Root = root,
            DotButton = dotButton,
            Subtitle = subtitle,
            Dot = dot
        };
    }

    private ProfileCard CreateProfileCard(int index, ProfileSlot slot, int active,
        IReadOnlyList<AutomationRule> rules)
    {
        (bool dark, Scheme scheme) = CurrentScheme();
        bool routed = rules.Any(rule =>
            (rule.Action is AutomationAction.ApplyProfile or AutomationAction.ReplayProfile) &&
            (rule.Action == AutomationAction.ReplayProfile
                ? index == active
                : Math.Clamp(rule.Value, 0, ProfileStore.ProfileCount - 1) == index));

        var root = new Button
        {
            Height = ProfileRowHeight,
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(10, 0, 10, 0),
            Background = new SolidColorBrush(WithAlpha(scheme.SurfaceContainerHigh, 200)),
            BorderThickness = new Thickness(1.5),
            BorderBrush = new SolidColorBrush(Colors.Transparent),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Tag = index
        };
        AutomationProperties.SetName(root, $"配置 {index + 1}");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Border dot = CreateDot(routed ? scheme.Primary.ToColor() : scheme.OutlineVariant.ToColor());
        dot.Margin = new Thickness(0, 0, 10, 0);
        Grid.SetColumn(dot, 0);
        grid.Children.Add(dot);

        var stack = new StackPanel
        {
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center
        };

        var nameRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6
        };
        nameRow.Children.Add(Text($"配置 {index + 1}", 13, scheme.OnSurface.ToColor(), semiBold: true));

        if (index == active)
        {
            var badge = new Border
            {
                Padding = new Thickness(6, 1, 6, 1),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(scheme.PrimaryContainer.ToColor()),
                VerticalAlignment = VerticalAlignment.Center
            };
            badge.Child = Text("使用中", 9, scheme.OnPrimaryContainer.ToColor(), semiBold: true);
            nameRow.Children.Add(badge);
        }

        stack.Children.Add(nameRow);

        foreach (string line in ProfileContent(slot))
        {
            var text = Text(line, 10, scheme.OnSurfaceVariant.ToColor());
            text.TextWrapping = TextWrapping.Wrap;
            stack.Children.Add(text);
        }

        Grid.SetColumn(stack, 1);
        grid.Children.Add(stack);

        root.Content = grid;
        root.PointerEntered += (_, _) =>
        {
            _hoverProfile = index;
            ApplyProfileBackground(index);
            UpdateLineStyles();
        };
        root.PointerExited += (_, _) =>
        {
            if (_hoverProfile == index)
            {
                _hoverProfile = null;
            }

            ApplyProfileBackground(index);
            UpdateLineStyles();
        };
        root.Click += ProfileCard_Click;

        return new ProfileCard
        {
            Index = index,
            Root = root,
            Dot = dot
        };
    }

    private void CreateLines(IReadOnlyList<AutomationRule> rules, int profileCount, int active)
    {
        foreach ((AutomationTrigger trigger, _, _) in TriggerDefs)
        {
            AutomationRule? rule = FindProfileRule(rules, trigger);
            if (rule is null)
            {
                continue;
            }

            bool follow = rule.Action == AutomationAction.ReplayProfile;
            int target = follow ? active : Math.Clamp(rule.Value, 0, profileCount - 1);
            LineVisual line = CreateLine(trigger, target, rule.Enabled, GetTriggerCenterY(trigger));
            line.EndY = GetProfileCenterY(target);
            RedrawLine(line);
        }
    }

    private LineVisual CreateLine(AutomationTrigger trigger, int targetIndex, bool enabled, double endY)
    {
        (bool dark, Scheme scheme) = CurrentScheme();

        var figure = new PathFigure
        {
            StartPoint = new Point(2, GetTriggerCenterY(trigger)),
            IsClosed = false
        };
        var segment = new BezierSegment
        {
            Point1 = new Point(2, GetTriggerCenterY(trigger)),
            Point2 = new Point(2, endY),
            Point3 = new Point(2, endY)
        };
        figure.Segments.Add(segment);
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);

        var hitFigure = new PathFigure
        {
            StartPoint = figure.StartPoint,
            IsClosed = false
        };
        var hitSegment = new BezierSegment
        {
            Point1 = segment.Point1,
            Point2 = segment.Point2,
            Point3 = segment.Point3
        };
        hitFigure.Segments.Add(hitSegment);
        var hitGeometry = new PathGeometry();
        hitGeometry.Figures.Add(hitFigure);

        var hit = new ShapesPath
        {
            Data = hitGeometry,
            Stroke = new SolidColorBrush(Colors.Transparent),
            StrokeThickness = 14,
            IsHitTestVisible = true
        };
        LineLayer.Children.Add(hit);

        var path = new ShapesPath
        {
            Data = geometry,
            Stroke = new SolidColorBrush(enabled ? scheme.Outline.ToColor() : scheme.OutlineVariant.ToColor()),
            StrokeThickness = 2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeDashArray = enabled ? null : new DoubleCollection { 3, 3 },
            IsHitTestVisible = false
        };
        LineLayer.Children.Add(path);

        var line = new LineVisual
        {
            Trigger = trigger,
            TargetIndex = targetIndex,
            Path = path,
            Hit = hit,
            Figure = figure,
            Segment = segment,
            HitFigure = hitFigure,
            HitSegment = hitSegment,
            StartY = GetTriggerCenterY(trigger),
            EndY = endY,
            Enabled = enabled
        };

        hit.PointerPressed += (_, e) =>
        {
            _selectedTrigger = trigger;
            UpdateSelectionUI();
            UpdateLineStyles();
            e.Handled = true;
        };

        _lines[trigger] = line;
        return line;
    }

    // ---------------------------------------------------------------- 布局与绘制

    private static int TriggerIndex(AutomationTrigger trigger) =>
        Array.FindIndex(TriggerDefs, def => def.Trigger == trigger);

    private static double GetTriggerCenterY(AutomationTrigger trigger) =>
        TriggerRowHeight / 2 + Math.Max(0, TriggerIndex(trigger)) * (TriggerRowHeight + TriggerSpacing);

    private static double GetProfileCenterY(int index) =>
        ProfileRowHeight / 2 + Math.Max(0, index) * (ProfileRowHeight + ProfileSpacing);

    private void RedrawAllLines()
    {
        foreach (LineVisual line in _lines.Values)
        {
            RedrawLine(line);
        }
    }

    private void RedrawLine(LineVisual line)
    {
        double width = Math.Max(32, LineLayer.ActualWidth);
        double x0 = 2;
        double x1 = width - 2;
        double c1x = x0 + (x1 - x0) * 0.42;
        double c2x = x0 + (x1 - x0) * 0.62;

        line.Figure.StartPoint = new Point(x0, line.StartY);
        line.Segment.Point1 = new Point(c1x, line.StartY);
        line.Segment.Point2 = new Point(c2x, line.EndY);
        line.Segment.Point3 = new Point(x1, line.EndY);

        line.HitFigure.StartPoint = new Point(x0, line.StartY);
        line.HitSegment.Point1 = new Point(c1x, line.StartY);
        line.HitSegment.Point2 = new Point(c2x, line.EndY);
        line.HitSegment.Point3 = new Point(x1, line.EndY);
    }

    /// <summary>自动配置开始展开；宿主可在左侧变高前把主题色卡移到右列。</summary>
    public event EventHandler? BodyExpanding;

    /// <summary>自动配置开始收起；宿主应立即把主题色卡飞向左列的最终位置。</summary>
    public event EventHandler? BodyCollapsing;

    /// <summary>自动配置收起动画结束；飞行中的主题色卡在此时才落位。</summary>
    public event EventHandler? BodyCollapsed;

    public bool IsBodyExpanded => _bodyExpanded;

    /// <summary>当前展开内容高度，宿主用它把卡片目标提前到收起后的最终 Y。</summary>
    public double BodyPanelHeight =>
        BodyPanel.Visibility == Visibility.Visible ? BodyPanel.ActualHeight : 0;

    private void BodyToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_bodyExpanded)
        {
            BodyCollapsing?.Invoke(this, EventArgs.Empty);
            CollapseBody(animate: true);
        }
        else
        {
            BodyExpanding?.Invoke(this, EventArgs.Empty);
            ExpandBody(animate: true);
        }
    }

    /// <summary>自动配置内容默认收起；展开时高度走临界阻尼弹簧，箭头同步旋转。</summary>
    private void ExpandBody(bool animate)
    {
        _bodyExpanded = true;
        BodyPanel.Visibility = Visibility.Visible;
        BodyPanel.Height = double.NaN;
        BodyPanel.Opacity = 1;
        BodyPanel.UpdateLayout();

        double measured = BodyPanel.ActualHeight;
        if (measured <= 0)
        {
            measured = BodyPanel.DesiredSize.Height;
        }

        if (measured <= 1)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_bodyExpanded)
                {
                    ExpandBody(animate: false);
                }
            });
            return;
        }

        _bodyTarget = measured;
        double from = Math.Clamp(_bodyProgress, 0, 1);
        _bodyProgress = from;
        BodyPanel.Height = from * _bodyTarget;
        BodyPanel.Opacity = from;

        _bodyHandle?.Cancel();
        if (!animate)
        {
            _bodyProgress = 1;
            BodyPanel.Height = double.NaN;
            BodyPanel.Opacity = 1;
            SetBodyChevron(1);
            StartReveal();
            return;
        }

        _bodyHandle = Spring.Start(from, 1, 1.0, 600, value =>
        {
            _bodyProgress = value;
            BodyPanel.Height = Math.Max(0, value * _bodyTarget);
            BodyPanel.Opacity = Math.Clamp(value, 0, 1);
            SetBodyChevron(Math.Clamp(value, 0, 1));
        }, () =>
        {
            _bodyProgress = 1;
            BodyPanel.Height = double.NaN;
            BodyPanel.Opacity = 1;
            SetBodyChevron(1);
            StartReveal();
        });
    }

    private void CollapseBody(bool animate)
    {
        if (!_bodyExpanded && _bodyProgress <= 0)
        {
            BodyPanel.Height = 0;
            BodyPanel.Opacity = 0;
            BodyPanel.Visibility = Visibility.Collapsed;
            SetBodyChevron(0);
            return;
        }

        _bodyExpanded = false;
        _bodyHandle?.Cancel();

        if (!animate)
        {
            _bodyProgress = 0;
            BodyPanel.Height = 0;
            BodyPanel.Opacity = 0;
            BodyPanel.Visibility = Visibility.Collapsed;
            SetBodyChevron(0);
            BodyCollapsed?.Invoke(this, EventArgs.Empty);
            return;
        }

        double from = _bodyProgress;
        double target = _bodyTarget;
        _bodyHandle = Spring.Start(from, 0, 1.0, 600, value =>
        {
            _bodyProgress = value;
            BodyPanel.Height = Math.Max(0, value * target);
            BodyPanel.Opacity = Math.Clamp(value, 0, 1);
            SetBodyChevron(Math.Clamp(value, 0, 1));
        }, () =>
        {
            _bodyProgress = 0;
            BodyPanel.Height = 0;
            BodyPanel.Opacity = 0;
            BodyPanel.Visibility = Visibility.Collapsed;
            SetBodyChevron(0);
            BodyCollapsed?.Invoke(this, EventArgs.Empty);
        });
    }

    private void SetBodyChevron(double progress)
    {
        BodyChevronTransform.Angle = Math.Clamp(progress, 0, 1) * 180;
        string name = progress >= 0.5 ? "收起自动配置" : "展开自动配置";
        AutomationProperties.SetName(BodyToggle, name);
        ToolTipService.SetToolTip(BodyToggle, name);
    }

    private void StartReveal()
    {
        if (_revealed)
        {
            return;
        }

        double width = LineLayer.ActualWidth;
        if (width <= 1)
        {
            // 收起状态下画布宽度为 0，等展开有实际宽度再播写入动画。
            return;
        }

        _revealed = true;
        var clip = new RectangleGeometry { Rect = new Rect(0, 0, 0, DiagramHeight) };
        LineLayer.Clip = clip;
        _revealHandle?.Cancel();
        _revealHandle = Spring.Start(0, 1, 0.8, 300,
            p => clip.Rect = new Rect(0, 0, width * Math.Clamp(p, 0, 1), DiagramHeight),
            () => LineLayer.Clip = null);
    }

    // ---------------------------------------------------------------- 交互

    private void TriggerRow_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Button { Tag: AutomationTrigger trigger } row)
        {
            return;
        }

        // 点端点圆点只切换规则，不开始拖动。按原始命中元素判断，避免依赖易残留的状态位。
        TriggerRow? info = _triggerRows.FirstOrDefault(item => item.Trigger == trigger);
        if (info is not null && e.OriginalSource is DependencyObject source &&
            IsInside(source, info.DotButton))
        {
            return;
        }

        Log($"press {trigger}");
        _selectedTrigger = trigger;
        UpdateSelectionUI();
        UpdateLineStyles();

        _dragTrigger = trigger;
        _dragPointerId = e.Pointer.PointerId;
        _pressPoint = e.GetCurrentPoint(RouteGrid).Position;
        _dragging = false;
        row.ReleasePointerCaptures();
        RouteGrid.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void TriggerRow_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragTrigger is not AutomationTrigger trigger ||
            e.Pointer.PointerId != _dragPointerId)
        {
            return;
        }

        Point point = e.GetCurrentPoint(RouteGrid).Position;
        if (!_dragging)
        {
            double dx = point.X - _pressPoint.X;
            double dy = point.Y - _pressPoint.Y;
            if (dx * dx + dy * dy < 36)
            {
                return;
            }

            _dragging = true;
            EnsureGhostLine(trigger);
            Log($"drag start {trigger} at {point.X:0},{point.Y:0}");
        }

        if (_ghostPath is not null)
        {
            UpdateGhostLine(trigger, point);
        }

        int drop = HitTestProfile(point);
        if (drop != _dropProfile)
        {
            _dropProfile = drop;
            UpdateProfileDots();
        }
    }

    private void TriggerRow_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragTrigger is not AutomationTrigger trigger)
        {
            return;
        }

        if (_dragging)
        {
            Point point = e.GetCurrentPoint(RouteGrid).Position;
            int drop = HitTestProfile(point);
            Log($"drop {trigger} at {point.X:0},{point.Y:0} index={drop} width={RouteGrid.ActualWidth:0}");
            if (drop >= 0)
            {
                Assign(trigger, drop);
            }
        }

        EndDrag();
        e.Handled = true;
    }

    private void EndDrag()
    {
        RouteGrid.ReleasePointerCaptures();
        _dragTrigger = null;
        _dragging = false;
        _dropProfile = -1;
        if (_ghostPath is not null)
        {
            LineLayer.Children.Remove(_ghostPath);
            _ghostPath = null;
        }

        UpdateProfileDots();
        UpdateLineStyles();
    }

    private void ProfileCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int index })
        {
            return;
        }

        if (_selectedTrigger is AutomationTrigger trigger)
        {
            Assign(trigger, index);
        }
    }

    private void Dot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AutomationTrigger trigger })
        {
            return;
        }

        AutomationRule? rule = FindProfileRule(trigger);
        if (rule is null || _automation is null)
        {
            return;
        }

        _suppressRulesChanged = true;
        try
        {
            rule.Enabled = !rule.Enabled;
            _automation.UpdateRule(rule);
        }
        finally
        {
            _suppressRulesChanged = false;
        }

        if (_lines.TryGetValue(trigger, out LineVisual? line))
        {
            line.Enabled = rule.Enabled;
            line.Path.StrokeDashArray = rule.Enabled ? null : new DoubleCollection { 3, 3 };
        }

        UpdateTriggerRow(trigger);
        UpdateProfileDots();
        UpdateLineStyles();
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedTrigger is not AutomationTrigger trigger || _automation is null)
        {
            return;
        }

        AutomationRule? rule = FindProfileRule(trigger);
        if (rule is not null)
        {
            _automation.RemoveRule(rule.Id);
        }
    }

    private void Assign(AutomationTrigger trigger, int index)
    {
        if (_profiles is null || _automation is null)
        {
            return;
        }

        IReadOnlyList<ProfileSlot> profiles = _profiles.Profiles;
        if (index < 0 || index >= profiles.Count)
        {
            return;
        }

        string name = profiles[index].Name;
        AutomationRule? rule = FindProfileRule(trigger);

        _suppressRulesChanged = true;
        try
        {
            if (rule is null)
            {
                _automation.AddRule(new AutomationRule
                {
                    Name = $"{TriggerName(trigger)} → {name}",
                    Trigger = trigger,
                    Action = AutomationAction.ApplyProfile,
                    Value = index,
                    Enabled = true
                });
            }
            else
            {
                rule.Action = AutomationAction.ApplyProfile;
                rule.Value = index;
                rule.Name = $"{TriggerName(trigger)} → {name}";
                _automation.UpdateRule(rule);
            }
        }
        finally
        {
            _suppressRulesChanged = false;
        }

        _selectedTrigger = trigger;

        if (_lines.TryGetValue(trigger, out LineVisual? line))
        {
            MoveLineTo(line, index);
            line.Enabled = true;
            line.Path.StrokeDashArray = null;
        }
        else
        {
            LineVisual created = CreateLine(trigger, index, true, GetTriggerCenterY(trigger));
            RedrawLine(created);
            MoveLineTo(created, index);
        }

        UpdateTriggerRow(trigger);
        UpdateProfileDots();
        UpdateSelectionUI();
        UpdateLineStyles();
    }

    private void MoveLineTo(LineVisual line, int index)
    {
        line.TargetIndex = index;
        double target = GetProfileCenterY(index);
        line.MoveSpring?.Cancel();
        line.MoveSpring = Spring.Start(line.EndY, target, 0.72, 380, v =>
        {
            line.EndY = v;
            RedrawLine(line);
        });
    }

    private void EnsureGhostLine(AutomationTrigger trigger)
    {
        (bool dark, Scheme scheme) = CurrentScheme();
        var figure = new PathFigure
        {
            StartPoint = new Point(2, GetTriggerCenterY(trigger)),
            IsClosed = false
        };
        figure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(2, GetTriggerCenterY(trigger)),
            Point2 = new Point(2, GetTriggerCenterY(trigger)),
            Point3 = new Point(2, GetTriggerCenterY(trigger))
        });

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);

        _ghostPath = new ShapesPath
        {
            Data = geometry,
            Stroke = new SolidColorBrush(WithAlpha(scheme.Primary, 210)),
            StrokeThickness = 2.5,
            StrokeDashArray = new DoubleCollection { 4, 3 },
            IsHitTestVisible = false
        };
        LineLayer.Children.Add(_ghostPath);
    }

    private void UpdateGhostLine(AutomationTrigger trigger, Point point)
    {
        if (_ghostPath?.Data is not PathGeometry { Figures.Count: > 0 } geometry ||
            geometry.Figures[0].Segments[0] is not BezierSegment segment)
        {
            return;
        }

        double width = Math.Max(32, LineLayer.ActualWidth);
        double x = Math.Clamp(point.X - 148, 2, width - 2);
        double y = Math.Clamp(point.Y, 2, DiagramHeight - 2);
        double startY = GetTriggerCenterY(trigger);
        segment.Point1 = new Point(x * 0.45, startY);
        segment.Point2 = new Point(x * 0.55, y);
        segment.Point3 = new Point(x, y);
    }

    private int HitTestProfile(Point point)
    {
        double profileLeft = RouteGrid.ActualWidth - 224;
        if (point.X < profileLeft - 12)
        {
            return -1;
        }

        for (int i = 0; i < _profileCards.Count; i++)
        {
            double top = i * (ProfileRowHeight + ProfileSpacing);
            if (point.Y >= top - 4 && point.Y <= top + ProfileRowHeight + 4)
            {
                return i;
            }
        }

        return -1;
    }

    // ---------------------------------------------------------------- 样式

    private void UpdateSelectionUI()
    {
        foreach (TriggerRow row in _triggerRows)
        {
            ApplyTriggerBackground(row.Trigger);
        }

        foreach (ProfileCard card in _profileCards)
        {
            ApplyProfileBackground(card.Index);
        }

        bool connected = _selectedTrigger is AutomationTrigger trigger &&
                         FindProfileRule(trigger) is not null;
        DisconnectButton.Visibility = _selectedTrigger is null || !connected
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void ApplyTriggerBackground(AutomationTrigger trigger)
    {
        TriggerRow? row = _triggerRows.FirstOrDefault(item => item.Trigger == trigger);
        if (row?.Root.Background is not SolidColorBrush brush)
        {
            return;
        }

        (bool dark, Scheme scheme) = CurrentScheme();
        Color color = _selectedTrigger == trigger
            ? WithAlpha(scheme.PrimaryContainer, 220)
            : _hoverTrigger == trigger
                ? WithAlpha(scheme.OnSurface, 18)
                : Colors.Transparent;
        ThemeAnimator.To(brush, color);
    }

    private void ApplyProfileBackground(int index)
    {
        ProfileCard? card = _profileCards.FirstOrDefault(item => item.Index == index);
        if (card?.Root.Background is not SolidColorBrush brush)
        {
            return;
        }

        (bool dark, Scheme scheme) = CurrentScheme();
        bool drop = _dragging && _dropProfile == index;
        Color color = drop || _hoverProfile == index
            ? WithAlpha(scheme.SurfaceContainerHighest, 230)
            : WithAlpha(scheme.SurfaceContainerHigh, 200);
        ThemeAnimator.To(brush, color);

        Color border = drop ? scheme.Primary.ToColor() : Colors.Transparent;
        if (card.Root.BorderBrush is SolidColorBrush borderBrush)
        {
            ThemeAnimator.To(borderBrush, border);
        }
    }

    private void UpdateTriggerRow(AutomationTrigger trigger)
    {
        TriggerRow? row = _triggerRows.FirstOrDefault(item => item.Trigger == trigger);
        if (row is null || _profiles is null)
        {
            return;
        }

        AutomationRule? rule = FindProfileRule(trigger);
        row.Subtitle.Text = SubtitleFor(trigger, rule, _profiles.Profiles, _profiles.ActiveIndex);

        (bool dark, Scheme scheme) = CurrentScheme();
        if (row.Dot.Background is SolidColorBrush dotBrush)
        {
            ThemeAnimator.To(dotBrush, rule is null
                ? scheme.OutlineVariant.ToColor()
                : rule.Enabled ? scheme.Primary.ToColor() : scheme.Outline.ToColor());
        }
    }

    private void UpdateProfileDots()
    {
        if (_profiles is null || _automation is null)
        {
            return;
        }

        IReadOnlyList<AutomationRule> rules = _automation.Rules;
        int active = _profiles.ActiveIndex;
        (bool dark, Scheme scheme) = CurrentScheme();

        foreach (ProfileCard card in _profileCards)
        {
            bool routed = rules.Any(rule =>
                (rule.Action is AutomationAction.ApplyProfile or AutomationAction.ReplayProfile) &&
                (rule.Action == AutomationAction.ReplayProfile
                    ? card.Index == active
                    : Math.Clamp(rule.Value, 0, ProfileStore.ProfileCount - 1) == card.Index));

            if (card.Dot.Background is SolidColorBrush brush)
            {
                Color color = _dropProfile == card.Index
                    ? scheme.Primary.ToColor()
                    : routed ? scheme.Primary.ToColor() : scheme.OutlineVariant.ToColor();
                ThemeAnimator.To(brush, color);
            }

            ApplyProfileBackground(card.Index);
        }
    }

    private void UpdateLineStyles()
    {
        (bool dark, Scheme scheme) = CurrentScheme();
        bool anyHover = _hoverTrigger is not null || _hoverProfile is not null;
        bool globalOff = _automation?.Enabled == false;

        foreach (LineVisual line in _lines.Values)
        {
            bool emphasized = (_hoverTrigger is not null && _hoverTrigger == line.Trigger) ||
                             (_hoverProfile is not null && _hoverProfile == line.TargetIndex) ||
                             (_selectedTrigger is not null && _selectedTrigger == line.Trigger);

            bool dimmed = anyHover && !emphasized ||
                          (!anyHover && _selectedTrigger is not null && !emphasized);

            double targetOpacity = emphasized ? 1.0
                : dimmed ? 0.2
                : line.Enabled ? 0.9 : 0.55;
            if (globalOff)
            {
                targetOpacity *= 0.72;
            }

            Color targetColor = emphasized
                ? scheme.Primary.ToColor()
                : line.Enabled
                    ? WithAlpha(scheme.Primary, 175)
                    : scheme.OutlineVariant.ToColor();

            line.Path.StrokeThickness = emphasized ? 2.6 : 2;

            line.OpacitySpring?.Cancel();
            line.OpacitySpring = Spring.Start(line.Path.Opacity, targetOpacity, 1.0, 900,
                v => line.Path.Opacity = v);
            line.Hit.IsHitTestVisible = targetOpacity > 0.25;

            if (line.Path.Stroke is SolidColorBrush brush)
            {
                ThemeAnimator.To(brush, targetColor);
            }
        }
    }

    // ---------------------------------------------------------------- 帮助函数

    private (bool Dark, Scheme Scheme) CurrentScheme()
    {
        bool dark = ActualTheme == ElementTheme.Dark ||
                    (ActualTheme == ElementTheme.Default &&
                     Application.Current.RequestedTheme == ApplicationTheme.Dark);
        return (dark, MaterialColor.Current(dark));
    }

    private static TextBlock Text(string text, double size, Color color, bool semiBold = false)
    {
        return new TextBlock
        {
            Text = text,
            FontSize = size,
            FontWeight = semiBold ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = new SolidColorBrush(color),
            FontFamily = UiFont,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static FontFamily UiFont =>
        Application.Current.Resources.TryGetValue("AppFontFamily", out object? value) &&
        value is FontFamily font
            ? font
            : new FontFamily("Segoe UI Variable");

    private static Border CreateDot(Color color)
    {
        return new Border
        {
            Width = 12,
            Height = 12,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(color),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
    }

    private static Color WithAlpha(Rgba color, byte alpha) =>
        Color.FromArgb(alpha, color.R, color.G, color.B);

    private static void Log(string message)
    {
        try
        {
            string folder = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MechControl");
            System.IO.Directory.CreateDirectory(folder);
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(folder, "routing.log"),
                $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    private static bool IsInside(DependencyObject? source, DependencyObject ancestor)
    {
        DependencyObject? node = source;
        while (node is not null)
        {
            if (ReferenceEquals(node, ancestor))
            {
                return true;
            }

            node = VisualTreeHelper.GetParent(node);
        }

        return false;
    }

    private static string TriggerName(AutomationTrigger trigger) => trigger switch
    {
        AutomationTrigger.PluggedIn => "插电",
        AutomationTrigger.OnBattery => "用电池",
        AutomationTrigger.Resume => "唤醒",
        _ => "解锁"
    };

    private static string ModeName(int mode) => mode switch
    {
        0 => "办公",
        2 => "狂暴",
        3 => "自定义",
        _ => "均衡"
    };

    private static string[] ProfileContent(ProfileSlot slot)
    {
        int peak = Math.Max(
            (slot.CpuDuty ?? Array.Empty<int>()).DefaultIfEmpty(0).Max(),
            (slot.GpuDuty ?? Array.Empty<int>()).DefaultIfEmpty(0).Max());
        string display = $"{GpuName(slot.GpuMode)} · " +
                         (slot.RefreshRate > 0 ? $"{slot.RefreshRate}Hz" : "跟随刷新");

        if (slot.PerformanceMode == 3)
        {
            return new[]
            {
                $"模式 自定义 · PL {slot.CustomPl1}/{slot.CustomPl2}/{slot.CustomPl4}W",
                $"TCC {slot.TccOffset} · 风扇 {peak}",
                $"强冷 {(slot.FanBoost ? "开" : "关")} · {(slot.HighPerformancePower ? "高性能" : "平衡")}",
                display
            };
        }

        return new[]
        {
            $"模式 {ModeName(slot.PerformanceMode)} · 风扇 {peak}",
            $"强冷 {(slot.FanBoost ? "开" : "关")} · {(slot.HighPerformancePower ? "高性能" : "平衡")}",
            display
        };
    }

    private static string GpuName(int mode) => mode switch
    {
        1 => "独显",
        2 => "核显",
        _ => "混合"
    };

    private static AutomationRule? FindProfileRule(IReadOnlyList<AutomationRule> rules,
        AutomationTrigger trigger)
    {
        return rules.FirstOrDefault(rule =>
            rule.Trigger == trigger &&
            (rule.Action is AutomationAction.ApplyProfile or AutomationAction.ReplayProfile));
    }

    private AutomationRule? FindProfileRule(AutomationTrigger trigger) =>
        _automation is null ? null : FindProfileRule(_automation.Rules, trigger);

    private static string SubtitleFor(AutomationTrigger trigger, AutomationRule? rule,
        IReadOnlyList<ProfileSlot> profiles, int active)
    {
        if (rule is null)
        {
            return "未设置";
        }

        bool follow = rule.Action == AutomationAction.ReplayProfile;
        int index = follow
            ? Math.Clamp(active, 0, Math.Max(0, profiles.Count - 1))
            : Math.Clamp(rule.Value, 0, Math.Max(0, profiles.Count - 1));
        string label = $"配置 {index + 1}";

        // 停用状态由端点颜色 + 虚线表达，文字保持短，避免窄列被截断。
        return follow ? $"跟随 · {label}" : $"→ {label}";
    }
}

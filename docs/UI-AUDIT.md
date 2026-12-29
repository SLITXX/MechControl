# MechControl UI 规范审计

> **0.4.1 落地状态（2026-11-13）**
>
> | 优先级 | 内容 | 状态 |
> |---|---|---|
> | P1 | 全局按钮 JellyPress（hover 1.012 / 按下 1.045·0.955 / 释放回弹）；Filled/TextButton 基于 McButtonStyle | 已完成 |
> | P2 | ThemeAnimator 按画刷保存/取消 Handle；ModeCard、M3Switch 颜色统一走该通道 | 已完成 |
> | P3 | 导航选中胶囊横向液体挤压；页面切换弹簧句柄化 | 已完成 |
> | P4 | ModeCard pressed 0.14、FocusRing 内外同心、角标补色 | 已完成 |
> | P5 | M3Switch state layer 0.08/0.14、连续进出取消旧弹簧 | 已完成 |
> | P6 | 自定义取色面板入场 scale 0.94→1；系统 ContentDialog 全部替换为应用内 `M3DialogHost`（遮罩淡入 + 面板弹簧入场 + 焦点归还） | 已完成 |
> | P7 | 快速切页时取消旧淡出队列，避免 completed 回调把当前页 Collapsed | 已完成 |
> | — | Fluent Slider 加粗（轨道 8 / thumb 26）；HEX 的 `#` 并入 TextBox 文本 | 已完成 |
> | — | 主题色切换全站色彩过渡：所有调色板画刷共享一条 effects 进度，约 400ms | 已完成 |
> | — | 键盘焦点环：McButtonStyle / McPlainButtonStyle / M3Switch / ModeCard | 已完成 |
> | — | ModeCard 角标内缩 14，避开选中描边环 | 已完成 |


- 审计日期：2026-11-13
- 代码快照：2026-11-13 19:30（UTC+8）
- 审计方式：只读静态审计，未修改现有代码/XAML，未运行 `dotnet build`
- 审计范围：`App.xaml`、`MainWindow.xaml(+.cs)`、`Pages/*.xaml(+.cs)`、`Controls/*.xaml(+.cs)`
- 依据：`UI-RULES.md`、全局 `CLAUDE.md` 设计语言、`design-motion-rules.md`
- 说明：`Pages/DisplayPage.xaml.cs` 在审计期间仍被其他任务并发修改，本报告以快照为准，行号可能随后续编辑漂移。

结论：共记录 30 条违例，其中高 6、中 18、低 6。最集中的问题不是“缺 hover”，而是功能重复、部分按钮遗漏按压反馈、状态层强度不一致、主题切换不刷新程序化画刷，以及基础 Button 仍用固定时长动画。

## 高严重度

| 位置 | 违例 | 规则 | 严重度 | 建议修法 |
|---|---|---|---|---|
| `Pages/SettingsPage.xaml:88-109`、`Pages/SettingsPage.xaml.cs:95-141`；`Pages/SystemPage.xaml:61-77`、`Pages/SystemPage.xaml.cs:467-569` | Win 键锁和 Fn 锁在“设置”和“系统”两页各实现一套，写同一组 EC 地址，状态可能不同步 | 检查 7：禁止重复功能 | 高 | 保留单一入口（建议系统页），删除设置页的“按键”分组；两页共用同一状态源 |
| `Pages/PowerPage.xaml:76-82`、`Pages/PowerPage.xaml.cs:236-265`；`Pages/SystemPage.xaml:52-59`、`Pages/SystemPage.xaml.cs:413-465` | 摄像头断电在“电源”和“系统”两页重复，操作同一个 `AddrCameraCutoff` | 检查 7：禁止重复功能 | 高 | 只保留一处；另一处改成只读状态或直接移除 |
| `MainWindow.xaml:149-162`、`MainWindow.xaml.cs:350-377`；`Pages/PerformancePage.xaml:149-162`、`Pages/PerformancePage.xaml.cs:270-299` | 风扇强冷有两个入口，且 `MainWindow._fanBoost` 与 `PerformancePage._fanBoost` 互不共享，容易出现一边显示开、一边显示关 | 检查 7 + 状态一致性 | 高 | 收敛为同一个服务状态和事件，两处 UI 同步订阅；或删除侧边栏“一键强冷” |
| `Pages/DisplayPage.xaml:92-99` | “亮度”数字 `BrightnessValue` 未设置右对齐，位于与左侧标题/说明相同的 Grid 单元格，会从左侧绘制并覆盖说明文字 | 检查 12：明显布局缺陷 | 高 | 给数值加 `HorizontalAlignment="Right"`，必要时加固定宽度和 `TextAlignment="Right"` |
| `MainWindow.xaml:23-26` | 键控样式 `SideNavTextStyle` 没有设置 `FontFamily`，键控样式不会自动继承隐式 TextBlock 字体，导航文字可能回退到 Segoe | 检查 3：键控 TextBlock 样式必须显式设置字体 | 高 | 添加 `<Setter Property="FontFamily" Value="{StaticResource AppFontFamily}" />` |
| `App.xaml:43-62` | 全局 Button 的 hover/pressed state layer 仍用固定时长的 `DoubleAnimation`（120/100/80ms），不是弹簧；这是所有基础按钮的共性路径 | `UI-RULES.md` 1.5；全局设计语言“状态层用 effects spring” | 高 | state layer 透明度改用临界阻尼 effects spring；按压缩放继续由 `PressFeedback` 负责，避免两套时长语义 |

## 中严重度

| 位置 | 违例 | 规则 | 严重度 | 建议修法 |
|---|---|---|---|---|
| `MainWindow.xaml:132-143`、`MainWindow.xaml:170-178`、`MainWindow.xaml.cs:219-230` | `DisplayPage` 已存在但未加入导航、页面宿主和 `ShowPage` 映射，当前不可达 | 检查 12：功能不可用；页面接入完整性 | 中 | 若页面要上线，补 `NavDisplay`、`DisplayView`、`ShowPage` 映射和 `Attach`；未完成前不要暴露入口 |
| `Pages/LightingPage.xaml.cs:40-42`；`Pages/LightingPage.xaml:232`、`246`、`260` | 灯效卡只给前 8 个挂了 `PressFeedback`，`EffectRipple`、`EffectQuicksand`、`EffectCurrent` 三个可点击卡片没有按下缩放 | 检查 9：按钮必须有按压缩放 | 中 | 把全部 11 个灯效按钮放进同一集合统一挂载，避免手工枚举漏项 |
| `Pages/SettingsPage.xaml:78-80`、`Pages/SettingsPage.xaml.cs:19-24` | 主题三个 `MorphButton` 没有 `PressFeedback.Attach`，只有圆角形变，没有按下缩放 | 检查 9 | 中 | 构造函数中统一挂载 `PressFeedback`，并补 hover 让位或形状变化 |
| `Pages/DisplayPage.xaml.cs:265-273`、`1129-1137` | 动态创建的刷新率按钮和色彩配置文件按钮只依赖 `McButtonStyle` 的 state layer，没有按下缩放；刷新率分段也没有 hover 权重让位 | 检查 2、9、UI-RULES 1.4 | 中 | 创建后逐个 `PressFeedback.Attach`；分段按钮组共享宽度弹簧，做 +8/−8 让位 |
| `Controls/M3Switch.cs:130-137` | M3Switch 的 state layer 使用 hover 5%、pressed 10%，低于规定的 8%/14% | `UI-RULES.md` 1.1、1.3 | 中 | hover 改为 0.08、pressed 改为 0.14，继续走 effects spring |
| `Controls/M3Switch.cs:148-170` | 切换时 thumb 的 X 位移直接跳到新位置，只有宽高在动；`_isOn` 在第一帧就改变，位置没有插值，视觉上会瞬移 | 全局设计语言：几何连续变化用弹簧 | 中 | 单独给 `ThumbOffset.X` 做 spatial spring，或把起点/终点 X 纳入同一归一化进度统一插值 |
| `Controls/ModeCard.cs:182-184` | ModeCard 的 pressed state layer 为 0.12，低于规定的 0.14；hover 0.08 正确 | `UI-RULES.md` 1.1 | 中 | pressed 改为 0.14 |
| `MainWindow.xaml:101-143` | 侧边导航 hover 只有 state layer 和按下缩放，没有悬停权重/形状让位 | `UI-RULES.md` 1.4：导航项 hover 需要权重或形状变化 | 中 | hover 时给胶囊背景更明显的圆角/缩放，或与相邻项做守恒宽度让位 |
| `Pages/LightingPage.xaml:75-272`、`Controls/MorphButton.cs:70-105` | 灯效卡 hover 只换 state layer；`MorphButton` 只在 pressed 时形变，没有 hover 圆角 16→18 或缩放 1.015 | `UI-RULES.md` 1.4：灯效卡 hover 要有形状/权重让位 | 中 | 在 `MorphButton` 增加 hover 态，或包装一层 hover 视觉；灯效卡 hover 同时让同组邻卡收缩 |
| `Pages/SettingsPage.xaml:78-80`、`Pages/DisplayPage.xaml:55-61` | 主题分段按钮和刷新率分段按钮没有 +8/−8 的总宽守恒 hover 让位（风扇页已经实现，可复用） | `UI-RULES.md` 1.4 | 中 | 抽出可复用的分段组控制/行为，hover 时被指段 +8、邻段 −8 |
| `MainWindow.xaml.cs:132-134`；`Pages/FanPage.xaml.cs:107-130`；`Pages/LightingPage.xaml.cs:101-153`；`Pages/PowerPage.xaml.cs:85-127`；`Controls/ModeCard.cs:169-221` | 主题切换只主动刷新 Dashboard/Performance；Fan/Lighting/Power 的程序化画刷和 ModeCard 不会自动重建，切换深浅色后可能残留旧配色 | 全局设计语言：浅色/深色都必须完整 | 中 | MainWindow 广播 `ApplyThemeColors` 到所有页面，或每页订阅 `ActualThemeChanged` 重刷所有程序化画刷 |
| `App.xaml:27-29`、`App.xaml:41-63`；`MainWindow.xaml:18-20`；`Controls/M3Switch.xaml:7` | 全局关闭了系统焦点框，但 VSM 只有 CommonStates，没有 FocusStates；键盘用户看不到焦点位置；M3Switch 也没有 GotFocus/焦点环 | 检查 1、12；M3E 可访问性 | 中 | 增加 FocusStates + 可见 outline/ring，或恢复系统焦点框；M3Switch 在键盘焦点时显示 state layer |
| `Pages/DashboardPage.xaml:63`、`108`、`163`、`189`、`221`；`Pages/PerformancePage.xaml:69`、`77`、`85` | 面板/子卡存在 8px 小圆角，风扇卡四角全为 8；不符合 16–20 的面板/卡片圆角偏好 | 检查 5；全局设计语言“避免小方角” | 中 | 面板统一 20、卡片 16；用 gap 或层次色区分，不要靠 8px 方角 |
| `Controls/ModeCard.xaml:16-20`、`Controls/ModeCard.cs:227` | `FocusRing` 的 Margin 是 4，圆角却设为 `Root` 半径 +4；同心内缩应减 4，当前方向相反，选中环在角部会不贴合甚至被裁切 | 检查 5：inner = outer − padding | 中 | `FocusRing.CornerRadius = radius - 4`，或改用 2px 内描边而非独立圆角环 |
| `Pages/DisplayPage.xaml:102-108`；`Pages/LightingPage.xaml:302-305` | 两个页面直接使用 WinUI 默认 Fluent Slider，轨道、thumb、state layer 都不是 M3E 视觉 | 检查 12；全局设计语言优先 M3E 控件 | 中 | 提供项目内 M3 Slider 模板/控件，统一轨道高度、thumb、gap 和 hover/pressed 反馈 |
| `Pages/FanPage.xaml:73-93`；`Pages/PerformancePage.xaml:124-130`；`App.xaml:98-106` | 主要操作（应用曲线、应用自定义功耗墙）与次要操作同为透明按钮，没有主按钮层级；现成的 `FilledButtonStyle` 未被使用 | 检查 12；M3E 用颜色/容器引导注意力 | 中 | 主动作使用 `FilledButtonStyle` 或 primary 容器，次要动作保持 text/tonal |
| `MainWindow.xaml.cs:250-275`、`339-343`；`Motion/PressFeedback.cs:38-45`；`Controls/M3Switch.cs:163-170`；`Controls/ModeCard.cs:165-166` | 多条弹簧会同时写同一属性：快速切页/连点导航/连续按压时，旧 `Spring` 不会取消；`Spring.Handle` 已存在但未保存 | 全局设计语言：同一属性同一时间只有一条驱动 | 中 | 每个属性保存一个 `Spring.Handle`，启动新动画前 `Cancel()`；页面透明度/位移按页缓存句柄 |
| `Controls/FanCurveEditor.xaml.cs:129-178`、`181-236` | 可拖拽曲线节点没有 hover 反馈；拖动时节点从 14 突增到 18，无过渡；没有键盘操作路径 | 检查 2；M3E 交互反馈 | 中 | 节点 hover 外环/放大，选中尺寸走弹簧，补键盘焦点与方向键调节 |

## 低严重度

| 位置 | 违例 | 规则 | 严重度 | 建议修法 |
|---|---|---|---|---|
| `Controls/ModeCard.xaml:14`；`Pages/DisplayPage.xaml.cs:1199`；`Controls/FanCurveEditor.xaml.cs:26-28`、`163-170`；`Controls/KeyboardPreview.cs:56`；`Controls/WaveProgress.cs:36-40`；`Pages/LightingPage.xaml:84-266`、`287-293` | 仍有硬编码颜色：`White`、黑色气泡、默认灰/白、键盘底色、灯效调色板。灯效色属于产品内容色，不应强行换成 Mc*，但应集中管理 | 检查 10 | 低 | 主题色全部走 Mc* 资源；灯效/渐变调色板抽成统一静态资源或数据表，删除无效的 `Background="White"` |
| `Pages/LightingPage.xaml:27` 及全项目字号/间距 | 键盘灯光页标题为 22，其他页为 26；大量 10/11/15 字号和 3/6/7/10/14/22 间距，未按 14/13/12 与 4/8/12/16 收口 | 检查 12；全局设计语言字阶/间距 | 低 | 页面主标题统一（26 或组件化 PageHeader），正文 13、说明 12；间距改到 4/8/12/16 网格 |
| `Controls/MorphButton.cs:36-43`、`59-63`；`Pages/LightingPage.xaml:75` 等 | 高度 <48 的 MorphButton 按下半径落到 8；灯效卡选中态从 16 缩到 12，视觉更方，和“选中态更圆润”的偏好相反 | 全局设计语言圆润偏好 / 检查 5 | 低 | 小按钮按下半径不低于 12；卡片选中态改为 16→20，按下可单独用压缩而非减圆角 |
| `Controls/WaveProgress.cs:18-25`、`236-238` | 类注释仍写“未完成段线宽 = 高度×0.30、细直线”，实现已改为与波浪同粗；后续改动容易被误导 | 检查 8（实现已合规） | 低 | 更新注释为“与已完成段同粗、仅形态不同” |
| `DESIGN.md:88`；`CHANGELOG.md:16`、`33` | 已删除的 OSD/性能横条仍被文档描述为功能，虽代码已无残留，但会诱导后续重新加回 | 检查 6；UI-RULES 三 | 低 | 清理或标注“已移除”，保留历史记录时明确不可恢复 |
| `Pages/FanPage.xaml:73-93`；`Pages/SettingsPage.xaml:78-80` | 这些 `MorphButton` 未显式指定基于 `McButtonStyle` 的样式，模板继承不确定；若回退到默认 Fluent Button，会使用项目主题里 14/22 的按钮资源 | 检查 1、2；状态层 8/14 | 低 | 显式加 `Style="{StaticResource ...BasedOn McButtonStyle}"`，让 M3 模板和 hover/pressed 行为确定 |

## 已核对通过

- **VSM 根元素**：`App.xaml:33-64` 把 VisualStateGroups 挂在 ControlTemplate 根 `Border` 上，而不是内层 Grid；`Normal`、`PointerOver`、`Pressed`、`Disabled` 齐全，state layer 为 8%/14%。未发现“只有 pressed 没有 hover”的可点击控件。
- **百分号**：所有 UI 文本使用裸数字；电量、充电上限、负载、亮度、风扇转速均未出现 `%`。
- **OSD 残留**：代码中没有 `OsdWindow`、性能横条入口或自绘 Shell 通知窗口；`Shell_NotifyIcon` 仅用于托盘图标，允许保留。
- **进度条**：`WaveProgress` 已完成段为粗波浪、无圆点/端帽，未完成段为同粗直线，中间留 gap，没有底层整条轨道；≤10% / ≥95% 压平逻辑存在。仅注释过期。
- **XAML 动画起点**：未发现把动画中间起点写进 XAML 属性的情况；现有 `Opacity="0"` 都是最终静息态，不是关键帧起点。
- **充电上限重复**：设置页已移除充电上限入口，当前仅电源页保留，已符合“一件功能一个入口”的方向。
- **父子圆角正确的部分**：`SettingsPage` 外观/按键/关于分组 20/4/16、`LightingPage` 预览 20/4/16、`FanPage` 分段外框 22/2/20、`DisplayPage` 刷新率分段 24/4/20 均符合 inner = outer − padding。
- **主题资源底座**：`MaterialColor` 已生成 Light/Default 两套 M3 ThemeDictionaries；问题在部分页面程序化画刷没有跟随主题刷新，不是缺少浅色资源。

## 修复优先级 Top 10

1. 删除重复功能入口：摄像头断电、Win/Fn 锁、风扇强冷各自收敛到唯一入口，并共享状态。
2. 处理 `DisplayPage`：修亮度数字右对齐；若上线，补齐导航、页面宿主、主题刷新与按压反馈。
3. 给 `SideNavTextStyle` 补 `FontFamily`，同时检查所有键控 TextBlock 样式。
4. 给遗漏的可点击元素补 `PressFeedback`：3 个灯效卡、3 个主题按钮、DisplayPage 两组动态按钮。
5. 修 M3Switch/ModeCard 的状态保真度：state layer 8%/14%，M3Switch thumb 的 X 位移改为真实弹簧插值。
6. 补 hover 让位/形状：导航项、灯效卡、设置/显示分段按钮；复用风扇页已有的宽度守恒弹簧。
7. 把全局 Button state layer 从固定时长动画改为 effects spring，并为所有连续动画保存/取消 `Spring.Handle`，避免多弹簧争用同一属性。
8. 统一主题切换刷新：MainWindow 广播到所有页面，各页面订阅 `ActualThemeChanged`，重建所有程序化画刷。
9. 恢复可见键盘焦点：McButtonStyle 增加 FocusStates，M3Switch 处理 GotFocus，ModeCard 提供键盘进入/激活。
10. 收口圆角与控件视觉：8px 面板/子卡改 16–20，修 FocusRing 的 inner = outer − padding；替换默认 Fluent Slider，并让主动作使用 filled 主按钮。

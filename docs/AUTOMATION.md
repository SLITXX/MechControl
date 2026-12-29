# 设置自动重放、自动化规则与配置槽

> 本文档描述新增的四个服务与主程序接线方式。所有文件均为新增，未修改现有页面或 `EcService`。
> 目录：`Services/ProfileStore.cs`、`Services/ReapplyService.cs`、`Services/AutomationService.cs`、`Services/StartupService.cs`。

## 1. 设计边界

- 不重新打开 EC 设备：`ReapplyService` 与 `AutomationService` 都复用 `MainWindow` 里已经打开的 `EcService` 实例，避免两个 `\\.\ACPIDriver` 句柄同时读写。
- 不依赖 `MainWindow`：服务只依赖 `EcService`、`ProfileStore` 和注入的回调。
- 不直接写显卡 NVRAM：`AutomationService` 只把偏好值交给 `GpuPreferenceSetter`。
- 不新增 NuGet：`Microsoft.Win32.SystemEvents` 与 `Microsoft.Win32.Registry` 已随现有依赖（桌面运行时/传递依赖）进入编译与运行输出。
- 不阻塞 UI：EC 写入全部在 `Task.Run` 内串行执行；事件回调只负责排队。

## 2. 数据文件

| 文件 | 路径 | 用途 |
|---|---|---|
| `profiles.json` | `%LOCALAPPDATA%\MechControl\profiles.json` | 5 个配置槽 |
| `automation.json` | `%LOCALAPPDATA%\MechControl\automation.json` | 自动化总开关与规则 |
| `reapply.log` | `%LOCALAPPDATA%\MechControl\reapply.log` | 自动重放失败记录 |

所有 JSON 均为“临时文件 + `File.Move(overwrite)`”原子写入；读取失败时回退到内置默认值，不向调用方抛异常。

### 2.1 配置槽结构

```json
{
  "Version": 1,
  "ActiveIndex": 1,
  "Profiles": [
    {
      "Name": "均衡",
      "PerformanceMode": 1,
      "CustomPl1": 75,
      "CustomPl2": 85,
      "CustomPl4": 95,
      "TccOffset": 0,
      "CpuUp": [0, 55, 58, 61, 65, 69, 72, 75, 78, 81, 255, 255, 255, 255, 255, 255],
      "CpuDown": [48, 58, 61, 65, 69, 73, 76, 79, 82, 255, 255, 255, 255, 255, 255, 255],
      "CpuDuty": [0, 60, 70, 80, 100, 110, 120, 130, 150, 160, 160, 160, 160, 160, 160, 160],
      "GpuUp": [0, 65, 65, 65, 65, 65, 68, 71, 74, 77, 255, 255, 255, 255, 255, 255],
      "GpuDown": [48, 58, 58, 58, 66, 69, 72, 75, 78, 255, 255, 255, 255, 255, 255, 255],
      "GpuDuty": [0, 60, 70, 80, 100, 110, 120, 130, 150, 160, 160, 160, 160, 160, 160, 160],
      "FanBoost": false,
      "BatteryLimit": 100,
      "HighPerformancePower": false,
      "GpuMode": 0,
      "RefreshRate": 0
    }
  ]
}
```

字段说明：

- `PerformanceMode`：0 办公 / 1 均衡 / 2 狂暴 / 3 自定义。
- `CustomPl1` / `CustomPl2` / `CustomPl4`：自定义模式功耗墙，单位瓦，写入 `0x1923 / 0x1924 / 0x1925`。
- `TccOffset`：0–127。重放时写 `ADDR_TCC(0x1926)`，bit7 表示使能，低 7 位为偏移；偏移 0 时清使能位。
- 六组 16 档曲线：升温阈值、降温阈值、占空比（CPU/GPU 各三组），与 `EcService.FanTable` 一一对应。
- `BatteryLimit`：50–100；出厂 UI 的 60 / 80 / 100 会原样保存。
- `GpuMode`：只存值（0 混合 / 1 独显 / 2 核显），不做任何固件写入。
- `RefreshRate`：目标 Hz；0 表示不指定。

默认 5 个槽：`办公`、`均衡`、`狂暴`、`自定义`、`长续航`，`ActiveIndex` 默认 1。曲线默认取 `FanDefaults.ForMode(...)`，长续航槽默认充电上限 80。

### 2.2 自动化规则结构

```json
{
  "Version": 1,
  "Enabled": false,
  "Rules": [
    {
      "Id": "ac-profile",
      "Name": "插电切换到配置 3",
      "Enabled": true,
      "Trigger": "PluggedIn",
      "Action": "ApplyProfile",
      "Value": 2
    }
  ]
}
```

枚举使用字符串保存，同时兼容数字输入。

## 3. ProfileStore

```csharp
var store = new ProfileStore();      // 构造时会自动 Load()
store.Load();                        // 可显式重读
bool ok = store.Save();              // 原子写入

IReadOnlyList<ProfileSlot> slots = store.Profiles; // 5 个槽的浅快照
ProfileSlot active = store.ActiveSlot;             // 当前槽深拷贝
int index = store.ActiveIndex;                     // 0–4
store.ActiveIndex = 2;                             // 立即持久化

store.Export(@"D:\backup\mech-profiles.json", out string exportLog);
store.Import(@"D:\backup\mech-profiles.json", out string importLog);

ProfileSlot copy = store.Snapshot();               // 纯内存深拷贝
bool captured = store.Snapshot(ec, out string captureLog, refreshRate: 165, gpuMode: 1);
```

说明：

- `Profiles` 返回数组快照，但其中的 `ProfileSlot` 仍是同一对象引用；修改字段后必须调用 `Save()`。
- `Snapshot()` 不访问 EC。
- `Snapshot(EcService, out string, int? refreshRate, int? gpuMode)` 会读取性能模式、自定义功耗墙、TCC、风扇曲线、强冷、充电上限和 Windows 电源模式，写入当前槽并保存。刷新率与显卡模式无法从 EC 通用读取，需由调用方传入；不传则保留槽内原值。
- `Import` 会校验并补齐 5 个槽，失败时不覆盖内存数据。

## 4. ReapplyService

```csharp
var reapply = new ReapplyService(ec, store);
reapply.Start(msg => Debug.WriteLine(msg)); // 立即重放一次，并监听唤醒/解锁
reapply.ReapplyNow();                       // 手动强制重放
reapply.Stop();                             // 取消事件订阅
```

行为：

1. `Start(Action<string>? log, bool reapplyOnStart = true)`：订阅 `SystemEvents.PowerModeChanged` 与 `SystemEvents.SessionSwitch`，默认立即调用 `ReapplyNow()` 覆盖“程序启动/开机”场景。重复调用只更新日志回调。
2. 触发条件：`PowerModes.Resume`、`PowerModes.StatusChange`、`SessionSwitchReason.SessionUnlock`。
3. 1.5 秒去抖：Resume 与 StatusChange 连续到达时只执行一次；`ReapplyNow()` 强制绕过去抖。
4. 重放顺序：性能模式 → 风扇曲线 → 强冷 → 充电上限 → Windows 电源模式。
5. 模式 0/1/2 调用 `EcService.ApplyPerformanceMode`；模式 3 依次写 PL1/PL2/PL4、TCC，最后写 `CUSTOM_MODE=0x41` 进入自定义模式（`0x40` 为退出，均已在 `EcService` 写白名单中）。
6. 所有失败步骤写入 `reapply.log`，格式为 `时间 [FAIL] 步骤：详情`；正常进度只走回调，不写文件。
7. `SystemEvents` 订阅失败时捕获异常，服务退化为只能手动 `ReapplyNow()`，不影响其他功能。

注意事项：

- 必须在 `EcService.TryOpen` 成功之后调用 `Start`，否则首次重放会因 EC 未连接被跳过。
- `PowerModes.StatusChange` 在电池百分比变化时也可能触发，因此重放会多次执行；1.5 秒去抖只能合并短时间内的重复事件。
- `ApplyPerformanceMode` 内部会同步官方控制台的 `MainOption.json`，这是现有行为，不是新增副作用。

## 5. AutomationService

```csharp
var automation = new AutomationService(store, reapply);
automation.RefreshRateSetter = hz => ApplyRefreshRateFromUi(hz); // 主程序接线
automation.GpuPreferenceSetter = mode => RememberGpuPreference(mode); // 只记录，不写 NVRAM
automation.Log = msg => Debug.WriteLine(msg);
automation.RuleApplied += (_, e) => Debug.WriteLine($"{e.Rule.Name}: {e.Result}");

automation.Enabled = true;
automation.Start();
```

API：

- `Enabled`：总开关；关闭时仍轮询供电状态，但不执行规则。
- `Rules`：规则深拷贝列表。
- `AddRule(rule)` / `UpdateRule(rule)` / `RemoveRule(id)` / `ResetToDefaults()`：代码内增删改，自动保存并触发 `RulesChanged`。
- `Start()` / `Stop()`：订阅电源事件 + 2 秒轮询 AC 状态。
- `NotifyPowerState(bool)` / `Trigger(AutomationTrigger)`：测试或外部触发。
- 事件：`EnabledChanged`、`RulesChanged`、`RuleApplied`。
- 回调：`RefreshRateSetter`、`GpuPreferenceSetter`、`ApplySlotCallback`、`ReplayCallback`、`Log`。

默认规则：

| Id | 触发 | 动作 | 默认值 | 默认启用 |
|---|---|---|---|---|
| `ac-profile` | 插电 | 应用槽 | 2（配置 3） | 是 |
| `battery-profile` | 电池 | 应用槽 | 0（配置 1） | 是 |
| `resume-replay` | 唤醒 | 重放当前槽 | — | 是 |
| `unlock-replay` | 解锁 | 重放当前槽 | — | 否 |
| `ac-refresh` | 插电 | 设置刷新率 | 0（跳过） | 否 |
| `battery-refresh` | 电池 | 设置刷新率 | 0（跳过） | 否 |
| `ac-gpu` | 插电 | 显卡偏好 | 1 独显 | 否 |
| `battery-gpu` | 电池 | 显卡偏好 | 0 混合 | 否 |

动作语义：

- `ApplyProfile`：默认 `store.ActiveIndex = Value` 后重放；设置了 `ApplySlotCallback` 时完全交给回调。
- `ReplayProfile`：优先 `ReplayCallback`，否则调用 `reapply.RequestReplay()`。
- `SetRefreshRate`：`Value > 0` 才调用 `RefreshRateSetter`；未接线时记录“跳过”。
- `SetGpuPreference`：只调用 `GpuPreferenceSetter`，不触碰 `GpuModeService.SetMode`。

`AutomationService` 与 `ReapplyService` 都会监听唤醒；自动化规则通过 `RequestReplay()` 进入同一个 1.5 秒去抖窗口，因此同一次唤醒不会写两遍 EC。若不需要自动化层的唤醒重放，把 `resume-replay` 规则设为 `Enabled=false` 即可。

## 6. StartupService

```csharp
bool enabled = StartupService.IsEnabled;
bool matches = StartupService.IsEnabledForCurrentProcess;
StartupService.Enable(out string enableLog);
StartupService.Disable(out string disableLog);
```

行为：

- 只操作 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`，值名固定 `MechControl`。
- 写入值为带引号的当前进程路径，例如 `"C:\Program Files\MechControl\MechControl.exe"`。
- 不写 HKLM、不创建计划任务、不需要管理员权限。
- `Disable` 只删除 `MechControl` 一个值，不删除整个 Run 键。
- `IsEnabledForCurrentProcess` 用于识别“程序被移动/覆盖后，Run 项仍指向旧路径”的情况；设置页可以据此提示重新启用。
- 用户也可以在 Windows 设置 → 应用 → 启动中关闭它；`IsEnabled` 会如实反映。

## 7. 主程序接线

推荐位置：`MainWindow.OnRootLoaded`，在 `_ec.TryOpen` 成功、各页面 `Attach` 之后。

```csharp
private ProfileStore? _profiles;
private ReapplyService? _reapply;
private AutomationService? _automation;

// OnRootLoaded 内，_ec.TryOpen 之后
_profiles = new ProfileStore();
_profiles.Load();

_reapply = new ReapplyService(_ec, _profiles);
_reapply.Start(msg => Debug.WriteLine($"[reapply] {msg}"));

_automation = new AutomationService(_profiles, _reapply);
_automation.Log = msg => Debug.WriteLine($"[automation] {msg}");

// 刷新率：需要 DisplayPage 暴露一个公共方法，或把现有切换逻辑抽成可注入委托。
// 当前 DisplayPage 的 TryApplyRefresh 是 private，本任务不允许改现有文件。
_automation.RefreshRateSetter = hz => DisplayView.ApplyRefreshRate(hz);

// 显卡偏好：只记录/提示，不写 NVRAM。
_automation.GpuPreferenceSetter = mode =>
    Debug.WriteLine($"显卡偏好值 {mode}（未写固件）");

// Enabled 已从 automation.json 读取，首次默认 false。
// 不要在这里无条件赋值，否则会覆盖用户上次的开关状态。
_automation.Start();
```

退出时（`OnClosed`）：

```csharp
_automation?.Dispose();
_reapply?.Dispose();
```

数据来源：

- EC：始终使用 `MainWindow` 中已有的 `_ec`。不要在每个服务里 `new EcService()`。
- 传感器：`SensorService` 与自动化无直接关系；插电状态由 `GetSystemPowerStatus` 轮询，不依赖 `SensorService`。
- 刷新率：由 `DisplayPage` 的显示配置逻辑负责，`AutomationService` 只发 Hz 数字。
- 显卡模式：`GpuModeService` 负责读写 UEFI 变量；`AutomationService` 只传偏好值，避免自动改固件导致重启。

设置页可接入：

```csharp
StartupSwitch.IsOn = StartupService.IsEnabled;
StartupSwitch.Toggled += (_, _) =>
{
    if (StartupSwitch.IsOn)
    {
        if (!StartupService.Enable(out string log)) { /* 回滚开关并显示 log */ }
    }
    else
    {
        if (!StartupService.Disable(out string log)) { /* 回滚开关并显示 log */ }
    }
};
```

配置槽页面可接入：

- 切换槽：`store.ActiveIndex = index; store.Save(); reapply?.ReapplyNow();`
- 保存当前状态：`store.Snapshot(ec, out log, currentRefreshHz, currentGpuMode);`
- 导入/导出：`store.Export(path, out log)` / `store.Import(path, out log)`。

## 8. 开机自启的实际行为

1. 用户打开设置页开关后，`StartupService.Enable` 写入 HKCU Run。
2. 下次登录时 Windows 启动 `MechControl.exe`，与手动双击一致。
3. `MainWindow` 在 `OnRootLoaded` 中打开 EC，随后 `ReapplyService.Start` 立即重放一次活动槽。
4. 如果程序被移动到新目录，旧 Run 项仍指向旧路径；需要重新调用 `Enable` 覆盖，或用 `IsEnabledForCurrentProcess` 检测。
5. 关闭开机自启不会删除 `profiles.json` / `automation.json`。

## 9. 未验证点

- 未运行 `dotnet build`（按任务要求，多个任务并行）。本文件的 API 与类型按现有工程引用编写，但编译结果需主程序合并后确认。
- `Microsoft.Win32.SystemEvents` 在当前 WinUI 3 + 自包含发布配置下的运行时加载未实测；代码已用 try/catch 退化为手动重放。
- 自定义模式进入采用 `EcService` 白名单注释中的 `CUSTOM_MODE=0x41`，尚未在真机上验证“先写功耗墙、再进入”的顺序是否会被 EC 接受。
- TCC 采用 `EcService` 注释约定的 bit7 使能 + 低 7 位偏移编码，实际温控效果与偏移方向未在本机验证。
- 显卡偏好值 0/1/2 与 `GpuMode` 枚举一致，但自动化服务不调用 `GpuModeService`，实际切换需要主程序另行确认。
- 刷新率回调依赖 `DisplayPage` 暴露公共方法；当前页面中的切换逻辑是 private，需在后续任务中抽出。
- `PowerModes.StatusChange` 的触发频率与去抖效果需要在真机上观察 `reapply.log`。
- HKCU Run 的自启路径在 MSIX 打包场景下不适用；当前工程为 `WindowsPackageType=None` 的非打包模式。

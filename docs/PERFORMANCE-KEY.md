# 物理性能键（AcpiTest_EventULong）接入说明

> 状态：`Services/PerformanceKeyService.cs` 已实现；**尚未接线、未构建、未实机验证**。
> 依据：Uniwill Control Utility / OpenRevo 的 EC 协议说明——ACPI WMI provider 会抛
> `AcpiTest_EventULong` 事件，物理性能键载荷为 `176`（0xB0）；只有在 EC 手动控制门
> `0x0741` 的 bit0 置位时，该事件才有效。
> 本次未新增 NuGet，`System.Management 9.0.0` 已在 `MechControl.csproj` 中。

---

## 1. 服务 API

文件：`Services/PerformanceKeyService.cs`

| 成员 | 说明 |
|---|---|
| `PerformanceKeyService()` | 不注入 EC，仅监听；`EnsureManualGate()` 会返回 false |
| `PerformanceKeyService(EcService ec)` | 注入主程序已打开的 EC，用于手动控制门 |
| `event EventHandler? Pressed` | 收到载荷 176 时触发；**回调在 WMI 后台线程** |
| `bool Start()` / `bool Start(out string log)` | 订阅 `root\WMI` 的 `AcpiTest_EventULong`；失败只返回 false，不抛异常 |
| `void Stop()` | 停止并释放 watcher；重复调用安全 |
| `bool IsRunning { get; }` | 是否已成功订阅且监听仍在运行 |
| `bool EnsureManualGate()` / `bool EnsureManualGate(out string log)` | 读 `0x0741`，读成功才把 bit0 置 1；读失败不写，返回 false |
| `void Dispose()` | 等价于 Stop，并标记服务不可再启动 |

行为细节：

- WQL 固定为 `SELECT * FROM AcpiTest_EventULong`，命名空间 `root\WMI`。
- 载荷属性按 `ULong` → `Data` → `EventData` 顺序查找，再做一次兜底扫描；
  兼容整数、字符串、字节数组、托管数组和嵌套 `ManagementBaseObject`。
- 只有载荷等于 `176` 才触发 `Pressed`。
- `OnEventArrived` 整体包在 try/catch 中；单个订阅者抛异常也只写日志，不会让 WMI 事件线程退出。
- 订阅不到事件类时返回 false，并写入固定文案：
  `本机 WMI 未提供 AcpiTest_EventULong`。
- 所有失败写入 `%LOCALAPPDATA%\MechControl\perfkey.log`，写日志自身失败会被静默忽略。

`0x0741` 与 `EcService.AddrApOemByte`（1857）是同一个已知寄存器；
`EnsureManualGate` 只做 bit0 的读改写，不碰其他位，也不写任何未收录寄存器。

---

## 2. 主程序接线步骤（本次未修改任何页面/窗口文件）

### 2.1 创建与启动

建议放在 `MainWindow.OnRootLoaded` 中，紧跟 `_ec.TryOpen(...)` 之后：

```csharp
private PerformanceKeyService? _perfKey;

// OnRootLoaded 内，_ec.TryOpen 之后
_perfKey = new PerformanceKeyService(_ec);

// 先确保手动控制门；失败不致命，只是物理键可能不产生事件。
_perfKey.EnsureManualGate(out string gateLog);

// 回调在 WMI 线程，必须切回 UI 线程处理。
_perfKey.Pressed += (_, _) => _queue.TryEnqueue(CyclePerformanceMode);

if (!_perfKey.Start(out string keyLog))
{
    // 降级：性能键不可用，程序其余功能不受影响。
    // 需要提示时把 keyLog 写到 ProbeText 或设置页状态文本。
}
```

`_queue` 是 `MainWindow` 已有的 `DispatcherQueue` 字段。

### 2.2 循环性能模式

`ApplyPerformanceMode` 会同步访问 EC（内部有等待），必须放到后台线程；
按下瞬间只做一次切换，避免连发导致 EC 写入竞争：

```csharp
private bool _modeSwitchBusy;

private void CyclePerformanceMode()
{
    if (_modeSwitchBusy || _ec is not { IsOpen: true })
    {
        return;
    }

    _modeSwitchBusy = true;
    _ = Task.Run(() =>
    {
        try
        {
            // 已有的读取/写入逻辑：0 办公、1 均衡、2 狂暴。
            int current = _ec.ReadPerformanceMode() ?? 1;
            int next = current switch
            {
                0 => 1,
                1 => 2,
                _ => 0
            };

            _ec.ApplyPerformanceMode(next, out string log);

            _queue.TryEnqueue(() =>
            {
                _modeSwitchBusy = false;

                // 复用 PerformancePage 已有的 Attach + Refresh，无需新增页面接口。
                PerformanceView.Attach(_ec);
                // 托盘颜色由 MainWindow 现有的 5 秒定时器刷新，无需额外处理。
            });
        }
        catch
        {
            _queue.TryEnqueue(() => _modeSwitchBusy = false);
        }
    });
}
```

说明：

- 模式循环按 `0 → 1 → 2 → 0`，不进入自定义模式（自定义需要用户单独调 PL1/PL2）。
- 性能页切换模式的真实写入入口就是 `EcService.ApplyPerformanceMode`，页面本身没有公开的
  `SetMode`；调用 `PerformanceView.Attach(_ec)` 会触发页面已有的 `Refresh()`，
  同步模式卡、功耗墙显示。
- 若希望按键后立即刷新托盘图标，可把 `MainWindow` 里现有的托盘刷新逻辑抽成方法后调用；
  目前等待 5 秒定时器刷新也能保持一致。
- `Pressed` 处理器应保持短小。不要在回调里直接操作 XAML 或同步执行 EC 写入。

### 2.3 退出

在 `MainWindow.OnClosed` 中，**先停监听，再释放 EC**：

```csharp
_perfKey?.Dispose();
_ec.Dispose();
```

顺序不能反：`Stop/Dispose` 期间可能还有 WMI 回调在途，服务内部会兜底，但 EC 已释放时
不应再进入模式切换逻辑。

---

## 3. 权限要求

- 读取/写入 `\\.\ACPIDriver` 与订阅 `root\WMI` 事件都需要**管理员权限**。
- 当前 `app.manifest` 没有配置 `requestedExecutionLevel=requireAdministrator`，
  因此需要用户手动“以管理员身份运行”。未提权时：
  - `_ec.TryOpen` 失败，`EnsureManualGate` 返回 false；
  - `Start` 仍可能成功，但物理键事件通常不会出现；
  - 模式循环直接跳过，不会崩溃。
- 若后续希望自动提权，需要维护者单独修改 manifest；本次按约束未改动。

---

## 4. 失败与降级行为

| 场景 | 表现 | 日志 |
|---|---|---|
| 本机 WMI 没有事件类 | `Start` 返回 false，`Pressed` 永不触发 | `本机 WMI 未提供 AcpiTest_EventULong：...` |
| WMI 服务/命名空间访问失败 | `Start` 返回 false | `订阅性能键事件失败：...` |
| 非管理员启动 | `EnsureManualGate` 返回 false；`Start` 可能成功但按键无事件 | `EC 未连接（需要管理员权限）` |
| `0x0741` 读取失败 | 不写入，返回 false | `读取手动控制门 0x0741 失败(...)，不执行写入` |
| 写 bit0 失败/回读不符 | 返回 false | `写入手动控制门 0x0741 失败(...)` / `...回读未确认` |
| 事件载荷解析失败或不是 176 | 静默忽略，不影响其他事件 | 不记录，避免事件刷屏 |
| 某个 `Pressed` 订阅者抛异常 | 捕获后继续监听 | `性能键 Pressed 订阅者异常：...` |
| 监听被 WMI 意外停止 | `IsRunning` 变为 false | `性能键监听意外停止：<Status>` |

统一降级原则：性能键只是附加输入通道。任何一步失败都不能影响窗口、托盘、
性能页和 EC 页面本身的正常工作。

---

## 5. 验证步骤（待实机执行）

1. 以管理员身份启动 MechControl（或确认开发环境已提权）。
2. 只读确认事件类是否存在：
   ```powershell
   Get-CimClass -Namespace root\WMI -ClassName AcpiTest_EventULong
   ```
3. 接线后启动程序，检查日志：
   ```powershell
   Get-Content "$env:LOCALAPPDATA\MechControl\perfkey.log" -Tail 20
   ```
   正常情况下应看到 `性能键监听已启动`；若类缺失则应看到
   `本机 WMI 未提供 AcpiTest_EventULong`。
4. 按一次物理性能键，确认：
   - 性能模式在办公/均衡/狂暴之间循环；
   - 性能页模式卡与功耗墙刷新；
   - 托盘颜色在 5 秒内跟随变化；
   - `perfkey.log` 中没有订阅者异常。
5. 反复快速按 5 次，确认不会叠加并发 EC 写入，也不会卡死 UI。
6. 退出程序，确认 `perfkey.log` 没有停止监听相关异常，托盘图标正常消失。

---

## 6. 已知限制

- 事件是否可用取决于机型/BIOS 是否暴露 `AcpiTest_EventULong`；未暴露时只能降级。
- `EnsureManualGate` 只保证 bit0 置位，不验证 EC 固件是否真的会上报按键。
- 不同固件可能使用不同属性名或数值编码，解析器已做多候选与类型容错，但 176 的
  约定来自 Uniwill Control Utility / OpenRevo，仍需在本机实测确认。
- 事件回调线程不是 UI 线程，任何订阅者都必须自行 `DispatcherQueue.TryEnqueue`。
- 本次没有运行 `dotnet build`，也没有实机按键测试；首次接线后按第 5 节验证。

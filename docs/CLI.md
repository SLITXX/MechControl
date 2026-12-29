# MechControl CLI

MechControl 提供一套命令行接口，供脚本读取状态、切换性能模式和写入硬件设置。实现位于：

- `Services/CliCommandService.cs`：参数解析、命令执行、JSON 输出、管道客户端。
- `Services/CliPipeServer.cs`：运行中实例的命名管道服务器。

CLI 不创建窗口。所有硬件写入都复用 `EcService`、`WindowsPower`、`GpuModeService` 的公开方法，不直接 P/Invoke EC 驱动。

## 1. 基本用法

```text
MechControl.exe --status
MechControl.exe --mode turbo
MechControl.exe --fan-boost on
MechControl.exe --battery-limit 80
MechControl.exe --power-mode perf
MechControl.exe --gpu-mode discrete --yes
MechControl.exe --help
```

一次调用只能执行一个命令。`--yes` 只用于 `--gpu-mode` 的二次确认。

读写 EC 需要管理员权限；读写 NVRAM 还要求固件允许 `SetVariable`。未以管理员身份运行时，依赖 EC 的命令返回退出码 `3`，NVRAM 写入返回 `4`。

## 2. 命令表

| 参数 | 取值 | 说明 | 需要 EC |
|---|---|---|---|
| `--status` | 无 | 读取当前状态并输出 JSON | 是 |
| `--mode` | `office` / `balance` / `turbo` / `custom` | 切换性能模式；`custom` 进入自定义档，沿用当前 PL/TCC | 是 |
| `--fan-boost` | `on` / `off` | 开关风扇强冷（`FAN_BOOST_CLAMP` bit6） | 是 |
| `--battery-limit` | `100` / `80` / `60` | 设置充电上限，下次充电生效；写入机器级设置，插拔电切换配置槽不会覆盖 | 是 |
| `--power-mode` | `perf` / `balanced` | 切换 Windows 电源模式（最佳性能 / 平衡） | 否 |
| `--gpu-mode` | `hybrid` / `discrete` / `integrated` | 写入固件变量；必须同时给 `--yes`，重启后生效 | 否 |
| `--help` / `-h` | 无 | 输出帮助 | 否 |

`--mode custom` 走 `EcService.ApplyCustomMode`：如果自定义 PL1/PL2/PL4 为空或无效，先补官方默认 75/85/145；同时写全表风扇、官方 GPU 邮箱默认值和 `FAN_CLAMP=0x00`，最后写 `CUSTOM_MODE=0x41`。CLI 暂不提供修改 PL 的参数，功耗墙仍需在界面“性能 → 自定义”中写入。

## 3. 输出

正常情况下，除 `--help` 外，标准输出是一行 JSON：

```json
{"ok":true,"exitCode":0,"command":"mode","message":"...","data":{"mode":"turbo","modeIndex":2}}
```

字段说明：

- `ok`：`exitCode == 0` 时为 `true`。
- `exitCode`：进程退出码，和命令行返回值一致。
- `command`：执行的命令名。
- `message`：中文结果说明；成功且无需说明时可能省略。
- `data`：命令相关数据；无数据时省略。
- 值为 `null` 的字段会被省略。

### 3.1 `--status` 示例

```json
{
  "ok": true,
  "exitCode": 0,
  "command": "status",
  "data": {
    "mode": "balance",
    "modeIndex": 33,
    "customMode": false,
    "fanRpm": {
      "cpu": 2410,
      "gpu": 2360
    },
    "fanBoost": false,
    "temperatures": {
      "cpu": 57.5,
      "gpu": 49
    },
    "battery": {
      "percent": 78,
      "limit": 80,
      "plugged": true,
      "protMode": 17,
      "platformRealId": 4,
      "chargeCtrl": 208,
      "gateStatus": 38
    },
    "gpuMode": "hybrid",
    "powerMode": "balanced"
  }
}
```

- `mode`：`office` / `balance` / `turbo` / `custom`；`custom` 由 `CUSTOM_MODE=0x41` 判定。
- `modeIndex`：`MODE_INDEX` 原始字节。
- `customMode`：是否处于自定义模式。
- `fanRpm`：主风扇与副风扇 RPM，读取失败时省略对应字段。
- `temperatures`：来自 LibreHardwareMonitor，单位 °C；传感器不可用时省略。
- `battery.percent`：系统电量，`battery.limit`：充电上限，`battery.plugged`：是否接电源。
- `battery.protMode`：`BATTERY_PROT_MODE(0x7A6)` 原始字节，bit5:4 是档位（0=100 / 1=80 / 2=60）。
- `battery.platformRealId`：平台门控 `0x7C3`，上限低于 95 时应为 4，满充时为 7。
- `battery.chargeCtrl`：充电控制寄存器 `0x7B9` 原始字节，**只读诊断**。本项目不写它；上限和 40–60 回差由 `0x7A6` 档位对应的固件策略管理。
- `battery.gateStatus`：`0x742` 门控状态，bit2 置位表示固件已经激活限充环路。
- `gpuMode`：`hybrid` / `discrete` / `integrated`；固件变量读取失败时省略，并在 `gpuModeError` 中给出原因。
- `powerMode`：`perf` / `balanced`。

### 3.2 控制台与日志

主程序是 WinExe：

- 有控制台时写 UTF-8 控制台。
- 没有控制台但 stdout 被重定向时，写 UTF-8 重定向目标，同时追加到日志。
- 没有控制台且未重定向时，结果写入：
  `%LOCALAPPDATA%\MechControl\cli.log`

脚本建议显式重定向 stdout：

```powershell
$json = & '.\MechControl.exe' --status | Out-String
$state = $json | ConvertFrom-Json
$state.data.battery.percent
```

## 4. 退出码

| 退出码 | 含义 |
|---|---|
| `0` | 成功 |
| `2` | 参数错误，包括缺少取值、取值非法、一次指定多个命令、`--gpu-mode` 缺少 `--yes` |
| `3` | EC 未连接（驱动未加载或权限不足） |
| `4` | 写入失败、固件变量读取失败、管道通信失败或内部执行异常 |

`--gpu-mode` 缺少 `--yes` 时不会写 NVRAM，返回 `2`，响应中带 `"requiresConfirmation": true`。

## 5. 命名管道协议

运行中的 MechControl 会监听：

```text
\\.\pipe\MechControl
```

新启动的 `MechControl.exe` 检测到已有实例时，会优先把命令转发给该管道；管道不存在时才自行打开 EC 执行。

- 编码：UTF-8，无 BOM。
- 一条连接只处理一条请求。
- 请求和响应都以换行结束。
- 响应始终是一行 JSON（`--help` 的帮助文本放在 `data.help`）。
- 服务器一次处理一个请求；并发脚本会排队。

### 5.1 请求格式

纯文本命令行：

```text
--status
```

或 JSON：

```json
{"args":["--gpu-mode","discrete","--yes"]}
```

### 5.2 响应格式

```json
{"ok":true,"exitCode":0,"command":"status","data":{...}}
```

请求 JSON 无效、缺少 `args` 数组或 `args` 含非字符串元素时，返回 `exitCode: 2`。

### 5.3 PowerShell 客户端示例

```powershell
$pipe = [System.IO.Pipes.NamedPipeClientStream]::new(
    '.', 'MechControl', [System.IO.Pipes.PipeDirection]::InOut)
$writer = $null
$reader = $null
try {
    $pipe.Connect(3000)
    $utf8 = [System.Text.UTF8Encoding]::new($false)
    $writer = [System.IO.StreamWriter]::new($pipe, $utf8, 4096, $true)
    $reader = [System.IO.StreamReader]::new($pipe, $utf8, $false, 4096, $true)
    $writer.AutoFlush = $true
    $writer.WriteLine('--status')
    $response = $reader.ReadLine()
    $response | ConvertFrom-Json | ConvertTo-Json -Depth 8
}
finally {
    if ($null -ne $writer) { $writer.Dispose() }
    if ($null -ne $reader) { $reader.Dispose() }
    $pipe.Dispose()
}
```

## 6. 接线（由主程序完成）

命令行入口必须在 `App.OnLaunched` 的最前面执行，早于创建窗口：

```csharp
if (Services.CliCommandService.TryHandle(
        System.Environment.GetCommandLineArgs(), out int cliExitCode))
{
    System.Environment.Exit(cliExitCode);
}
```

管道服务器在 `MainWindow` 完成 EC 初始化后启动，并在窗口退出时先于 EC 释放：

```csharp
private CliPipeServer? _cliPipe;

// OnRootLoaded 中，_ec.TryOpen(...) 之后
// _sensors 由后台任务创建，这里传入委托；尚未创建时 status 的温度为 null。
_cliPipe = new CliPipeServer(_ec, () => _sensors?.Read());
_cliPipe.Start();

// OnClosed 中，_ec.Dispose() 之前
_cliPipe?.Dispose();
_cliPipe = null;
```

## 7. 已知限制

- 运行中实例和 UI 共用同一个 `EcService`。`EcService` 的每次寄存器读写有锁，但多步模式切换不是整体事务，极短时间内与 UI 或自动重放服务同时操作可能出现交错。脚本不应在用户手动切换模式或自动重放执行时写入。
- 管道不可连接时，CLI 会退化为自己打开 EC 直接执行；此时可能与运行中的 UI 同时访问 EC。
- 管道使用 `PipeOptions.CurrentUserOnly`，但同一用户下的其他进程仍可连接并执行命令。不要把 MechControl 暴露给不受信任的脚本环境。
- 多个 MechControl UI 实例同时运行会同时监听同名管道，客户端连接目标不确定。当前程序没有单实例互斥。
- `--mode custom` 只进入自定义档，未提供 PL1/PL2 参数，不能仅靠 CLI 修改自定义功耗墙。
- 显卡模式写入后需要重启，且写入期间断电有风险。

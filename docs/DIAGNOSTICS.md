# MechControl 崩溃与传感器诊断

## 已观察到的现象

- 2026-11-13 至 11-15 的崩溃现场里，**每次都加载了**：
  - `C:\Program Files\Windhawk\Engine\1.7.3\64\windhawk.dll`
  - `C:\ProgramData\Windhawk\Engine\Mods\64\win32-ui-modernizer_1.0.4_782189.dll`
  - NVIDIA 注入模块：`nvspcap64.dll`、`NvMemMapStoragex.dll`、`nvwgf2umx.dll`、`nvidia` overlay
- 崩溃码包括：
  - `0xC0000374`：堆损坏（ntdll）
  - `0xC0000409`：fast-fail
  - `0xC000027B` / `0x8000000E`：WinRT stowed exception
  - `0x80004005`、`0x802B000A`：COM / WinRT 失败
- 这类原生堆损坏与 in-process Win32 hook（Windhawk mod、NVIDIA overlay）高度相关；目前还不能 100% 归因，需要 dump 验证。

## 先做的排除实验

1. Windhawk → `win32-ui-modernizer` → 高级/设置 → **排除程序** 添加 `MechControl.exe`（或临时停用该 mod）。
2. NVIDIA App → 设置 → **叠加层/Overlay** → 关闭，或把 `MechControl.exe` 加入不注入列表。
3. 完全退出 MechControl（托盘 → 退出），重新启动，正常使用 1–2 天。
4. 如果崩溃消失，说明是注入 hook 导致；再逐项恢复以确认是哪一项。

## 采集诊断

### 1. 开启崩溃 dump（管理员 PowerShell）

```powershell
powershell -ExecutionPolicy Bypass -File tools\enable-localdumps.ps1
```

会写入：

```
HKLM\SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\MechControl.exe
DumpFolder = %LOCALAPPDATA%\MechControl\dumps
DumpType   = 2 (full)
DumpCount  = 10
```

下一次崩溃会自动生成 `.dmp`。关闭 dump：

```powershell
powershell -ExecutionPolicy Bypass -File tools\enable-localdumps.ps1 -Disable
```

### 2. 生成诊断报告

```powershell
powershell -ExecutionPolicy Bypass -File tools\collect-diagnostics.ps1
```

输出：`%LOCALAPPDATA%\MechControl\diagnostics\diagnostics-<时间>.txt`

包含：
- 进程启动时间、内存、响应状态
- 所有非系统模块（可直接看到 Windhawk / NVIDIA 注入）
- 最近 3 天 Application 崩溃事件（异常码、故障模块）
- 最近 WER 报告签名与注入了哪些 hook
- `lifecycle.log` / `crash.log` / `sensors.log` / `reapply.log` / `panel.log` / `fan_safety.log` / `lighting.log`
- `settings.json`
- EC 关键寄存器：`0x767`（USB 供电等 trigger）、`0x751`（性能模式）、`0x770`、`0x7A6`、`0x7AB`、`0x7C3`、`0x7C5`

### 3. 下一次崩溃后

把以下内容一起提供：
- `%LOCALAPPDATA%\MechControl\diagnostics\diagnostics-*.txt`
- `%LOCALAPPDATA%\MechControl\dumps\*.dmp`
- 崩溃前最后操作（切页、开关托盘面板、插拔电、改灯效等）

## 应用侧已加入的自愈

- 仪表盘传感器读取失败会写 `lifecycle.log`：`dashboard sensor read failed: ...`。
- 仪表盘顶部出现「传感器离线 · 重试」按钮，点击会丢弃旧 `SensorService` 并重新创建。
- 主窗口每 5 秒检查一次：
  - 可见但没有传感器 → 自动重建。
  - 传感器加载卡死超过 15 秒 → 解锁并重试。
- `EnsureSensors` 失败会写 `sensors.log`，不再静默停在 `--`。
- `ProcessExit` / `SessionEnding` 写入 `lifecycle.log`，用于区分正常退出、关机与原生崩溃。

## 已知的传感器释放路径

主窗口收进托盘后，托盘面板关闭会释放传感器；再次打开面板或主窗口会重建。日志里出现以下序列是正常的：

```
OnTrayPanelHidden release sensors
EnsureSensors start released=True panel=True
EnsureSensors complete null=False released=True panel=True
EnsureSensors assigned
```

如果出现 `EnsureSensors failed` 或 `watchdog reset stuck sensor load`，说明创建传感器失败或加载卡死，需要结合 WER/dump 看是否与 NVIDIA 驱动 / LHM 原生模块有关。

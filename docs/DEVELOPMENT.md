# 开发与部署

## 日常改代码（不走安装包）

```powershell
# 编译 Release，直接从 build 输出启动（和 MyFinder 的开发流程一致）
.\dev.ps1

# 后台启动，只留托盘
.\dev.ps1 -Silent

# 编译 + publish 自包含目录，覆盖 C:\Program Files\MechControl 后启动
# 不会生成安装包，也不走 Inno Setup；需要管理员权限时会自动提权
.\dev.ps1 -Deploy
```

- 默认路径：`bin\x64\Release\net8.0-windows10.0.19041.0\win-x64\MechControl.exe`
- 设置、配置槽、自动化规则都在 `%LOCALAPPDATA%\MechControl`，开发版和安装版共用。
- 单实例互斥：运行开发版前脚本会先结束已有 MechControl 进程。

## 启动参数

| 参数 | 用途 |
|---|---|
| `--silent` / `--background` | 后台启动，窗口不显示，只留托盘；计划任务使用该参数 |
| `--page <tag>` | 调试时直接打开指定页面 |
| `--panel` | 调试时直接弹出性能面板 |
| `--accent <name>` | 调试时切换主题色 |

## 开机自启

计划任务名 `MechControl`，登录时以最高权限运行：

```
C:\Program Files\MechControl\MechControl.exe --silent
```

不要改回 `HKCU\...\Run`：程序要求管理员权限，Run 项在登录时不会自动提权，会被 Windows 跳过。

另有一条开机任务 `MechControlPrelight`（SYSTEM + 开机触发 + 最高权限），在登录界面之前点亮键盘：

```
C:\Program Files\MechControl\MechControl.exe --prelogin
```

- 读取 `%ProgramData%\MechControl\prelight.json`（由灯效设置自动镜像）
- 等待 HID 最多 12 秒，播 4 秒迎宾后继续推流用户当前效果
- 主程序自动接管前写 `%ProgramData%\MechControl\takeover.flag` 并等 120ms；prelight 命中后释放 HID，不提交黑帧
- 120 秒超时或主程序出现 30 秒仍无交接时回落固件效果
- 日志：`%ProgramData%\MechControl\prelight.log`

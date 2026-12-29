# MechControl

机械革命耀世 16 Ultra（同方 X6AR55xY / EC project 26）第三方控制台，用来替代官方控制中心。  
**WinUI 3 · C# · .NET 8 · Windows App SDK 2.4**，Material 3 Expressive 视觉风格 + 系统亚克力。

## 截图

![仪表盘](docs/screenshots/dashboard.png)

| 性能模式 | 键盘灯光 |
|---|---|
| ![性能模式](docs/screenshots/performance.png) | ![键盘灯光](docs/screenshots/lighting.png) |

## 功能

- **仪表盘** — CPU / GPU 温度、功耗、负载、双风扇转速实时卡片，60 点趋势曲线，波浪进度条
- **性能模式** — 办公 / 均衡 / 狂暴 / 自定义四档，PL1 / PL2 / PL4 功耗墙读写，模式切换同步回官方控制中心
- **风扇曲线** — 16 档 CPU / GPU 温度-占空比曲线编辑器（拖拽节点、单调约束、松手回弹），写入 EC 风扇表
- **键盘灯效** — ITE8291 键盘 RGB：逐帧推流引擎（20 种动态效果、音乐频谱律动、自定义逐键画板）+ 固件灯效引擎（11 种），开机前迎宾灯效（SYSTEM 计划任务）
- **显示** — 亮度（WMI，拖动连续生效）、刷新率切换、屏幕色彩增强（色温 / 饱和度 / 对比度 / Gamma / RGB 增益）与 ICC 配置文件导入
- **电池** — 三档充电上限（100 / 80 / 60）+ 平台门控与限充守护，电量波浪显示
- **GPU 超频** — NVAPI pstate 偏移滑杆（核心 −250~+250 MHz、显存 0~1000 MHz），含启动安全策略（仅狂暴/自定义模式生效、系统稳定后才应用、异常关机自动关闭）
- **自动化** — 可编排的电源 / 模式 / 灯效自动化规则与 5 个配置槽，支持导入导出
- **托盘与面板** — 系统托盘图标 + 独立性能速览面板，支持 `--silent` 静默启动

## 技术要点

- **直接访问 EC**：通过 `\\.\ACPIDriver`（UWACPIDriver）IOCTL `0x9C40A488` / `0x9C40A48C` 读写嵌入式控制器寄存器，实现模式切换、功耗墙、风扇表、充电上限、USB 关机供电等硬件控制
- **HID 灯效协议**：用户态 HID 读写 ITE8291 键盘背光，逐键 RGB 映射（102 键物理布局），推流与固件双引擎自动切换
- **动效引擎**：自研弹簧物理积分（半隐式欧拉，1/240s 子步 + `CompositionTarget.Rendering`，收敛自动解绑），分段控件、滑杆、卡片跨列迁移均采用物理驱动
- **动态取色**：Monet 风格 TonalSpot 调色板，从系统强调色生成深浅两套 Material 3 配色
- **系统集成**：Win32 托盘（`TaskbarCreated` 重建）、前台窗口握手（`AttachThreadInput`）、计划任务开机自启、NVAPI / LibreHardwareMonitor 传感器

## 文档

- [`DESIGN.md`](DESIGN.md) — 设计语言与动效参数
- [`UI-RULES.md`](UI-RULES.md) — UI 交互 / 托盘 / 窗口规则
- [`CHANGELOG.md`](CHANGELOG.md) — 版本迭代记录
- [`docs/`](docs/) — 开发部署、EC 寄存器、CLI、自动化与诊断说明

## 构建与运行

```powershell
dotnet build -c Debug -p:Platform=x64
```

输出：`bin\x64\Debug\net8.0-windows10.0.19041.0\MechControl.exe`  
EC 访问需要管理员权限（manifest 已声明 `requireAdministrator`）。

```powershell
.\dev.ps1            # 编译 Release 并启动
.\dev.ps1 -Deploy    # 编译 + 发布到 C:\Program Files\MechControl
```

## 致谢

EC 寄存器表与协议数据参考了以下开源项目：

- [faintonce/open-revo](https://github.com/faintonce/open-revo) — X6AR55 风扇曲线、PL 参数与 EC 寄存器表
- [Uniwill-Control-Utility](https://github.com/Uniwill-Control-Utility/Uniwill-Control-Utility) — EC 引擎分层设计
- [AstralMemory/RevoHelper](https://github.com/AstralMemory/RevoHelper)
- [ZavierChen/BetterRGB-ITE8291-Adaptive](https://github.com/ZavierChen/BetterRGB-ITE8291-Adaptive) — ITE8291 键盘灯效协议

## 免责声明与许可

本项目仅针对机械革命耀世 16 Ultra（X6AR55xY）开发。直接写 EC 寄存器存在风险，其他机型请勿直接使用。

基于 [MIT License](LICENSE) 开源。

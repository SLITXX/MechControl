# 驱动体检与更新

驱动页把三件事放在一起：

1. 本机设备节点体检（SetupAPI / CfgMgr32）——找 Code 28、Code 10、Code 43 等异常设备。
2. 已安装驱动清单（WMI `Win32_PnPSignedDriver`）——按设备类分组只读展示。
3. 驱动更新（Windows Update Agent COM）——搜索、下载、安装，**不自动重启**。

全部数据来自本机接口，不访问任何第三方驱动站，不爬取 OEM 下载页。

---

## 1. 文件

| 文件 | 作用 |
|---|---|
| `Services/DriverAuditService.cs` | SetupAPI 异常设备枚举 + WMI 已安装驱动 |
| `Services/DriverUpdateService.cs` | WUA 搜索 / 下载 / 安装 |
| `Pages/DriverPage.xaml` / `.xaml.cs` | 驱动页 UI 与交互 |

不新增 NuGet 包；`System.Management` 项目已有引用，WUA 通过 `Type.GetTypeFromProgID` 使用系统内置 COM。

---

## 2. DriverAuditService

```csharp
public static DriverAuditResult Read();
```

返回值：

```csharp
public sealed record ProblemDevice(
    string DeviceName,      // FriendlyName，缺失时回退 DeviceDesc
    string ClassName,       // SPDRP_CLASS，缺失为“未知类”
    uint ProblemCode,       // CfgMgr32 问题码（28 / 10 / 43 …）
    string StatusText);     // 中文说明，例如“未安装驱动程序（Code 28）”

public sealed record InstalledDriver(
    string DeviceName,
    string DeviceClass,
    string DriverVersion,
    DateTime? DriverDate,
    string Manufacturer,
    string InfName);

public sealed record DriverAuditResult(
    IReadOnlyList<ProblemDevice> ProblemDevices,
    IReadOnlyList<InstalledDriver> InstalledDrivers,
    string? Error);
```

### 2.1 数据来源

**异常设备**（`SetupAPI` + `cfgmgr32.dll`）：

```text
SetupDiGetClassDevsW(NULL, NULL, NULL, DIGCF_PRESENT | DIGCF_ALLCLASSES)
  → SetupDiEnumDeviceInfo
  → CM_Get_DevNode_Status           // status 含 DN_HAS_PROBLEM(0x400) 且 problem != 0
  → SetupDiGetDeviceRegistryPropertyW(SPDRP_FRIENDLYNAME / SPDRP_DEVICEDESC / SPDRP_CLASS)
  → SetupDiDestroyDeviceInfoList
```

只枚举**当前存在**的设备（`DIGCF_PRESENT`）。已拔掉的设备不会出现在列表里。

问题码说明覆盖常见码：1、2、3、4、5、6、7、10、14、18、19、21、22、24、28、31、32、37、39、43、44、45、48、52。未收录的码显示“设备存在问题（码 N）”，不猜含义。

**已安装驱动**（WMI）：

```sql
SELECT DeviceName, DeviceClass, DriverVersion, DriverDate,
       Manufacturer, InfName, DeviceID
FROM Win32_PnPSignedDriver
```

- 用 `DeviceID + DriverVersion` 去重。
- `DriverDate` 可能是 `DateTime`、WMI 日期字符串或普通字符串，统一转 `DateTime?`。
- 年份早于 1980 或晚于 2100 的哨兵值按无效日期处理。
- 设备类为空时归入“其他”。
- 结果按设备类、设备名排序。

### 2.2 失败降级

| 失败点 | 行为 |
|---|---|
| `SetupDiGetClassDevs` 失败 | `ProblemDevices` 为空，`Error` 包含 Win32 错误码 |
| 单个属性读取失败 | 该字段回退为空字符串，不影响其它设备 |
| `CM_Get_DevNode_Status` 非 0 | 跳过该节点 |
| WMI 连接 / 查询失败 | `InstalledDrivers` 为空，`Error` 包含异常类型 |
| 任一来源失败 | 另一来源仍正常返回，`Error` 用 ` · ` 拼接多条原因 |

`Read()` 不抛异常，可在后台线程直接调用。

---

## 3. DriverUpdateService

```csharp
public sealed class DriverUpdateService : IDisposable
{
    public DriverUpdateScanResult Search();
    public DriverOperationResult Download(IEnumerable<int> indices,
        IProgress<DriverProgress>? progress = null);
    public DriverOperationResult Install(IEnumerable<int> indices,
        IProgress<DriverProgress>? progress = null);
    public void Dispose();
}
```

`Search / Download / Install` 都是**同步阻塞**方法，调用方必须放进 `Task.Run`。内部用一把锁串行化 COM 调用。

### 3.1 数据模型

```csharp
public sealed record DriverUpdateInfo(
    int Index,              // WUA 更新集合下标，下载/安装时原样传回
    string Title,           // 通常包含驱动版本号
    string Manufacturer,
    string KbArticle,       // "KB1234567"，可能为空
    DateTime? DriverDate,   // IUpdate.DriverVerDate
    long SizeBytes,         // IUpdate.MaxDownloadSize
    bool IsDownloaded);

public sealed record DriverUpdateScanResult(
    IReadOnlyList<DriverUpdateInfo> Updates,
    string? Error,
    DateTime CheckedAt);

public sealed record DriverProgress(string Stage, double Fraction);

public sealed record DriverStepResult(
    int Index, string Title, bool Success, bool RebootRequired, string Message);

public sealed record DriverOperationResult(
    IReadOnlyList<DriverStepResult> Items,
    bool RebootRequired,
    bool AllSucceeded,
    string Message);
```

### 3.2 搜索

```csharp
Type.GetTypeFromProgID("Microsoft.Update.Session")
  → IUpdateSession.CreateUpdateSearcher()
  → searcher.Online = true
  → searcher.Search("IsInstalled=0 AND Type='Driver'")
```

- 隐藏更新（`IsHidden == true`）不显示，但保留其 WUA 集合下标，不重排。
- `Index` 用于后续 Download / Install，必须来自最近一次 `Search()`。
- 每次 `Search()` 都会释放旧的 COM 对象并重建更新集合，因此 UI 在重新检查后会清空勾选。

### 3.3 下载

```csharp
session.CreateUpdateCollection()      // 按 Index 加入选中的 IUpdate
session.CreateUpdateDownloader()
downloader.Updates = collection
downloader.Download()                 // IDownloadResult
  → GetUpdateResult(i).ResultCode / HResult
```

结果码：`2` 成功、`3` 成功但有警告、`4` 失败、`5` 已中止。

WUA 的下载是**一次阻塞调用**，没有逐字节进度。页面把 0–0.5 映射给下载阶段，0.5–1.0 映射给安装阶段。

### 3.4 安装

```csharp
update.AcceptEula()                   // 未接受过 EULA 的更新逐项接受
session.CreateUpdateInstaller()
installer.Updates = collection
installer.Install()                   // IInstallationResult
  → ResultCode / HResult / RebootRequired / GetUpdateResult(i)
```

- 只会安装**下载成功**的项（页面先过滤再调用 `Install`）。
- `RebootRequired` 汇总安装器与每项结果；只提示，**不调用重启 API**。
- EULA 自动接受等价于在 Windows Update 界面点“接受并安装”。如果不希望自动接受，删除 `AcceptEulas(ordered)` 调用，安装会因未接受许可而失败并在结果里提示。

### 3.5 错误描述

常见 HRESULT 转中文：

| HRESULT | 提示 |
|---|---|
| `0x80070422` | Windows Update 服务未启动 |
| `0x8024002E` | Windows Update 访问被策略限制 |
| `0x80240036` | Windows Update 服务已被禁用 |
| `0x8024000B` | 更新操作已取消 |
| `0x80240034` | 驱动更新下载失败 |
| `0x8024402C` | 网络代理或 DNS 解析失败 |
| `0x80240438` | 当前无法连接 Windows Update |
| `0x80248007` | Windows Update 数据存储状态异常 |

其他异常返回 `消息（0xXXXXXXXX）`，最多保留 160 字符。

### 3.6 失败降级

| 失败点 | 行为 |
|---|---|
| `Microsoft.Update.Session` 未注册 | `Updates` 为空，`Error` 为中文提示 |
| 搜索抛异常 | 释放 COM，返回空列表 + 中文 `Error` |
| 下载 / 安装抛异常 | 返回逐项失败结果，`Message` 带中文原因 |
| 未先搜索就下载 / 安装 | 返回“尚未完成驱动更新检查” |
| 索引越界或重复 | 自动过滤；没有有效索引时返回“未选择任何驱动更新” |
| 单项结果读取失败 | 该项标记失败，其他项继续 |

---

## 4. 页面行为

- 标题「驱动」，副标题「缺失驱动、异常设备与 Windows Update 驱动更新」。
- 顶部状态卡：异常设备数、可用更新数、最近检查时间，右侧「重新检查」Filled 胶囊按钮。
- 「异常设备」：设备名 / 类 / 问题码说明；无问题时显示“没有发现缺失或异常设备”。
- 「可用驱动更新」：标题、厂商、日期、KB、大小；复选框；底部「下载并安装所选」+ M3E 波浪进度条 + 状态文本。
- 「已安装驱动」：按设备类分组，最多 6 组、每组 6 项，只读。
- 安全提示：可能短暂黑屏、需要重启、建议先建还原点、本页不自动重启。
- 数字不带百分号；所有容器 20 圆角；按钮使用 `FilledButtonStyle`；颜色全部来自 `Mc*` 资源。
- 页面在首次加载时自动检查一次（SetupAPI + WUA 并行）。WUA 在线搜索可能持续数十秒，期间按钮禁用、状态文本显示“正在检查”。

`ApplyThemeColors()` 供主窗口在运行时切换主题色后重建列表配色。

---

## 5. 权限要求

| 能力 | 要求 |
|---|---|
| SetupAPI / CfgMgr32 枚举 | 普通用户可读；本程序已 `requireAdministrator` |
| WMI `Win32_PnPSignedDriver` | 普通用户可读 |
| WUA 搜索 | 需要 Windows Update 服务可访问；在线搜索需要网络 |
| WUA 下载 / 安装 / AcceptEula | **管理员权限**（本程序清单已要求） |
| 驱动安装 | 系统可能弹出驱动签名 / UAC / 重启提示 |

程序 `app.manifest` 已设置 `requestedExecutionLevel level="requireAdministrator"`，与 EC 直连一致。

---

## 6. 主程序接线

以下改动尚未执行（本次只新建文件），按顺序加入 `MainWindow.xaml` / `MainWindow.xaml.cs`：

### 6.1 导航项（MainWindow.xaml）

放在「设备」分组内、「系统」之前：

```xml
<Button x:Name="NavDrivers"
        Style="{StaticResource SideNavButtonStyle}"
        Click="Nav_Click"
        Tag="drivers">
    <StackPanel Orientation="Horizontal" Spacing="14">
        <FontIcon Glyph="&#xE7F2;" FontSize="18" />
        <TextBlock Text="驱动" Style="{StaticResource SideNavTextStyle}" />
    </StackPanel>
</Button>
```

### 6.2 页面宿主（MainWindow.xaml）

```xml
<Grid x:Name="PageHost">
    ...
    <pages:DriverPage x:Name="DriverView" Visibility="Collapsed" />
</Grid>
```

### 6.3 按压反馈数组（MainWindow.xaml.cs 构造函数）

```csharp
foreach (Button button in new[]
{
    NavDashboard, NavPerformance, NavFan, NavPower,
    NavLighting, NavDisplay, NavGpu, NavDrivers, NavSystem, NavSettings
})
```

### 6.4 OnRootLoaded

```csharp
DriverView.Attach(_ec);
```

`Attach` 只触发首次体检，驱动页本身不读写 EC。

### 6.5 ShowPage

```csharp
FrameworkElement target = tag switch
{
    ...
    "system" => SystemView,
    "drivers" => DriverView,
    _ => DashboardView
};
```

同时把 `DriverView` 加进隐藏其它页面的数组：

```csharp
foreach (FrameworkElement page in new FrameworkElement[]
{
    DashboardView, PerformanceView, FanView, PowerView, LightingView,
    DisplayView, GpuModeView, SystemView, DriverView, SettingsView
})
```

### 6.6 SetNavSelection

```csharp
(Button Button, string Tag)[] items =
{
    ...
    (NavDrivers, "drivers"),
    (NavSystem, "system"),
    (NavSettings, "settings"),
};
```

### 6.7 可选：运行时主题色刷新

`RefreshPalette()` 里加：

```csharp
DriverView.ApplyThemeColors();
```

页面本身监听 `ActualThemeChanged`，深浅色切换会自动重建列表。

---

## 7. 已知限制与风险

1. **WUA 搜索慢且不可取消**。COM `Search` 是同步调用，没有可靠的取消手段；页面用“按钮禁用 + 状态文本”兜底。网络差时可能等待数十秒。
2. **只覆盖 Windows Update 上的驱动**。OEM 私有驱动、官网才有的新版本不会出现；这是有意设计（不接第三方驱动站）。
3. **EULA 自动接受**。安装前对未接受的更新调用 `AcceptEula()`。如果合规上不允许，删除该调用即可。
4. **驱动安装可能黑屏 / 重启**。页面只提示，绝不自动重启。安装后未保存的工作可能受重启影响，安全提示已常驻页面底部。
5. **索引绑定最近一次搜索**。下载 / 安装必须使用同一次 `Search()` 的 `Index`；重新检查会重建集合并清空勾选。
6. **隐藏更新不显示但占下标**。`Index` 是 WUA 原始下标，不是 UI 列表序号；不要用 UI 循环序号代替。
7. **`Win32_PnPSignedDriver` 可能重复 / 缺字段**。已按 `DeviceID + DriverVersion` 去重，空字段分别回退为“--”“其他”“无”。
8. **SetupAPI 只枚举当前存在的设备**。拔掉的设备、幽灵设备不会列出。
9. **问题码映射不是全集**。未收录码显示原始数字，避免错误解释。
10. **无逐字节下载进度**。WUA 下载是单次阻塞调用，进度条只能按阶段推进。
11. **驱动版本号**。WUA 的 `IUpdate` 没有独立的驱动版本字段，版本号通常在 `Title` 中；页面显示 `DriverVerDate` 作为日期信息。
12. **COM 生命周期**。服务持有 `IUpdateSession` 与 `IUpdateCollection` 直到下次搜索或 `Dispose()`；页面随主窗口存活，应用退出时由进程回收。

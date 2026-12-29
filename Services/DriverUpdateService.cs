using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

namespace MechControl.Services;

/// <summary>Windows Update 中的一条驱动更新。</summary>
public sealed record DriverUpdateInfo(
    int Index,
    string Title,
    string Manufacturer,
    string KbArticle,
    DateTime? DriverDate,
    long SizeBytes,
    bool IsDownloaded);

/// <summary>一次可用驱动更新检查的结果。</summary>
public sealed record DriverUpdateScanResult(
    IReadOnlyList<DriverUpdateInfo> Updates,
    string? Error,
    DateTime CheckedAt);

/// <summary>下载 / 安装进度。Fraction 为当前阶段的 0–1 进度。</summary>
public sealed record DriverProgress(string Stage, double Fraction);

/// <summary>单项更新的下载或安装结果。</summary>
public sealed record DriverStepResult(
    int Index,
    string Title,
    bool Success,
    bool RebootRequired,
    string Message);

/// <summary>一次下载或安装操作的汇总。</summary>
public sealed record DriverOperationResult(
    IReadOnlyList<DriverStepResult> Items,
    bool RebootRequired,
    bool AllSucceeded,
    string Message);

/// <summary>
/// Windows Update Agent（WUA）驱动更新。只使用本机 Microsoft.Update.Session，
/// 不访问任何第三方驱动站，也不在后台自动重启。
///
/// 所有方法都是同步阻塞的，调用方必须放在 Task.Run 里；内部用一把锁串行化
/// COM 调用，避免搜索、下载、安装同时操作同一个 Session。
/// </summary>
public sealed class DriverUpdateService : IDisposable
{
    private const string DriverSearchQuery = "IsInstalled=0 AND Type='Driver'";

    private readonly object _gate = new();
    private object? _session;
    private object? _updates;
    private List<DriverUpdateInfo> _items = new();
    private Dictionary<int, DriverUpdateInfo> _byIndex = new();
    private int _updateCount;
    private bool _disposed;

    /// <summary>
    /// 在线搜索本机可用的驱动更新。失败时返回空列表 + 中文 Error，不抛异常。
    /// </summary>
    public DriverUpdateScanResult Search()
    {
        lock (_gate)
        {
            DateTime checkedAt = DateTime.Now;
            if (_disposed)
            {
                return new DriverUpdateScanResult(
                    Array.Empty<DriverUpdateInfo>(), "驱动更新服务已释放", checkedAt);
            }

            ReleaseCom();

            object? session = null;
            object? collection = null;
            try
            {
                Type? sessionType = Type.GetTypeFromProgID("Microsoft.Update.Session");
                if (sessionType is null)
                {
                    return new DriverUpdateScanResult(
                        Array.Empty<DriverUpdateInfo>(),
                        "Windows Update 组件不可用（Microsoft.Update.Session 未注册）",
                        checkedAt);
                }

                session = Activator.CreateInstance(sessionType)
                    ?? throw new InvalidOperationException("无法创建 Windows Update 会话");

                dynamic updateSession = session;
                dynamic searcher = updateSession.CreateUpdateSearcher();
                searcher.Online = true;

                dynamic searchResult = searcher.Search(DriverSearchQuery);
                collection = searchResult.Updates;
                dynamic updates = collection;

                int count = Convert.ToInt32(updates.Count, CultureInfo.InvariantCulture);
                var items = new List<DriverUpdateInfo>(count);
                var byIndex = new Dictionary<int, DriverUpdateInfo>(count);

                for (int i = 0; i < count; i++)
                {
                    dynamic update = updates.Item(i);

                    bool hidden = false;
                    try
                    {
                        hidden = Convert.ToBoolean(update.IsHidden, CultureInfo.InvariantCulture);
                    }
                    catch
                    {
                        // 该属性不可用时按未隐藏处理。
                    }

                    if (hidden)
                    {
                        continue;
                    }

                    string title = ReadString(update, "Title");
                    if (title.Length == 0)
                    {
                        title = $"驱动更新 {i + 1}";
                    }

                    var info = new DriverUpdateInfo(
                        i,
                        title,
                        ReadString(update, "DriverManufacturer"),
                        ReadKbArticles(update),
                        ReadDriverDate(update),
                        ReadSize(update),
                        ReadBool(update, "IsDownloaded"));

                    items.Add(info);
                    byIndex[i] = info;
                }

                _session = session;
                _updates = collection;
                _items = items;
                _byIndex = byIndex;
                _updateCount = count;

                return new DriverUpdateScanResult(items, null, checkedAt);
            }
            catch (Exception ex)
            {
                ReleaseComObject(collection);
                ReleaseComObject(session);
                ReleaseCom();
                return new DriverUpdateScanResult(
                    Array.Empty<DriverUpdateInfo>(),
                    $"Windows Update 检查失败 · {DescribeException(ex)}",
                    checkedAt);
            }
        }
    }

    /// <summary>
    /// 下载指定索引的更新。indices 对应最近一次 Search 返回的 Index。
    /// 调用方负责把本方法放进 Task.Run。
    /// </summary>
    public DriverOperationResult Download(
        IEnumerable<int> indices, IProgress<DriverProgress>? progress = null)
    {
        lock (_gate)
        {
            List<int> ordered = Normalize(indices);
            if (ordered.Count == 0)
            {
                return EmptyResult("未选择任何驱动更新");
            }

            if (_disposed || _session is null || _updates is null)
            {
                return FailResult(ordered, "尚未完成驱动更新检查", "请先重新检查可用更新");
            }

            object? collection = null;
            try
            {
                progress?.Report(new DriverProgress("正在下载驱动更新…", 0.05));

                collection = BuildCollection(ordered);
                dynamic session = _session;
                dynamic downloader = session.CreateUpdateDownloader();
                downloader.Updates = collection;
                dynamic downloadResult = downloader.Download();

                List<DriverStepResult> steps = ReadSteps(downloadResult, ordered, "下载");
                progress?.Report(new DriverProgress("下载阶段完成", 1.0));

                int okCount = steps.Count(step => step.Success);
                string message = okCount == steps.Count
                    ? $"已下载 {okCount} 项驱动更新"
                    : $"下载完成 {okCount}/{steps.Count} 项，其余失败";

                return new DriverOperationResult(
                    steps, false, okCount == steps.Count && steps.Count > 0, message);
            }
            catch (Exception ex)
            {
                return FailResult(
                    ordered, $"下载失败 · {DescribeException(ex)}", "驱动更新未能下载");
            }
            finally
            {
                ReleaseComObject(collection);
            }
        }
    }

    /// <summary>
    /// 安装指定索引的更新。会为带 EULA 的更新调用 AcceptEula（等同于在
    /// Windows Update 界面点“接受并安装”），但绝不自动重启。
    /// 调用方负责把本方法放进 Task.Run。
    /// </summary>
    public DriverOperationResult Install(
        IEnumerable<int> indices, IProgress<DriverProgress>? progress = null)
    {
        lock (_gate)
        {
            List<int> ordered = Normalize(indices);
            if (ordered.Count == 0)
            {
                return EmptyResult("未选择任何驱动更新");
            }

            if (_disposed || _session is null || _updates is null)
            {
                return FailResult(ordered, "尚未完成驱动更新检查", "请先重新检查可用更新");
            }

            object? collection = null;
            try
            {
                progress?.Report(new DriverProgress("正在准备安装驱动更新…", 0.05));

                collection = BuildCollection(ordered);
                AcceptEulas(ordered);

                dynamic session = _session;
                dynamic installer = session.CreateUpdateInstaller();
                installer.Updates = collection;
                dynamic installResult = installer.Install();

                List<DriverStepResult> steps = ReadSteps(installResult, ordered, "安装");

                bool rebootRequired = false;
                try
                {
                    rebootRequired = Convert.ToBoolean(
                        installResult.RebootRequired, CultureInfo.InvariantCulture);
                }
                catch
                {
                    // 某些更新不返回该属性。
                }

                rebootRequired |= steps.Any(step => step.RebootRequired);
                progress?.Report(new DriverProgress("安装阶段完成", 1.0));

                int okCount = steps.Count(step => step.Success);
                string message = okCount == steps.Count
                    ? $"已安装 {okCount} 项驱动更新"
                    : $"安装完成 {okCount}/{steps.Count} 项，其余失败";

                if (rebootRequired)
                {
                    message += " · 需要重启后生效";
                }

                return new DriverOperationResult(
                    steps, rebootRequired, okCount == steps.Count && steps.Count > 0, message);
            }
            catch (Exception ex)
            {
                return FailResult(
                    ordered, $"安装失败 · {DescribeException(ex)}", "驱动更新未能安装");
            }
            finally
            {
                ReleaseComObject(collection);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ReleaseCom();
        }
    }

    // ── WUA 辅助 ──

    private object BuildCollection(IReadOnlyList<int> ordered)
    {
        dynamic session = _session!;
        dynamic updates = _updates!;
        dynamic collection = session.CreateUpdateCollection();

        foreach (int index in ordered)
        {
            dynamic update = updates.Item(index);
            collection.Add(update);
        }

        return (object)collection;
    }

    private void AcceptEulas(IReadOnlyList<int> ordered)
    {
        if (_updates is null)
        {
            return;
        }

        dynamic updates = _updates;
        foreach (int index in ordered)
        {
            try
            {
                dynamic update = updates.Item(index);
                bool accepted = Convert.ToBoolean(
                    update.EulaAccepted, CultureInfo.InvariantCulture);

                if (!accepted)
                {
                    update.AcceptEula();
                }
            }
            catch
            {
                // 没有 EULA 或该属性不可用时忽略；真正的安装错误会在结果里返回。
            }
        }
    }

    /// <summary>把 IDownloadResult / IInstallationResult 拆成逐项结果。</summary>
    private List<DriverStepResult> ReadSteps(
        dynamic operationResult, IReadOnlyList<int> ordered, string action)
    {
        var steps = new List<DriverStepResult>(ordered.Count);

        for (int i = 0; i < ordered.Count; i++)
        {
            int index = ordered[i];
            string title = TitleFor(index);
            bool success = false;
            bool reboot = false;
            string message = $"{action}失败";

            try
            {
                dynamic itemResult = operationResult.GetUpdateResult(i);
                int resultCode = Convert.ToInt32(
                    itemResult.ResultCode, CultureInfo.InvariantCulture);
                int hResult = Convert.ToInt32(
                    itemResult.HResult, CultureInfo.InvariantCulture);

                success = resultCode is 2 or 3;
                message = DescribeOperationResult(resultCode, hResult, action);

                if (action == "安装")
                {
                    try
                    {
                        reboot = Convert.ToBoolean(
                            itemResult.RebootRequired, CultureInfo.InvariantCulture);
                    }
                    catch
                    {
                        reboot = false;
                    }
                }
            }
            catch (Exception ex)
            {
                message = $"{action}结果读取失败 · {ex.GetType().Name}";
            }

            steps.Add(new DriverStepResult(index, title, success, reboot, message));
        }

        return steps;
    }

    private string TitleFor(int index)
    {
        if (_byIndex.TryGetValue(index, out DriverUpdateInfo info) &&
            info.Title.Length > 0)
        {
            return info.Title;
        }

        return $"更新 {index + 1}";
    }

    private List<int> Normalize(IEnumerable<int>? indices)
    {
        var seen = new HashSet<int>();
        var ordered = new List<int>();

        if (indices is null)
        {
            return ordered;
        }

        foreach (int index in indices)
        {
            // Index 是 WUA 集合里的原始下标，可能因为隐藏项而不连续。
            if (index >= 0 && index < _updateCount && seen.Add(index))
            {
                ordered.Add(index);
            }
        }

        return ordered;
    }

    private static string DescribeOperationResult(int resultCode, int hResult, string action)
    {
        return resultCode switch
        {
            2 => $"{action}成功",
            3 => $"{action}成功（有警告）",
            4 => $"{action}失败（0x{unchecked((uint)hResult):X8}）",
            5 => $"{action}已中止",
            _ => $"{action}未完成（结果码 {resultCode}）"
        };
    }

    private DriverOperationResult FailResult(
        IReadOnlyList<int> ordered, string message, string itemMessage)
    {
        List<DriverStepResult> steps = ordered
            .Select(index => new DriverStepResult(
                index, TitleFor(index), false, false, itemMessage))
            .ToList();

        return new DriverOperationResult(steps, false, false, message);
    }

    private static DriverOperationResult EmptyResult(string message) =>
        new(Array.Empty<DriverStepResult>(), false, false, message);

    // ── COM 字符串 / 数值读取 ──

    private static string ReadString(dynamic update, string property)
    {
        try
        {
            object? value = property == "Title"
                ? (object?)update.Title
                : property == "DriverManufacturer"
                    ? (object?)update.DriverManufacturer
                    : null;

            return (value as string)?.Trim() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool ReadBool(dynamic update, string property)
    {
        try
        {
            object? value = property == "IsDownloaded"
                ? (object?)update.IsDownloaded
                : property == "IsHidden"
                    ? (object?)update.IsHidden
                    : null;

            return value is bool flag && flag;
        }
        catch
        {
            return false;
        }
    }

    private static DateTime? ReadDriverDate(dynamic update)
    {
        try
        {
            return update.DriverVerDate is DateTime date ? date.Date : null;
        }
        catch
        {
            return null;
        }
    }

    private static long ReadSize(dynamic update)
    {
        try
        {
            return Convert.ToInt64(update.MaxDownloadSize, CultureInfo.InvariantCulture);
        }
        catch
        {
            return 0;
        }
    }

    private static string ReadKbArticles(dynamic update)
    {
        try
        {
            dynamic kbIds = update.KBArticleIDs;
            int count = Convert.ToInt32(kbIds.Count, CultureInfo.InvariantCulture);
            var parts = new List<string>(count);

            for (int i = 0; i < count; i++)
            {
                string? id = Convert.ToString(kbIds.Item(i), CultureInfo.InvariantCulture);
                if (!string.IsNullOrWhiteSpace(id))
                {
                    parts.Add($"KB{id.Trim()}");
                }
            }

            return string.Join(" ", parts);
        }
        catch
        {
            return string.Empty;
        }
    }

    // ── 错误描述与 COM 释放 ──

    private static string DescribeException(Exception ex)
    {
        if (ex is TargetInvocationException { InnerException: Exception inner })
        {
            ex = inner;
        }

        int hResult = ex.HResult;
        string? hint = (uint)hResult switch
        {
            0x80070422 => "Windows Update 服务未启动",
            0x8024002E => "Windows Update 访问被策略限制",
            0x80240036 => "Windows Update 服务已被禁用",
            0x8024000B => "更新操作已取消",
            0x80240034 => "驱动更新下载失败",
            0x8024402C => "网络代理或 DNS 解析失败",
            0x80240438 => "当前无法连接 Windows Update",
            0x80248007 => "Windows Update 数据存储状态异常",
            _ => null
        };

        string detail = ex.Message.Trim();
        if (detail.Length > 160)
        {
            detail = detail[..160];
        }

        string code = $"0x{unchecked((uint)hResult):X8}";
        if (hint is not null)
        {
            return $"{hint}（{code}）";
        }

        return detail.Length > 0 ? $"{detail}（{code}）" : $"未知错误（{code}）";
    }

    private void ReleaseCom()
    {
        ReleaseComObject(_updates);
        _updates = null;

        ReleaseComObject(_session);
        _session = null;

        _items = new List<DriverUpdateInfo>();
        _byIndex = new Dictionary<int, DriverUpdateInfo>();
        _updateCount = 0;
    }

    private static void ReleaseComObject(object? value)
    {
        if (value is null)
        {
            return;
        }

        try
        {
            if (Marshal.IsComObject(value))
            {
                Marshal.FinalReleaseComObject(value);
            }
        }
        catch
        {
            // 释放失败交给 GC。
        }
    }
}

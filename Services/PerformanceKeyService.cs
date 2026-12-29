using System;
using System.Globalization;
using System.IO;
using System.Management;
using System.Threading;

namespace MechControl.Services;

/// <summary>
/// 物理性能键监听（同方 / 机械革命 EC）。
///
/// ACPI WMI provider 会抛出 <c>AcpiTest_EventULong</c> 事件，物理性能键的 ULong 载荷为 176。
/// 该事件只有在 EC 手动控制门（0x0741 bit0）置位时才有效，因此接线时通常先调用
/// <see cref="EnsureManualGate()"/> 再调用 <see cref="Start()"/>。
///
/// 事件回调运行在 WMI 的后台线程，订阅者若要操作 UI，必须自行切换回 DispatcherQueue。
/// 本类不拥有注入的 <see cref="EcService"/>，不负责释放它。
/// </summary>
public sealed class PerformanceKeyService : IDisposable
{
    /// <summary>物理性能键在 AcpiTest_EventULong 事件中的 ULong 载荷。</summary>
    public const ulong PhysicalKeyPayload = 176;

    /// <summary>
    /// EC 手动控制门。0x0741 == EcService.AddrApOemByte(1857)，是已知寄存器，
    /// 只做 bit0 的读改写，不触碰其他位。
    /// </summary>
    private const ushort ManualControlGate = 0x0741;

    private const string WmiNamespace = @"root\WMI";
    private const string EventQuery = "SELECT * FROM AcpiTest_EventULong";

    /// <summary>不同固件 / 驱动版本下载荷属性名可能不同，按顺序尝试。</summary>
    private static readonly string[] PayloadPropertyCandidates = { "ULong", "Data", "EventData" };

    private static readonly object LogGate = new();

    private readonly object _gate = new();
    private readonly EcService? _ec;
    private ManagementEventWatcher? _watcher;
    private bool _running;
    private bool _disposed;

    public PerformanceKeyService()
    {
    }

    /// <summary>
    /// 注入主程序已经打开的 EcService，仅用于 <see cref="EnsureManualGate()"/>。
    /// 服务不会调用 TryOpen，也不会 Dispose 该实例。
    /// </summary>
    public PerformanceKeyService(EcService ec)
    {
        _ec = ec ?? throw new ArgumentNullException(nameof(ec));
    }

    /// <summary>
    /// 物理性能键被按下。回调在 WMI 事件线程上触发，不是 UI 线程。
    /// </summary>
    public event EventHandler? Pressed;

    /// <summary>是否已成功订阅且监听仍在运行。</summary>
    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _running;
            }
        }
    }

    public bool Start() => Start(out _);

    /// <summary>
    /// 订阅 <c>root\WMI</c> 下的 <c>AcpiTest_EventULong</c>。
    /// 任何异常都只写 perfkey.log 并返回 false，不会向调用方抛出。
    /// </summary>
    public bool Start(out string log)
    {
        lock (_gate)
        {
            log = string.Empty;
            if (_disposed)
            {
                log = "服务已释放";
                return false;
            }

            if (_running)
            {
                log = "性能键监听已在运行";
                return true;
            }

            ManagementEventWatcher? watcher = null;
            try
            {
                var scope = new ManagementScope(WmiNamespace);
                scope.Connect();

                watcher = new ManagementEventWatcher(scope, new WqlEventQuery(EventQuery));
                watcher.EventArrived += OnEventArrived;
                watcher.Stopped += OnWatcherStopped;
                watcher.Start();

                _watcher = watcher;
                watcher = null; // 所有权移交给字段
                _running = true;
                log = "已订阅 AcpiTest_EventULong";
                WriteLog("性能键监听已启动");
                return true;
            }
            catch (ManagementException ex) when (IsMissingEventClass(ex))
            {
                log = "本机 WMI 未提供 AcpiTest_EventULong";
                WriteLog($"{log}：{ex.Message}");
                return false;
            }
            catch (Exception ex)
            {
                log = $"订阅性能键事件失败：{ex.Message}";
                WriteLog(log + Environment.NewLine + ex);
                return false;
            }
            finally
            {
                if (watcher is not null)
                {
                    try
                    {
                        watcher.EventArrived -= OnEventArrived;
                        watcher.Stopped -= OnWatcherStopped;
                        watcher.Dispose();
                    }
                    catch
                    {
                        // 清理失败不影响返回值。
                    }
                }
            }
        }
    }

    /// <summary>停止监听。重复调用或清理异常都不会抛出。</summary>
    public void Stop()
    {
        ManagementEventWatcher? watcher;
        lock (_gate)
        {
            watcher = _watcher;
            _watcher = null;
            _running = false;
        }

        if (watcher is null)
        {
            return;
        }

        try
        {
            watcher.EventArrived -= OnEventArrived;
            watcher.Stopped -= OnWatcherStopped;
            watcher.Stop();
        }
        catch (Exception ex)
        {
            WriteLog("停止性能键监听时异常：" + ex.Message);
        }
        finally
        {
            try
            {
                watcher.Dispose();
            }
            catch
            {
            }
        }
    }

    public bool EnsureManualGate() => EnsureManualGate(out _);

    /// <summary>
    /// 确保 EC 手动控制门 0x0741 的 bit0 置位。
    /// 只有读取成功才写入；读取失败直接返回 false，绝不盲写。
    /// 需要 EcService 已打开（进程具备管理员权限）。
    /// </summary>
    public bool EnsureManualGate(out string log)
    {
        log = string.Empty;
        if (_ec is null)
        {
            log = "未注入 EcService";
            return false;
        }

        if (!_ec.IsOpen)
        {
            log = "EC 未连接（需要管理员权限）";
            return false;
        }

        if (!_ec.TryRead(ManualControlGate, out byte current, out int readError))
        {
            log = $"读取手动控制门 0x0741 失败({readError})，不执行写入";
            WriteLog(log);
            return false;
        }

        if ((current & 0x01) != 0)
        {
            log = "手动控制门已置位";
            return true;
        }

        byte next = (byte)(current | 0x01);
        if (!_ec.TryWrite(ManualControlGate, next, out int writeError))
        {
            log = $"写入手动控制门 0x0741 失败({writeError})";
            WriteLog(log);
            return false;
        }

        // 回读确认，避免驱动静默丢弃写入。
        if (_ec.TryRead(ManualControlGate, out byte after, out _) && (after & 0x01) != 0)
        {
            log = $"手动控制门已置位（0x{current:X2} -> 0x{after:X2}）";
            return true;
        }

        log = "手动控制门写入后回读未确认";
        WriteLog(log);
        return false;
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
        }

        Stop();
    }

    private void OnEventArrived(object sender, EventArrivedEventArgs e)
    {
        // WMI 事件线程的异常会导致监听线程退出，整段必须兜底。
        try
        {
            if (!IsRunning)
            {
                return;
            }

            if (!TryExtractPayload(e.NewEvent, out ulong payload) ||
                payload != PhysicalKeyPayload)
            {
                return;
            }

            EventHandler? handler = Pressed;
            if (handler is null)
            {
                return;
            }

            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                // 单个订阅者异常不能拖垮 WMI 事件线程。
                WriteLog("性能键 Pressed 订阅者异常：" + ex);
            }
        }
        catch (Exception ex)
        {
            WriteLog("处理 AcpiTest_EventULong 事件异常：" + ex);
        }
    }

    private void OnWatcherStopped(object sender, StoppedEventArgs e)
    {
        try
        {
            lock (_gate)
            {
                _running = false;
            }

            if (e.Status != ManagementStatus.NoError)
            {
                WriteLog($"性能键监听意外停止：{e.Status}");
            }
        }
        catch
        {
        }
    }

    /// <summary>从事件对象中提取 ULong 载荷，属性名做多候选容错。</summary>
    private static bool TryExtractPayload(ManagementBaseObject? eventObject, out ulong payload)
    {
        payload = 0;
        if (eventObject is null)
        {
            return false;
        }

        foreach (string candidate in PayloadPropertyCandidates)
        {
            foreach (PropertyData property in eventObject.Properties)
            {
                if (!string.Equals(property.Name, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryConvertToUInt64(property.Value, out payload, 0))
                {
                    return true;
                }
            }
        }

        // 兜底：个别固件把载荷放在其他属性名下，取第一个能转成无符号整数的属性。
        foreach (PropertyData property in eventObject.Properties)
        {
            if (!string.Equals(property.Name, "__CLASS", StringComparison.OrdinalIgnoreCase) &&
                TryConvertToUInt64(property.Value, out payload, 0))
            {
                return true;
            }
        }

        payload = 0;
        return false;
    }

    /// <summary>
    /// 把 WMI 可能返回的各种形态（整数、字符串、字节数组、托管数组、嵌套对象）统一转成 ULong。
    /// </summary>
    private static bool TryConvertToUInt64(object? raw, out ulong value, int depth)
    {
        value = 0;
        if (raw is null || depth > 4)
        {
            return false;
        }

        switch (raw)
        {
            case ulong u:
                value = u;
                return true;
            case uint ui:
                value = ui;
                return true;
            case ushort us:
                value = us;
                return true;
            case byte b:
                value = b;
                return true;
            case sbyte sb when sb >= 0:
                value = (ulong)sb;
                return true;
            case short s when s >= 0:
                value = (ulong)s;
                return true;
            case int i when i >= 0:
                value = (ulong)i;
                return true;
            case long l when l >= 0:
                value = (ulong)l;
                return true;
            case string text when ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong parsed):
                value = parsed;
                return true;
            case byte[] bytes when bytes.Length is > 0 and <= 8:
                // CIM uint64 有时以字节数组下发，按小端聚合。
                ulong acc = 0;
                for (int index = 0; index < bytes.Length; index++)
                {
                    acc |= (ulong)bytes[index] << (8 * index);
                }

                value = acc;
                return true;
            case Array array:
                foreach (object? item in array)
                {
                    if (TryConvertToUInt64(item, out value, depth + 1))
                    {
                        return true;
                    }
                }

                return false;
            case ManagementBaseObject nested:
                foreach (PropertyData property in nested.Properties)
                {
                    if (TryConvertToUInt64(property.Value, out value, depth + 1))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }

    private static bool IsMissingEventClass(ManagementException ex)
    {
        if (ex.ErrorCode == ManagementStatus.InvalidClass)
        {
            return true;
        }

        string message = ex.Message;
        return message.Contains("Invalid class", StringComparison.OrdinalIgnoreCase)
            || message.Contains("无效类", StringComparison.Ordinal)
            || message.Contains("无效的类", StringComparison.Ordinal);
    }

    /// <summary>追加写入 %LOCALAPPDATA%\MechControl\perfkey.log；日志本身失败一律忽略。</summary>
    private static void WriteLog(string message)
    {
        try
        {
            string directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MechControl");
            Directory.CreateDirectory(directory);

            string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}";
            lock (LogGate)
            {
                File.AppendAllText(Path.Combine(directory, "perfkey.log"), line);
            }
        }
        catch
        {
            // 日志失败不能影响主流程。
        }
    }
}

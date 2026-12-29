using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace MechControl.Services;

/// <summary>自动化触发条件。</summary>
public enum AutomationTrigger
{
    /// <summary>接入电源适配器。</summary>
    PluggedIn,

    /// <summary>切换到电池供电。</summary>
    OnBattery,

    /// <summary>系统从睡眠/休眠唤醒。</summary>
    Resume,

    /// <summary>会话解锁。</summary>
    Unlock
}

/// <summary>自动化动作。</summary>
public enum AutomationAction
{
    /// <summary>切换到指定配置槽并重放。</summary>
    ApplyProfile,

    /// <summary>重放当前配置槽。</summary>
    ReplayProfile,

    /// <summary>调用注入的刷新率回调。</summary>
    SetRefreshRate,

    /// <summary>调用注入的显卡偏好回调，不直接写 NVRAM。</summary>
    SetGpuPreference
}

/// <summary>一条自动化规则。Value 的含义由 Action 决定。</summary>
public sealed class AutomationRule
{
    /// <summary>稳定标识，删除与更新都按它匹配。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>显示名称。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>规则是否参与执行。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>触发条件。</summary>
    public AutomationTrigger Trigger { get; set; } = AutomationTrigger.PluggedIn;

    /// <summary>执行动作。</summary>
    public AutomationAction Action { get; set; } = AutomationAction.ApplyProfile;

    /// <summary>
    /// 动作参数：
    /// ApplyProfile = 槽下标 0–4；
    /// SetRefreshRate = 目标 Hz，0 表示跳过；
    /// SetGpuPreference = 0 混合 / 1 独显 / 2 核显；
    /// ReplayProfile 忽略。
    /// </summary>
    public int Value { get; set; }

    public AutomationRule Clone() => new()
    {
        Id = Id,
        Name = Name,
        Enabled = Enabled,
        Trigger = Trigger,
        Action = Action,
        Value = Value
    };
}

/// <summary>规则执行结果，事件订阅方可用于刷新界面或写自己的日志。</summary>
public sealed class AutomationRuleAppliedEventArgs : EventArgs
{
    public AutomationRuleAppliedEventArgs(AutomationRule rule, string result)
    {
        Rule = rule;
        Result = result;
    }

    public AutomationRule Rule { get; }

    public string Result { get; }
}

/// <summary>
/// 插电/电池切换、唤醒与解锁的自动化规则。
/// 文件：%LOCALAPPDATA%\MechControl\automation.json。
/// 不直接依赖 MainWindow：应用槽通过 ProfileStore + ReapplyService 完成，
/// 刷新率与显卡偏好都通过可注入回调完成，显卡偏好绝不直接写 NVRAM。
/// </summary>
public sealed class AutomationService : IDisposable
{
    private static readonly string Folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MechControl");

    private static readonly string FilePath = Path.Combine(Folder, "automation.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ProfileStore _store;
    private readonly ReapplyService? _reapply;
    private readonly Func<bool?> _pluggedProvider;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _execGate = new(1, 1);

    private Document _document;
    private System.Threading.Timer? _timer;
    private bool _started;
    private bool _eventsAttached;
    private bool? _lastPlugged;
    private DateTime _lastPowerTriggerUtc = DateTime.MinValue;

    public AutomationService(
        ProfileStore store,
        ReapplyService? reapply = null,
        Func<bool?>? pluggedProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _reapply = reapply;
        _pluggedProvider = pluggedProvider ?? ReadPluggedFromKernel;
        _document = CreateDefaultDocument();
        Load();
    }

    /// <summary>自动化总开关。关闭后仍会记录电源状态，但不执行规则。</summary>
    public bool Enabled
    {
        get
        {
            lock (_gate)
            {
                return _document.Enabled;
            }
        }
        set
        {
            bool changed;
            lock (_gate)
            {
                changed = _document.Enabled != value;
                _document.Enabled = value;
            }

            if (!changed)
            {
                return;
            }

            Save();
            Log?.Invoke(value ? "自动化已启用" : "自动化已关闭");
            EnabledChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>规则快照（深拷贝）。修改请走 AddRule / UpdateRule / RemoveRule。</summary>
    public IReadOnlyList<AutomationRule> Rules
    {
        get
        {
            lock (_gate)
            {
                return _document.Rules.Select(rule => rule.Clone()).ToArray();
            }
        }
    }

    /// <summary>刷新率写入回调。主程序接 DisplayPage 的实际切换逻辑，服务本身不猜显示 API。</summary>
    public Action<int>? RefreshRateSetter { get; set; }

    /// <summary>显卡偏好回调。只提供值，不直接写 UEFI 变量。</summary>
    public Action<int>? GpuPreferenceSetter { get; set; }

    /// <summary>覆盖默认的“应用槽”行为。为空时使用 ProfileStore.ActiveIndex + 重放。</summary>
    public Action<int>? ApplySlotCallback { get; set; }

    /// <summary>覆盖默认的重放行为。为空时调用 ReapplyService。</summary>
    public Action? ReplayCallback { get; set; }

    /// <summary>诊断日志回调。</summary>
    public Action<string>? Log { get; set; }

    public event EventHandler? EnabledChanged;

    public event EventHandler? RulesChanged;

    public event EventHandler<AutomationRuleAppliedEventArgs>? RuleApplied;

    /// <summary>从磁盘读取规则；文件损坏时回到默认规则。</summary>
    public void Load()
    {
        Document? loaded = null;
        try
        {
            if (File.Exists(FilePath))
            {
                loaded = JsonSerializer.Deserialize<Document>(File.ReadAllText(FilePath), JsonOptions);
            }
        }
        catch
        {
            loaded = null;
        }

        lock (_gate)
        {
            _document = NormalizeDocument(loaded);
        }
    }

    /// <summary>原子写入 automation.json。</summary>
    public bool Save()
    {
        string json;
        lock (_gate)
        {
            json = JsonSerializer.Serialize(_document, JsonOptions);
        }

        try
        {
            WriteAtomic(FilePath, json);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>追加规则。Id 为空或重复时自动生成新 Id。</summary>
    public AutomationRule AddRule(AutomationRule rule)
    {
        AutomationRule copy = rule.Clone();
        NormalizeRule(copy);

        lock (_gate)
        {
            while (_document.Rules.Any(existing =>
                       string.Equals(existing.Id, copy.Id, StringComparison.Ordinal)))
            {
                copy.Id = Guid.NewGuid().ToString("N");
            }

            _document.Rules.Add(copy);
        }

        Save();
        RulesChanged?.Invoke(this, EventArgs.Empty);
        return copy;
    }

    /// <summary>按 Id 更新规则。找不到返回 false。</summary>
    public bool UpdateRule(AutomationRule rule)
    {
        AutomationRule copy = rule.Clone();
        NormalizeRule(copy);

        bool updated;
        lock (_gate)
        {
            int index = _document.Rules.FindIndex(existing =>
                string.Equals(existing.Id, copy.Id, StringComparison.Ordinal));
            updated = index >= 0;
            if (updated)
            {
                _document.Rules[index] = copy;
            }
        }

        if (updated)
        {
            Save();
            RulesChanged?.Invoke(this, EventArgs.Empty);
        }

        return updated;
    }

    /// <summary>按 Id 删除规则。找不到返回 false。</summary>
    public bool RemoveRule(string id)
    {
        bool removed;
        lock (_gate)
        {
            int index = _document.Rules.FindIndex(rule =>
                string.Equals(rule.Id, id, StringComparison.Ordinal));
            removed = index >= 0;
            if (removed)
            {
                _document.Rules.RemoveAt(index);
            }
        }

        if (removed)
        {
            Save();
            RulesChanged?.Invoke(this, EventArgs.Empty);
        }

        return removed;
    }

    /// <summary>恢复内置默认规则。</summary>
    public void ResetToDefaults()
    {
        lock (_gate)
        {
            _document = CreateDefaultDocument();
        }

        Save();
        RulesChanged?.Invoke(this, EventArgs.Empty);
        EnabledChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 开始监听。SystemEvents 不可用时仍会每 2 秒轮询 AC 状态，
    /// 因此插电/电池规则不受影响；唤醒与解锁规则需要 SystemEvents。
    /// </summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_started)
            {
                return;
            }

            _started = true;
        }

        try
        {
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;
            _eventsAttached = true;
        }
        catch (Exception ex)
        {
            _eventsAttached = false;
            Log?.Invoke($"SystemEvents 不可用，自动化仅使用电源轮询：{ex.Message}");
        }

        _lastPlugged = _pluggedProvider();
        _timer = new System.Threading.Timer(_ => PollPowerState(), null, 2000, 2000);
        Log?.Invoke("自动化监听已启动");
    }

    public void Stop()
    {
        bool attached;
        lock (_gate)
        {
            if (!_started)
            {
                return;
            }

            _started = false;
            attached = _eventsAttached;
            _eventsAttached = false;
        }

        if (attached)
        {
            try
            {
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                SystemEvents.SessionSwitch -= OnSessionSwitch;
            }
            catch
            {
            }
        }

        _timer?.Dispose();
        _timer = null;
        Log?.Invoke("自动化监听已停止");
    }

    /// <summary>手动通知供电状态，主要供测试或外部传感器使用。</summary>
    public void NotifyPowerState(bool plugged)
    {
        bool? previous;
        lock (_gate)
        {
            previous = _lastPlugged;
            _lastPlugged = plugged;
        }

        if (previous is null || previous == plugged)
        {
            return;
        }

        Fire(plugged ? AutomationTrigger.PluggedIn : AutomationTrigger.OnBattery);
    }

    /// <summary>手动触发一次规则，用于界面“立即执行”或调试。</summary>
    public void Trigger(AutomationTrigger trigger) => Fire(trigger);

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        switch (e.Mode)
        {
            case PowerModes.Resume:
                Fire(AutomationTrigger.Resume);
                PollPowerState();
                break;
            case PowerModes.StatusChange:
                PollPowerState();
                break;
        }
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            Fire(AutomationTrigger.Unlock);
        }
    }

    private void PollPowerState()
    {
        try
        {
            bool? plugged = _pluggedProvider();
            if (plugged is null)
            {
                return;
            }

            bool? previous;
            lock (_gate)
            {
                previous = _lastPlugged;
                _lastPlugged = plugged;
            }

            if (previous is null || previous == plugged)
            {
                return;
            }

            lock (_gate)
            {
                DateTime now = DateTime.UtcNow;
                if (now - _lastPowerTriggerUtc < TimeSpan.FromSeconds(1))
                {
                    return;
                }

                _lastPowerTriggerUtc = now;
            }

            Fire(plugged.Value ? AutomationTrigger.PluggedIn : AutomationTrigger.OnBattery);
        }
        catch
        {
            // 轮询失败不能把线程池线程打崩。
        }
    }

    private void Fire(AutomationTrigger trigger)
    {
        if (!Enabled)
        {
            Log?.Invoke($"自动化未启用，忽略触发：{trigger}");
            return;
        }

        AutomationRule[] rules;
        lock (_gate)
        {
            rules = _document.Rules
                .Where(rule => rule.Enabled && rule.Trigger == trigger)
                .Select(rule => rule.Clone())
                .ToArray();
        }

        if (rules.Length == 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            _execGate.Wait();
            try
            {
                foreach (AutomationRule rule in rules)
                {
                    Execute(rule);
                }
            }
            finally
            {
                _execGate.Release();
            }
        });
    }

    private void Execute(AutomationRule rule)
    {
        string result;
        try
        {
            switch (rule.Action)
            {
                case AutomationAction.ApplyProfile:
                {
                    int index = Math.Clamp(rule.Value, 0, ProfileStore.ProfileCount - 1);
                    if (ApplySlotCallback is { } apply)
                    {
                        apply(index);
                    }
                    else
                    {
                        _store.ActiveIndex = index;
                        ReplayProfile();
                    }

                    result = $"应用配置槽 {index + 1}";
                    break;
                }

                case AutomationAction.ReplayProfile:
                    ReplayProfile();
                    result = "重放当前配置";
                    break;

                case AutomationAction.SetRefreshRate:
                    if (rule.Value <= 0)
                    {
                        result = "刷新率未配置，跳过";
                    }
                    else if (RefreshRateSetter is { } setRefreshRate)
                    {
                        setRefreshRate(rule.Value);
                        result = $"设置刷新率 {rule.Value} Hz";
                    }
                    else
                    {
                        result = "未接线刷新率回调，跳过";
                    }

                    break;

                case AutomationAction.SetGpuPreference:
                    if (GpuPreferenceSetter is { } setGpu)
                    {
                        setGpu(rule.Value);
                        result = $"设置显卡偏好 {rule.Value}（仅回调，未写 NVRAM）";
                    }
                    else
                    {
                        result = "未接线显卡偏好回调，跳过";
                    }

                    break;

                default:
                    result = "未知动作";
                    break;
            }
        }
        catch (Exception ex)
        {
            result = $"执行失败：{ex.GetType().Name} {ex.Message}";
        }

        Log?.Invoke($"规则「{rule.Name}」：{result}");
        RuleApplied?.Invoke(this, new AutomationRuleAppliedEventArgs(rule, result));
    }

    private void ReplayProfile()
    {
        if (ReplayCallback is { } callback)
        {
            callback();
            return;
        }

        if (_reapply is not null)
        {
            _reapply.RequestReplay();
            return;
        }

        throw new InvalidOperationException("未接线重放服务");
    }

    private static Document NormalizeDocument(Document? source)
    {
        Document result = CreateDefaultDocument();

        if (source is not null)
        {
            result.Enabled = source.Enabled;
            if (source.Rules is not null)
            {
                // 允许用户删除全部规则；只有文件缺失或 Rules 字段缺失时才保留默认规则。
                result.Rules.Clear();
                foreach (AutomationRule rule in source.Rules)
                {
                    if (rule is null)
                    {
                        continue;
                    }

                    NormalizeRule(rule);
                    result.Rules.Add(rule);
                }
            }
        }

        return result;
    }

    private static Document CreateDefaultDocument()
    {
        var document = new Document { Enabled = false };
        document.Rules.AddRange(CreateDefaultRules());
        return document;
    }

    private static IEnumerable<AutomationRule> CreateDefaultRules()
    {
        yield return new AutomationRule
        {
            Id = "ac-profile",
            Name = "插电切换到配置 3",
            Trigger = AutomationTrigger.PluggedIn,
            Action = AutomationAction.ApplyProfile,
            Value = 2,
            Enabled = true
        };

        yield return new AutomationRule
        {
            Id = "battery-profile",
            Name = "电池切换到配置 1",
            Trigger = AutomationTrigger.OnBattery,
            Action = AutomationAction.ApplyProfile,
            Value = 0,
            Enabled = true
        };

        yield return new AutomationRule
        {
            Id = "resume-replay",
            Name = "唤醒后重放当前配置",
            Trigger = AutomationTrigger.Resume,
            Action = AutomationAction.ReplayProfile,
            Enabled = true
        };

        yield return new AutomationRule
        {
            Id = "unlock-replay",
            Name = "解锁后重放当前配置",
            Trigger = AutomationTrigger.Unlock,
            Action = AutomationAction.ReplayProfile,
            Enabled = false
        };

        yield return new AutomationRule
        {
            Id = "ac-refresh",
            Name = "插电设置刷新率",
            Trigger = AutomationTrigger.PluggedIn,
            Action = AutomationAction.SetRefreshRate,
            Value = 0,
            Enabled = false
        };

        yield return new AutomationRule
        {
            Id = "battery-refresh",
            Name = "电池设置刷新率",
            Trigger = AutomationTrigger.OnBattery,
            Action = AutomationAction.SetRefreshRate,
            Value = 0,
            Enabled = false
        };

        yield return new AutomationRule
        {
            Id = "ac-gpu",
            Name = "插电切换显卡偏好",
            Trigger = AutomationTrigger.PluggedIn,
            Action = AutomationAction.SetGpuPreference,
            Value = 1,
            Enabled = false
        };

        yield return new AutomationRule
        {
            Id = "battery-gpu",
            Name = "电池切换显卡偏好",
            Trigger = AutomationTrigger.OnBattery,
            Action = AutomationAction.SetGpuPreference,
            Value = 0,
            Enabled = false
        };
    }

    private static void NormalizeRule(AutomationRule rule)
    {
        if (string.IsNullOrWhiteSpace(rule.Id))
        {
            rule.Id = Guid.NewGuid().ToString("N");
        }

        if (string.IsNullOrWhiteSpace(rule.Name))
        {
            rule.Name = rule.Action.ToString();
        }
        else
        {
            rule.Name = rule.Name.Trim();
        }

        if (!Enum.IsDefined(typeof(AutomationTrigger), rule.Trigger))
        {
            rule.Trigger = AutomationTrigger.PluggedIn;
        }

        if (!Enum.IsDefined(typeof(AutomationAction), rule.Action))
        {
            rule.Action = AutomationAction.ApplyProfile;
        }

        rule.Value = rule.Action switch
        {
            AutomationAction.ApplyProfile => Math.Clamp(rule.Value, 0, ProfileStore.ProfileCount - 1),
            AutomationAction.SetRefreshRate => rule.Value is >= 24 and <= 480 ? rule.Value : 0,
            AutomationAction.SetGpuPreference => Math.Clamp(rule.Value, 0, 2),
            _ => rule.Value
        };
    }

    private static bool? ReadPluggedFromKernel()
    {
        if (!GetSystemPowerStatus(out SystemPowerStatus status))
        {
            return null;
        }

        return status.AcLineStatus switch
        {
            0 => false,
            1 => true,
            _ => null
        };
    }

    private static void WriteAtomic(string path, string content)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            System.IO.Directory.CreateDirectory(directory);
        }

        string temp = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(content);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch
            {
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    private sealed class Document
    {
        public int Version { get; set; } = 1;

        public bool Enabled { get; set; }

        public List<AutomationRule> Rules { get; set; } = new();
    }

    public void Dispose() => Stop();
}

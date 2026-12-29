using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MechControl.Services;

/// <summary>
/// 一个配置槽。保存性能模式、自定义功耗墙、风扇曲线、强冷、电池上限、
/// Windows 电源模式、显卡模式值与刷新率。所有字段都是可持久化的纯数据。
/// </summary>
public sealed class ProfileSlot
{
    /// <summary>显示名称。</summary>
    public string Name { get; set; } = "配置";

    /// <summary>性能模式：0 办公 / 1 均衡 / 2 狂暴 / 3 自定义。</summary>
    public int PerformanceMode { get; set; } = 1;

    /// <summary>自定义模式 PL1（瓦）。</summary>
    public int CustomPl1 { get; set; } = 75;

    /// <summary>自定义模式 PL2（瓦）。</summary>
    public int CustomPl2 { get; set; } = 85;

    /// <summary>自定义模式 PL4（瓦）。</summary>
    public int CustomPl4 { get; set; } = 95;

    /// <summary>TCC 温度偏移（0–127，写入低 7 位，bit7 保持原值）。</summary>
    public int TccOffset { get; set; }

    /// <summary>CPU 风扇 16 档升温阈值。</summary>
    public int[] CpuUp { get; set; } = ToIntArray(FanDefaults.CpuUp);

    /// <summary>CPU 风扇 16 档降温阈值。</summary>
    public int[] CpuDown { get; set; } = ToIntArray(FanDefaults.CpuDown);

    /// <summary>CPU 风扇 16 档占空比。</summary>
    public int[] CpuDuty { get; set; } = ToIntArray(FanDefaults.CpuDuty);

    /// <summary>GPU 风扇 16 档升温阈值。</summary>
    public int[] GpuUp { get; set; } = ToIntArray(FanDefaults.GpuUp);

    /// <summary>GPU 风扇 16 档降温阈值。</summary>
    public int[] GpuDown { get; set; } = ToIntArray(FanDefaults.GpuDown);

    /// <summary>GPU 风扇 16 档占空比。</summary>
    public int[] GpuDuty { get; set; } = ToIntArray(FanDefaults.GpuDuty);

    /// <summary>风扇强冷（FAN_BOOST_CLAMP bit6）。</summary>
    public bool FanBoost { get; set; }

    /// <summary>旧字段，仅保留 JSON 兼容；实际生效的是机器级 AppSettings.BatteryLimit。</summary>
    public int BatteryLimit { get; set; } = 100;

    /// <summary>是否启用 Windows 最佳性能电源模式。</summary>
    public bool HighPerformancePower { get; set; }

    /// <summary>显卡模式值，只保存不自动写入 NVRAM（0 混合 / 1 独显 / 2 核显）。</summary>
    public int GpuMode { get; set; }

    /// <summary>目标刷新率（Hz）；0 表示不指定。</summary>
    public int RefreshRate { get; set; }

    /// <summary>六组曲线是否都是 16 档，可安全写回 EC。</summary>
    [JsonIgnore]
    public bool HasValidFanCurve =>
        CpuUp is { Length: 16 } &&
        CpuDown is { Length: 16 } &&
        CpuDuty is { Length: 16 } &&
        GpuUp is { Length: 16 } &&
        GpuDown is { Length: 16 } &&
        GpuDuty is { Length: 16 };

    /// <summary>深拷贝。导入、导出与重放都使用独立副本，避免外部修改影响内存状态。</summary>
    public ProfileSlot Clone() => new()
    {
        Name = Name,
        PerformanceMode = PerformanceMode,
        CustomPl1 = CustomPl1,
        CustomPl2 = CustomPl2,
        CustomPl4 = CustomPl4,
        TccOffset = TccOffset,
        CpuUp = (int[])CpuUp.Clone(),
        CpuDown = (int[])CpuDown.Clone(),
        CpuDuty = (int[])CpuDuty.Clone(),
        GpuUp = (int[])GpuUp.Clone(),
        GpuDown = (int[])GpuDown.Clone(),
        GpuDuty = (int[])GpuDuty.Clone(),
        FanBoost = FanBoost,
        BatteryLimit = BatteryLimit,
        HighPerformancePower = HighPerformancePower,
        GpuMode = GpuMode,
        RefreshRate = RefreshRate
    };

    /// <summary>把 EC 曲线复制到配置槽。</summary>
    public void CopyFanTable(EcService.FanTable table)
    {
        CpuUp = ToIntArray(table.CpuUp);
        CpuDown = ToIntArray(table.CpuDown);
        CpuDuty = ToIntArray(table.CpuDuty);
        GpuUp = ToIntArray(table.GpuUp);
        GpuDown = ToIntArray(table.GpuDown);
        GpuDuty = ToIntArray(table.GpuDuty);
    }

    /// <summary>转成 EC 可直接写入的曲线表；曲线不完整时返回 null。</summary>
    public EcService.FanTable? ToFanTable()
    {
        if (!HasValidFanCurve)
        {
            return null;
        }

        var table = new EcService.FanTable();
        for (int i = 0; i < 16; i++)
        {
            table.CpuUp[i] = ToByte(CpuUp[i]);
            table.CpuDown[i] = ToByte(CpuDown[i]);
            table.CpuDuty[i] = ToByte(CpuDuty[i]);
            table.GpuUp[i] = ToByte(GpuUp[i]);
            table.GpuDown[i] = ToByte(GpuDown[i]);
            table.GpuDuty[i] = ToByte(GpuDuty[i]);
        }

        return table;
    }

    /// <summary>修正越界值与不完整数组。读取旧文件或导入后必须调用。</summary>
    internal void Normalize()
    {
        Name = string.IsNullOrWhiteSpace(Name) ? "配置" : Name.Trim();
        PerformanceMode = Math.Clamp(PerformanceMode, 0, 3);
        CustomPl1 = Math.Clamp(CustomPl1, 5, 255);
        CustomPl2 = Math.Clamp(CustomPl2, 5, 255);
        CustomPl4 = Math.Clamp(CustomPl4, 5, 255);
        TccOffset = Math.Clamp(TccOffset, 0, 127);
        BatteryLimit = Math.Clamp(BatteryLimit, 50, 100);
        GpuMode = Math.Clamp(GpuMode, 0, 2);
        RefreshRate = RefreshRate is >= 24 and <= 480 ? RefreshRate : 0;

        if (!HasValidFanCurve)
        {
            // 曲线缺失时按当前性能模式取出厂表，避免把全 0 表写进 EC。
            EcService.FanTable fallback = FanDefaults.ForMode(Math.Clamp(PerformanceMode, 0, 2));
            CpuUp = NormalizeArray(null, fallback.CpuUp, 255);
            CpuDown = NormalizeArray(null, fallback.CpuDown, 255);
            CpuDuty = NormalizeArray(null, fallback.CpuDuty, 200);
            GpuUp = NormalizeArray(null, fallback.GpuUp, 255);
            GpuDown = NormalizeArray(null, fallback.GpuDown, 255);
            GpuDuty = NormalizeArray(null, fallback.GpuDuty, 200);
            return;
        }

        CpuUp = NormalizeArray(CpuUp, FanDefaults.CpuUp, 255);
        CpuDown = NormalizeArray(CpuDown, FanDefaults.CpuDown, 255);
        CpuDuty = NormalizeArray(CpuDuty, FanDefaults.CpuDuty, 200);
        GpuUp = NormalizeArray(GpuUp, FanDefaults.GpuUp, 255);
        GpuDown = NormalizeArray(GpuDown, FanDefaults.GpuDown, 255);
        GpuDuty = NormalizeArray(GpuDuty, FanDefaults.GpuDuty, 200);
    }

    private static int[] ToIntArray(byte[] values)
    {
        var result = new int[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            result[i] = values[i];
        }

        return result;
    }

    private static int[] NormalizeArray(int[]? values, byte[] fallback, int max)
    {
        var result = new int[16];
        for (int i = 0; i < 16; i++)
        {
            int value = values is not null && i < values.Length ? values[i] : fallback[i];
            result[i] = Math.Clamp(value, 0, max);
        }

        return result;
    }

    private static byte ToByte(int value) => (byte)Math.Clamp(value, 0, 255);
}

/// <summary>
/// 五个配置槽的本地存储。文件：%LOCALAPPDATA%\MechControl\profiles.json。
/// 写入采用临时文件 + 原子替换；读取失败直接回退到默认配置，不抛异常。
/// </summary>
public sealed class ProfileStore
{
    /// <summary>配置槽数量固定为 5。</summary>
    public const int ProfileCount = 5;

    private static readonly string Folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MechControl");

    private static readonly string FilePath = Path.Combine(Folder, "profiles.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    private readonly object _gate = new();
    private Document _document;

    /// <summary>配置槽内容或活动槽变化后触发；用于设置页卡片实时刷新。</summary>
    public event EventHandler? Changed;

    public ProfileStore()
    {
        _document = CreateDefaultDocument();
        Load();
    }

    /// <summary>全部配置槽的只读快照；修改槽内字段后需要调用 Save。</summary>
    public IReadOnlyList<ProfileSlot> Profiles
    {
        get
        {
            lock (_gate)
            {
                return _document.Profiles.ToArray();
            }
        }
    }

    /// <summary>当前活动槽的深拷贝。</summary>
    public ProfileSlot ActiveSlot
    {
        get
        {
            lock (_gate)
            {
                return _document.Profiles[ClampActiveIndex()].Clone();
            }
        }
    }

    /// <summary>
    /// 就地修改活动槽并立即持久化。页面上的模式/风扇/强冷改动都走这里，
    /// 保证不点“保存当前状态”，下次开机重放也能恢复最后一次使用的配置。
    /// </summary>
    public void UpdateActive(Action<ProfileSlot> mutate)
    {
        if (mutate is null)
        {
            return;
        }

        lock (_gate)
        {
            ProfileSlot slot = _document.Profiles[ClampActiveIndex()];
            mutate(slot);
            slot.Normalize();
        }

        Save();
    }

    /// <summary>活动槽下标（0–4）。写入后立即持久化。</summary>
    public int ActiveIndex
    {
        get
        {
            lock (_gate)
            {
                return ClampActiveIndex();
            }
        }
        set
        {
            bool changed;
            lock (_gate)
            {
                int clamped = Math.Clamp(value, 0, ProfileCount - 1);
                changed = _document.ActiveIndex != clamped;
                _document.ActiveIndex = clamped;
            }

            if (changed)
            {
                Save();
            }
        }
    }

    /// <summary>从磁盘读取。文件不存在或损坏时使用默认 5 个槽。</summary>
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

    /// <summary>原子写入 profiles.json。</summary>
    public bool Save()
    {
        string json;
        lock (_gate)
        {
            _document.ActiveIndex = ClampActiveIndex();
            json = JsonSerializer.Serialize(_document, JsonOptions);
        }

        try
        {
            WriteAtomic(FilePath, json);
            try
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
            catch
            {
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>导出完整配置文档（含活动槽下标）。</summary>
    public bool Export(string path, out string log)
    {
        log = string.Empty;
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                log = "导出路径为空";
                return false;
            }

            string json;
            lock (_gate)
            {
                json = JsonSerializer.Serialize(_document, JsonOptions);
            }

            WriteAtomic(path, json);
            log = $"已导出配置到 {path}";
            return true;
        }
        catch (Exception ex)
        {
            log = $"导出失败：{ex.Message}";
            return false;
        }
    }

    public bool Export(string path) => Export(path, out _);

    /// <summary>导入配置文档并覆盖当前 5 个槽。失败时保持原状。</summary>
    public bool Import(string path, out string log)
    {
        log = string.Empty;
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                log = "配置文件不存在";
                return false;
            }

            Document? loaded = JsonSerializer.Deserialize<Document>(
                File.ReadAllText(path), JsonOptions);
            if (loaded is null)
            {
                log = "配置文件内容无效";
                return false;
            }

            Document normalized = NormalizeDocument(loaded);
            lock (_gate)
            {
                _document = normalized;
            }

            Save();
            log = $"已导入 {ProfileCount} 个配置槽";
            return true;
        }
        catch (Exception ex)
        {
            log = $"导入失败：{ex.Message}";
            return false;
        }
    }

    public bool Import(string path) => Import(path, out _);

    /// <summary>返回当前活动槽的深拷贝（纯内存操作，不读取 EC）。</summary>
    public ProfileSlot Snapshot() => ActiveSlot;

    /// <summary>
    /// 从 EC / Windows 采集当前状态到活动槽并保存。
    /// 刷新率与显卡模式无法从 EC 通用读取，由调用方通过参数传入；null 表示保持槽内原值。
    /// </summary>
    public bool Snapshot(EcService ec, out string log, int? refreshRate = null, int? gpuMode = null) =>
        SnapshotInto(ClampActiveIndex(), ec, out log, refreshRate, gpuMode);

    /// <summary>
    /// 从 EC / Windows 采集当前状态到指定配置槽并保存。
    /// 刷新率与显卡模式无法从 EC 通用读取，由调用方通过参数传入；null 表示保持槽内原值。
    /// </summary>
    public bool SnapshotInto(int index, EcService ec, out string log,
        int? refreshRate = null, int? gpuMode = null)
    {
        log = string.Empty;
        if (!ec.IsOpen)
        {
            log = "EC 未连接，无法采集当前状态";
            return false;
        }

        int slotIndex = Math.Clamp(index, 0, ProfileCount - 1);
        ProfileSlot slot;
        lock (_gate)
        {
            slot = _document.Profiles[slotIndex].Clone();
        }

        var notes = new List<string>();

        int? mode = ec.ReadPerformanceMode();
        if (mode is int currentMode)
        {
            slot.PerformanceMode = Math.Clamp(currentMode, 0, 3);
        }
        else
        {
            notes.Add("性能模式");
        }

        var custom = ec.ReadPowerLimits(3);
        if (custom is { } limits)
        {
            slot.CustomPl1 = Math.Clamp(limits.Pl1, 5, 255);
            slot.CustomPl2 = Math.Clamp(limits.Pl2, 5, 255);
            slot.CustomPl4 = Math.Clamp(limits.Pl4, 5, 255);
        }
        else
        {
            notes.Add("自定义功耗墙");
        }

        if (ec.TryRead(EcService.AddrTcc, out byte tcc, out _))
        {
            slot.TccOffset = tcc & 0x7F;
        }
        else
        {
            notes.Add("TCC");
        }

        EcService.FanTable? table = ec.ReadFanTable();
        if (table is not null)
        {
            slot.CopyFanTable(table);
        }
        else
        {
            notes.Add("风扇曲线");
        }

        if (ec.TryRead(EcService.AddrFanBoostClamp, out byte clamp, out _))
        {
            slot.FanBoost = (clamp & 0x40) != 0;
        }
        else
        {
            notes.Add("风扇强冷");
        }

        if (ec.TryRead(EcService.AddrBatteryProtMode, out byte prot, out _))
        {
            slot.BatteryLimit = EcService.ChargeLimitFromProtMode(prot);
        }
        else
        {
            notes.Add("充电上限");
        }

        slot.HighPerformancePower = WindowsPower.IsHighPerformance;

        if (refreshRate is int hz)
        {
            slot.RefreshRate = hz is >= 24 and <= 480 ? hz : 0;
        }

        if (gpuMode is int gpu)
        {
            slot.GpuMode = Math.Clamp(gpu, 0, 2);
        }

        lock (_gate)
        {
            _document.Profiles[slotIndex] = slot;
        }

        Save();

        log = notes.Count == 0
            ? $"已采集当前状态到配置「{slot.Name}」"
            : $"部分项目读取失败（{string.Join("、", notes)}），其余已保存";
        return notes.Count == 0;
    }

    private int ClampActiveIndex() =>
        Math.Clamp(_document.ActiveIndex, 0, ProfileCount - 1);

    private static Document NormalizeDocument(Document? source)
    {
        Document result = CreateDefaultDocument();

        if (source?.Profiles is { Count: > 0 })
        {
            for (int i = 0; i < ProfileCount && i < source.Profiles.Count; i++)
            {
                if (source.Profiles[i] is not null)
                {
                    result.Profiles[i] = source.Profiles[i];
                }
            }
        }

        for (int i = 0; i < ProfileCount; i++)
        {
            ProfileSlot slot = result.Profiles[i];
            slot.Normalize();
            if (string.IsNullOrWhiteSpace(slot.Name) || slot.Name == "配置")
            {
                slot.Name = $"配置 {i + 1}";
            }
        }

        result.ActiveIndex = source is null
            ? 1
            : Math.Clamp(source.ActiveIndex, 0, ProfileCount - 1);
        result.Version = 1;
        return result;
    }

    private static Document CreateDefaultDocument()
    {
        var document = new Document { ActiveIndex = 1 };
        document.Profiles.Add(CreateDefaultSlot("办公", 0));
        document.Profiles.Add(CreateDefaultSlot("均衡", 1));
        document.Profiles.Add(CreateDefaultSlot("狂暴", 2));
        document.Profiles.Add(CreateDefaultSlot("自定义", 3));
        ProfileSlot endurance = CreateDefaultSlot("长续航", 0);
        endurance.BatteryLimit = 80;
        document.Profiles.Add(endurance);
        return document;
    }

    private static ProfileSlot CreateDefaultSlot(string name, int mode)
    {
        var slot = new ProfileSlot
        {
            Name = name,
            PerformanceMode = mode
        };

        slot.CopyFanTable(FanDefaults.ForMode(Math.Clamp(mode, 0, 2)));

        if (mode == 3)
        {
            slot.CustomPl1 = 75;
            slot.CustomPl2 = 85;
            slot.CustomPl4 = 95;
            slot.TccOffset = 0;
        }

        return slot;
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

    private sealed class Document
    {
        public int Version { get; set; } = 1;

        public int ActiveIndex { get; set; } = 1;

        public List<ProfileSlot> Profiles { get; set; } = new();
    }
}

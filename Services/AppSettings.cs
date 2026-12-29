using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MechControl.Services;

/// <summary>本地设置：主题模式等。存 %LOCALAPPDATA%\MechControl\settings.json。</summary>
public static class AppSettings
{
    private static readonly string Directory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MechControl");

    private static readonly string FilePath = Path.Combine(Directory, "settings.json");

    private sealed class Model
    {
        public string Theme { get; set; } = "system";

        /// <summary>system / purple / green / blue / orange / pink / teal / custom</summary>
        public string Accent { get; set; } = "system";

        /// <summary>自定义主题色的 #RRGGBB 值。</summary>
        public string AccentHex { get; set; } = "#6750A4";

        public bool LightBarEnabled { get; set; }
        public string LightBarHex { get; set; } = "#00E5D0";
        public int LightBarBrightness { get; set; } = 80;
        public int LightBarEffect { get; set; } = 1;
        public int LightBarSpeed { get; set; } = 2;
        public int LightingSleepSeconds { get; set; }
        public int LightBarSleepSeconds { get; set; }

        /// <summary>使用电池时关闭全部灯效。null 表示尚未从旧键盘设置迁移。</summary>
        public bool? LightingBatteryOff { get; set; }

        public bool LogoEnabled { get; set; }
        public string LogoHex { get; set; } = "#FFFFFF";
        public int LogoBrightness { get; set; } = 80;
        public int LogoEffect { get; set; } = 1;
        public int LogoSpeed { get; set; } = 2;
        public int LogoSleepSeconds { get; set; }

        public bool OfficialTakeover { get; set; }

        /// <summary>过热失效保护开关，跨重启保留。</summary>
        public bool FanSafetyEnabled { get; set; }

        /// <summary>充电上限，机器级设置，不跟性能配置槽走。50–100。</summary>
        public int BatteryLimit { get; set; } = 100;

        /// <summary>限充守护：门控被固件或官方服务重置时自动补写 0x7C3=4。</summary>
        public bool BatteryLimitGuard { get; set; } = true;

        /// <summary>关机后是否继续给 USB 口供电（EC 0x767 bit4，机器级设置）。</summary>
        public bool UsbChargeEnabled { get; set; }

        /// <summary>来电自动开机（EC 1830 bit3，机器级设置）。</summary>
        public bool AcBootEnabled { get; set; }

        /// <summary>风扇升速覆盖（毫秒/步）。null 表示使用各性能模式的出厂默认。</summary>
        public int? FanRampDelayMs { get; set; }

        /// <summary>显卡超频是否应在启动 / 唤醒 / 被清掉后自动恢复。</summary>
        public bool GpuOcEnabled { get; set; }

        /// <summary>显卡超频预设：核心偏移 MHz（0–250）。</summary>
        public int GpuOcCore { get; set; } = 100;

        /// <summary>显卡超频预设：显存偏移 MHz（0–1000）。</summary>
        public int GpuOcMemory { get; set; } = 200;

        /// <summary>每挡 CPU 功耗预设；默认关闭，关闭时跟随 EC 出厂表。</summary>
        public ModePowerPresetData OfficePreset { get; set; } = new();
        public ModePowerPresetData BalancePreset { get; set; } = new();
        public ModePowerPresetData TurboPreset { get; set; } = new();
    }

    public sealed class ModePowerPresetData
    {
        public bool Enabled { get; set; }
        public int Pl1 { get; set; } = 75;
        public int Pl2 { get; set; } = 85;
        public int Pl4 { get; set; } = 145;
        /// <summary>Intel TCC offset（相对 TjMax 的度）。</summary>
        public int TccOffset { get; set; } = 10;
    }

    public sealed record ModePowerPreset(bool Enabled, int Pl1, int Pl2, int Pl4, int TccOffset);

    private static Model _model = new();

    private static readonly string[] Accents =
        { "system", "purple", "green", "blue", "orange", "pink", "teal", "custom" };

    /// <summary>主题色种子：跟随系统或固定一种 Monet 色。</summary>
    public static string Accent
    {
        get => _model.Accent;
        set
        {
            string normalized = Array.IndexOf(Accents, value) >= 0 ? value : "system";
            if (_model.Accent == normalized)
            {
                return;
            }

            _model.Accent = normalized;
            Save();
        }
    }

    public static IReadOnlyList<string> AccentOptions => Accents;

    /// <summary>自定义主题色 #RRGGBB。</summary>
    public static string AccentHex
    {
        get => _model.AccentHex;
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            _model.AccentHex = value;
            Save();
        }
    }

    /// <summary>system / dark / light</summary>
    public static string Theme
    {
        get => _model.Theme;
        set
        {
            string normalized = value is "dark" or "light" ? value : "system";
            if (_model.Theme == normalized)
            {
                return;
            }

            _model.Theme = normalized;
            Save();
        }
    }

    public static bool LightBarEnabled
    {
        get => _model.LightBarEnabled;
        set
        {
            if (_model.LightBarEnabled == value) return;
            _model.LightBarEnabled = value;
            Save();
        }
    }

    public static string LightBarHex
    {
        get => _model.LightBarHex;
        set
        {
            string normalized = NormalizeHex(value, "#00E5D0");
            if (_model.LightBarHex == normalized) return;
            _model.LightBarHex = normalized;
            Save();
        }
    }

    public static int LightBarBrightness
    {
        get => _model.LightBarBrightness;
        set
        {
            int normalized = Math.Clamp(value, 1, 100);
            if (_model.LightBarBrightness == normalized) return;
            _model.LightBarBrightness = normalized;
            Save();
        }
    }

    public static int LightBarEffect
    {
        get => _model.LightBarEffect;
        set
        {
            int normalized = value is 1 or 2 or 3 or 4 or 6 or 9 or 10 or 20 ? value : 1;
            if (_model.LightBarEffect == normalized) return;
            _model.LightBarEffect = normalized;
            Save();
        }
    }

    public static int LightBarSpeed
    {
        get => _model.LightBarSpeed;
        set
        {
            int normalized = Math.Clamp(value, 0, 4);
            if (_model.LightBarSpeed == normalized) return;
            _model.LightBarSpeed = normalized;
            Save();
        }
    }

    public static int LightingSleepSeconds
    {
        get => _model.LightingSleepSeconds;
        set
        {
            int normalized = Math.Clamp(value, 0, 3600);
            if (_model.LightingSleepSeconds == normalized) return;
            _model.LightingSleepSeconds = normalized;
            Save();
        }
    }

    public static int LightBarSleepSeconds
    {
        get => _model.LightBarSleepSeconds;
        set
        {
            int normalized = Math.Clamp(value, 0, 3600);
            if (_model.LightBarSleepSeconds == normalized) return;
            _model.LightBarSleepSeconds = normalized;
            Save();
        }
    }

    /// <summary>
    /// 使用电池时关闭全部灯效（键盘、海岸线灯带、Logo 共用一个开关）。
    /// 旧版本只有键盘一份 BatteryAutoOff，首次读取时迁移过来。
    /// </summary>
    public static bool LightingBatteryOff
    {
        get
        {
            if (_model.LightingBatteryOff is bool value)
            {
                return value;
            }

            bool legacy = LightingSettingsStore.Load().BatteryAutoOff;
            _model.LightingBatteryOff = legacy;
            Save();
            return legacy;
        }
        set
        {
            if (_model.LightingBatteryOff == value) return;
            _model.LightingBatteryOff = value;
            Save();
        }
    }

    public static bool LogoEnabled
    {
        get => _model.LogoEnabled;
        set
        {
            if (_model.LogoEnabled == value) return;
            _model.LogoEnabled = value;
            Save();
        }
    }

    public static int LogoEffect
    {
        get => _model.LogoEffect;
        set
        {
            int normalized = value is 1 or 2 or 20 ? value : 1;
            if (_model.LogoEffect == normalized) return;
            _model.LogoEffect = normalized;
            Save();
        }
    }

    public static int LogoSleepSeconds
    {
        get => _model.LogoSleepSeconds;
        set
        {
            int normalized = Math.Clamp(value, 0, 3600);
            if (_model.LogoSleepSeconds == normalized) return;
            _model.LogoSleepSeconds = normalized;
            Save();
        }
    }

    public static int LogoSpeed
    {
        get => _model.LogoSpeed;
        set
        {
            int normalized = Math.Clamp(value, 0, 4);
            if (_model.LogoSpeed == normalized) return;
            _model.LogoSpeed = normalized;
            Save();
        }
    }

    public static string LogoHex
    {
        get => _model.LogoHex;
        set
        {
            string normalized = NormalizeHex(value, "#FFFFFF");
            if (_model.LogoHex == normalized) return;
            _model.LogoHex = normalized;
            Save();
        }
    }

    public static int LogoBrightness
    {
        get => _model.LogoBrightness;
        set
        {
            int normalized = Math.Clamp(value, 1, 100);
            if (_model.LogoBrightness == normalized) return;
            _model.LogoBrightness = normalized;
            Save();
        }
    }

    public static bool OfficialTakeover
    {
        get => _model.OfficialTakeover;
        set
        {
            if (_model.OfficialTakeover == value) return;
            _model.OfficialTakeover = value;
            Save();
        }
    }

    public static bool FanSafetyEnabled
    {
        get => _model.FanSafetyEnabled;
        set
        {
            if (_model.FanSafetyEnabled == value) return;
            _model.FanSafetyEnabled = value;
            Save();
        }
    }

    /// <summary>
    /// 充电上限。这是机器级设置，不能跟性能配置槽走：
    /// 插电/电池自动切换配置槽时，仍需保持同一个上限。
    /// </summary>
    public static int BatteryLimit
    {
        get => _model.BatteryLimit;
        set
        {
            int normalized = Math.Clamp(value, 50, 100);
            int old = _model.BatteryLimit;
            if (old == normalized) return;
            _model.BatteryLimit = normalized;
            Save();
            LogBatteryChange(old, normalized);
        }
    }

    /// <summary>
    /// 限充守护开关。开启时后台会周期性检查平台门控 0x7C3 是否仍为 4，
    /// 被固件/官方服务重置时自动补写；关闭后完全不动门控。
    /// </summary>
    public static bool BatteryLimitGuard
    {
        get => _model.BatteryLimitGuard;
        set
        {
            if (_model.BatteryLimitGuard == value) return;
            _model.BatteryLimitGuard = value;
            Save();
        }
    }

    private static void LogBatteryChange(int oldValue, int newValue)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(Directory, "settings.log"),
                $"[{DateTime.Now:HH:mm:ss.fff}] BatteryLimit {oldValue}->{newValue}{Environment.NewLine}" +
                $"{Environment.StackTrace}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    private static string NormalizeHex(string? value, string fallback)
    {
        string text = (value ?? string.Empty).Trim().TrimStart('#').ToUpperInvariant();
        return text.Length == 6 && text.All(Uri.IsHexDigit) ? "#" + text : fallback;
    }

    /// <summary>
    /// 关机 USB 供电。0x767 bit4 是 EC 的触发位，关机流程会消费/清掉它，
    /// 所以 UI 以本设置作为“用户意图”，启动与唤醒时重新置位。
    /// </summary>
    public static bool UsbChargeEnabled
    {
        get => _model.UsbChargeEnabled;
        set
        {
            if (_model.UsbChargeEnabled == value) return;
            _model.UsbChargeEnabled = value;
            Save();
        }
    }

    /// <summary>来电自动开机：启动/唤醒时按此意图重放 EC 1830 bit3。</summary>
    public static bool AcBootEnabled
    {
        get => _model.AcBootEnabled;
        set
        {
            if (_model.AcBootEnabled == value) return;
            _model.AcBootEnabled = value;
            Save();
        }
    }

    /// <summary>
    /// 风扇升速覆盖。性能模式的 EC 写入链会重置 0x787，
    /// 所以这里保存用户选择，每次 ApplyPerformanceMode 时重新写入。
    /// null = 沿用模式默认（狂暴 0x00，其余 0x83）。
    /// </summary>
    public static int? FanRampDelayMs
    {
        get => _model.FanRampDelayMs;
        set
        {
            int? normalized = value is int ms ? Math.Clamp(ms, 0, 12700) : null;
            if (_model.FanRampDelayMs == normalized) return;
            _model.FanRampDelayMs = normalized;
            Save();
        }
    }

    /// <summary>显卡超频持久化开关：为真时启动/唤醒自动重放。</summary>
    public static bool GpuOcEnabled
    {
        get => _model.GpuOcEnabled;
        set
        {
            if (_model.GpuOcEnabled == value) return;
            _model.GpuOcEnabled = value;
            Save();
        }
    }

    /// <summary>显卡核心偏移预设，0–250 MHz（官方控制中心上限）。</summary>
    public static int GpuOcCore
    {
        get => _model.GpuOcCore;
        set
        {
            int normalized = Math.Clamp(value, 0, 250);
            if (_model.GpuOcCore == normalized) return;
            _model.GpuOcCore = normalized;
            Save();
        }
    }

    /// <summary>显卡显存偏移预设，0–1000 MHz（官方控制中心上限）。</summary>
    public static int GpuOcMemory
    {
        get => _model.GpuOcMemory;
        set
        {
            int normalized = Math.Clamp(value, 0, 1000);
            if (_model.GpuOcMemory == normalized) return;
            _model.GpuOcMemory = normalized;
            Save();
        }
    }

    public static ModePowerPreset GetModePreset(int mode)
    {
        ModePowerPresetData data = mode switch
        {
            0 => _model.OfficePreset,
            2 => _model.TurboPreset,
            _ => _model.BalancePreset
        };

        return new ModePowerPreset(data.Enabled, data.Pl1, data.Pl2, data.Pl4, data.TccOffset);
    }

    public static void SetModePreset(int mode, ModePowerPreset preset)
    {
        var data = new ModePowerPresetData
        {
            Enabled = preset.Enabled,
            Pl1 = preset.Pl1,
            Pl2 = preset.Pl2,
            Pl4 = preset.Pl4,
            TccOffset = preset.TccOffset
        };

        switch (mode)
        {
            case 0:
                _model.OfficePreset = data;
                break;
            case 2:
                _model.TurboPreset = data;
                break;
            default:
                _model.BalancePreset = data;
                break;
        }

        Save();
    }

    public static void Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                _model = JsonSerializer.Deserialize<Model>(File.ReadAllText(FilePath)) ?? new Model();
            }
        }
        catch
        {
            _model = new Model();
        }
    }

    private static void Save()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_model,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
        }
    }
}

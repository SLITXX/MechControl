using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MechControl.Services;

/// <summary>一套屏幕调色参数。色温 4000–9000K，增益/对比度/Gamma 都按倍率表示。</summary>
public sealed class DisplayColorPreset
{
    public string Id { get; set; } = "preset_custom";
    public string Name { get; set; } = "用户自定义";
    public bool IsBuiltin { get; set; }
    public int ColorTempK { get; set; } = 6500;
    public double GainR { get; set; } = 1.0;
    public double GainG { get; set; } = 1.0;
    public double GainB { get; set; } = 1.0;
    public double Saturation { get; set; } = 1.0;
    public double Contrast { get; set; } = 1.0;
    public double Gamma { get; set; } = 1.0;

    public DisplayColorPreset Clone() => new()
    {
        Id = Id,
        Name = Name,
        IsBuiltin = IsBuiltin,
        ColorTempK = ColorTempK,
        GainR = GainR,
        GainG = GainG,
        GainB = GainB,
        Saturation = Saturation,
        Contrast = Contrast,
        Gamma = Gamma
    };

    public void Normalize()
    {
        ColorTempK = Math.Clamp(ColorTempK, 4000, 9000);
        GainR = Math.Clamp(GainR, 0.5, 1.5);
        GainG = Math.Clamp(GainG, 0.5, 1.5);
        GainB = Math.Clamp(GainB, 0.5, 1.5);
        Saturation = Math.Clamp(Saturation, 0, 2.0);
        Contrast = Math.Clamp(Contrast, 0.5, 1.5);
        Gamma = Math.Clamp(Gamma, 0.7, 1.3);
    }
}

public sealed class DisplayTuningConfig
{
    public bool Enabled { get; set; }
    public string ActivePresetId { get; set; } = "preset_vibrant";
    public DisplayColorPreset Custom { get; set; } = new();
    public List<DisplayColorPreset> UserPresets { get; set; } = new();
    public Dictionary<string, DisplayColorPreset> Overrides { get; set; } = new();
}

public sealed record DisplayTuningState(
    bool Enabled,
    string ActivePresetId,
    DisplayColorPreset Active,
    IReadOnlyList<DisplayColorPreset> Presets,
    bool HdrActive);

/// <summary>
/// 屏幕色彩增强：Gamma Ramp（GPU LUT）+ Magnification 5×5 全屏矩阵。
/// 与 ICC/WCS 色彩校正互斥：本服务启用时，DisplayPage 应用 ICC 后需要重新套用调色。
/// HDR 开启时只提示不写入。
/// </summary>
public sealed class DisplayColorTuningService
{
    private static readonly string Directory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MechControl");

    private static readonly string ConfigPath = Path.Combine(Directory, "display-tuning.json");

    private static readonly object Gate = new();
    private static DisplayTuningConfig? _config;

    private const string CustomId = "preset_custom";

    public static IReadOnlyList<DisplayColorPreset> GetBuiltIns() => new[]
    {
        new DisplayColorPreset
        {
            Id = "preset_vibrant", Name = "多彩鲜艳", IsBuiltin = true,
            ColorTempK = 6500, Saturation = 1.5
        },
        new DisplayColorPreset
        {
            Id = "preset_internet", Name = "上网模式", IsBuiltin = true,
            ColorTempK = 6500, GainR = 98.0 / 128.0, GainG = 88.0 / 128.0, GainB = 114.0 / 128.0
        },
        new DisplayColorPreset
        {
            Id = "preset_video", Name = "视频模式", IsBuiltin = true,
            ColorTempK = 6500, GainR = 110.0 / 128.0, GainG = 119.0 / 128.0, GainB = 114.0 / 128.0
        },
        new DisplayColorPreset
        {
            Id = "preset_lowblue", Name = "低蓝光护眼", IsBuiltin = true,
            ColorTempK = 5000
        },
        new DisplayColorPreset
        {
            Id = "preset_cinema", Name = "影院模式", IsBuiltin = true,
            ColorTempK = 6000, GainR = 107.0 / 128.0, GainG = 119.0 / 128.0, GainB = 116.0 / 128.0
        },
        new DisplayColorPreset
        {
            Id = "preset_photo", Name = "照片模式", IsBuiltin = true,
            ColorTempK = 6500, GainR = 98.0 / 128.0, GainG = 129.0 / 128.0, GainB = 114.0 / 128.0
        }
    };

    public static bool IsHdrActive() => DisplayGamma.IsHdrActive();

    public static DisplayTuningState GetState()
    {
        lock (Gate)
        {
            DisplayTuningConfig config = EnsureLoaded();
            List<DisplayColorPreset> presets = BuildPresets(config);
            DisplayColorPreset active = presets.FirstOrDefault(preset =>
                                           preset.Id == config.ActivePresetId)
                                       ?? presets.FirstOrDefault()
                                       ?? new DisplayColorPreset();

            return new DisplayTuningState(
                config.Enabled,
                active.Id,
                active.Clone(),
                presets.Select(preset => preset.Clone()).ToArray(),
                DisplayGamma.IsHdrActive());
        }
    }

    public static bool SetEnabled(bool enabled, out string log)
    {
        lock (Gate)
        {
            DisplayTuningConfig config = EnsureLoaded();
            config.Enabled = enabled;
            Save(config);

            if (!enabled)
            {
                ResetCore(out log);
                return true;
            }

            return ApplyActiveCore(out log);
        }
    }

    public static bool SelectPreset(string id, out string log)
    {
        lock (Gate)
        {
            DisplayTuningConfig config = EnsureLoaded();
            DisplayColorPreset? preset = BuildPresets(config)
                .FirstOrDefault(item => item.Id == id);
            if (preset is null)
            {
                log = "未找到该调色方案";
                return false;
            }

            config.ActivePresetId = preset.Id;
            if (preset.Id == CustomId)
            {
                config.Custom = preset.Clone();
            }

            Save(config);
            return config.Enabled ? ApplyCore(preset, out log) : Success("已选择方案", out log);
        }
    }

    public static bool UpdateCustom(DisplayColorPreset preset, out string log)
    {
        lock (Gate)
        {
            DisplayTuningConfig config = EnsureLoaded();
            preset.Id = CustomId;
            preset.Name = "用户自定义";
            preset.IsBuiltin = false;
            preset.Normalize();

            config.Custom = preset.Clone();
            config.ActivePresetId = CustomId;
            Save(config);
            return config.Enabled ? ApplyCore(preset, out log) : Success("已保存自定义方案", out log);
        }
    }

    public static bool ResetPreset(string id, out string log)
    {
        lock (Gate)
        {
            DisplayTuningConfig config = EnsureLoaded();
            if (id == CustomId)
            {
                config.Custom = new DisplayColorPreset();
            }
            else
            {
                config.Overrides.Remove(id);
            }

            Save(config);
            DisplayColorPreset active = BuildPresets(config)
                .FirstOrDefault(preset => preset.Id == config.ActivePresetId)
                ?? new DisplayColorPreset();
            return config.Enabled ? ApplyCore(active, out log) : Success("已恢复默认参数", out log);
        }
    }

    public static DisplayColorPreset ImportJson(string content, string? filename, out string log)
    {
        lock (Gate)
        {
            DisplayTuningConfig config = EnsureLoaded();
            DisplayColorPreset? preset = ParsePreset(content, filename);
            if (preset is null)
            {
                log = "无法识别的 JSON 配色文件";
                return new DisplayColorPreset();
            }

            preset.Id = "custom_" + DateTime.Now.Ticks;
            preset.IsBuiltin = false;
            preset.Normalize();
            config.UserPresets.Add(preset);
            config.ActivePresetId = preset.Id;
            Save(config);

            if (config.Enabled)
            {
                ApplyCore(preset, out _);
            }

            log = $"已导入 {preset.Name}";
            return preset.Clone();
        }
    }

    public static bool DeleteUserPreset(string id, out string log)
    {
        lock (Gate)
        {
            DisplayTuningConfig config = EnsureLoaded();
            int removed = config.UserPresets.RemoveAll(preset => preset.Id == id);
            if (removed == 0)
            {
                log = "未找到该方案";
                return false;
            }

            if (config.ActivePresetId == id)
            {
                config.ActivePresetId = "preset_vibrant";
            }

            Save(config);
            log = "已删除方案";
            return true;
        }
    }

    public static void InitializeOnStartup()
    {
        lock (Gate)
        {
            DisplayTuningConfig config = EnsureLoaded();
            if (!config.Enabled || DisplayGamma.IsHdrActive())
            {
                return;
            }

            ApplyActiveCore(out _);
        }
    }

    private static bool ApplyActiveCore(out string log)
    {
        DisplayTuningConfig config = EnsureLoaded();
        DisplayColorPreset active = BuildPresets(config)
            .FirstOrDefault(preset => preset.Id == config.ActivePresetId)
            ?? new DisplayColorPreset();
        return ApplyCore(active, out log);
    }

    private static bool ApplyCore(DisplayColorPreset preset, out string log)
    {
        if (DisplayGamma.IsHdrActive())
        {
            log = "HDR 已开启，SDR 调色不会写入";
            return false;
        }

        ushort[] ramp = BuildRamp(preset);
        bool gammaOk = DisplayGamma.Apply(ramp);
        bool matrixOk = TryApplyMatrix(preset, out string matrixLog);

        log = gammaOk && matrixOk
            ? $"已应用 {preset.Name}"
            : gammaOk
                ? $"已应用 {preset.Name}（全屏矩阵不可用：{matrixLog}）"
                : matrixOk
                    ? $"已应用 {preset.Name}（GPU LUT 写入被驱动忽略）"
                    : $"调色写入失败：{matrixLog}";

        return gammaOk || matrixOk;
    }

    private static bool ResetCore(out string log)
    {
        bool rampOk = DisplayGamma.Reset();
        bool matrixOk = TryResetMatrix(out string matrixLog);
        log = rampOk && matrixOk ? "调色已关闭" : $"复位不完整：{(matrixOk ? "LUT" : matrixLog)}";
        return true;
    }

    private static bool Success(string message, out string log)
    {
        log = message;
        return true;
    }

    private static DisplayTuningConfig EnsureLoaded()
    {
        if (_config is not null)
        {
            return _config;
        }

        try
        {
            if (File.Exists(ConfigPath))
            {
                _config = JsonSerializer.Deserialize<DisplayTuningConfig>(
                    File.ReadAllText(ConfigPath));
            }
        }
        catch
        {
        }

        _config ??= new DisplayTuningConfig();
        _config.Custom ??= new DisplayColorPreset();
        _config.UserPresets ??= new List<DisplayColorPreset>();
        _config.Overrides ??= new Dictionary<string, DisplayColorPreset>();
        if (string.IsNullOrWhiteSpace(_config.ActivePresetId))
        {
            _config.ActivePresetId = "preset_vibrant";
        }

        return _config;
    }

    private static void Save(DisplayTuningConfig config)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            string temp = ConfigPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(config,
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, ConfigPath, overwrite: true);
        }
        catch
        {
        }
    }

    private static List<DisplayColorPreset> BuildPresets(DisplayTuningConfig config)
    {
        var presets = new List<DisplayColorPreset>();
        foreach (DisplayColorPreset builtin in GetBuiltIns())
        {
            DisplayColorPreset copy = builtin.Clone();
            if (config.Overrides.TryGetValue(copy.Id, out DisplayColorPreset? over))
            {
                copy.ColorTempK = over.ColorTempK;
                copy.GainR = over.GainR;
                copy.GainG = over.GainG;
                copy.GainB = over.GainB;
                copy.Saturation = over.Saturation;
                copy.Contrast = over.Contrast;
                copy.Gamma = over.Gamma;
            }

            presets.Add(copy);
        }

        presets.Add(config.Custom.Clone());
        foreach (DisplayColorPreset user in config.UserPresets)
        {
            presets.Add(user.Clone());
        }

        return presets;
    }

    private static DisplayColorPreset? ParsePreset(string content, string? filename)
    {
        try
        {
            // 只在 JSON 明确带调色字段时按本服务的格式解析；
            // 官方 DisplayTable.json 字段完全不同，直接反序列化会得到一份全默认值。
            bool looksLikePreset =
                content.Contains("ColorTempK", StringComparison.OrdinalIgnoreCase) ||
                content.Contains("color_temp", StringComparison.OrdinalIgnoreCase) ||
                content.Contains("\"Saturation\"", StringComparison.OrdinalIgnoreCase);
            if (looksLikePreset)
            {
                DisplayColorPreset? direct = JsonSerializer.Deserialize<DisplayColorPreset>(content);
                if (direct is not null && direct.ColorTempK > 0)
                {
                    return direct;
                }
            }
        }
        catch
        {
        }

        try
        {
            JsonNode? root = JsonNode.Parse(content);
            if (root is JsonObject rootObject)
            {
                JsonObject? setting = FindObject(rootObject, "DisplayTableSetting");
                JsonArray? list = setting is null ? null : FindArray(setting, "ProfileNameList");
                if (list is { Count: > 0 })
                {
                    string? selected = GetString(setting!, "CurrentSelectName");
                    JsonObject? item = list.OfType<JsonObject>()
                                           .FirstOrDefault(entry =>
                                               GetString(entry, "colorProfileName") == selected)
                                       ?? list.OfType<JsonObject>().FirstOrDefault();
                    if (item is not null)
                    {
                        return new DisplayColorPreset
                        {
                            Name = FriendlyName(GetString(item, "colorProfileName") ?? "官方方案"),
                            ColorTempK = (int)(GetNumber(item, "ColorTemp") ?? 6500),
                            GainR = (GetNumber(item, "ColorR") ?? 128) / 128.0,
                            GainG = (GetNumber(item, "ColorG") ?? 128) / 128.0,
                            GainB = (GetNumber(item, "ColorB") ?? 128) / 128.0,
                            Saturation = GetNumber(item, "VibrantValue") ?? 1.0,
                            Contrast = GetNumber(item, "Constrast")
                                       ?? GetNumber(item, "Contrast") ?? 1.0,
                            Gamma = GetNumber(item, "Gamma") ?? 1.0
                        };
                    }
                }

                string? name = filename?.Replace(".json", string.Empty, StringComparison.OrdinalIgnoreCase);
                return new DisplayColorPreset
                {
                    Name = string.IsNullOrWhiteSpace(name) ? "导入方案" : name,
                    ColorTempK = (int)(GetNumber(rootObject, "color_temp_k")
                                       ?? GetNumber(rootObject, "ColorTemp") ?? 6500),
                    Saturation = GetNumber(rootObject, "saturation")
                                 ?? GetNumber(rootObject, "VibrantValue") ?? 1.0,
                    Contrast = GetNumber(rootObject, "contrast")
                               ?? GetNumber(rootObject, "Constrast") ?? 1.0,
                    Gamma = GetNumber(rootObject, "gamma")
                            ?? GetNumber(rootObject, "Gamma") ?? 1.0
                };
            }
        }
        catch
        {
        }

        return null;
    }

    private static JsonObject? FindObject(JsonObject parent, string name)
    {
        foreach ((string key, JsonNode? value) in parent)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase) &&
                value is JsonObject child)
            {
                return child;
            }
        }

        return null;
    }

    private static JsonArray? FindArray(JsonObject parent, string name)
    {
        foreach ((string key, JsonNode? value) in parent)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase) &&
                value is JsonArray child)
            {
                return child;
            }
        }

        return null;
    }

    private static string? GetString(JsonObject parent, string name)
    {
        foreach ((string key, JsonNode? value) in parent)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase) &&
                value is JsonValue jsonValue &&
                jsonValue.TryGetValue(out string? text))
            {
                return text;
            }
        }

        return null;
    }

    private static double? GetNumber(JsonObject parent, string name)
    {
        foreach ((string key, JsonNode? value) in parent)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase) &&
                value is JsonValue jsonValue &&
                jsonValue.TryGetValue(out double number))
            {
                return number;
            }
        }

        return null;
    }

    private static string FriendlyName(string name) => name switch
    {
        "VibrantMode" => "多彩鲜艳",
        "InternetMode" => "上网模式",
        "VideoMode" => "视频模式",
        "LowBlueMode" => "低蓝光护眼",
        "CinemaMode" => "影院模式",
        "PhotoMode" => "照片模式",
        _ => name
    };

    private static ushort[] BuildRamp(DisplayColorPreset preset)
    {
        preset.Normalize();
        (double tempR, double tempG, double tempB) = KelvinToRgb(preset.ColorTempK);
        double gainR = preset.GainR * tempR;
        double gainG = preset.GainG * tempG;
        double gainB = preset.GainB * tempB;
        double gamma = preset.Gamma;
        double contrast = preset.Contrast;

        var ramp = new ushort[768];
        for (int i = 0; i < 256; i++)
        {
            double x = i / 255.0;
            double curved = Math.Pow(x, 1.0 / gamma);
            double adjusted = (curved - 0.5) * contrast + 0.5;
            ramp[i] = Channel(adjusted, gainR);
            ramp[256 + i] = Channel(adjusted, gainG);
            ramp[512 + i] = Channel(adjusted, gainB);
        }

        return ramp;
    }

    private static ushort Channel(double value, double gain) =>
        (ushort)Math.Round(Math.Clamp(value * gain, 0.0, 1.0) * 65535.0);

    /// <summary>色温转相对 D65 的 RGB 增益，公式与 open-revo 一致。</summary>
    public static (double R, double G, double B) KelvinToRgb(int kelvin)
    {
        if (kelvin == 6500)
        {
            return (1.0, 1.0, 1.0);
        }

        static (double R, double G, double B) BlackBody(int k)
        {
            double temp = Math.Clamp(k, 1000, 40000) / 100.0;
            double r = temp <= 66.0
                ? 255.0
                : 329.698727446 * Math.Pow(temp - 60.0, -0.1332047592);
            double g = temp <= 66.0
                ? 99.4708025861 * Math.Log(temp) - 161.1195681661
                : 288.1221695283 * Math.Pow(temp - 60.0, -0.0755148492);
            double b = temp >= 66.0
                ? 255.0
                : temp <= 19.0
                    ? 0.0
                    : 138.5177312231 * Math.Log(temp - 10.0) - 305.0447927307;
            return (Math.Clamp(r, 0, 255), Math.Clamp(g, 0, 255), Math.Clamp(b, 0, 255));
        }

        (double d65R, double d65G, double d65B) = BlackBody(6500);
        (double rawR, double rawG, double rawB) = BlackBody(kelvin);
        return (
            Math.Clamp(rawR / d65R, 0, 2),
            Math.Clamp(rawG / d65G, 0, 2),
            Math.Clamp(rawB / d65B, 0, 2));
    }

    // ── Magnification.dll（DWM 全屏颜色矩阵）──

    [StructLayout(LayoutKind.Sequential)]
    private struct MagColorEffect
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 25)]
        public float[] Transform;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate bool MagInitializeDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate bool MagUninitializeDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate bool MagSetFullscreenColorEffectDelegate(ref MagColorEffect effect);

    private static readonly object MagGate = new();
    private static IntPtr _magHandle;
    private static MagInitializeDelegate? _magInitialize;
    private static MagUninitializeDelegate? _magUninitialize;
    private static MagSetFullscreenColorEffectDelegate? _magSetEffect;
    private static bool _magInitialized;

    private static bool TryEnsureMag(out string error)
    {
        error = string.Empty;
        lock (MagGate)
        {
            if (_magSetEffect is not null)
            {
                return true;
            }

            try
            {
                _magHandle = NativeLibrary.Load("Magnification.dll");
                _magInitialize = Marshal.GetDelegateForFunctionPointer<MagInitializeDelegate>(
                    NativeLibrary.GetExport(_magHandle, "MagInitialize"));
                _magUninitialize = Marshal.GetDelegateForFunctionPointer<MagUninitializeDelegate>(
                    NativeLibrary.GetExport(_magHandle, "MagUninitialize"));
                _magSetEffect = Marshal.GetDelegateForFunctionPointer<MagSetFullscreenColorEffectDelegate>(
                    NativeLibrary.GetExport(_magHandle, "MagSetFullscreenColorEffect"));
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }

    private static bool TryApplyMatrix(DisplayColorPreset preset, out string error)
    {
        if (!TryEnsureMag(out error))
        {
            return false;
        }

        try
        {
            if (!_magInitialized && _magInitialize is not null)
            {
                _magInitialized = _magInitialize();
                if (!_magInitialized)
                {
                    error = "MagInitialize 失败";
                    return false;
                }
            }

            double saturation = preset.Saturation;
            (double tempR, double tempG, double tempB) = KelvinToRgb(preset.ColorTempK);
            double gainR = preset.GainR * tempR;
            double gainG = preset.GainG * tempG;
            double gainB = preset.GainB * tempB;
            double contrast = preset.Contrast;

            const double wr = 0.2126;
            const double wg = 0.7152;
            const double wb = 0.0722;

            var matrix = new MagColorEffect { Transform = new float[25] };
            matrix.Transform[0] = (float)(((1.0 - saturation) * wr + saturation) * gainR * contrast);
            matrix.Transform[5] = (float)((1.0 - saturation) * wg * gainR * contrast);
            matrix.Transform[10] = (float)((1.0 - saturation) * wb * gainR * contrast);

            matrix.Transform[1] = (float)((1.0 - saturation) * wr * gainG * contrast);
            matrix.Transform[6] = (float)(((1.0 - saturation) * wg + saturation) * gainG * contrast);
            matrix.Transform[11] = (float)((1.0 - saturation) * wb * gainG * contrast);

            matrix.Transform[2] = (float)((1.0 - saturation) * wr * gainB * contrast);
            matrix.Transform[7] = (float)((1.0 - saturation) * wg * gainB * contrast);
            matrix.Transform[12] = (float)(((1.0 - saturation) * wb + saturation) * gainB * contrast);

            matrix.Transform[18] = 1.0f;
            float offset = (float)(0.5 * (1.0 - contrast));
            matrix.Transform[20] = offset;
            matrix.Transform[21] = offset;
            matrix.Transform[22] = offset;
            matrix.Transform[24] = 1.0f;

            bool ok = _magSetEffect!(ref matrix);
            if (!ok)
            {
                error = "MagSetFullscreenColorEffect 返回失败";
            }

            return ok;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryResetMatrix(out string error)
    {
        error = string.Empty;
        lock (MagGate)
        {
            if (_magSetEffect is null || !_magInitialized)
            {
                return true;
            }

            try
            {
                var identity = new MagColorEffect { Transform = new float[25] };
                identity.Transform[0] = 1.0f;
                identity.Transform[6] = 1.0f;
                identity.Transform[12] = 1.0f;
                identity.Transform[18] = 1.0f;
                identity.Transform[24] = 1.0f;
                _magSetEffect(ref identity);

                if (_magUninitialize is not null)
                {
                    _magUninitialize();
                }

                _magInitialized = false;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using HidSharp;
using Windows.UI;

namespace MechControl.Services;

/// <summary>动态灯效参数：速度、方向与随机颜色。</summary>
public readonly record struct LightingEffectOptions(double Speed, bool Reverse, bool RandomColors);

/// <summary>键盘灯效与自动策略设置。存 %LOCALAPPDATA%\MechControl\lighting.json。</summary>
public sealed class LightingSettings
{
    public string Effect { get; set; } = "static";
    public string Color { get; set; } = "#00E5D0";
    public int Brightness { get; set; } = 80;
    public double Speed { get; set; } = 1.0;
    public bool Reverse { get; set; }
    public bool RandomColors { get; set; }
    public int Fps { get; set; } = 30;
    public int IdleMinutes { get; set; }
    public bool BatteryAutoOff { get; set; }

    /// <summary>键盘引擎：streamer = 逐帧推流，hardware = ITE MCU 固件灯效。</summary>
    public string Engine { get; set; } = "streamer";

    /// <summary>固件引擎效果 ID（1/2/3/4/5/6/9/10/14/17/21）。</summary>
    public int HardwareEffect { get; set; } = 3;

    /// <summary>拔电策略：off = 关灯，hardware = 切固件，streamer = 保持推流。</summary>
    public string BatteryPolicy { get; set; } = "hardware";

    /// <summary>开机/接管时播放一次迎宾灯效。</summary>
    public bool CeremonyEnabled { get; set; } = true;

    /// <summary>官方自定义键盘背光：键名 → #RRGGBB。</summary>
    public Dictionary<string, string> CustomKeyColors { get; set; } = new();
}

/// <summary>lighting.json 读写。独立于 AppSettings，避免影响全局设置文件。</summary>
public static class LightingSettingsStore
{
    private static readonly string DirectoryPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MechControl");

    private static readonly int[] FpsValues = { 15, 30, 45, 60 };
    private static readonly int[] IdleValues = { 0, 1, 5, 10, 30 };

    public static string FilePath { get; } = Path.Combine(DirectoryPath, "lighting.json");

    public static LightingSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                LightingSettings? settings =
                    JsonSerializer.Deserialize<LightingSettings>(File.ReadAllText(FilePath));
                if (settings is not null)
                {
                    Normalize(settings);
                    return settings;
                }
            }
        }
        catch
        {
        }

        return new LightingSettings();
    }

    public static void Save(LightingSettings settings)
    {
        try
        {
            Normalize(settings);
            System.IO.Directory.CreateDirectory(DirectoryPath);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
        }
    }

    private static void Normalize(LightingSettings settings)
    {
        settings.Speed = Math.Clamp(settings.Speed, 0.5, 2.0);
        settings.Brightness = Math.Clamp(settings.Brightness, 5, 100);
        settings.Fps = FpsValues.Contains(settings.Fps) ? settings.Fps : 30;
        settings.IdleMinutes = IdleValues.Contains(settings.IdleMinutes) ? settings.IdleMinutes : 0;
        settings.Engine = settings.Engine is "hardware" ? "hardware" : "streamer";
        settings.BatteryPolicy = settings.BatteryPolicy is "off" or "streamer" ? settings.BatteryPolicy : "hardware";
        if (LightsService.HardwareEffects.All(effect => effect.Id != settings.HardwareEffect))
        {
            settings.HardwareEffect = 3;
        }
        if (string.IsNullOrWhiteSpace(settings.Color) ||
            settings.Color.Length != 7 ||
            settings.Color[0] != '#')
        {
            settings.Color = "#00E5D0";
        }

        settings.CustomKeyColors ??= new Dictionary<string, string>();
        var validKeys = LightsService.KeyMap.Select(key => key.Name).ToHashSet();
        var normalized = new Dictionary<string, string>();
        foreach ((string keyName, string value) in settings.CustomKeyColors)
        {
            if (!validKeys.Contains(keyName) ||
                string.IsNullOrWhiteSpace(value) ||
                value.Length != 7 ||
                value[0] != '#' ||
                !int.TryParse(value[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
            {
                continue;
            }

            normalized[keyName] = value.ToUpperInvariant();
        }

        settings.CustomKeyColors = normalized;
    }
}

/// <summary>GetLastInputInfo / GetSystemPowerStatus 的轻量封装，用于自动关灯策略。</summary>
public static class LightingSystemState
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    /// <summary>距离上一次系统输入（键鼠）的时间；读取失败返回零。</summary>
    public static TimeSpan GetIdleTime()
    {
        try
        {
            var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
            if (!GetLastInputInfo(ref info))
            {
                return TimeSpan.Zero;
            }

            uint elapsed = unchecked((uint)Environment.TickCount - info.Time);
            return TimeSpan.FromMilliseconds(elapsed);
        }
        catch
        {
            return TimeSpan.Zero;
        }
    }

    /// <summary>当前是否使用电池供电。</summary>
    public static bool IsOnBattery
    {
        get
        {
            try
            {
                return GetSystemPowerStatus(out SystemPowerStatus status) && status.AcLineStatus == 0;
            }
            catch
            {
                return false;
            }
        }
    }
}

/// <summary>
/// ITE8291 键盘 RGB 控制。协议与键位表来自 BetterRGB（MIT）。
/// 纯用户态 HID，不读写 EC；512 字节帧拆 8 个 64 字节块发送。
/// </summary>
public sealed class LightsService : IDisposable
{
    private const int VendorId = 0x048D;
    private const int ProductId = 0x600B;
    private const int FrameSize = 512;

    public readonly record struct KeySlot(string Name, int Offset, int Row, int Column);

    public static readonly KeySlot[] KeyMap =
    {
        new("Esc", 21, 0, 0), new("F1", 45, 0, 1), new("F2", 69, 0, 2), new("F3", 93, 0, 3),
        new("F4", 117, 0, 4), new("F5", 141, 0, 5), new("F6", 165, 0, 6), new("F7", 189, 0, 7),
        new("F8", 213, 0, 8), new("F9", 237, 0, 9), new("F10", 261, 0, 10), new("F11", 285, 0, 11),
        new("F12", 309, 0, 12), new("FnLockCam", 333, 0, 13), new("PrtSc", 357, 0, 14),
        new("Del", 381, 0, 15), new("Home", 405, 0, 16), new("PgUp", 429, 0, 17),
        new("PgDn", 453, 0, 18), new("End", 477, 0, 19),

        new("Grave", 17, 1, 0), new("1", 41, 1, 1), new("2", 65, 1, 2), new("3", 89, 1, 3),
        new("4", 113, 1, 4), new("5", 137, 1, 5), new("6", 161, 1, 6), new("7", 185, 1, 7),
        new("8", 209, 1, 8), new("9", 233, 1, 9), new("0", 257, 1, 10), new("Minus", 281, 1, 11),
        new("Equals", 305, 1, 12), new("Backspace", 353, 1, 13), new("NumLock", 377, 1, 14),
        new("NumpadDiv", 401, 1, 15), new("NumpadMul", 425, 1, 16), new("NumpadMinus", 449, 1, 17),

        new("Tab", 13, 2, 0), new("Q", 61, 2, 1), new("W", 85, 2, 2), new("E", 109, 2, 3),
        new("R", 133, 2, 4), new("T", 157, 2, 5), new("Y", 181, 2, 6), new("U", 205, 2, 7),
        new("I", 229, 2, 8), new("O", 253, 2, 9), new("P", 277, 2, 10), new("BracketL", 301, 2, 11),
        new("BracketR", 325, 2, 12), new("Backslash", 349, 2, 13), new("Numpad7", 373, 2, 14),
        new("Numpad8", 397, 2, 15), new("Numpad9", 421, 2, 16), new("NumpadPlus", 445, 2, 17),

        new("CapsLock", 9, 3, 0), new("A", 57, 3, 1), new("S", 81, 3, 2), new("D", 105, 3, 3),
        new("F", 129, 3, 4), new("G", 153, 3, 5), new("H", 177, 3, 6), new("J", 201, 3, 7),
        new("K", 225, 3, 8), new("L", 249, 3, 9), new("Semicolon", 273, 3, 10), new("Quote", 297, 3, 11),
        new("Enter", 321, 3, 12), new("Numpad4", 369, 3, 13), new("Numpad5", 393, 3, 14),
        new("Numpad6", 417, 3, 15),

        new("ShiftL", 5, 4, 0), new("ISO_Backslash", 53, 4, 1), new("Z", 77, 4, 2), new("X", 101, 4, 3),
        new("C", 125, 4, 4), new("V", 149, 4, 5), new("B", 173, 4, 6), new("N", 197, 4, 7),
        new("M", 221, 4, 8), new("Comma", 245, 4, 9), new("Period", 269, 4, 10), new("Slash", 293, 4, 11),
        new("ShiftR", 341, 4, 12), new("Numpad1", 365, 4, 13), new("Numpad2", 389, 4, 14),
        new("Numpad3", 413, 4, 15), new("NumpadEnter", 437, 4, 16),

        new("CtrlL", 1, 5, 0), new("Fn", 49, 5, 1), new("Windows", 73, 5, 2), new("AltL", 97, 5, 3),
        new("Space", 169, 5, 4), new("AltGr", 241, 5, 5), new("CopilotKey", 289, 5, 6),
        new("ArrowUp", 337, 5, 7), new("Numpad0", 385, 5, 8), new("NumpadDecimal", 409, 5, 9),

        new("ArrowLeft", 313, 6, 6), new("ArrowDown", 433, 6, 7), new("ArrowRight", 361, 6, 8),
    };

    private static readonly int[] AuxOffsets = { 29, 345 };

    private HidStream? _stream;
    private readonly byte[] _frame = new byte[FrameSize];
    private readonly object _gate = new object();

    public bool IsConnected { get; private set; }
    public string DevicePath { get; private set; } = string.Empty;
    public string LastError { get; private set; } = string.Empty;

    private bool _suspendedGcu;

    /// <summary>官方 GCUBridge 会周期性重写灯效，接管前必须暂停它。</summary>
    public void SuspendOfficialService()
    {
        try
        {
            using var controller = new System.ServiceProcess.ServiceController("GCUBridge");
            if (controller.Status == System.ServiceProcess.ServiceControllerStatus.Running)
            {
                controller.Stop();
                // Stop() 已发出就记为已暂停；即使等待超时，退出时也要尝试恢复。
                _suspendedGcu = true;
                controller.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Stopped,
                    TimeSpan.FromSeconds(3));
            }
        }
        catch (Exception ex)
        {
            LastError = $"暂停官方服务失败：{ex.Message}";
        }
    }

    public void ResumeOfficialService()
    {
        if (!_suspendedGcu)
        {
            return;
        }

        try
        {
            using var controller = new System.ServiceProcess.ServiceController("GCUBridge");
            controller.Start();
            controller.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Running,
                TimeSpan.FromSeconds(3));
            _suspendedGcu = false;
        }
        catch
        {
        }
    }

    public bool TryConnect()
    {
        lock (_gate)
        {
            if (IsConnected)
            {
                return true;
            }

            try
            {
                var candidates = DeviceList.Local
                    .GetHidDevices(VendorId, ProductId)
                    .OrderByDescending(d => d.DevicePath.Contains("mi_01", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(d => d.MaxFeatureReportLength > 8)
                    .ToList();

                foreach (HidDevice device in candidates)
                {
                    if (!device.TryOpen(out HidStream stream))
                    {
                        continue;
                    }

                    // 重连时先释放旧句柄，避免设备重枚举后仍持有失效的 stream。
                    try
                    {
                        _stream?.Dispose();
                    }
                    catch
                    {
                    }

                    _stream = stream;
                    _stream.WriteTimeout = 1000;
                    DevicePath = device.DevicePath;
                    IsConnected = true;
                    EnterCustomMode();
                    return true;
                }

                LastError = "未找到可打开的 ITE8291 RGB 接口（请确认官方控制中心已安装驱动）";
                return false;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return false;
            }
        }
    }

    /// <summary>重新进入逐帧模式（暂停官方服务后调用）。</summary>
    public void EnterCustomModePublic() => EnterCustomMode();

    private void EnterCustomMode()
    {
        HardwareEngineActive = false;
        SendFeature(new byte[] { 0x00, 0x12, 0x00, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00 });
        SendOutput(new byte[65]);
        SendFeature(new byte[] { 0x00, 0x08, 0x02, 0x33, 0x00, 0x32, 0x00, 0x00, 0x00 });
    }

    private bool SendFeature(byte[] data)
    {
        try
        {
            if (_stream is null)
            {
                return false;
            }

            _stream.SetFeature(data);
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            IsConnected = false;
            return false;
        }
    }

    private bool SendOutput(byte[] data)
    {
        try
        {
            if (_stream is null)
            {
                return false;
            }

            _stream.Write(data);
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            IsConnected = false;
            return false;
        }
    }

    /// <summary>提交一帧：先发帧头 feature，再发 8 个 65 字节 output 块。</summary>
    public bool Submit(byte[] frame)
    {
        lock (_gate)
        {
            if (_stream is null || frame.Length != FrameSize)
            {
                return false;
            }

            if (!SendFeature(new byte[] { 0x00, 0x12, 0x00, 0x00, 0x08, 0x00, 0x00, 0x00, 0x00 }))
            {
                return false;
            }

            var block = new byte[65];
            for (int chunk = 0; chunk < 8; chunk++)
            {
                block[0] = 0x00;
                Array.Copy(frame, chunk * 64, block, 1, 64);
                if (!SendOutput(block))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>当前效果是否支持方向。</summary>
    public static bool SupportsDirection(string effect) => effect is
        "rainbow" or "wave" or "rain" or "matrix" or "ripple" or "quicksand" or
        "current" or "wheel" or "lightning" or "touch" or "devour" or "colorfulwave";

    /// <summary>当前效果是否支持随机颜色。</summary>
    public static bool SupportsRandomColors(string effect) => effect is
        "wave" or "sparkle" or "flame" or "rain" or "matrix" or "ripple" or
        "quicksand" or "current" or "lightning" or "touch" or "mix" or
        "colorfulwave" or "music";

    /// <summary>当前效果是否使用主色；彩虹、火焰、矩阵固定配色。</summary>
    public static bool SupportsPrimaryColor(string effect) => effect is
        "static" or "breath" or "wave" or "sparkle" or "rain" or "ripple" or
        "quicksand" or "current" or "lightning" or "touch" or "devour" or
        "flash" or "mix" or "thinking" or "colorfulwave" or "music";

    public static bool IsDynamicEffect(string effect) => effect is not ("static" or "custom");

    public static bool IsKnownEffect(string effect) => effect is
        "static" or "breath" or "rainbow" or "wave" or "sparkle" or
        "flame" or "rain" or "matrix" or "ripple" or "quicksand" or "current" or
        "wheel" or "lightning" or "touch" or "custom" or
        "devour" or "flash" or "mix" or "thinking" or "colorfulwave" or "music";

    /// <summary>官方自定义键盘背光：按 KeyMap 的键名保存逐键颜色。</summary>
    private IReadOnlyDictionary<string, Color>? _customColors;

    public void SetCustomColors(IReadOnlyDictionary<string, Color>? colors) => _customColors = colors;

    /// <summary>音乐律动：0–1 的系统音频电平，由 LightingPage 每帧写入。</summary>
    public double AudioLevel { get; set; }

    /// <summary>音乐律动：12 段对数频谱，0 低频、11 高频；由 LightingPage 每帧填充。</summary>
    public float[] AudioSpectrum { get; } = new float[12];

    /// <summary>ITE 8291 固件内置灯效（MCU 运算，主机 0% CPU）。</summary>
    public static readonly (int Id, string Name, string Description)[] HardwareEffects =
    {
        (1, "单色", "经典纯色静态照明"),
        (2, "呼吸", "平滑渐变光晕呼吸"),
        (3, "波浪", "全彩流动幻彩波"),
        (4, "单点亮", "击键触发局部闪光"),
        (5, "彩虹", "七彩环形平滑循环"),
        (6, "涟漪", "按键为中心向外扩散"),
        (9, "七彩跑马", "全彩循环巡航跑马"),
        (10, "雨滴", "随机落雨点阵效果"),
        (14, "极光", "幽静平缓流动极光"),
        (17, "烟火", "指尖绽放璀璨烟火"),
        (21, "游戏", "WASD 核心键位高亮")
    };

    private static readonly byte[] HardwareSpeedMap = { 10, 7, 5, 3, 1 };
    private static readonly byte[] HardwareBrightnessMap = { 0, 8, 22, 36, 50 };
    private static readonly byte[] HardwareDirectionMap = { 1, 2, 3, 4 };
    private static readonly (byte R, byte G, byte B)[] HardwareRainbow =
    {
        (255, 0, 0), (255, 128, 0), (255, 255, 0), (0, 255, 0),
        (0, 255, 255), (0, 0, 255), (139, 0, 255)
    };

    /// <summary>固件按键响应类效果需要同步 EC AP_OEM bit3。</summary>
    public EcService? Ec { get; set; }

    public bool HardwareEngineActive { get; private set; }

    /// <summary>
    /// 应用 ITE MCU 固件灯效。包顺序：
    /// 停止动画 → 唤醒通道并写亮度 → 颜色槽（循环效果写 7 色）→ 效果包。
    /// Save 位固定 0，避免写 8291 eFlash。
    /// </summary>
    public bool ApplyHardwareEffect(int effectId, int brightnessPercent, double speed, bool reverse, Color color)
    {
        lock (_gate)
        {
            if (_stream is null)
            {
                return false;
            }

            int level = brightnessPercent switch
            {
                <= 0 => 0,
                <= 25 => 1,
                <= 50 => 2,
                <= 75 => 3,
                _ => 4
            };

            int speedIndex = Math.Clamp(
                (int)Math.Round((Math.Clamp(speed, 0.5, 2.0) - 0.5) / 1.5 * 4), 0, 4);
            byte speedValue = HardwareSpeedMap[speedIndex];
            byte light = HardwareBrightnessMap[level];
            byte direction = reverse ? (byte)2 : HardwareDirectionMap[0];

            int actual = effectId switch
            {
                22 => 6,
                18 => 17,
                _ => effectId
            };

            bool reactive = actual is 4 or 6 or 14 or 17 or 52;
            if (Ec is { IsOpen: true })
            {
                if (Ec.TryRead(EcService.AddrApOemByte, out byte ap, out _))
                {
                    byte next = reactive ? (byte)(ap | 0x08) : (byte)(ap & ~0x08);
                    if (next != ap)
                    {
                        Ec.TryWrite(EcService.AddrApOemByte, next, out _);
                    }
                }
            }

            bool circular = actual is 3 or 5 or 6 or 9 or 10 or 14 or 17 or 52;
            byte colorIndex = circular ? (byte)8 : (byte)1;

            SendFeature(new byte[] { 0x00, 0x08, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 });
            Thread.Sleep(20);

            SendFeature(new byte[] { 0x00, 0x08, 0x02, 0x00, 0x00, light, 0x00, 0x00, 0x00 });
            Thread.Sleep(15);

            if (circular)
            {
                for (int i = 0; i < HardwareRainbow.Length; i++)
                {
                    (byte r, byte g, byte b) = HardwareRainbow[i];
                    SendFeature(new byte[] { 0x00, 0x14, 0x00, (byte)(i + 1), r, g, b, 0x00, 0x00 });
                    SendFeature(new byte[] { 0x00, 0x14, 0x00, (byte)(i + 9), r, g, b, 0x00, 0x00 });
                }
            }
            else
            {
                SendFeature(new byte[] { 0x00, 0x14, 0x00, 0x01, color.R, color.G, color.B, 0x00, 0x00 });
            }

            Thread.Sleep(15);

            bool ok = SendFeature(new byte[]
            {
                0x00, 0x08, 0x02, (byte)actual, speedValue, light, colorIndex, direction, 0x00
            });

            HardwareEngineActive = ok;
            return ok;
        }
    }

    /// <summary>切回逐帧推流：重新进入 0x33 自定义模式。调用方随后应提交一帧验证。</summary>
    public bool EnterStreamerEngine()
    {
        lock (_gate)
        {
            HardwareEngineActive = false;
            if (_stream is null)
            {
                return false;
            }

            EnterCustomMode();
            return true;
        }
    }

    /// <summary>固件引擎下直接熄灭 MCU 动画，不进入逐帧模式。</summary>
    public bool TurnOffHardware()
    {
        lock (_gate)
        {
            if (_stream is null)
            {
                return false;
            }

            bool ok = SendFeature(new byte[] { 0x00, 0x08, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 });
            HardwareEngineActive = false;
            return ok;
        }
    }

    /// <summary>
    /// 按效果渲染当前帧。时间由调用方按真实时钟推进，本方法只负责
    /// 速度倍率与方向符号；方向不适用时忽略 Reverse。
    /// </summary>
    public void Render(string effect, Color color, double time, double brightness,
        LightingEffectOptions options)
    {
        double speed = Math.Clamp(options.Speed, 0.5, 2.0);
        bool reverse = options.Reverse && SupportsDirection(effect);
        double scaledTime = time * speed * (reverse ? -1.0 : 1.0);
        bool random = options.RandomColors && SupportsRandomColors(effect);

        switch (effect)
        {
            case "rainbow":
                RenderRainbow(scaledTime, brightness);
                break;
            case "ceremony":
                RenderCeremony(scaledTime, brightness);
                break;
            case "custom":
                RenderCustom(brightness);
                break;
            case "breath":
                RenderBreathing(color, scaledTime, brightness);
                break;
            case "wave":
                RenderWave(color, scaledTime, brightness, random);
                break;
            case "sparkle":
                RenderSparkle(color, scaledTime, brightness, random);
                break;
            case "flame":
                RenderFlame(scaledTime, brightness, random);
                break;
            case "rain":
                RenderRain(color, scaledTime, brightness, random);
                break;
            case "matrix":
                RenderMatrix(scaledTime, brightness, random);
                break;
            case "ripple":
                RenderRipple(color, scaledTime, brightness, random);
                break;
            case "quicksand":
                RenderQuicksand(color, scaledTime, brightness, random);
                break;
            case "current":
                RenderCurrent(color, scaledTime, brightness, random);
                break;
            case "wheel":
                RenderWheel(scaledTime, brightness);
                break;
            case "lightning":
                RenderLightning(color, scaledTime, brightness, random);
                break;
            case "touch":
                RenderTouch(color, scaledTime, brightness, random);
                break;
            case "devour":
                RenderDevour(color, scaledTime, brightness, random);
                break;
            case "flash":
                RenderFlash(color, scaledTime, brightness);
                break;
            case "mix":
                RenderMix(color, scaledTime, brightness, random);
                break;
            case "thinking":
                RenderThinking(color, scaledTime, brightness, random);
                break;
            case "colorfulwave":
                RenderColorfulWave(scaledTime, brightness);
                break;
            case "music":
                RenderMusic(color, scaledTime, brightness, random);
                break;
            default:
                RenderStatic(color, brightness);
                break;
        }
    }

    public void RenderStatic(Color color, double brightness)
    {
        Array.Clear(_frame);
        byte r = Scale(color.R, brightness);
        byte g = Scale(color.G, brightness);
        byte b = Scale(color.B, brightness);

        foreach (KeySlot key in KeyMap)
        {
            Write(key.Offset, r, g, b);
        }

        foreach (int aux in AuxOffsets)
        {
            Write(aux, r, g, b);
        }
    }

    /// <summary>官方自定义键盘背光：逐键颜色直接写入帧缓冲，未上色的键保持熄灭。</summary>
    private void RenderCustom(double brightness)
    {
        Array.Clear(_frame);
        if (_customColors is null)
        {
            return;
        }

        foreach (KeySlot key in KeyMap)
        {
            if (!_customColors.TryGetValue(key.Name, out Color color))
            {
                continue;
            }

            Write(key.Offset, Scale(color.R, brightness), Scale(color.G, brightness), Scale(color.B, brightness));
        }

        // Shift / Enter 的辅助灯珠跟随主键颜色。
        if (_customColors.TryGetValue("ShiftL", out Color shift))
        {
            Write(29, Scale(shift.R, brightness), Scale(shift.G, brightness), Scale(shift.B, brightness));
        }

        if (_customColors.TryGetValue("Enter", out Color enter))
        {
            Write(345, Scale(enter.R, brightness), Scale(enter.G, brightness), Scale(enter.B, brightness));
        }
    }

    private void RenderRainbow(double time, double brightness)
    {
        Array.Clear(_frame);

        foreach (KeySlot key in KeyMap)
        {
            double hue = Wrap01(key.Column / 20.0 + time * 0.15);
            Color color = HsvToRgb(hue, 1.0, 1.0);
            Write(key.Offset, Scale(color.R, brightness), Scale(color.G, brightness), Scale(color.B, brightness));
        }

        foreach (int aux in AuxOffsets)
        {
            Write(aux, Scale(255, brightness), Scale(0, brightness), Scale(0, brightness));
        }
    }

    /// <summary>
    /// 迎宾：从键盘中心向外扩散的实心光团。半径内始终满亮，
    /// 只在最外圈收暗，避免做成空心环。
    /// </summary>
    private void RenderCeremony(double time, double brightness)
    {
        Array.Clear(_frame);

        // 键位坐标是 0–19 列、0–6 行；用键距做真实圆形扩散，
        // 不要把行列分别归一化，否则会变成横向拉长的椭圆。
        const double centerRow = 3.5;
        const double centerColumn = 9.5;
        const double expandSeconds = 1.8;
        const double totalSeconds = 4.0;
        const double maxRadius = 10.2;

        double progress = Math.Clamp(time / expandSeconds, 0.0, 1.0);
        double eased = 1.0 - Math.Pow(1.0 - progress, 3.0);
        double radius = 0.9 + (maxRadius - 0.9) * eased;
        double fade = time <= totalSeconds - 0.45
            ? 1.0
            : Math.Clamp((totalSeconds - time) / 0.45, 0.0, 1.0);
        if (fade <= 0.0)
        {
            return;
        }

        double hueShift = time * 0.05;
        foreach (KeySlot key in KeyMap)
        {
            double dr = key.Row - centerRow;
            double dc = key.Column - centerColumn;
            double distance = Math.Sqrt(dr * dr + dc * dc);
            if (distance > radius)
            {
                continue;
            }

            // 内部满亮，最外 1 个键距内轻微收暗，保留软边。
            double edge = Math.Clamp(radius - distance, 0.0, 1.0);
            double level = 0.70 + 0.30 * edge;
            double hue = Wrap01(0.88 + distance * 0.155 + hueShift);
            Color color = HsvToRgb(hue, 0.85, 1.0);
            double b = brightness * level * fade;
            Write(key.Offset, Scale(color.R, b), Scale(color.G, b), Scale(color.B, b));
        }

        if (radius >= maxRadius - 0.4)
        {
            Color edgeColor = HsvToRgb(
                Wrap01(0.88 + maxRadius * 0.155 + hueShift), 0.85, 1.0);
            double b = brightness * fade;
            foreach (int aux in AuxOffsets)
            {
                Write(aux, Scale(edgeColor.R, b), Scale(edgeColor.G, b), Scale(edgeColor.B, b));
            }
        }
    }

    private void RenderBreathing(Color color, double time, double brightness)
    {
        double pulse = 0.35 + 0.65 * (0.5 + 0.5 * Math.Sin(time * 2.2));
        RenderStatic(color, brightness * pulse);
    }

    private void RenderWave(Color color, double time, double brightness, bool randomColors)
    {
        Array.Clear(_frame);

        foreach (KeySlot key in KeyMap)
        {
            double phase = time * 2.0 - key.Column * 0.22 - key.Row * 0.35;
            double level = 0.25 + 0.75 * (0.5 + 0.5 * Math.Sin(phase));
            Color tint = randomColors ? RandomHue(key.Column * 53 + 17) : color;
            Write(key.Offset, Scale(tint.R, brightness * level),
                Scale(tint.G, brightness * level), Scale(tint.B, brightness * level));
        }

        Color auxColor = randomColors ? RandomHue(991) : color;
        foreach (int aux in AuxOffsets)
        {
            Write(aux, Scale(auxColor.R, brightness), Scale(auxColor.G, brightness), Scale(auxColor.B, brightness));
        }
    }

    /// <summary>当前帧缓冲，供预览控件读取。</summary>
    public byte[] CurrentFrame => _frame;

    /// <summary>提交当前渲染缓冲区。</summary>
    public bool SubmitCurrent() => Submit(_frame);

    /// <summary>星光：每个键有独立相位，按幂次闪烁，稀疏点亮。</summary>
    private void RenderSparkle(Color color, double time, double brightness, bool randomColors)
    {
        Array.Clear(_frame);

        foreach (KeySlot key in KeyMap)
        {
            double phase = Hash(key.Offset) * Math.PI * 2.0;
            double wave = 0.5 + 0.5 * Math.Sin(time * 2.6 + phase);
            double level = Math.Pow(wave, 14);
            Color tint = randomColors ? RandomHue(key.Offset * 31 + 7) : color;
            Write(key.Offset, Scale(tint.R, brightness * level),
                Scale(tint.G, brightness * level), Scale(tint.B, brightness * level));
        }

        Color auxColor = randomColors ? RandomHue(313) : color;
        foreach (int aux in AuxOffsets)
        {
            Write(aux, Scale(auxColor.R, brightness * 0.3),
                Scale(auxColor.G, brightness * 0.3), Scale(auxColor.B, brightness * 0.3));
        }
    }

    /// <summary>火焰：底部暖色向上衰减，叠加低频闪烁。</summary>
    private void RenderFlame(double time, double brightness, bool randomColors)
    {
        Array.Clear(_frame);

        foreach (KeySlot key in KeyMap)
        {
            double height = 1.0 - key.Row / 6.0;
            double flicker = 0.6 + 0.4 * Math.Sin(time * 9 + Hash(key.Offset) * 12);
            double level = height * height * flicker;
            Color tint = randomColors ? RandomHue(key.Offset * 71 + 9) : Color.FromArgb(255, 255, 120, 20);
            double green = randomColors ? level : level * level;
            double blue = randomColors ? level : level * level * 0.6;
            Write(key.Offset, Scale(tint.R, brightness * level),
                Scale(tint.G, brightness * green), Scale(tint.B, brightness * blue));
        }
    }

    /// <summary>雨滴：每列一个下落光点，尾部渐隐。</summary>
    private void RenderRain(Color color, double time, double brightness, bool randomColors)
    {
        Array.Clear(_frame);

        foreach (KeySlot key in KeyMap)
        {
            double phase = Hash(key.Column * 97 + 7);
            double drop = Wrap01(time * 0.45 + phase);
            double keyPos = key.Row / 6.0;
            double distance = Math.Abs(keyPos - drop);
            double level = distance < 0.18 ? 1.0 - distance / 0.18 : 0.0;
            if (level > 0)
            {
                Color tint = randomColors ? RandomHue(key.Column * 97 + 7) : color;
                Write(key.Offset, Scale(tint.R, brightness * level),
                    Scale(tint.G, brightness * level), Scale(tint.B, brightness * level));
            }
        }
    }

    /// <summary>矩阵：每列字符雨，默认绿色，随机颜色按列换色。</summary>
    private void RenderMatrix(double time, double brightness, bool randomColors)
    {
        Array.Clear(_frame);

        foreach (KeySlot key in KeyMap)
        {
            double phase = Hash(key.Column * 31 + 3);
            double head = Wrap01(time * 0.35 + phase) * 1.25 - 0.15;
            double distance = head - key.Row / 6.0;
            if (distance >= 0 && distance < 0.5)
            {
                double level = Math.Pow(1.0 - distance / 0.5, 2);
                Color tint = randomColors
                    ? RandomHue(key.Column * 31 + 3)
                    : Color.FromArgb(255, 40, 255, 90);
                Write(key.Offset, Scale(tint.R, brightness * level),
                    Scale(tint.G, brightness * level), Scale(tint.B, brightness * level));
            }
        }
    }

    /// <summary>涟漪：从 J/K 中心向外扩散的环。</summary>
    private void RenderRipple(Color color, double time, double brightness, bool randomColors)
    {
        Array.Clear(_frame);

        const double centerCol = 8.0;
        const double centerRow = 3.5;

        foreach (KeySlot key in KeyMap)
        {
            double dx = key.Column - centerCol;
            double dy = (key.Row - centerRow) * 1.6;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            double wave = Wrap01(time * 1.2 - distance * 0.12);
            double level = wave < 0.25 ? Math.Sin(wave / 0.25 * Math.PI) : 0.0;
            Color tint = randomColors ? RandomHue(key.Offset * 13 + 5) : color;
            Write(key.Offset, Scale(tint.R, brightness * level),
                Scale(tint.G, brightness * level), Scale(tint.B, brightness * level));
        }
    }

    /// <summary>
    /// 流沙：按 (列 + 行) 的相位差形成斜向流带，速度约 1.6 rad/s。
    /// 亮度用幂次压成窄亮带，暗部接近 0、亮部接近 1，并叠加轻微颗粒抖动。
    /// </summary>
    private void RenderQuicksand(Color color, double time, double brightness, bool randomColors)
    {
        Array.Clear(_frame);

        const double angularSpeed = 1.6;
        const double rowWeight = 1.35;
        const double diagonalSpacing = 0.62;

        foreach (KeySlot key in KeyMap)
        {
            double diagonal = key.Column + key.Row * rowWeight;
            double phase = time * angularSpeed - diagonal * diagonalSpacing;
            double band = 0.5 + 0.5 * Math.Sin(phase);

            // 幂次让暗区更暗、亮带更窄，形成明显的沙流对比。
            double level = Math.Pow(band, 2.6);

            // 细颗粒：每键独立的微小亮度差，避免整条带过于平滑。
            double grain = 0.82 + 0.18 * Math.Sin(time * 5.4 + key.Offset * 1.7);
            level = Math.Clamp(level * grain, 0.0, 1.0);

            Color tint = randomColors ? RandomHue((key.Column + key.Row) * 41 + 7) : color;
            Write(key.Offset, Scale(tint.R, brightness * level),
                Scale(tint.G, brightness * level), Scale(tint.B, brightness * level));
        }
    }

    /// <summary>电流：随机高速脉冲沿行传播。</summary>
    private void RenderCurrent(Color color, double time, double brightness, bool randomColors)
    {
        Array.Clear(_frame);

        foreach (KeySlot key in KeyMap)
        {
            double phase = Hash(key.Offset) * Math.PI * 2.0;
            double pulse = 0.5 + 0.5 * Math.Sin(time * 7.5 + phase + key.Row * 0.9);
            double level = Math.Pow(pulse, 6);
            Color tint = randomColors ? RandomHue(key.Offset * 19 + 23) : color;
            Write(key.Offset, Scale(tint.R, brightness * level),
                Scale(tint.G, brightness * level), Scale(tint.B, brightness * level));
        }
    }

    /// <summary>色轮：以键盘中心为极点，角度决定色相并缓慢旋转。</summary>
    private void RenderWheel(double time, double brightness)
    {
        Array.Clear(_frame);

        const double centerCol = 8.0;
        const double centerRow = 3.0;

        foreach (KeySlot key in KeyMap)
        {
            double dx = key.Column - centerCol;
            double dy = (key.Row - centerRow) * 1.4;
            double angle = Math.Atan2(dy, dx) / (Math.PI * 2.0);
            double hue = Wrap01(angle + time * 0.18);
            double radius = Math.Sqrt(dx * dx + dy * dy) / 14.0;
            double level = 0.55 + 0.45 * Math.Pow(1.0 - Math.Clamp(radius, 0, 1), 1.5);
            Color color = HsvToRgb(hue, 1.0, 1.0);
            Write(key.Offset, Scale(color.R, brightness * level),
                Scale(color.G, brightness * level), Scale(color.B, brightness * level));
        }
    }

    /// <summary>闪电：随机列落雷，主通道亮、相邻列弱，随时间快速衰减。</summary>
    private void RenderLightning(Color color, double time, double brightness, bool randomColors)
    {
        Array.Clear(_frame);

        double cycle = time * 0.8;
        int boltIndex = (int)Math.Floor(cycle);
        double phase = Wrap01(cycle);
        double boltColumn = Hash(boltIndex * 37 + 11) * 20.0;
        double falloff = Math.Exp(-phase * 5.5);
        Color tint = randomColors ? RandomHue(boltIndex * 53 + 3) : color;

        foreach (KeySlot key in KeyMap)
        {
            double distance = Math.Abs(key.Column - boltColumn);
            double level = distance < 1.8
                ? falloff * (1.0 - distance / 1.8)
                : 0.0;
            double flicker = level > 0 ? 0.75 + 0.25 * Math.Sin(time * 46 + key.Offset) : 0;
            level = Math.Clamp(level * flicker, 0, 1);
            Write(key.Offset, Scale(tint.R, brightness * level),
                Scale(tint.G, brightness * level), Scale(tint.B, brightness * level));
        }
    }

    /// <summary>双向电流：从中心向左右两侧传播的窄脉冲带。</summary>
    private void RenderTouch(Color color, double time, double brightness, bool randomColors)
    {
        Array.Clear(_frame);

        const double centerCol = 8.0;
        double phase = Wrap01(time * 0.9);
        double radius = phase * 12.0;

        foreach (KeySlot key in KeyMap)
        {
            double distance = Math.Abs(key.Column - centerCol);
            double delta = Math.Abs(distance - radius);
            double level = delta < 1.3 ? 1.0 - delta / 1.3 : 0.0;
            if (level > 0)
            {
                Color tint = randomColors ? RandomHue(key.Column * 29 + 5) : color;
                Write(key.Offset, Scale(tint.R, brightness * level),
                    Scale(tint.G, brightness * level), Scale(tint.B, brightness * level));
            }
        }
    }

    private static double Wrap01(double value)
    {
        double wrapped = value % 1.0;
        return wrapped < 0 ? wrapped + 1.0 : wrapped;
    }

    /// <summary>吞食：一条高亮光带横向扫过，扫过的键先亮后暗。</summary>
    private void RenderDevour(Color color, double time, double brightness, bool randomColors)
    {
        Array.Clear(_frame);
        double sweep = Wrap01(time * 0.12) * 20.0;
        foreach (KeySlot key in KeyMap)
        {
            double delta = key.Column - sweep;
            if (delta < -10)
            {
                delta += 20;
            }
            else if (delta > 10)
            {
                delta -= 20;
            }

            double band = Math.Exp(-(delta * delta) / 5.0);
            double level = 0.06 + 0.94 * band;
            Color tint = randomColors
                ? RandomHue(key.Column * 37 + key.Row * 11)
                : color;
            Write(key.Offset, Scale(tint.R, brightness * level),
                Scale(tint.G, brightness * level), Scale(tint.B, brightness * level));
        }

        Color auxColor = randomColors ? RandomHue(733) : color;
        foreach (int aux in AuxOffsets)
        {
            Write(aux, Scale(auxColor.R, brightness), Scale(auxColor.G, brightness), Scale(auxColor.B, brightness));
        }
    }

    /// <summary>闪烁：整体明暗脉冲。</summary>
    private void RenderFlash(Color color, double time, double brightness)
    {
        Array.Clear(_frame);
        double pulse = Math.Pow((Math.Sin(time * 3.2) + 1.0) * 0.5, 2.0);
        double level = 0.12 + 0.88 * pulse;
        foreach (KeySlot key in KeyMap)
        {
            Write(key.Offset, Scale(color.R, brightness * level),
                Scale(color.G, brightness * level), Scale(color.B, brightness * level));
        }

        foreach (int aux in AuxOffsets)
        {
            Write(aux, Scale(color.R, brightness * level),
                Scale(color.G, brightness * level), Scale(color.B, brightness * level));
        }
    }

    /// <summary>混色：不同色相的波浪叠加。</summary>
    private void RenderMix(Color color, double time, double brightness, bool randomColors)
    {
        Array.Clear(_frame);
        foreach (KeySlot key in KeyMap)
        {
            double hue = Wrap01(time * 0.07 + key.Column * 0.045 + key.Row * 0.03 +
                                (randomColors ? Hash(key.Offset * 13 + 7) * 0.35 : 0));
            double wave = (Math.Sin(time * 2.2 - key.Column * 0.55 + key.Row * 0.4) + 1.0) * 0.5;
            double level = 0.18 + 0.82 * wave;
            Color tint = HsvToRgb(hue, 0.9, 1.0);
            Write(key.Offset, Scale(tint.R, brightness * level),
                Scale(tint.G, brightness * level), Scale(tint.B, brightness * level));
        }

        Color auxColor = HsvToRgb(Wrap01(time * 0.07 + 0.2), 0.9, 1.0);
        foreach (int aux in AuxOffsets)
        {
            Write(aux, Scale(auxColor.R, brightness), Scale(auxColor.G, brightness), Scale(auxColor.B, brightness));
        }
    }

    /// <summary>思维：从键盘中心持续扩散的同心波纹。</summary>
    private void RenderThinking(Color color, double time, double brightness, bool randomColors)
    {
        Array.Clear(_frame);
        const double centerRow = 3.5;
        const double centerColumn = 9.5;
        foreach (KeySlot key in KeyMap)
        {
            double dr = key.Row - centerRow;
            double dc = key.Column - centerColumn;
            double distance = Math.Sqrt(dr * dr + dc * dc);
            double wave = Math.Sin(distance * 1.6 - time * 2.4);
            double level = 0.08 + 0.92 * Math.Pow(Math.Max(0, wave), 2.0);
            double hue = Wrap01(0.55 + distance * 0.03 + time * 0.03);
            Color tint = randomColors
                ? RandomHue(key.Column * 29 + key.Row * 17)
                : HsvToRgb(hue, 0.75, 1.0);
            Write(key.Offset, Scale(tint.R, brightness * level),
                Scale(tint.G, brightness * level), Scale(tint.B, brightness * level));
        }

        Color auxColor = randomColors ? RandomHue(991) : color;
        foreach (int aux in AuxOffsets)
        {
            Write(aux, Scale(auxColor.R, brightness), Scale(auxColor.G, brightness), Scale(auxColor.B, brightness));
        }
    }

    /// <summary>多彩波浪：多条不同色相的波浪横向扫过。</summary>
    private void RenderColorfulWave(double time, double brightness)
    {
        Array.Clear(_frame);
        foreach (KeySlot key in KeyMap)
        {
            double hue = Wrap01(time * 0.06 + key.Column * 0.05 + key.Row * 0.03);
            double wave = (Math.Sin(time * 3.0 - key.Column * 0.6 + key.Row * 0.5) + 1.0) * 0.5;
            double level = 0.15 + 0.85 * wave * wave;
            Color tint = HsvToRgb(hue, 1.0, 1.0);
            Write(key.Offset, Scale(tint.R, brightness * level),
                Scale(tint.G, brightness * level), Scale(tint.B, brightness * level));
        }

        foreach (int aux in AuxOffsets)
        {
            Color tint = HsvToRgb(Wrap01(time * 0.06 + 0.33), 1.0, 1.0);
            Write(aux, Scale(tint.R, brightness), Scale(tint.G, brightness), Scale(tint.B, brightness));
        }
    }

    private readonly float[] _musicPeaks = new float[12];

    /// <summary>
    /// 音乐律动：12 段频谱以键盘中心为对称轴，低频在中心、高频向两侧展开。
    /// 每段从底排向上长成频谱柱，柱顶保留浅色峰值帽；颜色按频段做渐变。
    /// </summary>
    private void RenderMusic(Color color, double time, double brightness, bool randomColors)
    {
        Array.Clear(_frame);
        const int bandCount = 12;
        double level = Math.Clamp(AudioLevel, 0.0, 1.0);
        double baseHue = HueOf(color);

        for (int band = 0; band < bandCount; band++)
        {
            _musicPeaks[band] = Math.Max(AudioSpectrum[band], _musicPeaks[band] - 0.012f);
        }

        foreach (KeySlot key in KeyMap)
        {
            VisualKey visual = KeyboardLayout.Get(key.Name);
            double centerX = (visual.X + visual.W * 0.5) / KeyboardLayout.TotalWidth;
            double centerY = (visual.Y + visual.H * 0.5) / KeyboardLayout.TotalHeight;
            double distance = Math.Abs(centerX - 0.5) * 2.0;
            double bandPos = distance * (bandCount - 1);
            int bandLow = Math.Clamp((int)Math.Floor(bandPos), 0, bandCount - 1);
            int bandHigh = Math.Min(bandCount - 1, bandLow + 1);
            double bandMix = bandPos - bandLow;
            double bandLevel = AudioSpectrum[bandLow] * (1.0 - bandMix) +
                               AudioSpectrum[bandHigh] * bandMix;
            double peakLevel = Math.Max(_musicPeaks[bandLow], _musicPeaks[bandHigh]);

            // 频谱柱从底排向上长：distanceFromBottom 0=底排，1=顶排。
            double distanceFromBottom = 1.0 - centerY;
            double bar = Math.Clamp(bandLevel, 0.0, 1.0);
            double lit = Math.Clamp((bar - distanceFromBottom) * 8.0, 0.0, 1.0);
            double keyLevel = 0.018 + lit * 0.92;

            // 峰值帽：当前柱还没达到历史峰值时，在柱顶上方留一小段浅色标记。
            bool cap = peakLevel > bar + 0.04 &&
                       distanceFromBottom <= peakLevel &&
                       distanceFromBottom > bar;
            double hue = Wrap01(baseHue + bandLow / (double)(bandCount - 1) * 0.34 +
                                time * 0.012 +
                                (randomColors ? Hash(key.Offset * 17 + 3) * 0.4 : 0));
            Color tint = cap
                ? HsvToRgb(hue, 0.28, 1.0)
                : randomColors
                    ? RandomHue(key.Offset * 19 + 5)
                    : HsvToRgb(hue, 0.88, 1.0);
            double outputLevel = cap ? Math.Max(keyLevel, 0.42) : keyLevel;
            Write(key.Offset, Scale(tint.R, brightness * outputLevel),
                Scale(tint.G, brightness * outputLevel), Scale(tint.B, brightness * outputLevel));
        }

        Color auxColor = HsvToRgb(Wrap01(baseHue + 0.15 + time * 0.01), 0.88, 1.0);
        double auxLevel = 0.12 + level * 0.88;
        foreach (int aux in AuxOffsets)
        {
            Write(aux, Scale(auxColor.R, brightness * auxLevel),
                Scale(auxColor.G, brightness * auxLevel), Scale(auxColor.B, brightness * auxLevel));
        }
    }

    private static double HueOf(Color color)
    {
        double r = color.R / 255.0;
        double g = color.G / 255.0;
        double b = color.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;
        if (delta <= 0.0001)
        {
            return 0.75;
        }

        double hue;
        if (max == r)
        {
            hue = ((g - b) / delta) % 6.0;
        }
        else if (max == g)
        {
            hue = (b - r) / delta + 2.0;
        }
        else
        {
            hue = (r - g) / delta + 4.0;
        }

        return Wrap01(hue / 6.0);
    }

    private static Color RandomHue(int seed) => HsvToRgb(Hash(seed), 1.0, 1.0);

    private static double Hash(int value)
    {
        unchecked
        {
            uint x = (uint)value;
            x ^= x >> 16;
            x *= 0x7FEB352D;
            x ^= x >> 15;
            x *= 0x846CA68B;
            x ^= x >> 16;
            return (x & 0xFFFF) / 65535.0;
        }
    }

    public void RenderOff()
    {
        Array.Clear(_frame);
        foreach (KeySlot key in KeyMap)
        {
            Write(key.Offset, 0, 0, 0);
        }

        Submit(_frame);
    }

    private void Write(int offset, byte r, byte g, byte b)
    {
        if (offset < 0 || offset + 2 >= FrameSize)
        {
            return;
        }

        _frame[offset] = r;
        _frame[offset + 1] = g;
        _frame[offset + 2] = b;
    }

    private static byte Scale(byte value, double factor) =>
        (byte)Math.Clamp(value * factor, 0, 255);

    private static Color HsvToRgb(double h, double s, double v)
    {
        double c = v * s;
        double x = c * (1 - Math.Abs((h * 6) % 2 - 1));
        double m = v - c;
        (double r, double g, double b) = h switch
        {
            < 1.0 / 6 => (c, x, 0.0),
            < 2.0 / 6 => (x, c, 0.0),
            < 3.0 / 6 => (0.0, c, x),
            < 4.0 / 6 => (0.0, x, c),
            < 5.0 / 6 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };

        return Color.FromArgb(255,
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255));
    }

    /// <summary>
    /// 登录前推流交接：只释放句柄，不提交黑帧，让键盘保留最后一帧直到主程序接管。
    /// 必须在主程序准备打开 HID 之前调用。
    /// </summary>
    public void Detach()
    {
        lock (_gate)
        {
            try
            {
                _stream?.Dispose();
            }
            catch
            {
            }

            _stream = null;
            IsConnected = false;
            HardwareEngineActive = false;
        }
    }

    /// <summary>
    /// 页面关闭或程序退出时调用：先熄灭自绘帧，再释放 HID 句柄并恢复官方服务。
    /// 如果官方服务无法恢复，键盘保持熄灯，而不是停留在最后一帧。
    /// </summary>
    public void RestoreOriginalLighting()
    {
        try
        {
            // 固件引擎下退出程序不要提交黑色帧：MCU 保持当前灯效，
            // 由官方服务接管后不会出现“退出前闪一下全灭”。
            if (!HardwareEngineActive)
            {
                RenderOff();
            }
        }
        catch
        {
        }

        lock (_gate)
        {
            try
            {
                _stream?.Dispose();
            }
            catch
            {
            }

            _stream = null;
            IsConnected = false;
        }

        ResumeOfficialService();
    }

    public void Dispose()
    {
        RestoreOriginalLighting();
    }
}

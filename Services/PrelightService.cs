using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Windows.UI;

namespace MechControl.Services;

/// <summary>登录前点亮键盘用的机器级配置，放 ProgramData 供 SYSTEM 任务读取。</summary>
public sealed class PrelightSettings
{
    public bool Ceremony { get; set; } = true;
    public string Engine { get; set; } = "streamer";
    public string Effect { get; set; } = "rainbow";
    public string Color { get; set; } = "#00E5D0";
    public int Brightness { get; set; } = 100;
    public double Speed { get; set; } = 1.0;
    public bool Reverse { get; set; }
    public bool RandomColors { get; set; }
    public int Fps { get; set; } = 30;
    public int HardwareEffect { get; set; } = 5;
    public Dictionary<string, string> CustomKeyColors { get; set; } = new();
}

/// <summary>
/// 开机 SYSTEM 任务入口：登录前先播一次中心扩散迎宾，随后继续渲染用户效果，
/// 直到主程序写好交接标记再退出。这样登录到接管之间不会出现固件效果空档。
/// </summary>
public static class PrelightService
{
    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MechControl");

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan BridgeTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan AppSeenTimeout = TimeSpan.FromSeconds(30);
    private const double CeremonySeconds = 4.0;

    public static string FilePath { get; } = Path.Combine(DirectoryPath, "prelight.json");

    private static string TakeoverPath => Path.Combine(DirectoryPath, "takeover.flag");

    private static string LogPath => Path.Combine(DirectoryPath, "prelight.log");

    public static PrelightSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                PrelightSettings? settings =
                    JsonSerializer.Deserialize<PrelightSettings>(File.ReadAllText(FilePath));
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

        return new PrelightSettings();
    }

    /// <summary>把用户灯效设置镜像到机器级配置。调用方需要管理员权限。</summary>
    public static void Mirror(LightingSettings lighting)
    {
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            var settings = new PrelightSettings
            {
                Ceremony = lighting.CeremonyEnabled,
                Engine = lighting.Engine,
                Effect = lighting.Effect,
                Color = lighting.Color,
                Brightness = lighting.Brightness,
                Speed = lighting.Speed,
                Reverse = lighting.Reverse,
                RandomColors = lighting.RandomColors,
                Fps = lighting.Fps,
                HardwareEffect = lighting.HardwareEffect,
                CustomKeyColors = new Dictionary<string, string>(lighting.CustomKeyColors),
            };
            Normalize(settings);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
        }
    }

    /// <summary>主程序即将接管 HID 时调用；prelight 看到标记后停止推流并释放句柄。</summary>
    public static void SignalTakeover()
    {
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            File.WriteAllText(TakeoverPath, DateTime.Now.ToString("O"));
        }
        catch
        {
        }
    }

    private static void Normalize(PrelightSettings settings)
    {
        settings.Brightness = Math.Clamp(settings.Brightness, 5, 100);
        settings.Speed = Math.Clamp(settings.Speed, 0.5, 2.0);
        settings.Fps = Math.Clamp(settings.Fps, 15, 60);
        settings.Engine = settings.Engine is "hardware" ? "hardware" : "streamer";
        if (string.IsNullOrWhiteSpace(settings.Effect))
        {
            settings.Effect = "rainbow";
        }

        if (LightsService.HardwareEffects.All(effect => effect.Id != settings.HardwareEffect))
        {
            settings.HardwareEffect = 5;
        }

        if (string.IsNullOrWhiteSpace(settings.Color) ||
            settings.Color.Length != 7 ||
            settings.Color[0] != '#')
        {
            settings.Color = "#00E5D0";
        }

        settings.CustomKeyColors ??= new Dictionary<string, string>();
    }

    /// <summary>开机任务入口。返回 0 表示已点亮或主动跳过。</summary>
    public static int Run()
    {
        try
        {
            ClearStaleTakeover();
            Log("prelight start");
            if (IsMainAppRunning())
            {
                Log("main app already running, skip");
                return 0;
            }

            PrelightSettings settings = Load();
            Color color = ParseColor(settings.Color);

            using var lights = new LightsService();
            var wait = Stopwatch.StartNew();
            while (!lights.TryConnect())
            {
                if (wait.Elapsed > ConnectTimeout)
                {
                    Log("connect timeout: " + lights.LastError);
                    return 3;
                }

                if (TakenOver())
                {
                    Log("takeover before connect, skip");
                    return 0;
                }

                Thread.Sleep(400);
            }

            Log("connected: " + lights.DevicePath);

            if (settings.Ceremony)
            {
                RenderCeremony(lights, color);
            }

            if (settings.Engine == "hardware")
            {
                ApplyFallback(lights, settings, color);
                return 0;
            }

            return BridgeUserEffect(lights, settings, color);
        }
        catch (Exception ex)
        {
            Log("prelight failed: " + ex);
            return 5;
        }
    }

    private static void RenderCeremony(LightsService lights, Color color)
    {
        lights.EnterCustomModePublic();
        var clock = Stopwatch.StartNew();
        int frames = 0;

        while (clock.Elapsed.TotalSeconds < CeremonySeconds)
        {
            if (TakenOver())
            {
                Log("takeover during ceremony");
                return;
            }

            lights.Render("ceremony", color, clock.Elapsed.TotalSeconds, 1.0,
                new LightingEffectOptions(1.0, false, false));
            if (!lights.SubmitCurrent())
            {
                Log("ceremony submit failed: " + lights.LastError);
                return;
            }

            frames++;
            PauseTo(clock, frames, 33);
        }

        Log($"ceremony frames={frames}");
    }

    /// <summary>迎宾结束后继续推流用户效果，直到主程序写好交接标记或超时。</summary>
    private static int BridgeUserEffect(LightsService lights, PrelightSettings settings, Color color)
    {
        string effect = settings.Effect == "music" ? "colorfulwave" : settings.Effect;
        if (effect == "custom")
        {
            lights.SetCustomColors(ParseCustomColors(settings.CustomKeyColors));
        }

        var options = new LightingEffectOptions(settings.Speed, settings.Reverse, settings.RandomColors);
        double brightness = settings.Brightness / 100.0;
        int interval = Math.Max(1, 1000 / settings.Fps);

        lights.EnterCustomModePublic();
        var clock = Stopwatch.StartNew();
        int frames = 0;
        DateTime? appSeenAt = null;
        Log($"bridge effect={effect} fps={settings.Fps}");

        while (true)
        {
            if (TakenOver())
            {
                Log($"takeover, bridge frames={frames}");
                lights.Detach();
                return 0;
            }

            if (clock.Elapsed > BridgeTimeout)
            {
                Log("bridge timeout");
                break;
            }

            if (IsMainAppRunning())
            {
                appSeenAt ??= DateTime.UtcNow;
                if (DateTime.UtcNow - appSeenAt.Value > AppSeenTimeout)
                {
                    Log("main app visible but no takeover signal, fallback");
                    break;
                }
            }

            lights.Render(effect, color, clock.Elapsed.TotalSeconds, brightness, options);
            if (!lights.SubmitCurrent())
            {
                Log("bridge submit failed: " + lights.LastError);
                return 3;
            }

            frames++;
            PauseTo(clock, frames, interval);
        }

        ApplyFallback(lights, settings, color);
        return 0;
    }

    private static void ApplyFallback(LightsService lights, PrelightSettings settings, Color color)
    {
        bool ok = lights.ApplyHardwareEffect(
            settings.HardwareEffect, settings.Brightness, settings.Speed, settings.Reverse, color);
        Log($"fallback effect={settings.HardwareEffect} brightness={settings.Brightness} ok={ok} err={lights.LastError}");

        if (!ok)
        {
            // 固件下发失败时至少留一帧可见光，避免迎宾淡出后全黑。
            lights.Render("static", color, 0, 0.35, new LightingEffectOptions(1, false, false));
            lights.SubmitCurrent();
            Log("static fallback submitted");
        }
    }

    private static void PauseTo(Stopwatch clock, int frames, int interval)
    {
        int delay = frames * interval - (int)clock.ElapsedMilliseconds;
        if (delay > 0)
        {
            Thread.Sleep(delay);
        }
    }

    private static bool TakenOver()
    {
        try
        {
            if (!File.Exists(TakeoverPath))
            {
                return false;
            }

            File.Delete(TakeoverPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ClearStaleTakeover()
    {
        try
        {
            if (File.Exists(TakeoverPath))
            {
                File.Delete(TakeoverPath);
            }
        }
        catch
        {
        }
    }

    private static bool IsMainAppRunning()
    {
        try
        {
            return Process.GetProcessesByName("MechControl")
                .Any(process => process.Id != Environment.ProcessId);
        }
        catch
        {
            return false;
        }
    }

    private static Dictionary<string, Color> ParseCustomColors(Dictionary<string, string> colors)
    {
        var result = new Dictionary<string, Color>();
        foreach ((string key, string value) in colors)
        {
            result[key] = ParseColor(value);
        }

        return result;
    }

    private static Color ParseColor(string value)
    {
        try
        {
            return Color.FromArgb(255,
                Convert.ToByte(value.Substring(1, 2), 16),
                Convert.ToByte(value.Substring(3, 2), 16),
                Convert.ToByte(value.Substring(5, 2), 16));
        }
        catch
        {
            return Color.FromArgb(255, 0, 229, 208);
        }
    }

    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            File.AppendAllText(LogPath, $"{DateTime.Now:O} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }
}

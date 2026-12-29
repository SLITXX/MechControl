using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MechControl.Services;

/// <summary>命令行执行结果。Json 始终是单行 JSON，可直接经命名管道返回。</summary>
public sealed class CliResult
{
    public int ExitCode { get; init; }

    /// <summary>单行 JSON 响应（--help 时也把帮助文本放进 data.help）。</summary>
    public string Json { get; init; } = string.Empty;

    /// <summary>控制台帮助文本，仅 --help 使用。</summary>
    public string Text { get; init; } = string.Empty;

    public bool IsHelp { get; init; }

    public string Output => IsHelp && !string.IsNullOrEmpty(Text) ? Text : Json;
}

/// <summary>
/// 命令行入口。只依赖 EcService / WindowsPower / GpuModeService，
/// 不创建窗口，也不直接操作 EC 驱动。
///
/// 用法（一次只执行一个命令）：
///   --status
///   --mode office|balance|turbo|custom
///   --fan-boost on|off
///   --battery-limit 100|80|60
///   --power-mode perf|balanced
///   --gpu-mode hybrid|discrete|integrated --yes
///   --help
///
/// 运行中的实例会启动 CliPipeServer；新的 MechControl.exe 进程会优先把命令
/// 转发给该管道，只有管道不存在时才自己打开 EC 执行。
/// </summary>
public static class CliCommandService
{
    public const int ExitSuccess = 0;
    public const int ExitUsage = 2;
    public const int ExitEcUnavailable = 3;
    public const int ExitWriteFailed = 4;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly string HelpText = string.Join("\n", new[]
    {
        "MechControl CLI",
        "",
        "用法：",
        "  MechControl.exe --status",
        "  MechControl.exe --mode office|balance|turbo|custom",
        "  MechControl.exe --fan-boost on|off",
        "  MechControl.exe --battery-limit 100|80|60",
        "  MechControl.exe --power-mode perf|balanced",
        "  MechControl.exe --gpu-mode hybrid|discrete|integrated --yes",
        "  MechControl.exe --help",
        "",
        "说明：",
        "  - 一次调用只能指定一个命令；--yes 仅用于 --gpu-mode 的二次确认。",
        "  - 运行中的 MechControl 会通过 \\\\.\\pipe\\MechControl 执行命令。",
        "  - 未运行时由当前进程直接打开 EC；读写 EC 与 NVRAM 需要管理员权限。",
        "  - 无控制台输出时，结果追加写入 %LOCALAPPDATA%\\MechControl\\cli.log。",
        "",
        "退出码：",
        "  0  成功",
        "  2  参数错误",
        "  3  EC 未连接",
        "  4  写入或执行失败",
    });

    /// <summary>
    /// App.OnLaunched 的最早入口。只有命令行参数里出现 CLI 选项时才返回 true。
    /// 返回 true 时调用方应立刻 Environment.Exit(exitCode)，不要创建窗口。
    /// </summary>
    public static bool TryHandle(string[] args, out int exitCode)
    {
        exitCode = ExitSuccess;

        if (!LooksLikeCliInvocation(args))
        {
            return false;
        }

        string[] normalized = NormalizeArgs(args);

        // 帮助信息不访问硬件，也不需要占用运行中实例的管道。
        if (IsHelpInvocation(normalized))
        {
            using var helpEc = new EcService();
            CliResult help = Execute(normalized, helpEc);
            WriteOutput(help.Output);
            exitCode = help.ExitCode;
            return true;
        }

        // 开机任务：不进入管道，也不要求已有实例；自己判断是否已有主程序在跑。
        foreach (string arg in normalized)
        {
            if (arg.Equals("--prelogin", StringComparison.OrdinalIgnoreCase))
            {
                exitCode = PrelightService.Run();
                return true;
            }
        }

        // 没有第二个同名进程时管道必然不存在，直接执行，避免 Connect 白等超时。
        int? forwardedExitCode = null;
        string? response = IsAnotherInstanceRunning()
            ? TryForwardToPipe(normalized, out forwardedExitCode)
            : null;
        if (response is not null)
        {
            WriteOutput(response);
            exitCode = forwardedExitCode ?? ExitWriteFailed;
            return true;
        }

        using var ec = new EcService();
        CliResult result = Execute(normalized, ec);
        WriteOutput(result.Output);
        exitCode = result.ExitCode;
        return true;
    }

    /// <summary>
    /// 执行一条已解析或未解析的命令。管道服务器、直接调用、帮助都走这里。
    /// 该方法不创建窗口；所有硬件写入都复用现有服务。
    /// </summary>
    public static CliResult Execute(
        string[] args, EcService ec, Func<SensorSnapshot?>? sensorProvider = null)
    {
        ArgumentNullException.ThrowIfNull(ec);

        if (!TryParse(args, out ParsedCommand command, out string parseError))
        {
            return Build("parse", ExitUsage, parseError);
        }

        if (command.Action == CliAction.Help)
        {
            CliResult help = Build("help", ExitSuccess, "MechControl CLI 帮助",
                new { Help = HelpText });
            return new CliResult
            {
                ExitCode = ExitSuccess,
                Json = help.Json,
                Text = HelpText,
                IsHelp = true,
            };
        }

        try
        {
            return command.Action switch
            {
                CliAction.Status => HandleStatus(ec, sensorProvider),
                CliAction.SetMode => HandleMode(ec, command.Value),
                CliAction.SetFanBoost => HandleFanBoost(ec, command.Value),
                CliAction.SetBatteryLimit => HandleBatteryLimit(ec, command.Value),
                CliAction.SetPowerMode => HandlePowerMode(command.Value),
                CliAction.SetGpuMode => HandleGpuMode(command.Value, command.Yes),
                _ => Build("parse", ExitUsage, "缺少命令"),
            };
        }
        catch (Exception ex)
        {
            return Build(command.CommandName, ExitWriteFailed, $"执行失败：{ex.Message}");
        }
    }

    /// <summary>供管道服务器在请求格式错误时返回单行 JSON。</summary>
    public static string BuildErrorJson(string message, int exitCode = ExitUsage, string command = "pipe") =>
        Build(command, exitCode, message).Json;

    /// <summary>去掉 Environment.GetCommandLineArgs() 第一个可执行文件路径。</summary>
    public static string[] NormalizeArgs(string[] args)
    {
        if (args is null || args.Length == 0)
        {
            return Array.Empty<string>();
        }

        int start = 0;
        string first = args[0];
        if (!first.StartsWith("-", StringComparison.Ordinal) &&
            (first.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
             first.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
             first.Contains('\\') ||
             first.Contains('/')))
        {
            start = 1;
        }

        if (start >= args.Length)
        {
            return Array.Empty<string>();
        }

        string[] normalized = new string[args.Length - start];
        Array.Copy(args, start, normalized, 0, normalized.Length);
        return normalized;
    }

    /// <summary>按空格拆分原始管道命令行，支持双引号包裹的单个参数。</summary>
    public static string[] SplitCommandLine(string line)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;

        foreach (char ch in line)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
        {
            result.Add(current.ToString());
        }

        return result.ToArray();
    }

    // ── 命令实现 ──

    private static CliResult HandleStatus(
        EcService ec, Func<SensorSnapshot?>? sensorProvider)
    {
        CliResult? failure = EnsureEc(ec, "status");
        if (failure is not null)
        {
            return failure;
        }

        int? mode = ec.ReadPerformanceMode();
        int? rawModeIndex = ec.ReadModeIndex();

        // 普通模式切换会写 CUSTOM_MODE=0x40，进入自定义写 0x41。
        bool? customMode = null;
        if (ec.TryRead(EcService.AddrCustomMode, out byte customValue, out _))
        {
            customMode = customValue == 0x41;
        }

        int? fanCpu = ec.ReadFanRpm(second: false);
        int? fanGpu = ec.ReadFanRpm(second: true);

        bool? fanBoost = null;
        if (ec.TryRead(EcService.AddrFanBoostClamp, out byte clamp, out _))
        {
            fanBoost = (clamp & 0x40) != 0;
        }

        int? batteryLimit = ReadBatteryLimit(ec);
        int? batteryPercent = ReadBatteryPercent();
        bool? plugged = ec.IsPluggedIn();
        plugged ??= ReadAcLineStatus();

        // 诊断字段：档位原始字节和平台门控，用来确认限充是否真的打开。
        byte? protMode = ec.TryRead(EcService.AddrBatteryProtMode, out byte prot, out _) ? prot : null;
        byte? platformRealId = ec.TryRead(EcService.AddrPlatformRealId, out byte platform, out _) ? platform : null;
        byte? chargeCtrl = ec.TryRead(EcService.AddrBatteryLimitUp, out byte ctrl, out _) ? ctrl : null;
        byte? gateStatus = ec.TryRead(EcService.AddrBatteryGateStatus, out byte gate, out _) ? gate : null;

        // 运行中实例传入已有 SensorService 的读取委托，避免在同一进程里再开一套
        // LibreHardwareMonitor；独立 CLI 进程没有提供者时才临时创建。
        SensorSnapshot? snapshot = null;
        try
        {
            if (sensorProvider is not null)
            {
                snapshot = sensorProvider();
            }
            else
            {
                using var sensors = new SensorService();
                snapshot = sensors.Read();
            }
        }
        catch
        {
            // 传感器不可用时保留 null，不影响 EC 状态读取。
        }

        float? cpuTemp = snapshot?.CpuTemp;
        float? gpuTemp = snapshot?.GpuTemp;

        string? gpuMode = null;
        string? gpuModeError = null;
        try
        {
            var gpuService = new GpuModeService();
            if (gpuService.Refresh(out string gpuError))
            {
                gpuMode = ToCliName(gpuService.Mode);
            }
            else
            {
                gpuModeError = gpuError;
            }
        }
        catch (Exception ex)
        {
            gpuModeError = ex.Message;
        }

        var data = new
        {
            Mode = customMode == true
                ? "custom"
                : mode switch
                {
                    0 => "office",
                    1 => "balance",
                    2 => "turbo",
                    _ => null,
                },
            ModeIndex = rawModeIndex,
            CustomMode = customMode,
            FanRpm = new
            {
                Cpu = fanCpu,
                Gpu = fanGpu,
            },
            FanBoost = fanBoost,
            Temperatures = new
            {
                Cpu = RoundTemperature(cpuTemp),
                Gpu = RoundTemperature(gpuTemp),
            },
            Battery = new
            {
                Percent = batteryPercent,
                Limit = batteryLimit,
                Plugged = plugged,
                ProtMode = protMode,
                PlatformRealId = platformRealId,
                ChargeCtrl = chargeCtrl,
                GateStatus = gateStatus,
                SettingsLimit = AppSettings.BatteryLimit,
            },
            GpuMode = gpuMode,
            GpuModeError = gpuModeError,
            PowerMode = WindowsPower.IsHighPerformance ? "perf" : "balanced",
        };

        return Build("status", ExitSuccess, null, data);
    }

    private static CliResult HandleMode(EcService ec, string modeName)
    {
        CliResult? failure = EnsureEc(ec, "mode");
        if (failure is not null)
        {
            return failure;
        }

        if (modeName == "custom")
        {
            bool entered = ec.ApplyCustomMode(out string customLog);
            if (!entered)
            {
                return Build("mode", ExitWriteFailed, customLog,
                    new { Mode = modeName, ModeIndex = 3, CustomMode = true });
            }

            return Build("mode", ExitSuccess, customLog,
                new { Mode = modeName, ModeIndex = 3, CustomMode = true });
        }

        int mode = modeName switch
        {
            "office" => 0,
            "turbo" => 2,
            _ => 1,
        };

        bool ok = ec.ApplyPerformanceMode(mode, out string log);
        if (!ok)
        {
            return Build("mode", ExitWriteFailed, log,
                new { Mode = modeName, ModeIndex = mode, CustomMode = false });
        }

        return Build("mode", ExitSuccess, log,
            new { Mode = modeName, ModeIndex = mode, CustomMode = false });
    }

    private static CliResult HandleFanBoost(EcService ec, string value)
    {
        CliResult? failure = EnsureEc(ec, "fan-boost");
        if (failure is not null)
        {
            return failure;
        }

        bool target = value == "on";
        bool ok = ec.SetFanBoost(target, out string log);
        return ok
            ? Build("fan-boost", ExitSuccess, log, new { FanBoost = target })
            : Build("fan-boost", ExitWriteFailed, log, new { FanBoost = target });
    }

    private static CliResult HandleBatteryLimit(EcService ec, string value)
    {
        CliResult? failure = EnsureEc(ec, "battery-limit");
        if (failure is not null)
        {
            return failure;
        }

        int limit = value switch
        {
            "80" => 80,
            "60" => 60,
            _ => 100,
        };

        bool ok = ec.SetChargeLimit(limit, out string log);
        if (ok)
        {
            // 独立 CLI 进程没有主窗口的事件订阅，这里直接持久化机器级设置。
            try
            {
                AppSettings.BatteryLimit = limit;
            }
            catch
            {
            }
        }

        return ok
            ? Build("battery-limit", ExitSuccess, log, new { BatteryLimit = limit })
            : Build("battery-limit", ExitWriteFailed, log, new { BatteryLimit = limit });
    }

    private static CliResult HandlePowerMode(string value)
    {
        bool performance = value == "perf";
        bool ok = WindowsPower.SetHighPerformance(performance, out string log);
        string normalized = performance ? "perf" : "balanced";

        return ok
            ? Build("power-mode", ExitSuccess, log, new { PowerMode = normalized })
            : Build("power-mode", ExitWriteFailed, log, new { PowerMode = normalized });
    }

    private static CliResult HandleGpuMode(string value, bool confirmed)
    {
        GpuMode target = value switch
        {
            "discrete" => GpuMode.Discrete,
            "integrated" => GpuMode.Integrated,
            _ => GpuMode.Hybrid,
        };

        if (!confirmed)
        {
            return Build("gpu-mode", ExitUsage,
                "写入 NVRAM 需要二次确认：请追加 --yes",
                new { GpuMode = value, RequiresConfirmation = true });
        }

        var service = new GpuModeService();
        if (!service.Refresh(out string refreshError))
        {
            return Build("gpu-mode", ExitWriteFailed,
                $"读取固件变量失败：{refreshError}", new { GpuMode = value });
        }

        if (service.Mode == target)
        {
            return Build("gpu-mode", ExitSuccess,
                $"{GpuModeService.ToDisplayName(target)}已经是当前固件设置",
                new { GpuMode = value, RequiresReboot = false });
        }

        bool ok = service.SetMode(target, out string log);
        return ok
            ? Build("gpu-mode", ExitSuccess, log,
                new { GpuMode = value, RequiresReboot = true })
            : Build("gpu-mode", ExitWriteFailed, log,
                new { GpuMode = value, RequiresReboot = true });
    }

    private static CliResult? EnsureEc(EcService ec, string command)
    {
        if (ec.IsOpen)
        {
            return null;
        }

        if (ec.TryOpen(out int error))
        {
            return null;
        }

        return Build(command, ExitEcUnavailable,
            $"EC 未连接（Win32={error}，请以管理员身份运行）");
    }

    private static int? ReadBatteryLimit(EcService ec)
    {
        // 与电源页保持一致：保护模式 bit5:4 决定 100 / 80 / 60，读不到再退回上限寄存器。
        if (ec.TryRead(EcService.AddrBatteryProtMode, out byte prot, out _))
        {
            return EcService.ChargeLimitFromProtMode(prot);
        }

        if (ec.TryRead(EcService.AddrBatteryLimitUp, out byte limit, out _))
        {
            return limit;
        }

        return null;
    }

    private static string? ToCliName(GpuMode? mode) => mode switch
    {
        GpuMode.Hybrid => "hybrid",
        GpuMode.Discrete => "discrete",
        GpuMode.Integrated => "integrated",
        _ => null,
    };

    private static double? RoundTemperature(float? value) =>
        value.HasValue ? Math.Round(value.Value, 1) : null;

    // ── 参数解析 ──

    private enum CliAction
    {
        None,
        Help,
        Status,
        SetMode,
        SetFanBoost,
        SetBatteryLimit,
        SetPowerMode,
        SetGpuMode,
    }

    private sealed class ParsedCommand
    {
        public CliAction Action { get; set; }

        public string Value { get; set; } = string.Empty;

        public bool Yes { get; set; }

        public string CommandName => Action switch
        {
            CliAction.Help => "help",
            CliAction.Status => "status",
            CliAction.SetMode => "mode",
            CliAction.SetFanBoost => "fan-boost",
            CliAction.SetBatteryLimit => "battery-limit",
            CliAction.SetPowerMode => "power-mode",
            CliAction.SetGpuMode => "gpu-mode",
            _ => "parse",
        };
    }

    private static bool TryParse(string[] rawArgs, out ParsedCommand parsed, out string error)
    {
        parsed = new ParsedCommand();
        error = string.Empty;

        string[] args = NormalizeArgs(rawArgs);
        if (args.Length == 0)
        {
            error = "缺少命令参数，使用 --help 查看用法";
            return false;
        }

        if (IsHelpInvocation(args))
        {
            parsed.Action = CliAction.Help;
            return true;
        }

        CliAction action = CliAction.None;
        string value = string.Empty;
        bool yes = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i].ToLowerInvariant();

            switch (arg)
            {
                case "--yes":
                    yes = true;
                    break;

                case "--status":
                    if (!TrySetAction(ref action, CliAction.Status, out error))
                    {
                        return false;
                    }

                    break;

                case "--mode":
                    if (!TrySetAction(ref action, CliAction.SetMode, out error) ||
                        !TryReadValue(args, ref i, out string modeValue, out error))
                    {
                        return false;
                    }

                    if (modeValue != "office" && modeValue != "balance" &&
                        modeValue != "turbo" && modeValue != "custom")
                    {
                        error = "--mode 取值必须是 office / balance / turbo / custom";
                        return false;
                    }

                    value = modeValue;
                    break;

                case "--fan-boost":
                    if (!TrySetAction(ref action, CliAction.SetFanBoost, out error) ||
                        !TryReadValue(args, ref i, out string boostValue, out error))
                    {
                        return false;
                    }

                    if (boostValue != "on" && boostValue != "off")
                    {
                        error = "--fan-boost 取值必须是 on / off";
                        return false;
                    }

                    value = boostValue;
                    break;

                case "--battery-limit":
                    if (!TrySetAction(ref action, CliAction.SetBatteryLimit, out error) ||
                        !TryReadValue(args, ref i, out string limitValue, out error))
                    {
                        return false;
                    }

                    if (limitValue != "100" && limitValue != "80" && limitValue != "60")
                    {
                        error = "--battery-limit 取值必须是 100 / 80 / 60";
                        return false;
                    }

                    value = limitValue;
                    break;

                case "--power-mode":
                    if (!TrySetAction(ref action, CliAction.SetPowerMode, out error) ||
                        !TryReadValue(args, ref i, out string powerValue, out error))
                    {
                        return false;
                    }

                    if (powerValue != "perf" && powerValue != "balanced")
                    {
                        error = "--power-mode 取值必须是 perf / balanced";
                        return false;
                    }

                    value = powerValue;
                    break;

                case "--gpu-mode":
                    if (!TrySetAction(ref action, CliAction.SetGpuMode, out error) ||
                        !TryReadValue(args, ref i, out string gpuValue, out error))
                    {
                        return false;
                    }

                    if (gpuValue != "hybrid" && gpuValue != "discrete" &&
                        gpuValue != "integrated")
                    {
                        error = "--gpu-mode 取值必须是 hybrid / discrete / integrated";
                        return false;
                    }

                    value = gpuValue;
                    break;

                default:
                    error = $"未知参数：{args[i]}";
                    return false;
            }
        }

        if (action == CliAction.None)
        {
            error = "缺少命令参数，使用 --help 查看用法";
            return false;
        }

        if (yes && action != CliAction.SetGpuMode)
        {
            error = "--yes 只能与 --gpu-mode 一起使用";
            return false;
        }

        parsed.Action = action;
        parsed.Value = value;
        parsed.Yes = yes;
        return true;
    }

    private static bool TrySetAction(ref CliAction current, CliAction next, out string error)
    {
        error = string.Empty;
        if (current != CliAction.None)
        {
            error = "一次只能执行一个命令";
            return false;
        }

        current = next;
        return true;
    }

    private static bool TryReadValue(
        string[] args, ref int index, out string value, out string error)
    {
        value = string.Empty;
        error = string.Empty;

        if (index + 1 >= args.Length ||
            args[index + 1].StartsWith("-", StringComparison.Ordinal))
        {
            error = $"{args[index]} 缺少取值";
            return false;
        }

        value = args[++index].ToLowerInvariant();
        return true;
    }

    private static bool LooksLikeCliInvocation(string[] rawArgs)
    {
        string[] args = NormalizeArgs(rawArgs);
        foreach (string arg in args)
        {
            // UI 启动参数，不属于 CLI。
            if (arg.Equals("--page", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--panel", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--tray-menu", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--tray-menu-live", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--accent", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--silent", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--background", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (arg.StartsWith("-", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsHelpInvocation(string[] args)
    {
        foreach (string arg in args)
        {
            if (arg.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("-h", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // ── JSON 与输出 ──

    private sealed class CliEnvelope
    {
        public bool Ok { get; init; }

        public int ExitCode { get; init; }

        public string Command { get; init; } = string.Empty;

        public string? Message { get; init; }

        public object? Data { get; init; }
    }

    private static CliResult Build(
        string command, int exitCode, string? message, object? data = null)
    {
        var envelope = new CliEnvelope
        {
            Ok = exitCode == ExitSuccess,
            ExitCode = exitCode,
            Command = command,
            Message = message,
            Data = data,
        };

        return new CliResult
        {
            ExitCode = exitCode,
            Json = JsonSerializer.Serialize(envelope, JsonOptions),
        };
    }

    /// <summary>
    /// WinExe 默认没有控制台。有控制台时写 UTF-8 控制台；无控制台时先尝试
    /// 重定向输出，并把同一份文本追加到 cli.log，保证脚本和排错都能拿到结果。
    /// </summary>
    private static void WriteOutput(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        bool hasConsole = false;
        try
        {
            hasConsole = GetConsoleWindow() != IntPtr.Zero;
        }
        catch
        {
        }

        if (hasConsole)
        {
            try
            {
                Console.OutputEncoding = Utf8NoBom;
                Console.Out.WriteLine(text);
                return;
            }
            catch
            {
                // 控制台写入失败时继续写日志。
            }
        }
        else
        {
            try
            {
                if (Console.IsOutputRedirected)
                {
                    using Stream stdout = Console.OpenStandardOutput();
                    using var writer = new StreamWriter(stdout, Utf8NoBom)
                    {
                        AutoFlush = true,
                        NewLine = Environment.NewLine,
                    };
                    writer.WriteLine(text);
                }
            }
            catch
            {
                // 重定向目标不可写时只保留日志。
            }
        }

        AppendLog(text);
    }

    private static void AppendLog(string text)
    {
        try
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(root))
            {
                root = AppContext.BaseDirectory;
            }

            string directory = Path.Combine(root, "MechControl");
            Directory.CreateDirectory(directory);

            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text}{Environment.NewLine}";
            File.AppendAllText(Path.Combine(directory, "cli.log"), entry, Utf8NoBom);
        }
        catch
        {
            // 日志失败不能掩盖命令本身的退出码。
        }
    }

    /// <summary>
    /// 同名进程超过一个时，才值得尝试命名管道。这样未运行主程序时不会为
    /// 一次 Connect 固定等待超时，CLI 的冷启动仍然接近即时。
    /// </summary>
    private static bool IsAnotherInstanceRunning()
    {
        try
        {
            string name = Process.GetCurrentProcess().ProcessName;
            return Process.GetProcessesByName(name).Length > 1;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>把原始参数转发给运行中的实例。连接失败返回 null，由调用方直接执行。</summary>
    private static string? TryForwardToPipe(string[] args, out int? exitCode)
    {
        exitCode = null;
        bool connected = false;

        try
        {
            using var client = new System.IO.Pipes.NamedPipeClientStream(
                ".", CliPipeServer.PipeName, System.IO.Pipes.PipeDirection.InOut,
                System.IO.Pipes.PipeOptions.Asynchronous);

            try
            {
                client.Connect(10000);
            }
            catch
            {
                return null;
            }

            connected = true;

            string request = JsonSerializer.Serialize(new { Args = args }, JsonOptions);
            using var writer = new StreamWriter(client, Utf8NoBom, 4096, leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n",
            };
            using var reader = new StreamReader(
                client, Utf8NoBom, detectEncodingFromByteOrderMarks: false,
                bufferSize: 4096, leaveOpen: true);

            writer.WriteLine(request);

            string? response = reader.ReadLineAsync()
                .WaitAsync(TimeSpan.FromSeconds(30))
                .GetAwaiter()
                .GetResult();

            if (string.IsNullOrWhiteSpace(response))
            {
                exitCode = ExitWriteFailed;
                return BuildErrorJson("命名管道返回为空", ExitWriteFailed, "pipe");
            }

            response = response.Trim();
            try
            {
                using JsonDocument document = JsonDocument.Parse(response);
                if (document.RootElement.TryGetProperty("exitCode", out JsonElement element) &&
                    element.TryGetInt32(out int code))
                {
                    exitCode = code;
                }
            }
            catch (JsonException)
            {
                // 响应不是合法 JSON 时仍原样输出，退出码按失败处理。
            }

            exitCode ??= ExitWriteFailed;
            return response;
        }
        catch (Exception ex)
        {
            if (!connected)
            {
                return null;
            }

            exitCode = ExitWriteFailed;
            return BuildErrorJson(
                $"命名管道通信失败：{ex.Message}", ExitWriteFailed, "pipe");
        }
    }

    // ── Win32 只读辅助（不涉及 EC 写入）──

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

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    private static int? ReadBatteryPercent()
    {
        // 与电源页一致：优先内核接口，Win32_Battery 在本机经常取不到值。
        if (GetSystemPowerStatus(out SystemPowerStatus status) &&
            status.BatteryLifePercent != 255)
        {
            return status.BatteryLifePercent;
        }

        return null;
    }

    private static bool? ReadAcLineStatus()
    {
        if (GetSystemPowerStatus(out SystemPowerStatus status))
        {
            return status.AcLineStatus switch
            {
                0 => false,
                1 => true,
                _ => null,
            };
        }

        return null;
    }
}

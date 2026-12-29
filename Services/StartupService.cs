using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace MechControl.Services;

/// <summary>
/// 开机自启：用“登录时运行 + 最高权限”的计划任务。
/// 不能用 HKCU\...\Run：本程序清单 requireAdministrator，登录时 Run 项无法自动提权，
/// Windows 会直接跳过，表现为“开了自启但重启没反应”。
/// 通过 Task Scheduler COM 注册，避免 schtasks /TR 对带空格路径的错误拆分。
/// </summary>
public static class StartupService
{
    public const string TaskName = "MechControl";

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string LegacyValueName = "MechControl";

    public static bool IsEnabled => IsTaskPresent() || IsLegacyRunValuePresent();

    public static bool IsEnabledForCurrentProcess
    {
        get
        {
            string? current = CurrentExecutablePath();
            return !string.IsNullOrWhiteSpace(current) &&
                   string.Equals(TaskExecutablePath(), current, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static bool Enable(out string log)
    {
        log = string.Empty;
        string? executable = CurrentExecutablePath();
        if (string.IsNullOrWhiteSpace(executable))
        {
            log = "无法确定当前程序路径";
            return false;
        }

        try
        {
            dynamic service = CreateService();
            dynamic root = service.GetFolder("\\");
            dynamic definition = service.NewTask(0);

            definition.RegistrationInfo.Description = "MechControl 开机自启（最高权限）";
            definition.Principal.LogonType = 3;   // TASK_LOGON_INTERACTIVE_TOKEN
            definition.Principal.RunLevel = 1;    // TASK_RUNLEVEL_HIGHEST

            dynamic trigger = definition.Triggers.Create(9); // TASK_TRIGGER_LOGON
            trigger.Enabled = true;

            dynamic action = definition.Actions.Create(0);   // TASK_ACTION_EXEC
            action.Path = executable;
            action.Arguments = "--silent";
            action.WorkingDirectory = Path.GetDirectoryName(executable) ?? string.Empty;

            definition.Settings.Enabled = true;
            definition.Settings.StartWhenAvailable = true;
            definition.Settings.DisallowStartIfOnBatteries = false;
            definition.Settings.StopIfGoingOnBatteries = false;
            definition.Settings.ExecutionTimeLimit = "PT0S";

            string user = $"{Environment.UserDomainName}\\{Environment.UserName}";
            root.RegisterTaskDefinition(TaskName, definition, 6, user, null, 3);

            RemoveLegacyRunValue();
            log = $"已启用开机自启（计划任务，最高权限）：{executable}";
            return true;
        }
        catch (Exception ex)
        {
            log = $"启用开机自启失败：{ex.Message}";
            return false;
        }
    }

    public static bool Enable() => Enable(out _);

    public static bool Disable(out string log)
    {
        log = string.Empty;
        try
        {
            dynamic service = CreateService();
            dynamic root = service.GetFolder("\\");
            root.DeleteTask(TaskName, 0);
            RemoveLegacyRunValue();
            log = "已关闭开机自启";
            return true;
        }
        catch (Exception ex)
        {
            log = $"关闭开机自启失败：{ex.Message}";
            return false;
        }
    }

    public static bool Disable() => Disable(out _);

    /// <summary>旧版本写 Run 项；任务路径不正确时顺手重建。</summary>
    public static void MigrateLegacy()
    {
        try
        {
            string? current = CurrentExecutablePath();
            if (IsTaskPresent())
            {
                bool pathOk = string.Equals(TaskExecutablePath(), current,
                    StringComparison.OrdinalIgnoreCase);
                bool silentOk = string.Equals(TaskArguments(), "--silent",
                    StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(current) && (!pathOk || !silentOk))
                {
                    Enable(out _);
                }

                RemoveLegacyRunValue();
                return;
            }

            if (IsLegacyRunValuePresent())
            {
                Enable(out _);
            }
        }
        catch
        {
        }
    }

    private static dynamic CreateService()
    {
        Type? type = Type.GetTypeFromProgID("Schedule.Service");
        if (type is null)
        {
            throw new InvalidOperationException("Task Scheduler COM 不可用");
        }

        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        return service;
    }

    private static bool IsTaskPresent()
    {
        try
        {
            dynamic service = CreateService();
            dynamic root = service.GetFolder("\\");
            dynamic? task = root.GetTask(TaskName);
            return task is not null;
        }
        catch
        {
            return false;
        }
    }

    private static string? TaskExecutablePath()
    {
        try
        {
            dynamic service = CreateService();
            dynamic root = service.GetFolder("\\");
            dynamic task = root.GetTask(TaskName);
            dynamic actions = task.Definition.Actions;
            if (actions.Count < 1)
            {
                return null;
            }

            return actions.Item(1).Path as string;
        }
        catch
        {
            return null;
        }
    }

    private static string? TaskArguments()
    {
        try
        {
            dynamic service = CreateService();
            dynamic root = service.GetFolder("\\");
            dynamic task = root.GetTask(TaskName);
            dynamic actions = task.Definition.Actions;
            if (actions.Count < 1)
            {
                return null;
            }

            return actions.Item(1).Arguments as string;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsLegacyRunValuePresent()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return !string.IsNullOrWhiteSpace(key?.GetValue(LegacyValueName) as string);
        }
        catch
        {
            return false;
        }
    }

    private static void RemoveLegacyRunValue()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(LegacyValueName, throwOnMissingValue: false);
        }
        catch
        {
        }
    }

    private static string? CurrentExecutablePath()
    {
        string? path = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        try
        {
            return Process.GetCurrentProcess().MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }
}

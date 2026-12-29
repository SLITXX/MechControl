using System;
using System.IO;

namespace MechControl.Services;

/// <summary>
/// 登录前点亮键盘的开机任务：SYSTEM 账户 + 最高权限 + 开机触发。
/// 登录任务（StartupService）无法在登录界面之前运行，所以单独建这一条。
/// </summary>
public static class PrelightTaskService
{
    public const string TaskName = "MechControlPrelight";

    public static bool Sync(bool enabled, out string log)
    {
        return enabled ? EnsureInstalled(out log) : Remove(out log);
    }

    public static bool EnsureInstalled(out string log)
    {
        log = string.Empty;
        string? executable = CurrentExecutablePath();
        if (string.IsNullOrWhiteSpace(executable))
        {
            log = "无法确定程序路径";
            return false;
        }

        try
        {
            dynamic service = CreateService();
            dynamic root = service.GetFolder("\\");
            dynamic definition = service.NewTask(0);

            definition.RegistrationInfo.Description = "MechControl 开机迎宾（登录前点亮键盘）";
            definition.Principal.UserId = "SYSTEM";
            definition.Principal.LogonType = 5;   // TASK_LOGON_SERVICE_ACCOUNT
            definition.Principal.RunLevel = 1;    // TASK_RUNLEVEL_HIGHEST

            dynamic trigger = definition.Triggers.Create(8); // TASK_TRIGGER_BOOT
            trigger.Enabled = true;

            dynamic action = definition.Actions.Create(0);   // TASK_ACTION_EXEC
            action.Path = executable;
            action.Arguments = "--prelogin";
            action.WorkingDirectory = Path.GetDirectoryName(executable) ?? string.Empty;

            definition.Settings.Enabled = true;
            definition.Settings.StartWhenAvailable = true;
            definition.Settings.DisallowStartIfOnBatteries = false;
            definition.Settings.StopIfGoingOnBatteries = false;
            definition.Settings.ExecutionTimeLimit = "PT1M";
            definition.Settings.Hidden = true;

            root.RegisterTaskDefinition(TaskName, definition, 6, "SYSTEM", null, 5);
            log = $"开机迎宾任务已注册：{executable} --prelogin";
            return true;
        }
        catch (Exception ex)
        {
            log = $"注册开机迎宾任务失败：{ex.Message}";
            return false;
        }
    }

    public static bool Remove(out string log)
    {
        log = string.Empty;
        try
        {
            dynamic service = CreateService();
            dynamic root = service.GetFolder("\\");
            root.DeleteTask(TaskName, 0);
            log = "开机迎宾任务已移除";
            return true;
        }
        catch (Exception ex)
        {
            // 任务本来就不存在时删除会抛异常，视为已关闭。
            log = $"移除开机迎宾任务失败：{ex.Message}";
            return ex.Message.Contains("找不到", StringComparison.Ordinal) ||
                   ex.Message.Contains("cannot find", StringComparison.OrdinalIgnoreCase);
        }
    }

    private static dynamic CreateService()
    {
        Type? type = Type.GetTypeFromProgID("Schedule.Service");
        if (type is null)
        {
            throw new InvalidOperationException("计划任务服务不可用");
        }

        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        return service;
    }

    private static string? CurrentExecutablePath()
    {
        string? path = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            return path;
        }

        path = Path.Combine(AppContext.BaseDirectory, "MechControl.exe");
        return File.Exists(path) ? path : null;
    }
}

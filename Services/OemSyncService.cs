using System;
using System.IO;

namespace MechControl.Services;

/// <summary>
/// 同步官方控制中心的 MainOption.json（OperatingMode）。
/// 官方 UI 的模式显示来自这个文件，不读 EC；不同步就会一直显示旧模式。
/// 映射：Office 0 / Balance 1 / Turbo 2 / Custom 3。
/// </summary>
public static class OemSyncService
{
    private static readonly string[] CandidatePaths =
    {
        @"C:\Program Files\OEM\智控中心\AiStoneService\MyControlCenter\UserPofiles\MainOption.json",
        @"C:\Program Files\OEM\机械革命电竞控制台\AiStoneService\MyControlCenter\UserPofiles\MainOption.json",
        @"C:\Program Files\OEM\机械革命控制中心\AiStoneService\MyControlCenter\UserPofiles\MainOption.json",
        @"C:\Program Files\OEM\Control Center\AiStoneService\MyControlCenter\UserPofiles\MainOption.json",
    };

    /// <summary>把 MechControl 的模式（0 办公 / 1 均衡 / 2 狂暴 / 3 自定义）写入官方配置。</summary>
    public static bool SyncOperatingMode(int mode, out string log)
    {
        log = string.Empty;
        int oemMode = Math.Clamp(mode, 0, 3);
        bool wroteAny = false;

        foreach (string path in CandidatePaths)
        {
            try
            {
                if (!File.Exists(path))
                {
                    continue;
                }

                string[] lines = File.ReadAllLines(path);
                bool modified = false;

                for (int i = 0; i < lines.Length; i++)
                {
                    if (lines[i].Contains("\"OperatingMode\"", StringComparison.Ordinal))
                    {
                        lines[i] = $"  \"OperatingMode\": {oemMode},";
                        modified = true;
                        break;
                    }
                }

                if (!modified)
                {
                    continue;
                }

                string temp = path + ".mc.tmp";
                File.WriteAllText(temp, string.Join("\r\n", lines));
                File.Move(temp, path, overwrite: true);
                wroteAny = true;
            }
            catch (Exception ex)
            {
                log = $"写入 {Path.GetFileName(path)} 失败：{ex.Message}";
            }
        }

        if (wroteAny)
        {
            log = $"官方配置已同步 OperatingMode={oemMode}";
            return true;
        }

        if (string.IsNullOrEmpty(log))
        {
            log = "未找到官方 MainOption.json（未安装官方控制中心）";
        }

        return false;
    }
}

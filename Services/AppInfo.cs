using System;

namespace MechControl.Services;

/// <summary>版本号的唯一来源，避免侧边栏和设置页各写一份。</summary>
public static class AppInfo
{
    public static string VersionText
    {
        get
        {
            Version? version = typeof(AppInfo).Assembly.GetName().Version;
            return version is null ? "0.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";
        }
    }
}

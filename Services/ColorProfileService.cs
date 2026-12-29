using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace MechControl.Services;

/// <summary>颜色配置文件关联范围。SystemWide 对应系统级，CurrentUser 对应当前用户（HKCU）。</summary>
public enum ColorProfileScope
{
    SystemWide = 0,
    CurrentUser = 1
}

/// <summary>一个已安装的 ICC/ICM 配置文件。</summary>
public sealed record ColorProfileInfo(string Name, string Path, bool IsBuiltIn)
{
    public string FileName => System.IO.Path.GetFileName(Path);
}

/// <summary>应用结果。Success 为 true 才代表关联真正写入并回读校验通过。</summary>
public sealed record ColorProfileApplyResult(
    bool Success,
    bool RequiresElevation,
    ColorProfileScope Scope,
    string Message,
    string ProfileName,
    string ProfilePath);

/// <summary>
/// 系统颜色配置文件：mscms.dll 的 InstallColorProfileW / WcsSetDefaultColorProfile。
/// 只接受本机已存在的 ICC/ICM；安装与关联失败一律返回错误，不伪造成功。
/// 系统级关联需要管理员权限，失败时可显式改用当前用户范围（WCS 写入 HKCU 关联）。
/// </summary>
public sealed class ColorProfileService
{
    private const int CptIcc = 0;                 // CPT_ICC
    private const int CpstPerceptual = 0;         // CPST_PERCEPTUAL
    private const uint ProfileId = 0;

    private const int ErrorAccessDenied = 5;
    private const int ErrorFileNotFound = 2;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorAlreadyExists = 183;
    private const int ErrorPrivilegeNotHeld = 1314;
    private const int EngineMissing = -1;

    // 显示类设备：{4d36e96e-e325-11ce-bfc1-08002be10318}。
    private const uint DisplayDevicePrimary = 0x00000004;

    private static readonly (string Label, string[] Tokens)[] BuiltInMatches =
    {
        ("sRGB", new[] { "srgb" }),
        ("DCI-P3", new[] { "dci-p3", "dci p3", "display p3", "displayp3" }),
        ("Adobe RGB", new[] { "adobergb", "adobe rgb" })
    };

    /// <summary>系统颜色配置文件目录。</summary>
    public static string ColorDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        "spool",
        "drivers",
        "color");

    /// <summary>
    /// 列出内置 sRGB / DCI-P3 / Adobe RGB。按上述顺序返回，文件不存在的不列出。
    /// </summary>
    public IReadOnlyList<ColorProfileInfo> ListBuiltInProfiles()
    {
        var result = new List<ColorProfileInfo>();
        string directory = ColorDirectory;

        if (!Directory.Exists(directory))
        {
            return result;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach ((string label, string[] tokens) in BuiltInMatches)
        {
            string? match = null;

            try
            {
                foreach (string file in Directory.EnumerateFiles(directory))
                {
                    if (!IsProfileFile(file))
                    {
                        continue;
                    }

                    string stem = Path.GetFileNameWithoutExtension(file);
                    if (ContainsAny(stem, tokens))
                    {
                        match = file;
                        break;
                    }
                }
            }
            catch
            {
                // 目录不可读时跳过该项，不影响其余配置文件。
            }

            if (match is not null && seen.Add(match))
            {
                result.Add(new ColorProfileInfo(label, match, true));
            }
        }

        return result;
    }

    /// <summary>列出系统颜色目录下的全部 ICC/ICM（含厂商配置），用于补充显示。</summary>
    public IReadOnlyList<ColorProfileInfo> ListInstalledProfiles()
    {
        var result = new List<ColorProfileInfo>();

        try
        {
            string directory = ColorDirectory;
            if (!Directory.Exists(directory))
            {
                return result;
            }

            foreach (string file in Directory.EnumerateFiles(directory))
            {
                if (!IsProfileFile(file))
                {
                    continue;
                }

                result.Add(CreateInfo(file));
            }

            result.Sort((x, y) => string.Compare(x.Name, y.Name, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
        }

        return result;
    }

    /// <summary>
    /// 读取主显示器当前默认配置文件。先读系统级，再读当前用户；都读不到返回 null。
    /// </summary>
    public ColorProfileInfo? GetCurrent()
    {
        string deviceName = GetPrimaryDisplayDeviceName();

        foreach (ColorProfileScope scope in new[] { ColorProfileScope.SystemWide, ColorProfileScope.CurrentUser })
        {
            if (TryReadDefaultProfileName(scope, NullIfEmpty(deviceName), out string name) ||
                TryReadDefaultProfileName(scope, null, out name))
            {
                return CreateInfo(name);
            }
        }

        return null;
    }

    /// <summary>按系统级范围应用配置文件（安装 + 关联 + 回读校验）。</summary>
    public ColorProfileApplyResult Apply(string profilePath) =>
        ApplyCore(profilePath, ColorProfileScope.SystemWide);

    /// <summary>
    /// 按当前用户范围应用。仅在用户明确同意「需要系统级颜色引擎」的提示后调用；
    /// WCS 的 CURRENT_USER 范围写入 HKCU 的颜色关联，不要求管理员。
    /// </summary>
    public ColorProfileApplyResult ApplyForCurrentUser(string profilePath) =>
        ApplyCore(profilePath, ColorProfileScope.CurrentUser);

    /// <summary>
    /// 从 ICC/ICM 的 vcgt 标签解析 GPU 曲线并立即写入 LUT。
    /// 没有 vcgt（例如只带 MHC2）时返回 false，WCS 关联仍会在下次登录由系统加载。
    /// </summary>
    public bool TryApplyRamp(string profilePath, out string log)
    {
        log = string.Empty;
        try
        {
            byte[] bytes = File.ReadAllBytes(profilePath);
            if (bytes.Length < 132)
            {
                log = "配置文件过小";
                return false;
            }

            int tagCount = ReadBigEndian32(bytes, 128);
            int offset = -1;
            for (int i = 0; i < tagCount; i++)
            {
                int entry = 132 + i * 12;
                if (entry + 12 > bytes.Length)
                {
                    break;
                }

                if (bytes[entry] == (byte)'v' && bytes[entry + 1] == (byte)'c' &&
                    bytes[entry + 2] == (byte)'g' && bytes[entry + 3] == (byte)'t')
                {
                    offset = ReadBigEndian32(bytes, entry + 4);
                    break;
                }
            }

            if (offset <= 0 || offset + 14 > bytes.Length)
            {
                log = "配置文件不含 VCGT 曲线";
                return false;
            }

            int channels = ReadBigEndian16(bytes, offset + 8);
            int count = ReadBigEndian16(bytes, offset + 10);
            int entrySize = ReadBigEndian16(bytes, offset + 12);
            if (channels < 3 || count < 2 || entrySize is not (2 or 4))
            {
                log = "VCGT 曲线格式不受支持";
                return false;
            }

            int dataStart = offset + 14;
            int needed = count * channels * entrySize;
            if (dataStart + needed > bytes.Length)
            {
                log = "VCGT 数据越界";
                return false;
            }

            var ramp = new ushort[768];
            for (int channel = 0; channel < 3; channel++)
            {
                for (int i = 0; i < 256; i++)
                {
                    double position = count == 256 ? i : i * (count - 1) / 255.0;
                    int low = (int)Math.Floor(position);
                    int high = Math.Min(low + 1, count - 1);
                    double fraction = position - low;
                    double lowValue = ReadSample(bytes, dataStart, channel, low, count, entrySize);
                    double highValue = ReadSample(bytes, dataStart, channel, high, count, entrySize);
                    double value = lowValue + (highValue - lowValue) * fraction;
                    ramp[channel * 256 + i] = (ushort)Math.Clamp(Math.Round(value), 0, 65535);
                }
            }

            bool ok = DisplayGamma.Apply(ramp);
            log = ok ? "已写入 ICC 曲线" : "GPU LUT 写入被驱动忽略";
            return ok;
        }
        catch (Exception ex)
        {
            log = $"解析 ICC 失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>恢复系统默认：清除 ICM 关联并复位 Gamma 曲线。</summary>
    public bool ResetToNative(bool systemWide, out string log)
    {
        var errors = new List<string>();
        ClearAssociations(Registry.CurrentUser, errors);
        if (systemWide)
        {
            ClearAssociations(Registry.LocalMachine, errors);
        }

        bool rampOk = DisplayGamma.Reset();
        log = errors.Count == 0 && rampOk
            ? "已恢复系统默认"
            : $"部分复位失败：{(rampOk ? string.Join("；", errors) : "Gamma 曲线")}";
        return errors.Count == 0 && rampOk;
    }

    private static void ClearAssociations(RegistryKey root, List<string> errors)
    {
        const string associationPath =
            @"Software\Microsoft\Windows NT\CurrentVersion\ICM\ProfileAssociations\Display" +
            @"\{4d36e96e-e325-11ce-bfc1-08002be10318}";

        try
        {
            using RegistryKey? key = root.OpenSubKey(associationPath, writable: true);
            if (key is null)
            {
                return;
            }

            foreach (string name in key.GetSubKeyNames())
            {
                using RegistryKey? subKey = key.OpenSubKey(name, writable: true);
                if (subKey is null)
                {
                    continue;
                }

                subKey.DeleteValue("ICMProfile", throwOnMissingValue: false);
                subKey.DeleteValue("ICMProfileSnapshot", throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            errors.Add(ex.Message);
        }
    }

    private static double ReadSample(byte[] bytes, int dataStart, int channel, int index,
        int count, int entrySize)
    {
        int position = dataStart + ((channel * count) + index) * entrySize;
        return entrySize == 2
            ? ReadBigEndian16(bytes, position)
            : ReadBigEndian32(bytes, position) / 65536.0;
    }

    private static int ReadBigEndian16(byte[] bytes, int offset) =>
        (bytes[offset] << 8) | bytes[offset + 1];

    private static int ReadBigEndian32(byte[] bytes, int offset) =>
        (bytes[offset] << 24) | (bytes[offset + 1] << 16) |
        (bytes[offset + 2] << 8) | bytes[offset + 3];

    private ColorProfileApplyResult ApplyCore(string profilePath, ColorProfileScope scope)
    {
        string profileName = Path.GetFileName(profilePath);
        string fullPath = profilePath;

        try
        {
            fullPath = Path.GetFullPath(profilePath);
        }
        catch
        {
            return Failure(scope, profileName, profilePath, "配置文件路径无效", requiresElevation: false);
        }

        if (!File.Exists(fullPath))
        {
            return Failure(scope, profileName, profilePath, "配置文件不存在", requiresElevation: false);
        }

        if (!IsProfileFile(fullPath))
        {
            return Failure(scope, profileName, profilePath, "只支持 .icc / .icm 文件", requiresElevation: false);
        }

        // 已在系统颜色目录中的文件无需再次安装；否则先 InstallColorProfileW 复制到颜色目录。
        bool installedInStore = string.Equals(
            Path.GetDirectoryName(fullPath),
            ColorDirectory,
            StringComparison.OrdinalIgnoreCase);

        if (!installedInStore)
        {
            try
            {
                if (!InstallColorProfileW(null, fullPath))
                {
                    int installError = Marshal.GetLastWin32Error();
                    if (installError != ErrorAlreadyExists)
                    {
                        return Failure(
                            scope,
                            profileName,
                            fullPath,
                            $"安装颜色配置文件失败（Win32={installError}，{DescribeWin32(installError)}）",
                            installError is ErrorAccessDenied or ErrorPrivilegeNotHeld);
                    }
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return Failure(
                    scope,
                    profileName,
                    fullPath,
                    "需要系统级颜色引擎：mscms.dll 不可用",
                    requiresElevation: true);
            }
        }

        string deviceName = GetPrimaryDisplayDeviceName();
        string? device = NullIfEmpty(deviceName);

        (bool setOk, int setError) = TrySetDefault(scope, device, profileName);
        if (!setOk && device is not null)
        {
            // 部分驱动只接受空设备名（系统默认目标），再试一次。
            (setOk, setError) = TrySetDefault(scope, null, profileName);
        }

        if (!setOk)
        {
            if (setError == EngineMissing)
            {
                return Failure(
                    scope,
                    profileName,
                    fullPath,
                    "需要系统级颜色引擎：mscms.dll 的 WCS 入口不可用",
                    requiresElevation: true);
            }

            bool needsAdmin = scope == ColorProfileScope.SystemWide &&
                              setError is ErrorAccessDenied or ErrorPrivilegeNotHeld;
            string hint = needsAdmin
                ? "需要系统级颜色引擎（请以管理员身份运行）"
                : DescribeWin32(setError);
            return Failure(
                scope,
                profileName,
                fullPath,
                $"关联颜色配置文件失败（Win32={setError}，{hint}）",
                needsAdmin);
        }

        // 回读校验：写入成功但系统未接受时必须报失败，不能当作已生效。
        bool verified = TryReadDefaultProfileName(scope, device, out string actual) ||
                        TryReadDefaultProfileName(scope, null, out actual);

        if (!verified || !string.Equals(Path.GetFileName(actual), profileName, StringComparison.OrdinalIgnoreCase))
        {
            return Failure(
                scope,
                profileName,
                fullPath,
                verified
                    ? $"写入已提交，但回读为「{actual}」，系统未接受该关联"
                    : "写入已提交，但回读校验失败，系统未确认该关联",
                requiresElevation: false);
        }

        string scopeText = scope == ColorProfileScope.SystemWide ? "系统" : "当前用户";
        return new ColorProfileApplyResult(
            true,
            false,
            scope,
            $"已应用到{scopeText}：{profileName}",
            profileName,
            fullPath);
    }

    private static (bool Ok, int Error) TrySetDefault(
        ColorProfileScope scope,
        string? deviceName,
        string profileName)
    {
        try
        {
            bool ok = WcsSetDefaultColorProfile(
                (int)scope,
                deviceName,
                CptIcc,
                CpstPerceptual,
                ProfileId,
                profileName);

            return (ok, ok ? 0 : Marshal.GetLastWin32Error());
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return (false, EngineMissing);
        }
        catch
        {
            return (false, ErrorInvalidParameter);
        }
    }

    private static bool TryReadDefaultProfileName(
        ColorProfileScope scope,
        string? deviceName,
        out string profileName)
    {
        profileName = string.Empty;

        try
        {
            if (!WcsGetDefaultColorProfileSize(
                    (int)scope,
                    deviceName,
                    CptIcc,
                    CpstPerceptual,
                    ProfileId,
                    out uint byteCount) || byteCount == 0)
            {
                return false;
            }

            int charCount = (int)(byteCount / sizeof(char)) + 2;
            var buffer = new char[charCount];

            if (!WcsGetDefaultColorProfile(
                    (int)scope,
                    deviceName,
                    CptIcc,
                    CpstPerceptual,
                    ProfileId,
                    (uint)(charCount * sizeof(char)),
                    buffer))
            {
                return false;
            }

            profileName = new string(buffer).TrimEnd('\0');
            return profileName.Length > 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static ColorProfileApplyResult Failure(
        ColorProfileScope scope,
        string profileName,
        string profilePath,
        string message,
        bool requiresElevation) =>
        new(false, requiresElevation, scope, message, profileName, profilePath);

    private static ColorProfileInfo CreateInfo(string nameOrPath)
    {
        string path = nameOrPath;

        if (!Path.IsPathRooted(path))
        {
            path = Path.Combine(ColorDirectory, path);
        }

        string stem = Path.GetFileNameWithoutExtension(path);

        foreach ((string label, string[] tokens) in BuiltInMatches)
        {
            if (ContainsAny(stem, tokens))
            {
                return new ColorProfileInfo(label, path, true);
            }
        }

        return new ColorProfileInfo(stem, path, false);
    }

    private static bool IsProfileFile(string path)
    {
        string extension = Path.GetExtension(path);
        return extension.Equals(".icc", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".icm", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsAny(string text, string[] tokens)
    {
        foreach (string token in tokens)
        {
            if (text.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

    private static string DescribeWin32(int error) => error switch
    {
        ErrorAccessDenied => "拒绝访问，请以管理员身份运行",
        ErrorPrivilegeNotHeld => "缺少所需权限，请以管理员身份运行",
        ErrorFileNotFound => "文件或系统颜色引擎不可用",
        ErrorInvalidParameter => "颜色引擎拒绝该参数（设备名或配置文件无效）",
        ErrorAlreadyExists => "同名配置文件已安装",
        _ => "未知错误"
    };

    /// <summary>取主显示器 GDI 设备名，例如 \\.\DISPLAY1。</summary>
    private static string GetPrimaryDisplayDeviceName()
    {
        try
        {
            for (uint index = 0; index < 16; index++)
            {
                var device = NewDisplayDevice();
                if (!EnumDisplayDevicesW(null, index, ref device, 0))
                {
                    break;
                }

                if ((device.StateFlags & DisplayDevicePrimary) != 0)
                {
                    return device.DeviceName;
                }
            }

            var first = NewDisplayDevice();
            return EnumDisplayDevicesW(null, 0, ref first, 0) ? first.DeviceName : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static DisplayDevice NewDisplayDevice() => new()
    {
        Cb = (uint)Marshal.SizeOf<DisplayDevice>()
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public uint Cb;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;

        public uint StateFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceId;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [DllImport("mscms.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InstallColorProfileW(string? pMachineName, string pProfileName);

    [DllImport("mscms.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WcsSetDefaultColorProfile(
        int scope,
        string? pDeviceName,
        int cptColorProfileType,
        int cpstColorProfileSubType,
        uint dwProfileID,
        string? pProfileName);

    [DllImport("mscms.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WcsGetDefaultColorProfileSize(
        int scope,
        string? pDeviceName,
        int cptColorProfileType,
        int cpstColorProfileSubType,
        uint dwProfileID,
        out uint pcbProfileName);

    [DllImport("mscms.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WcsGetDefaultColorProfile(
        int scope,
        string? pDeviceName,
        int cptColorProfileType,
        int cpstColorProfileSubType,
        uint dwProfileID,
        uint cbProfileName,
        [Out] char[] pProfileName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevicesW(
        string? lpDevice,
        uint iDevNum,
        ref DisplayDevice lpDisplayDevice,
        uint dwFlags);
}

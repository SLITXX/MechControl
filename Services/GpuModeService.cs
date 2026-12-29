using System;
using System.Management;
using System.Runtime.InteropServices;

namespace MechControl.Services;

/// <summary>显卡模式。切换写入 UEFI 固件变量，重启后才真正生效。</summary>
public enum GpuMode
{
    Hybrid,
    Discrete,
    Integrated
}

/// <summary>处理器平台，决定固件变量里模式值的编码方式。</summary>
public enum GpuPlatform
{
    Intel,
    Amd
}

/// <summary>
/// 显卡模式读写：机械革命（同方）固件变量。
/// 变量名 OemMagicVariable，GUID {9F33F85C-13CA-4FD1-9C4A-96217722C593}，
/// 偏移 0x62 是 NVRAM_STRUCT.OemDisplayMode。
/// Intel（原厂 DGgpuDirectConnectionMode 常量）：1 = 核显，2 = 独显直连，4 = 动态/混合。
/// AMD：0 = 混合，1 = 独显直连，2 = 核显。
/// 读到 0 视为未配置，按混合模式处理。
/// 读取需要 SeSystemEnvironmentPrivilege；写入还要求固件允许 SetVariable，
/// 任何一步失败都只返回错误，不修改变量。
/// </summary>
public sealed class GpuModeService
{
    /// <summary>固件变量 GUID。</summary>
    public const string VariableGuid = "{9F33F85C-13CA-4FD1-9C4A-96217722C593}";

    /// <summary>模式字节在变量数据中的偏移。</summary>
    public const int ModeOffset = 0x62;

    /// <summary>NVRAM 写入门闩变量名。</summary>
    private const string DoorVariableName = "OemMagicDoor";

    // UEFI 变量属性：NON_VOLATILE | BOOTSERVICE_ACCESS | RUNTIME_ACCESS。
    private const uint FileAttributeNonVolatile = 0x00000002;
    private const uint FileAttributeBootServiceAccess = 0x00000001;
    private const uint FileAttributeRuntimeAccess = 0x00000004;
    private const uint VariableAttributes =
        FileAttributeNonVolatile | FileAttributeBootServiceAccess | FileAttributeRuntimeAccess;

    // 固件不返回变量大小时的兜底缓冲；UEFI 单变量上限为 64 KB。
    private const uint FallbackBufferSize = 4096;
    private const uint MaxBufferSize = 64 * 1024;

    private const int ErrorAccessDenied = 5;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorEnvVarNotFound = 203;
    private const int ErrorNotAllAssigned = 1300;
    private const int ErrorPrivilegeNotHeld = 1314;

    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x0002;

    /// <summary>
    /// 变量名。BIOS Setup 数据通常命名为 Setup；若本机名称不同，改这里即可。
    /// 候选列表只是兼容不同 BIOS 版本的防御，读到即锁定名称，写回同一变量。
    /// </summary>
    private static readonly string[] CandidateNames =
    {
        // 原厂 UEFI_Firmware.dll 里的真实变量名；本机实际存在的是 OemMagicVariable。
        "OemMagicVariable",
        "UniWillVariable",
        "OemDgpuPresent",
        "OemMagicDoor",
        "Setup"
    };

    private string? _variableName;
    private bool _readOk;

    /// <summary>当前机器平台，检测失败时按 Intel 处理。</summary>
    public GpuPlatform Platform { get; private set; } = GpuPlatform.Intel;

    /// <summary>最近一次成功读取到的模式；读不到时为 null。</summary>
    public GpuMode? Mode { get; private set; }

    /// <summary>只有成功读取过现有变量，才允许写入。</summary>
    public bool CanWrite => _readOk && Mode is not null;

    /// <summary>最近一次失败的说明。</summary>
    public string LastError { get; private set; } = string.Empty;

    /// <summary>
    /// 检测平台并读取固件变量。必须在 SetMode 之前成功调用一次。
    /// 读取失败会清空可写状态，返回中文错误。
    /// </summary>
    public bool Refresh(out string error)
    {
        error = string.Empty;
        Platform = DetectPlatform();
        _readOk = false;
        _variableName = null;
        Mode = null;

        // 读取同样需要系统环境变量权限。
        if (!TryEnablePrivilege(out string privilegeError))
        {
            LastError = privilegeError;
            error = privilegeError;
            return false;
        }

        string firstError = string.Empty;

        foreach (string name in CandidateNames)
        {
            if (!TryReadRaw(name, out byte[] data, out _, out int readError))
            {
                if (firstError.Length == 0)
                {
                    firstError = $"读取固件变量失败（Win32={readError}，{Describe(readError)}）";
                }

                continue;
            }

            if (data.Length <= ModeOffset)
            {
                firstError = $"固件变量长度 {data.Length} 不足，无法读取偏移 0x{ModeOffset:X2}";
                continue;
            }

            byte value = data[ModeOffset];
            if (!TryDecode(value, out GpuMode mode))
            {
                firstError = Platform == GpuPlatform.Amd
                    ? $"无法识别的显卡模式值 0x{value:X2}（AMD 平台）"
                    : $"无法识别的显卡模式值 0x{value:X2}（Intel 平台）";
                continue;
            }

            _variableName = name;
            _readOk = true;
            Mode = mode;
            LastError = string.Empty;
            return true;
        }

        LastError = firstError.Length > 0 ? firstError : "未找到显卡模式固件变量";
        error = LastError;
        return false;
    }

    /// <summary>
    /// 写入目标模式。调用前必须已成功 Refresh；写入会先重读现有数据，
    /// 只改偏移 0x62 的单字节，写入后回读校验。
    /// </summary>
    public bool SetMode(GpuMode mode, out string log)
    {
        log = string.Empty;

        if (!_readOk || _variableName is null)
        {
            log = "尚未成功读取显卡模式变量，已禁止写入";
            return false;
        }

        if (!TryEnablePrivilege(out string privilegeError))
        {
            log = privilegeError;
            return false;
        }

        // 写入前再次读取，确认变量仍可访问且长度足够，避免写坏其他 Setup 数据。
        if (!TryReadRaw(_variableName, out byte[] data, out _, out int readError))
        {
            log = $"写入前重新读取失败（Win32={readError}，{Describe(readError)}）";
            return false;
        }

        if (data.Length <= ModeOffset)
        {
            log = $"固件变量长度 {data.Length} 不足，拒绝写入";
            return false;
        }

        byte target = Encode(mode);
        data[ModeOffset] = target;

        // 同方 50 系机型的 NVRAM 写入门闩：必须先写 OemMagicDoor=0x01，
        // 否则 BIOS 会忽略紧接着的 OemMagicVariable 写入。
        byte[] doorOpen = { 0x01 };
        if (!SetFirmwareEnvironmentVariableExW(
                DoorVariableName,
                VariableGuid,
                doorOpen,
                (uint)doorOpen.Length,
                VariableAttributes))
        {
            int doorCode = Marshal.GetLastWin32Error();
            log = $"显卡模式解锁失败（Win32={doorCode}，{Describe(doorCode)}）";
            return false;
        }

        if (!SetFirmwareEnvironmentVariableExW(
                _variableName,
                VariableGuid,
                data,
                (uint)data.Length,
                VariableAttributes))
        {
            int code = Marshal.GetLastWin32Error();
            log = $"写入固件变量失败（Win32={code}，{Describe(code)}）";
            return false;
        }

        // 写完关上门闩，保持与原厂一致。
        byte[] doorClosed = { 0x00 };
        SetFirmwareEnvironmentVariableExW(
            DoorVariableName, VariableGuid, doorClosed, (uint)doorClosed.Length, VariableAttributes);

        // 回读校验，避免固件静默丢弃写入。
        if (!TryReadRaw(_variableName, out byte[] verified, out _, out int verifyError) ||
            verified.Length <= ModeOffset ||
            verified[ModeOffset] != target)
        {
            log = $"写入已提交，但回读校验失败（Win32={verifyError}）；请重启后在 BIOS 中确认";
            return false;
        }

        Mode = mode;
        LastError = string.Empty;
        log = $"显卡模式已写入：{ToDisplayName(mode)}（重启后生效）";
        return true;
    }

    /// <summary>模式的中文显示名。</summary>
    public static string ToDisplayName(GpuMode mode) => mode switch
    {
        GpuMode.Discrete => "独显直连",
        GpuMode.Integrated => "核显模式",
        _ => "混合模式"
    };

    private byte Encode(GpuMode mode)
    {
        if (Platform == GpuPlatform.Amd)
        {
            return mode switch
            {
                GpuMode.Discrete => 1,
                GpuMode.Integrated => 2,
                _ => 0
            };
        }

        return mode switch
        {
            GpuMode.Discrete => 2,
            GpuMode.Integrated => 1,
            _ => 4
        };
    }

    private bool TryDecode(byte value, out GpuMode mode)
    {
        if (Platform == GpuPlatform.Amd)
        {
            mode = value switch
            {
                0 => GpuMode.Hybrid,
                1 => GpuMode.Discrete,
                2 => GpuMode.Integrated,
                _ => default
            };

            return value <= 2;
        }

        // 原厂 Intel 常量：1 = iGPU only，2 = dGPU only，4 = Dynamic（MS Hybrid）。
        // 0 表示固件还没写过这项，按默认混合处理。
        mode = value switch
        {
            1 => GpuMode.Integrated,
            2 => GpuMode.Discrete,
            4 => GpuMode.Hybrid,
            0 => GpuMode.Hybrid,
            _ => default
        };

        return value is 0 or 1 or 2 or 4;
    }

    /// <summary>
    /// 先取大小，再按大小读取。部分固件在 nSize=0 时只返回
    /// ERROR_INSUFFICIENT_BUFFER，此时退化为固定缓冲区，并在读满时翻倍重试。
    /// </summary>
    private static bool TryReadRaw(
        string name,
        out byte[] data,
        out uint attributes,
        out int win32Error)
    {
        data = Array.Empty<byte>();
        attributes = 0;
        win32Error = 0;

        uint size = GetFirmwareEnvironmentVariableExW(
            name,
            VariableGuid,
            null,
            0,
            out attributes);
        int probeError = Marshal.GetLastWin32Error();

        if (size == 0)
        {
            if (probeError == ErrorInsufficientBuffer || probeError == 0)
            {
                size = FallbackBufferSize;
            }
            else
            {
                win32Error = probeError;
                return false;
            }
        }

        if (size > MaxBufferSize)
        {
            win32Error = ErrorInsufficientBuffer;
            return false;
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var buffer = new byte[size];
            uint read = GetFirmwareEnvironmentVariableExW(
                name,
                VariableGuid,
                buffer,
                size,
                out attributes);

            if (read > 0 && read <= size)
            {
                // 恰好读满可能代表被截断，扩容后再确认一次。
                if (read == size && size < MaxBufferSize && attempt == 0)
                {
                    size = Math.Min(size * 2, MaxBufferSize);
                    continue;
                }

                Array.Resize(ref buffer, (int)read);
                data = buffer;
                return true;
            }

            win32Error = Marshal.GetLastWin32Error();
            if (win32Error == ErrorInsufficientBuffer && size < MaxBufferSize)
            {
                size = Math.Min(size * 2, MaxBufferSize);
                continue;
            }

            return false;
        }

        return false;
    }

    /// <summary>通过 WMI 判断 CPU 厂商；WMI 不可用时读 PROCESSOR_IDENTIFIER，默认 Intel。</summary>
    private static GpuPlatform DetectPlatform()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Manufacturer FROM Win32_Processor");
            using ManagementObjectCollection results = searcher.Get();

            foreach (ManagementBaseObject item in results)
            {
                string manufacturer = item["Manufacturer"]?.ToString() ?? string.Empty;
                if (manufacturer.Contains("AuthenticAMD", StringComparison.OrdinalIgnoreCase) ||
                    manufacturer.Contains("AMD", StringComparison.OrdinalIgnoreCase))
                {
                    return GpuPlatform.Amd;
                }

                if (manufacturer.Contains("GenuineIntel", StringComparison.OrdinalIgnoreCase) ||
                    manufacturer.Contains("Intel", StringComparison.OrdinalIgnoreCase))
                {
                    return GpuPlatform.Intel;
                }
            }
        }
        catch
        {
            // WMI 不可用，走环境变量兜底。
        }

        string identifier = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? string.Empty;
        if (identifier.Contains("AuthenticAMD", StringComparison.OrdinalIgnoreCase) ||
            identifier.Contains("AMD", StringComparison.OrdinalIgnoreCase))
        {
            return GpuPlatform.Amd;
        }

        return GpuPlatform.Intel;
    }

    /// <summary>启用 SeSystemEnvironmentPrivilege；失败返回明确原因。</summary>
    private static bool TryEnablePrivilege(out string error)
    {
        error = string.Empty;
        IntPtr token = IntPtr.Zero;

        try
        {
            if (!OpenProcessToken(
                    GetCurrentProcess(),
                    TokenAdjustPrivileges | TokenQuery,
                    out token))
            {
                error = $"OpenProcessToken 失败（Win32={Marshal.GetLastWin32Error()}）";
                return false;
            }

            if (!LookupPrivilegeValueW(null, "SeSystemEnvironmentPrivilege", out Luid luid))
            {
                error = $"LookupPrivilegeValue 失败（Win32={Marshal.GetLastWin32Error()}）";
                return false;
            }

            var state = new TokenPrivileges
            {
                PrivilegeCount = 1,
                PrivilegeLuid = luid,
                Attributes = SePrivilegeEnabled
            };

            // AdjustTokenPrivileges 成功时不会主动清空 last error，先归零再判断。
            Marshal.SetLastPInvokeError(0);
            if (!AdjustTokenPrivileges(
                    token,
                    false,
                    ref state,
                    (uint)Marshal.SizeOf<TokenPrivileges>(),
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                error = $"AdjustTokenPrivileges 失败（Win32={Marshal.GetLastWin32Error()}）";
                return false;
            }

            if (Marshal.GetLastWin32Error() == ErrorNotAllAssigned)
            {
                error = "当前进程缺少 SeSystemEnvironmentPrivilege，请以管理员身份运行";
                return false;
            }

            return true;
        }
        finally
        {
            if (token != IntPtr.Zero)
            {
                CloseHandle(token);
            }
        }
    }

    private static string Describe(int code) => code switch
    {
        ErrorAccessDenied => "拒绝访问，请以管理员身份运行",
        ErrorInsufficientBuffer => "缓冲区不足",
        ErrorEnvVarNotFound => "未找到该固件变量",
        ErrorPrivilegeNotHeld => "缺少系统环境变量权限，请以管理员身份运行",
        1 => "固件不支持该操作",
        _ => "未知错误"
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public Luid PrivilegeLuid;
        public uint Attributes;
    }

    // 注意：lpGuid 不是 GUID 结构指针，而是带花括号的 GUID 字符串
    // "{xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx}"。传 ref Guid 会得到 Win32=87。
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFirmwareEnvironmentVariableExW(
        string lpName,
        string lpGuid,
        byte[]? pBuffer,
        uint nSize,
        out uint pdwAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFirmwareEnvironmentVariableExW(
        string lpName,
        string lpGuid,
        byte[] pValue,
        uint nSize,
        uint dwAttributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(
        IntPtr processHandle,
        uint desiredAccess,
        out IntPtr tokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(
        string? systemName,
        string name,
        out Luid luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr tokenHandle,
        [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
        ref TokenPrivileges newState,
        uint bufferLength,
        IntPtr previousState,
        IntPtr returnLength);
}

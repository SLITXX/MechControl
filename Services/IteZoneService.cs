using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace MechControl.Services;

/// <summary>
/// ITE 灯带 / Logo 控制。协议来自 X6AR55xY Frida 抓包：
/// 9 字节 HID feature report，zone 2 = 机身前缘灯带，zone 3 = 品牌 Logo；
/// 两个 zone 共用 Usage=2 的 HID 句柄，靠 report 里的 zone 编号区分。
/// Logo 额外写 EC 做持久化，灯带纯 HID。
/// </summary>
public sealed class IteZoneService : IDisposable
{
    public const int LightBarZone = 2;
    public const int LogoZone = 3;

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareReadWrite = 3;
    private const uint OpenExisting = 3;
    private const uint DigcfPresent = 0x02;
    private const uint DigcfDeviceInterface = 0x10;
    private const uint HidpStatusSuccess = 0x00110000;

    private static readonly IntPtr InvalidHandle = new(-1);
    private readonly EcService _ec;
    private readonly object _gate = new();
    private IntPtr _bodyHandle = InvalidHandle;

    public IteZoneService(EcService ec)
    {
        _ec = ec;
    }

    public bool BodyAvailable { get; private set; }

    public string LastError { get; private set; } = string.Empty;

    public string LastDiagnostic { get; private set; } = string.Empty;

    /// <summary>最近一次 9 字节 feature report，排查灯光协议时写进日志。</summary>
    public string LastPacket { get; private set; } = string.Empty;

    /// <summary>一次 Apply 内发出的所有 feature report（颜色包 + 效果包）。</summary>
    public string LastPackets { get; private set; } = string.Empty;

    public bool EnsureOpen()
    {
        lock (_gate)
        {
            if (_bodyHandle != InvalidHandle)
            {
                return true;
            }

            Scan();
            return _bodyHandle != InvalidHandle;
        }
    }

    /// <summary>
    /// 读取 Logo 当前状态（Logo 状态在 EC 里有持久化）。
    /// 这一代耀世 16 Ultra 的 A 面 Logo 是 EC PWM 方案，不是 USB Lettering Logo：
    /// 亮度在 MODE_INDEX 的 bit5–7，效果在 TRIGGER bit7 / RGB_CONTROL 低 3 位。
    /// </summary>
    public (bool Enabled, byte R, byte G, byte B, int Brightness, int Effect)? ReadLogo()
    {
        if (_ec is not { IsOpen: true } ||
            !_ec.TryRead(EcService.AddrLogoOnOff, out byte mode, out _) ||
            !_ec.TryRead(EcService.AddrLogoTrigger, out byte trigger, out _) ||
            !_ec.TryRead(EcService.AddrFanCurveEnable, out byte rgbCtrl, out _))
        {
            return null;
        }

        int brightness = (mode & 0x80) != 0 ? 100
            : (mode & 0x40) != 0 ? 75
            : (mode & 0x20) != 0 ? 50
            : 0;
        bool enabled = (mode & 0x01) != 0 && brightness > 0;
        if (!enabled)
        {
            return (false, 0, 0, 0, 0, 1);
        }

        int effect = (trigger & 0x80) != 0
            ? 20
            : (rgbCtrl & 0x07) != 0 ? 2 : 1;

        byte r = 0, g = 0, b = 0;
        if (effect == 2)
        {
            (r, g, b) = PaletteColor(rgbCtrl & 0x07);
        }
        else
        {
            if (_ec.TryRead(EcService.AddrRgbRed, out byte rr, out _)) r = ScaleTo255(rr);
            if (_ec.TryRead(EcService.AddrRgbGreen, out byte gg, out _)) g = ScaleTo255(gg);
            if (_ec.TryRead(EcService.AddrRgbBlue, out byte bb, out _)) b = ScaleTo255(bb);
        }

        return (true, r, g, b, brightness, effect);
    }

    /// <summary>EC 呼吸效果固定 7 色。</summary>
    private static (byte R, byte G, byte B) PaletteColor(int code) => code switch
    {
        2 => (255, 0, 0),
        3 => (0, 255, 0),
        4 => (0, 0, 255),
        5 => (255, 255, 0),
        6 => (136, 0, 255),
        7 => (0, 255, 255),
        _ => (255, 255, 255)
    };

    private static int PaletteCode(byte r, byte g, byte b)
    {
        (int R, int G, int B)[] palette =
        {
            (255, 255, 255), (255, 0, 0), (0, 255, 0), (0, 0, 255),
            (255, 255, 0), (136, 0, 255), (0, 255, 255)
        };

        int best = 1;
        long bestDistance = long.MaxValue;
        for (int i = 0; i < palette.Length; i++)
        {
            int dr = r - palette[i].R;
            int dg = g - palette[i].G;
            int db = b - palette[i].B;
            long distance = (long)dr * dr + (long)dg * dg + (long)db * db;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = i + 1;
            }
        }

        return best;
    }

    public bool Apply(int zone, bool enabled, byte r, byte g, byte b, int brightness,
        int effect = 1, int speedIndex = 2)
    {
        if (zone != LightBarZone && zone != LogoZone)
        {
            LastError = "非法灯光 zone";
            return false;
        }

        lock (_gate)
        {
            brightness = Math.Clamp(brightness, 0, 100);

            // 本机 A 面 Logo 走主板 EC PWM，不是 USB Lettering Logo。
            // 参考 OpenRevo：EC Logo 不经过 048D:7001 的 zone 3，直接写 EC 寄存器。
            if (zone == LogoZone)
            {
                WriteLogoEc(enabled, r, g, b, brightness, effect);
                LastPacket = "EC Logo (0x767/0x7AB/0x7C5)";
                LastPackets = LastPacket;
                LastError = string.Empty;
                return true;
            }

            if (_bodyHandle == InvalidHandle)
            {
                Scan();
            }

            if (_bodyHandle == InvalidHandle)
            {
                LastError = "未找到灯带/Logo 的 ITE HID 接口";
                return false;
            }

            LastPackets = string.Empty;
            if (!SendZone(zone, enabled, r, g, b, brightness, effect, speedIndex))
            {
                // HID 句柄可能被系统重置；重扫一次再发。
                Scan();
                if (_bodyHandle == InvalidHandle ||
                    !SendZone(zone, enabled, r, g, b, brightness, effect, speedIndex))
                {
                    LastError = "写入灯带 HID 失败";
                    return false;
                }
            }

            LastError = string.Empty;
            return true;
        }
    }

    private bool SendZone(int zone, bool enabled, byte r, byte g, byte b, int brightness,
        int effect, int speedIndex)
    {
        byte cmd = zone == LightBarZone ? (byte)0x22 : (byte)0x23;

        // 关闭：官方/OpenRevo 用 effect=255 的单包，save=0，避免写 eFlash。
        if (!enabled || brightness <= 0)
        {
            return Send(0x08, cmd, 0xFF, 0x01, 0x32, 0x00, 0x00, 0x00);
        }

        int actual = MapEffect(zone, effect);

        // 硬件自带颜色的效果：彩虹呼吸、波浪、跑马，不灌色。
        // 对撞允许自选颜色，但硬件会循环 8 个色槽，必须把 8 个槽都写成同一颜色，
        // 否则未写入的槽会显示默认色，看起来就是“每次循环换一种颜色”。
        bool hardwareColor = effect is 20 or 3 or 9;
        bool collision = effect == 4;
        int slots = hardwareColor ? 0 : collision ? 8 : 1;
        byte colorIndex = (byte)(hardwareColor || collision ? 8 : 1);
        byte speed = (byte)SpeedMap[Math.Clamp(speedIndex, 0, 4)];
        byte direction = (byte)(zone == LightBarZone && actual == 3 ? 1 : 0);
        if (zone == LogoZone)
        {
            direction = 1; // 官方 Logo 包固定 byte7=1
        }

        for (int index = 1; index <= slots; index++)
        {
            if (!Send(0x14, (byte)zone, (byte)index, r, g, b, 0x00, 0x00))
            {
                return false;
            }

            System.Threading.Thread.Sleep(12);
        }

        // 7001 固件只认 0/25/50/75/100 五档亮度，发送任意 0–100 会让效果包被忽略。
        byte light = brightness switch
        {
            >= 88 => 100,
            >= 63 => 75,
            >= 38 => 50,
            _ => 25
        };

        byte[] packet = { 0x08, cmd, (byte)actual, speed, light, colorIndex, direction, 0x00 };
        if (!Send(packet))
        {
            return false;
        }

        // 官方对静态效果会再发一次，确保固件切换到静态。
        if (actual == 1)
        {
            System.Threading.Thread.Sleep(100);
            return Send(packet);
        }

        return true;
    }

    private static readonly int[] SpeedMap = { 10, 7, 5, 3, 1 };

    private static int MapEffect(int zone, int effect)
    {
        if (zone == LightBarZone)
        {
            return effect switch
            {
                20 => 2,          // 彩虹呼吸 -> 固件呼吸
                13 or 4 => 4,     // 对撞
                12 or 6 => 6,     // 流星
                10 => 6,          // 7001 灯条无点阵，官方映射为流星
                9 => 3,           // 跑马 -> 波浪，避免灯条黑屏
                14 => 3,
                _ => effect
            };
        }

        return effect switch
        {
            20 => 2,          // 彩虹呼吸
            13 or 4 => 4,     // 对撞
            12 or 6 => 6,     // 流星
            10 => 6,
            9 => 9,           // Logo 支持跑马
            _ => effect
        };
    }

    private bool Send(params byte[] payload)
    {
        if (_bodyHandle == InvalidHandle)
        {
            return false;
        }

        // 9 字节 feature report 的第 0 字节固定是 ReportID=0，命令从第 1 字节开始。
        var report = new byte[9];
        Array.Copy(payload, 0, report, 1, Math.Min(payload.Length, 8));
        LastPacket = BitConverter.ToString(report).Replace('-', ' ');
        LastPackets = LastPackets.Length == 0
            ? LastPacket
            : LastPackets + " | " + LastPacket;
        return HidD_SetFeature(_bodyHandle, report, report.Length);
    }

    /// <summary>
    /// EC Logo 写入，严格照 OpenRevo 的 sync_ec_logo：
    /// MODE_INDEX(0x7AB) bit0=支持位, bit5–7=亮度档；TRIGGER(0x767) bit7=多彩；
    /// RGB_CONTROL(0x7C5) 低 3 位=呼吸固定色号；RGB 寄存器 0–50。
    /// 只有单色 / 呼吸 / 多彩三种，官方同款。
    /// </summary>
    private void WriteLogoEc(bool enabled, byte r, byte g, byte b, int brightness, int effect)
    {
        if (_ec is not { IsOpen: true })
        {
            return;
        }

        _ec.TryRead(EcService.AddrLogoOnOff, out byte mode, out _);
        _ec.TryRead(EcService.AddrLogoCommit, out byte backlight, out _);
        _ec.TryRead(EcService.AddrLogoTrigger, out byte trigger, out _);
        _ec.TryRead(EcService.AddrFanCurveEnable, out byte rgbCtrl, out _);

        int brightnessIndex = brightness <= 0
            ? 0
            : brightness < 38 ? 1
            : brightness < 63 ? 2
            : brightness < 88 ? 3
            : 4;
        byte brightnessBits = brightnessIndex switch
        {
            1 => 32,
            2 => 64,
            3 => 96,
            4 => 128,
            _ => 0
        };

        if (!enabled || brightnessIndex == 0)
        {
            _ec.TryWrite(EcService.AddrLogoOnOff, (byte)((mode & 0x1F) | 0x01), out _);
            _ec.TryWrite(EcService.AddrLogoCommit, (byte)(backlight | 0x10), out _);
            _ec.TryWrite(EcService.AddrRgbRed, 0, out _);
            _ec.TryWrite(EcService.AddrRgbGreen, 0, out _);
            _ec.TryWrite(EcService.AddrRgbBlue, 0, out _);
            _ec.TryWrite(EcService.AddrLogoTrigger, (byte)(trigger & ~0x80), out _);
            _ec.TryWrite(EcService.AddrFanCurveEnable, (byte)(rgbCtrl & 0xF8), out _);
            return;
        }

        // UI 只保留单色(1) / 呼吸(2) / 多彩(其它)。
        int effectId = effect == 1 ? 1 : effect == 2 ? 2 : 20;
        if (effectId == 1)
        {
            _ec.TryWrite(EcService.AddrLogoTrigger, (byte)(trigger & ~0x80), out _);
            _ec.TryWrite(EcService.AddrFanCurveEnable, (byte)(rgbCtrl & 0xF8), out _);
            _ec.TryWrite(EcService.AddrRgbRed, ScaleTo50(r), out _);
            _ec.TryWrite(EcService.AddrRgbGreen, ScaleTo50(g), out _);
            _ec.TryWrite(EcService.AddrRgbBlue, ScaleTo50(b), out _);
        }
        else if (effectId == 2)
        {
            _ec.TryWrite(EcService.AddrLogoTrigger, (byte)(trigger & ~0x80), out _);
            _ec.TryWrite(EcService.AddrFanCurveEnable,
                (byte)((rgbCtrl & 0xF8) | PaletteCode(r, g, b)), out _);
        }
        else
        {
            _ec.TryWrite(EcService.AddrFanCurveEnable, (byte)(rgbCtrl & 0xF8), out _);
            _ec.TryWrite(EcService.AddrLogoTrigger, (byte)(trigger | 0x80), out _);
        }

        _ec.TryWrite(EcService.AddrLogoOnOff,
            (byte)((mode & 0x1F) | brightnessBits | 0x01), out _);
        _ec.TryWrite(EcService.AddrLogoCommit, (byte)(backlight | 0x10), out _);
    }

    private static byte ScaleTo50(byte value) =>
        (byte)Math.Clamp((int)Math.Round(value * 50.0 / 255.0), 0, 50);

    private static byte ScaleTo255(byte value) =>
        (byte)Math.Clamp((int)Math.Round(value * 255.0 / 50.0), 0, 255);

    // ── HID 枚举 ────────────────────────────────────────────────

    private void Scan()
    {
        CloseHandleInternal();
        LastError = string.Empty;
        HidD_GetHidGuid(out Guid hidGuid);

        IntPtr set = SetupDiGetClassDevsW(ref hidGuid, IntPtr.Zero, IntPtr.Zero,
            DigcfPresent | DigcfDeviceInterface);
        if (set == InvalidHandle)
        {
            BodyAvailable = false;
            LastError = "SetupDiGetClassDevs 失败";
            LastDiagnostic = "set=INVALID lastError=" + Marshal.GetLastWin32Error();
            return;
        }

        try
        {
            var diagnostic = new System.Text.StringBuilder();
            int interfaceCount = 0;
            var candidates = new List<(string Path, ushort Usage)>();
            for (uint index = 0; ; index++)
            {
                var iface = new SpDeviceInterfaceData
                {
                    cbSize = Marshal.SizeOf<SpDeviceInterfaceData>()
                };

                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, index, ref iface))
                {
                    break;
                }

                interfaceCount++;

                // 第一次调用按设计返回 false + ERROR_INSUFFICIENT_BUFFER，只取 required。
                // 旧实现把 false 当成失败，导致 41 个接口全部被跳过。
                SetupDiGetDeviceInterfaceDetailW(set, ref iface, IntPtr.Zero, 0,
                    out uint required, IntPtr.Zero);
                if (required == 0)
                {
                    continue;
                }

                IntPtr buffer = Marshal.AllocHGlobal((int)required);
                try
                {
                    // x64 的 SP_DEVICE_INTERFACE_DETAIL_DATA_W 头 8 字节，字符串从 offset 4 开始。
                    Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailW(set, ref iface, buffer, required,
                            out _, IntPtr.Zero))
                    {
                        continue;
                    }

                    string? path = Marshal.PtrToStringUni(buffer + 4);
                    if (string.IsNullOrWhiteSpace(path))
                    {
                        // 某些 Win11 版本的 x64 详情结构把字符串放在 offset 8。
                        path = Marshal.PtrToStringUni(buffer + 8);
                    }

                    if (string.IsNullOrWhiteSpace(path))
                    {
                        continue;
                    }

                    bool ite = path.IndexOf("vid_048d", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool capsOk = TryGetUsage(path, out ushort usage, out ushort usagePage,
                        out ushort featureLength, out ushort outputLength, out ushort inputLength);
                    if (ite && capsOk && featureLength == 9)
                    {
                        candidates.Add((path, usage));
                        diagnostic.Append($"\n  usage={usage} page=0x{usagePage:X4} out={outputLength} in={inputLength}");
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            (string Path, ushort Usage) body = candidates.Find(c => c.Usage == 2);
            if (body.Path is null)
            {
                body = candidates.Find(c => c.Usage == 3);
            }

            diagnostic.Append($"\n  interfaces={interfaceCount} candidates={candidates.Count}" +
                              $" chosenUsage={(body.Path is null ? "none" : body.Usage.ToString())}");
            LastDiagnostic = diagnostic.ToString();

            if (body.Path is null)
            {
                BodyAvailable = false;
                LastError = "未找到 Usage=2/3 的 ITE 灯带接口";
                return;
            }

            _bodyHandle = OpenPath(body.Path);
            BodyAvailable = _bodyHandle != InvalidHandle;
            if (!BodyAvailable)
            {
                LastError = "ITE 灯带接口打开失败";
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    private static bool TryGetUsage(string path, out ushort usage, out ushort usagePage,
        out ushort featureLength, out ushort outputLength, out ushort inputLength)
    {
        usage = 0;
        usagePage = 0;
        featureLength = 0;
        outputLength = 0;
        inputLength = 0;
        IntPtr handle = OpenPath(path);
        if (handle == InvalidHandle)
        {
            return false;
        }

        try
        {
            if (!HidD_GetPreparsedData(handle, out IntPtr preparsed))
            {
                return false;
            }

            try
            {
                var caps = new HidpCaps { Reserved = new ushort[17] };
                if (HidP_GetCaps(preparsed, ref caps) != HidpStatusSuccess)
                {
                    return false;
                }

                usage = caps.Usage;
                usagePage = caps.UsagePage;
                featureLength = caps.FeatureReportByteLength;
                outputLength = caps.OutputReportByteLength;
                inputLength = caps.InputReportByteLength;
                return true;
            }
            finally
            {
                HidD_FreePreparsedData(preparsed);
            }
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static IntPtr OpenPath(string path)
    {
        IntPtr handle = CreateFileW(path, GenericWrite, FileShareReadWrite,
            IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle == InvalidHandle)
        {
            handle = CreateFileW(path, GenericRead | GenericWrite, FileShareReadWrite,
                IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        }

        return handle;
    }

    private void CloseHandleInternal()
    {
        if (_bodyHandle != InvalidHandle)
        {
            CloseHandle(_bodyHandle);
            _bodyHandle = InvalidHandle;
        }

        BodyAvailable = false;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            CloseHandleInternal();
        }
    }

    // ── P/Invoke ────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidpCaps
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid guid);

    [DllImport("hid.dll")]
    private static extern bool HidD_GetPreparsedData(IntPtr handle, out IntPtr preparsed);

    [DllImport("hid.dll")]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsed);

    [DllImport("hid.dll")]
    private static extern bool HidD_SetFeature(IntPtr handle, byte[] report, int length);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsed, ref HidpCaps caps);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, IntPtr enumerator,
        IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo,
        ref Guid interfaceClassGuid, uint memberIndex, ref SpDeviceInterfaceData interfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set,
        ref SpDeviceInterfaceData interfaceData, IntPtr detailData, uint detailSize,
        out uint requiredSize, IntPtr devInfo);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string fileName, uint access, uint share,
        IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}

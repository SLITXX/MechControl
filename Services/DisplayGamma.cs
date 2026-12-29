using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace MechControl.Services;

/// <summary>
/// 显示器 Gamma Ramp 与 HDR 状态的轻量封装。
/// SetDeviceGammaRamp 只能写 256 级 LUT，独占全屏或部分驱动下可能被忽略。
/// </summary>
public static class DisplayGamma
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDeviceGammaRamp(IntPtr hdc, ushort[] ramp);

    /// <summary>单位曲线：R/G/B 都是 0..65535 线性。</summary>
    public static ushort[] CreateIdentityRamp()
    {
        var ramp = new ushort[768];
        for (int i = 0; i < 256; i++)
        {
            ushort value = (ushort)Math.Round(i / 255.0 * 65535.0);
            ramp[i] = value;
            ramp[256 + i] = value;
            ramp[512 + i] = value;
        }

        return ramp;
    }

    /// <summary>把 768 个 ushort（R 256 / G 256 / B 256）写到当前显示器 LUT。</summary>
    public static bool Apply(ushort[] ramp)
    {
        if (ramp is null || ramp.Length != 768)
        {
            return false;
        }

        IntPtr hdc = GetDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            return SetDeviceGammaRamp(hdc, ramp);
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, hdc);
        }
    }

    public static bool Reset() => Apply(CreateIdentityRamp());

    /// <summary>读取注册表判断当前是否开启 HDR；HDR 下 SDR 调色会被系统接管。</summary>
    public static bool IsHdrActive()
    {
        try
        {
            using RegistryKey? baseKey = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers\MonitorDataStore");
            if (baseKey is null)
            {
                return false;
            }

            foreach (string name in baseKey.GetSubKeyNames())
            {
                using RegistryKey? subKey = baseKey.OpenSubKey(name);
                if (subKey?.GetValue("HDREnabled") is int value && value == 1)
                {
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }
}

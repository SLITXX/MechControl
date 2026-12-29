namespace MechControl.Services;

/// <summary>
/// X6AR55（耀世 16 Ultra）风扇表。
/// 与官方控制中心 UserFanTables 的默认表逐项一致：
/// CPU 48–85°C、GPU 46–81°C，duty 0/60/70/80/100/110/120/140/160/180/200。
/// 官方四个性能模式共用同一张表，不再按模式封顶 duty。
/// </summary>
public static class FanDefaults
{
    private static readonly byte[] FactoryCpuUp =
    {
        48, 52, 56, 60, 64, 68, 72, 76, 80, 85, 255, 255, 255, 255, 255, 255
    };

    private static readonly byte[] FactoryCpuDown =
    {
        0, 46, 50, 54, 58, 62, 66, 70, 74, 78, 82, 255, 255, 255, 255, 255
    };

    private static readonly byte[] FactoryGpuUp =
    {
        46, 50, 54, 58, 62, 66, 70, 74, 78, 81, 255, 255, 255, 255, 255, 255
    };

    private static readonly byte[] FactoryGpuDown =
    {
        0, 44, 48, 52, 56, 60, 64, 68, 72, 76, 80, 255, 255, 255, 255, 255
    };

    private static readonly byte[] FactoryDuty =
    {
        0, 60, 70, 80, 100, 110, 120, 140, 160, 180, 200, 200, 200, 200, 200, 200
    };

    // ── 官方默认：四个性能模式共用同一张 0–200 原表，不做模式封顶 ──
    public static readonly byte[] OfficeCpuUp = FactoryCpuUp;
    public static readonly byte[] OfficeCpuDown = FactoryCpuDown;
    public static readonly byte[] OfficeCpuDuty = FactoryDuty;

    public static readonly byte[] OfficeGpuUp = FactoryGpuUp;
    public static readonly byte[] OfficeGpuDown = FactoryGpuDown;
    public static readonly byte[] OfficeGpuDuty = FactoryDuty;

    public static readonly byte[] CpuUp = FactoryCpuUp;
    public static readonly byte[] CpuDown = FactoryCpuDown;
    public static readonly byte[] CpuDuty = FactoryDuty;

    public static readonly byte[] GpuUp = FactoryGpuUp;
    public static readonly byte[] GpuDown = FactoryGpuDown;
    public static readonly byte[] GpuDuty = FactoryDuty;

    public static readonly byte[] TurboCpuUp = FactoryCpuUp;
    public static readonly byte[] TurboCpuDown = FactoryCpuDown;
    public static readonly byte[] TurboCpuDuty = FactoryDuty;

    public static readonly byte[] TurboGpuUp = FactoryGpuUp;
    public static readonly byte[] TurboGpuDown = FactoryGpuDown;
    public static readonly byte[] TurboGpuDuty = FactoryDuty;

    /// <summary>按模式（0 办公 / 1 均衡 / 2 狂暴）返回风扇表。</summary>
    public static EcService.FanTable ForMode(int mode)
    {
        var table = new EcService.FanTable();
        byte[] cpuUp, cpuDown, cpuDuty, gpuUp, gpuDown, gpuDuty;

        switch (mode)
        {
            case 0:
                cpuUp = OfficeCpuUp; cpuDown = OfficeCpuDown; cpuDuty = OfficeCpuDuty;
                gpuUp = OfficeGpuUp; gpuDown = OfficeGpuDown; gpuDuty = OfficeGpuDuty;
                break;
            case 2:
                cpuUp = TurboCpuUp; cpuDown = TurboCpuDown; cpuDuty = TurboCpuDuty;
                gpuUp = TurboGpuUp; gpuDown = TurboGpuDown; gpuDuty = TurboGpuDuty;
                break;
            default:
                cpuUp = CpuUp; cpuDown = CpuDown; cpuDuty = CpuDuty;
                gpuUp = GpuUp; gpuDown = GpuDown; gpuDuty = GpuDuty;
                break;
        }

        cpuUp.CopyTo(table.CpuUp, 0);
        cpuDown.CopyTo(table.CpuDown, 0);
        cpuDuty.CopyTo(table.CpuDuty, 0);
        gpuUp.CopyTo(table.GpuUp, 0);
        gpuDown.CopyTo(table.GpuDown, 0);
        gpuDuty.CopyTo(table.GpuDuty, 0);
        return table;
    }
}

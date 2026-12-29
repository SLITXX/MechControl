using System;
using System.Runtime.InteropServices;

namespace MechControl.Services;

/// <summary>
/// NVIDIA GPU 时钟偏移（NVAPI PStates20）。结构布局与 magic ID 来自 OpenRevo，已在同方平台验证。
/// 失败只返回错误码，不会修改其他状态。
/// </summary>
public sealed class GpuService : IDisposable
{
    private const int NvapiOk = 0;
    private const uint IdInitialize = 0x0150E828;
    private const uint IdEnumPhysicalGpus = 0xE5AC921F;
    private const uint IdSetPstates20 = 0x0F4DAE6B;
    private const uint IdGetPstates20 = 0x6FF81213;

    private const uint DomainGraphics = 0;
    private const uint DomainMemory = 4;

    private const int PstatesSizeV1 = 7316;
    private const uint PstatesVerV1 = 0x00011C94;
    private const int PstatesSizeV2 = 7416;
    private const uint PstatesVerV2 = 0x00021CF8;

    private delegate IntPtr QueryInterfaceFn(uint id);
    private delegate int InitializeFn();
    private delegate int EnumGpusFn([Out] IntPtr[] handles, out uint count);
    private delegate int SetPstatesFn(IntPtr gpu, IntPtr data);
    private delegate int GetPstatesFn(IntPtr gpu, IntPtr data);

    private readonly object _initGate = new();
    private IntPtr _lib;
    private IntPtr _gpu;
    private SetPstatesFn? _setPstates;
    private GetPstatesFn? _getPstates;

    public bool IsReady { get; private set; }
    public string LastError { get; private set; } = string.Empty;

    public bool Initialize()
    {
        if (IsReady)
        {
            return true;
        }

        lock (_initGate)
        {
            return IsReady || InitializeCore();
        }
    }

    private bool InitializeCore()
    {
        try
        {
            _lib = NativeLibrary.Load("nvapi64.dll");
            IntPtr queryPtr = NativeLibrary.GetExport(_lib, "nvapi_QueryInterface");
            var query = Marshal.GetDelegateForFunctionPointer<QueryInterfaceFn>(queryPtr);

            IntPtr initPtr = query(IdInitialize);
            if (initPtr == IntPtr.Zero)
            {
                LastError = "NvAPI_Initialize 入口不存在";
                return false;
            }

            var init = Marshal.GetDelegateForFunctionPointer<InitializeFn>(initPtr);
            int initResult = init();
            if (initResult != NvapiOk)
            {
                LastError = $"NvAPI_Initialize 返回 {initResult}";
                return false;
            }

            IntPtr enumPtr = query(IdEnumPhysicalGpus);
            if (enumPtr == IntPtr.Zero)
            {
                LastError = "NvAPI_EnumPhysicalGPUs 入口不存在";
                return false;
            }

            var enumGpus = Marshal.GetDelegateForFunctionPointer<EnumGpusFn>(enumPtr);
            var handles = new IntPtr[64];
            int enumResult = enumGpus(handles, out uint count);
            if (enumResult != NvapiOk || count == 0)
            {
                LastError = $"未找到 NVIDIA GPU（{enumResult}）";
                return false;
            }

            _gpu = handles[0];

            IntPtr setPtr = query(IdSetPstates20);
            if (setPtr == IntPtr.Zero)
            {
                LastError = "NvAPI_GPU_SetPstates20 入口不存在";
                return false;
            }

            _setPstates = Marshal.GetDelegateForFunctionPointer<SetPstatesFn>(setPtr);

            // 读回是可选的：入口不存在时 Set 仍然可用，只显示“读取失败”。
            IntPtr getPtr = query(IdGetPstates20);
            _getPstates = getPtr == IntPtr.Zero
                ? null
                : Marshal.GetDelegateForFunctionPointer<GetPstatesFn>(getPtr);

            IsReady = true;
            LastError = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
    }

    /// <summary>设置核心/显存时钟偏移（MHz）。传 0,0 恢复默认。</summary>
    public bool SetClockOffsets(int coreMhz, int memoryMhz, out string log)
    {
        log = string.Empty;
        if (!Initialize() || _setPstates is null)
        {
            log = $"NVAPI 不可用：{LastError}";
            return false;
        }

        int coreResult = ApplyOffset(DomainGraphics, coreMhz);
        if (coreResult != NvapiOk)
        {
            log = $"核心偏移写入失败，NVAPI 错误 {coreResult}";
            return false;
        }

        int memResult = ApplyOffset(DomainMemory, memoryMhz);
        if (memResult != NvapiOk)
        {
            log = $"显存偏移写入失败，NVAPI 错误 {memResult}（核心已生效）";
            return false;
        }

        log = $"GPU 偏移已应用：核心 {coreMhz:+0;-0;0} MHz / 显存 {memoryMhz:+0;-0;0} MHz";
        return true;
    }

    /// <summary>
    /// 读回驱动当前 P0 的核心 / 显存偏移（MHz）。纯只读，不写任何寄存器。
    /// NVAPI 返回的结构里 P0 的时钟项从 u32[6] 开始，每项 11 个 u32：
    /// domainId 在项内 +1、freqDelta_kHz 在 +4。
    /// </summary>
    public bool TryGetClockOffsets(out int coreMhz, out int memoryMhz, out string log)
    {
        coreMhz = 0;
        memoryMhz = 0;
        log = string.Empty;

        if (!Initialize() || _getPstates is null)
        {
            log = $"NVAPI 读取不可用：{LastError}";
            return false;
        }

        var data = new byte[PstatesSizeV2];
        BitConverter.GetBytes(PstatesVerV2).CopyTo(data, 0);
        BitConverter.GetBytes(1).CopyTo(data, 2 * 4);   // numPstates
        BitConverter.GetBytes(2).CopyTo(data, 3 * 4);   // numClocks：核心 + 显存

        IntPtr buffer = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, buffer, data.Length);
            int result = _getPstates(_gpu, buffer);
            if (result != NvapiOk)
            {
                log = $"读取 Pstates20 失败，NVAPI 错误 {result}";
                return false;
            }

            Marshal.Copy(buffer, data, 0, data.Length);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        int clocks = BitConverter.ToInt32(data, 3 * 4);
        const int firstClock = 6;
        const int clockStride = 11;
        bool coreFound = false;
        bool memoryFound = false;

        for (int i = 0; i < clocks; i++)
        {
            int entry = firstClock + i * clockStride;
            if ((entry + 5) * 4 > data.Length)
            {
                break;
            }

            int domain = BitConverter.ToInt32(data, (entry + 1) * 4);
            int mhz = (int)Math.Round(BitConverter.ToInt32(data, (entry + 4) * 4) / 1000.0);
            if (mhz is < -2000 or > 2000)
            {
                continue;
            }

            if (domain == (int)DomainGraphics && !coreFound)
            {
                coreMhz = mhz;
                coreFound = true;
            }
            else if (domain == (int)DomainMemory && !memoryFound)
            {
                memoryMhz = mhz;
                memoryFound = true;
            }
        }

        if (coreFound && memoryFound)
        {
            return true;
        }

        // 驱动结构变化时的兜底：在 P0 区域按 (domainId, +3 处的 delta) 扫描。
        for (int i = 4; i < 200 && (i + 4) * 4 <= data.Length; i++)
        {
            int domain = BitConverter.ToInt32(data, i * 4);
            int mhz = (int)Math.Round(BitConverter.ToInt32(data, (i + 3) * 4) / 1000.0);
            if (mhz is < -2000 or > 2000)
            {
                continue;
            }

            if (domain == (int)DomainGraphics && !coreFound)
            {
                coreMhz = mhz;
                coreFound = true;
            }
            else if (domain == (int)DomainMemory && !memoryFound)
            {
                memoryMhz = mhz;
                memoryFound = true;
            }
        }

        if (coreFound && memoryFound)
        {
            return true;
        }

        log = "Pstates20 结构不匹配，未找到核心/显存偏移项";
        return false;
    }

    private int ApplyOffset(uint domain, int deltaMhz)
    {
        int size = domain == DomainMemory ? PstatesSizeV1 : PstatesSizeV2;
        uint version = domain == DomainMemory ? PstatesVerV1 : PstatesVerV2;

        var data = new byte[size];
        BitConverter.GetBytes(version).CopyTo(data, 0);          // u32[0] version
        BitConverter.GetBytes(1).CopyTo(data, 2 * 4);            // u32[2] numPstates
        BitConverter.GetBytes(1).CopyTo(data, 3 * 4);            // u32[3] numClocks
        BitConverter.GetBytes(domain).CopyTo(data, 7 * 4);       // u32[7] domainId
        BitConverter.GetBytes(deltaMhz * 1000).CopyTo(data, 10 * 4); // i32[10] freqDelta_kHz

        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.Copy(data, 0, buffer, size);
            return _setPstates!(_gpu, buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public void Dispose()
    {
        if (_lib != IntPtr.Zero)
        {
            try
            {
                NativeLibrary.Free(_lib);
            }
            catch
            {
            }

            _lib = IntPtr.Zero;
        }

        IsReady = false;
    }
}

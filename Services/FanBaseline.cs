using System;
using System.IO;
using System.Text.Json;

namespace MechControl.Services;

/// <summary>
/// 风扇曲线基线：首次读取 EC 时保存用户机器的原始曲线，
/// “恢复出厂曲线”优先恢复这份备份（而不是社区采集的表）。
/// </summary>
public static class FanBaseline
{
    private static readonly string Folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MechControl");

    private static readonly string FilePath = Path.Combine(Folder, "fan_baseline.json");

    private sealed class Model
    {
        public int[] CpuUp { get; set; } = Array.Empty<int>();
        public int[] CpuDown { get; set; } = Array.Empty<int>();
        public int[] CpuDuty { get; set; } = Array.Empty<int>();
        public int[] GpuUp { get; set; } = Array.Empty<int>();
        public int[] GpuDown { get; set; } = Array.Empty<int>();
        public int[] GpuDuty { get; set; } = Array.Empty<int>();
    }

    public static bool Exists => File.Exists(FilePath);

    public static void Save(EcService.FanTable table)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Folder);
            var model = new Model
            {
                CpuUp = ToInts(table.CpuUp),
                CpuDown = ToInts(table.CpuDown),
                CpuDuty = ToInts(table.CpuDuty),
                GpuUp = ToInts(table.GpuUp),
                GpuDown = ToInts(table.GpuDown),
                GpuDuty = ToInts(table.GpuDuty)
            };

            File.WriteAllText(FilePath, JsonSerializer.Serialize(model,
                new JsonSerializerOptions { WriteIndented = false }));
        }
        catch
        {
        }
    }

    public static EcService.FanTable? Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return null;
            }

            var model = JsonSerializer.Deserialize<Model>(File.ReadAllText(FilePath));
            if (model is null || model.CpuDuty.Length != 16 || model.GpuDuty.Length != 16)
            {
                return null;
            }

            var table = new EcService.FanTable();
            ToBytes(model.CpuUp, table.CpuUp);
            ToBytes(model.CpuDown, table.CpuDown);
            ToBytes(model.CpuDuty, table.CpuDuty);
            ToBytes(model.GpuUp, table.GpuUp);
            ToBytes(model.GpuDown, table.GpuDown);
            ToBytes(model.GpuDuty, table.GpuDuty);
            return table;
        }
        catch
        {
            return null;
        }
    }

    private static int[] ToInts(byte[] values)
    {
        var result = new int[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            result[i] = values[i];
        }

        return result;
    }

    private static void ToBytes(int[] source, byte[] target)
    {
        for (int i = 0; i < target.Length; i++)
        {
            target[i] = i < source.Length ? (byte)Math.Clamp(source[i], 0, 255) : (byte)0;
        }
    }
}

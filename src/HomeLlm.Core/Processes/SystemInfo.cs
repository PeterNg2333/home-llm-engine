using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace HomeLlm.Core.Processes;

public sealed record RamInfo(double UsedGib, double TotalGib, double AvailableGib);

public sealed record GpuInfo(double UsedGib, double TotalGib, double? Utilization = null, double? TemperatureC = null, double? PowerW = null, string? Name = null);

public static class SystemInfo
{
    static readonly Lock GpuGate = new();
    static GpuInfo? gpu;
    static DateTime gpuAt;

    public static RamInfo Ram()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status))
        {
            throw new Win32Exception();
        }
        var total = status.TotalPhys / (double)(1L << 30);
        var available = status.AvailPhys / (double)(1L << 30);
        return new RamInfo(Math.Round(total - available, 2), Math.Round(total, 2), Math.Round(available, 2));
    }

    public static GpuInfo? Gpu()
    {
        lock (GpuGate)
        {
            if (DateTime.UtcNow - gpuAt > TimeSpan.FromSeconds(2))
            {
                gpu = QueryGpu();
                gpuAt = DateTime.UtcNow;
            }
            return gpu;
        }
    }

    static GpuInfo? QueryGpu()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("nvidia-smi", "--query-gpu=memory.used,memory.total,utilization.gpu,temperature.gpu,power.draw,name --format=csv,noheader,nounits")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (process is null)
            {
                return null;
            }
            var output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(5000))
            {
                process.Kill();
                return null;
            }
            return ParseGpu(output);
        }
        catch (Exception error) when (error is Win32Exception or FormatException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    internal static GpuInfo ParseGpu(string output)
    {
        var values = output.Split('\n')[0].Split(',').Select(v => v.Trim()).ToArray();
        return new GpuInfo(
            Math.Round(double.Parse(values[0], CultureInfo.InvariantCulture) / 1024, 2),
            Math.Round(double.Parse(values[1], CultureInfo.InvariantCulture) / 1024, 2),
            Optional(values, 2),
            Optional(values, 3),
            Optional(values, 4),
            values.Length > 5 && values[5].Length > 0 ? values[5] : null);
    }

    static double? Optional(string[] values, int index) =>
        index < values.Length && double.TryParse(values[index], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}

using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;

namespace NostromoInfoPanel;

/// <summary>
/// Collects the panel's readings. A null value means "unavailable"; the panel shows it as "--".
/// CPU temperature and power need admin rights, so they come from the sensor service. The library's own CPU
/// support stays off here: without admin it adds several seconds to startup and yields nothing useful.
/// </summary>
public sealed class SensorReader : IDisposable
{
    private const double BytesPerMegabyte = 1_000_000;

    private readonly Computer _computer = new()
    {
        IsGpuEnabled = true,
        IsMemoryEnabled = true,
    };
    private readonly CpuPipeClient _cpuService = new();
    private readonly PerformanceCounter? _cpuPerformance = Counter("Processor Information", "% Processor Performance");
    private readonly PerformanceCounter? _cpuUtility = Counter("Processor Information", "% Processor Utility"); // as in Task Manager
    private readonly PerformanceCounter? _diskIdle = Counter("PhysicalDisk", "% Idle Time");
    private readonly double _cpuBaseGhz =
        Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "~MHz", 0) is int mhz ? mhz / 1000.0 : 0;
    private Dictionary<string, (long Received, long Sent)> _network = [];
    private long _networkTime;

    public SensorReader() => _computer.Open();

    public string? CpuName { get; } =
        (Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) as string)?.Trim();

    public string? GpuName => Gpu?.Name;

    private IHardware? Gpu =>
        _computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.GpuNvidia)
        ?? _computer.Hardware.FirstOrDefault(h => h.HardwareType is HardwareType.GpuAmd or HardwareType.GpuIntel);

    public Dictionary<string, double?> Read()
    {
        foreach (var h in _computer.Hardware) h.Update();

        var gpu = Gpu;
        var memory = _computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Memory && h.Name != "Virtual Memory");
        var (down, up) = ReadNetwork();

        return new()
        {
            ["cpuTemp"] = _cpuService.Temperature,
            ["cpuLoad"] = Percent(Next(_cpuUtility)),
            ["cpuClock"] = Positive(Next(_cpuPerformance) / 100 * _cpuBaseGhz),
            ["cpuPower"] = _cpuService.Power,
            ["gpuTemp"] = Positive(Value(gpu, SensorType.Temperature, "GPU Core")),
            ["gpuLoad"] = Value(gpu, SensorType.Load, "GPU Core"),
            ["gpuClock"] = Positive(Value(gpu, SensorType.Clock, "GPU Core") / 1000),
            ["gpuPower"] = Positive(Value(gpu, SensorType.Power, "GPU Package", "GPU Core")),
            ["vram"] = Value(gpu, SensorType.Load, "GPU Memory"),
            ["memory"] = Value(memory, SensorType.Load, "Memory"),
            ["diskLoad"] = Percent(100 - Next(_diskIdle)),
            ["diskTemp"] = DiskTemperature.ReadHottest(),
            ["netDown"] = down,
            ["netUp"] = up,
            ["uptime"] = Environment.TickCount64 / 1000.0,
        };
    }

    public string Describe()
    {
        var text = new StringBuilder();
        foreach (var hardware in _computer.Hardware)
        {
            text.AppendLine($"{hardware.HardwareType}: {hardware.Name}");
            foreach (var s in hardware.Sensors)
                text.AppendLine($"    {s.SensorType,-12} {s.Name,-32} {s.Value?.ToString("0.##") ?? "null"}");
        }
        return text.ToString();
    }

    public void Dispose()
    {
        _cpuService.Dispose();
        _cpuPerformance?.Dispose();
        _cpuUtility?.Dispose();
        _diskIdle?.Dispose();
        _computer.Close();
    }

    private static double? Value(IHardware? hardware, SensorType type, params string[] names)
    {
        foreach (var name in names)
        {
            var value = hardware?.Sensors.FirstOrDefault(s => s.SensorType == type && s.Name == name)?.Value;
            if (value is { } v && float.IsFinite(v)) return v;
        }
        return null;
    }

    // Boosted clocks can push the CPU counter past 100.
    private static double? Percent(double? value) => value is { } v ? Math.Clamp(v, 0, 100) : null;

    // The library can report 0 for a sensor it fails to read, which is never a real reading here.
    private static double? Positive(double? value) => value > 0 ? value : null;

    // Megabytes per second on the busiest adapter. Summing adapters would count VPN traffic twice.
    private (double? Down, double? Up) ReadNetwork()
    {
        var now = Stopwatch.GetTimestamp();
        var current = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(n => (n.Id, Stats: n.GetIPStatistics()))
            .ToDictionary(n => n.Id, n => (n.Stats.BytesReceived, n.Stats.BytesSent));
        var (previous, seconds) = (_network, Stopwatch.GetElapsedTime(_networkTime, now).TotalSeconds);
        (_network, _networkTime) = (current, now);

        var rates = current
            .Where(n => previous.ContainsKey(n.Key))
            .Select(n => (
                Down: Math.Max(0, n.Value.BytesReceived - previous[n.Key].Received) / seconds / BytesPerMegabyte,
                Up: Math.Max(0, n.Value.BytesSent - previous[n.Key].Sent) / seconds / BytesPerMegabyte))
            .ToList();
        if (rates.Count == 0) return (null, null);
        var busiest = rates.MaxBy(r => r.Down + r.Up);
        return (busiest.Down, busiest.Up);
    }

    private static PerformanceCounter? Counter(string category, string name)
    {
        try
        {
            var counter = new PerformanceCounter(category, name, "_Total", readOnly: true);
            counter.NextValue(); // the first sample is always 0
            return counter;
        }
        catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return null; // counters can be disabled or corrupted on some PCs
        }
    }

    private static double? Next(PerformanceCounter? counter)
    {
        try { return counter?.NextValue(); }
        catch (InvalidOperationException) { return null; }
    }
}

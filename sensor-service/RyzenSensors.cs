using System.ComponentModel;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Logging;

namespace NostromoInfoPanel;

/// <summary>
/// Reads package temperature and power from an AMD Ryzen CPU through PawnIO.
/// It uses only the read functions of one PawnIO module. LibreHardwareMonitor's full CPU update is
/// avoided on purpose: it moves onto every CPU thread in turn, which can stall for seconds on a busy PC.
/// </summary>
internal sealed class RyzenSensors(ILogger log) : IDisposable
{
    // Register names and layouts as in LibreHardwareMonitor's Amd17Cpu and Linux's k10temp.
    private const uint TemperatureRegister = 0x00059800;
    private const uint TemperatureOffsetFlag = 0x80000;
    private const uint PowerUnitMsr = 0xC0010299;
    private const uint PackageEnergyMsr = 0xC001029B;
    private static readonly TimeSpan BusTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaxPowerWindow = TimeSpan.FromSeconds(10);

    private PawnIoReader? _registers; // opened at the first read, and retried while that fails
    private bool _failureLogged;
    private readonly Mutex _pciBus = OpenPciBusLock();
    private uint _lastEnergy;
    private long _lastEnergyTime; // 0 until the first sample

    /// <summary>Returns null if the temperature couldn't be read this time. Power alone may be missing (NaN).</summary>
    public CpuReading? Read()
    {
        if (!Open()) return null;
        var power = ReadPower(); // always sampled, so the next one has a recent starting point
        if (ReadTemperature() is not { } temperature) return null;

        // Whole numbers only: precise power readings can leak what other programs are doing.
        return new(Math.Round(temperature), Math.Round(power ?? double.NaN));
    }

    private bool Open()
    {
        try
        {
            _registers ??= new();
            return true;
        }
        catch (Win32Exception e)
        {
            if (!_failureLogged) log.LogWarning("PawnIO can't be used: {Reason}", e.Message);
            _failureLogged = true;
            return false;
        }
    }

    private double? ReadTemperature()
    {
        // Selecting the register and reading it are two steps, so hold the lock other monitoring tools also use.
        try
        {
            if (!_pciBus.WaitOne(BusTimeout)) return null;
        }
        catch (AbandonedMutexException) { } // another tool crashed while holding it; it is ours now

        uint? read;
        try { read = _registers!.ReadSmn(TemperatureRegister); }
        finally { _pciBus.ReleaseMutex(); }

        if (read is not { } raw || raw == 0) return null;
        var celsius = (raw >> 21) * 0.125 - ((raw & TemperatureOffsetFlag) != 0 ? 49 : 0);
        return celsius is > 0 and < 150 ? celsius : null;
    }

    // The CPU counts energy used; power is how fast that count rises.
    private double? ReadPower()
    {
        if (_registers!.ReadMsr(PowerUnitMsr) is not { } unit || unit == 0) return null;
        if (_registers.ReadMsr(PackageEnergyMsr) is not { } counter) return null;
        var energy = (uint)counter; // the upper half is unused

        var now = Stopwatch.GetTimestamp();
        var (previous, since) = (_lastEnergy, _lastEnergyTime);
        (_lastEnergy, _lastEnergyTime) = (energy, now);
        var elapsed = Stopwatch.GetElapsedTime(since, now);
        if (since == 0 || elapsed > MaxPowerWindow) return null; // no recent sample to compare with

        var joules = unchecked(energy - previous) * Math.Pow(0.5, (int)(unit >> 8) & 0x1F); // the 32-bit counter wraps around
        var watts = joules / elapsed.TotalSeconds;
        return watts is > 0 and < 2000 ? watts : null;
    }

    private static Mutex OpenPciBusLock()
    {
        // The name and open access are a convention shared by hardware monitoring tools.
        var security = new MutexSecurity();
        security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.WorldSid, null), MutexRights.FullControl, AccessControlType.Allow));
        return MutexAcl.Create(false, @"Global\Access_PCI", out _, security);
    }

    public void Dispose()
    {
        _registers?.Dispose();
        _pciBus.Dispose();
    }
}

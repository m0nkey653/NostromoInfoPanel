using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using LibreHardwareMonitor.PawnIo;
using Microsoft.Win32.SafeHandles;

namespace NostromoInfoPanel;

/// <summary>
/// Reads AMD CPU registers through PawnIO, using the signed module that ships with LibreHardwareMonitor.
/// That library opens the driver for writing too, which Windows refuses because this service is write-restricted.
/// Here it is opened for reading only, and only the module's two read functions can be called.
/// </summary>
internal sealed partial class PawnIoReader : IDisposable
{
    private const string Device = @"\\?\GLOBALROOT\Device\PawnIO";
    private const string Module = "LibreHardwareMonitor.Resources.PawnIo.AMDFamily17.bin";
    private const uint GenericRead = 0x80000000, ShareReadWrite = 3, OpenExisting = 3;
    private const uint LoadModule = (41394u << 16) | (0x821 << 2);
    private const uint RunFunction = (41394u << 16) | (0x841 << 2);
    private const int NameLength = 32;

    private readonly SafeFileHandle _driver;

    /// <summary>Throws Win32Exception if the driver is missing or refuses.</summary>
    public PawnIoReader()
    {
        using var resource = typeof(AmdFamily17).Assembly.GetManifestResourceStream(Module)
            ?? throw new InvalidOperationException($"{Module} is missing from LibreHardwareMonitor");
        var module = new byte[resource.Length];
        resource.ReadExactly(module);

        _driver = CreateFileW(Device, GenericRead, ShareReadWrite, 0, OpenExisting, 0, 0);
        if (_driver.IsInvalid) throw new Win32Exception();
        if (DeviceIoControl(_driver, LoadModule, module, module.Length, null, 0, out _, 0)) return;
        var error = new Win32Exception();
        _driver.Dispose();
        throw error;
    }

    /// <summary>Reads a model-specific register, or returns null if that fails.</summary>
    public ulong? ReadMsr(uint register) => Run("ioctl_read_msr", register);

    /// <summary>Reads a system management register, or returns null if that fails. Hold the PCI bus lock.</summary>
    public uint? ReadSmn(uint register) => (uint?)Run("ioctl_read_smn", register);

    // The input is the function's name, padded, then its argument.
    private ulong? Run(string function, uint argument)
    {
        var input = new byte[NameLength + sizeof(ulong)];
        Encoding.ASCII.GetBytes(function, input);
        BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(NameLength), argument);
        var output = new byte[sizeof(ulong)];
        return DeviceIoControl(_driver, RunFunction, input, input.Length, output, output.Length, out var length, 0) && length == output.Length
            ? BinaryPrimitives.ReadUInt64LittleEndian(output)
            : null;
    }

    public void Dispose() => _driver.Dispose();

    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputLength,
        [Out] byte[]? output, int outputLength, out int returned, nint overlapped);
}

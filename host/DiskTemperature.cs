using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NostromoInfoPanel;

/// <summary>Reads drive temperatures through Windows' storage query, which needs no admin rights.</summary>
internal static partial class DiskTemperature
{
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint StorageDeviceTemperatureProperty = 52;
    private const int MaxDrives = 16;

    // STORAGE_TEMPERATURE_DATA_DESCRIPTOR: InfoCount at 12, then 12-byte-plus entries from 24
    // whose temperature (Celsius, 16-bit) follows a 16-bit index.
    private const int InfoCountOffset = 12;
    private const int FirstTemperatureOffset = 26;

    public static double? ReadHottest()
    {
        double? hottest = null;
        for (var i = 0; i < MaxDrives; i++)
            if (Read(i) is { } t && !(hottest >= t)) hottest = t;
        return hottest;
    }

    private static double? Read(int drive)
    {
        // Zero desired access: enough for this query, and doesn't require elevation.
        using var handle = CreateFile($@"\\.\PhysicalDrive{drive}", 0, 3 /* share read+write */, 0, 3 /* open existing */, 0, 0);
        if (handle.IsInvalid) return null;

        var query = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(query, StorageDeviceTemperatureProperty);
        var result = new byte[512];
        if (!DeviceIoControl(handle, IoctlStorageQueryProperty, query, query.Length, result, result.Length, out var length, 0)) return null;
        if (length < FirstTemperatureOffset + 2 || BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(InfoCountOffset)) == 0) return null;

        var celsius = BinaryPrimitives.ReadInt16LittleEndian(result.AsSpan(FirstTemperatureOffset));
        return celsius is > 0 and < 150 ? celsius : null;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, nint overlapped);
}

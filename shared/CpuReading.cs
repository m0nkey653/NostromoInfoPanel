using System.Buffers.Binary;

namespace NostromoInfoPanel;

/// <summary>
/// The only message the sensor service sends: two numbers, always 16 bytes.
/// NaN means the reading is unavailable.
/// </summary>
internal readonly record struct CpuReading(double Temperature, double Power)
{
    public const string PipeName = "NostromoInfoPanel.CpuSensors";
    public const int Size = 16;

    public byte[] ToBytes()
    {
        var bytes = new byte[Size];
        BinaryPrimitives.WriteDoubleLittleEndian(bytes, Temperature);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(8), Power);
        return bytes;
    }

    public static CpuReading FromBytes(ReadOnlySpan<byte> bytes) =>
        new(BinaryPrimitives.ReadDoubleLittleEndian(bytes), BinaryPrimitives.ReadDoubleLittleEndian(bytes[8..]));
}

using System.Runtime.InteropServices;
using System.Text;

namespace TaikoMapper.Ml.Runtime.Weights;

/// <summary>One named float32 tensor from a saved model: its shape and its values (row-major).</summary>
public sealed record WeightTensor(string Name, long[] Shape, float[] Values);

/// <summary>
/// Reads the file TorchSharp's <c>Module.save</c> writes, without TorchSharp: an entry count, then for each
/// parameter its name, element type, shape and raw little-endian values. Counts, type codes and dimensions
/// are LEB128 varints; names use <see cref="BinaryWriter"/>'s length-prefixed UTF-8. Only float32 is
/// supported — the style model is float32 throughout.
/// </summary>
public static class StateDictReader
{
    private const long Float32TypeCode = 6; // TorchSharp ScalarType.Float32
    private const int MaxRank = 8;

    public static IReadOnlyDictionary<string, WeightTensor> Read(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        using var stream = File.OpenRead(path);
        return Read(stream);
    }

    public static IReadOnlyDictionary<string, WeightTensor> Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!BitConverter.IsLittleEndian)
            throw new PlatformNotSupportedException("Model weights are stored little-endian.");

        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var count = ReadVarint(reader);
        var tensors = new Dictionary<string, WeightTensor>(StringComparer.Ordinal);

        for (var i = 0L; i < count; i++)
        {
            var name = reader.ReadString();
            var typeCode = ReadVarint(reader);
            if (typeCode != Float32TypeCode)
                throw new InvalidDataException($"Weight '{name}' has element type {typeCode}; only float32 ({Float32TypeCode}) is supported.");

            var rank = ReadVarint(reader);
            if (rank is < 0 or > MaxRank)
                throw new InvalidDataException($"Weight '{name}' has an invalid rank ({rank}).");

            var shape = new long[rank];
            var length = 1L;
            for (var d = 0; d < rank; d++)
            {
                shape[d] = ReadVarint(reader);
                length *= shape[d];
                if (length > Array.MaxLength)
                    throw new InvalidDataException($"Weight '{name}' is too large.");
            }

            var values = new float[length];
            ReadExactly(reader, MemoryMarshal.AsBytes(values.AsSpan()));
            tensors[name] = new WeightTensor(name, shape, values);
        }

        return tensors;
    }

    private static void ReadExactly(BinaryReader reader, Span<byte> destination)
    {
        while (destination.Length > 0)
        {
            var read = reader.Read(destination);
            if (read == 0)
                throw new EndOfStreamException("Model weights end before all values were read.");
            destination = destination[read..];
        }
    }

    private static long ReadVarint(BinaryReader reader)
    {
        var result = 0L;
        for (var shift = 0; shift < 64; shift += 7)
        {
            var b = reader.ReadByte();
            result |= (long)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return result;
        }
        throw new InvalidDataException("Malformed varint in model weights.");
    }
}

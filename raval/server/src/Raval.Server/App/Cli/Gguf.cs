using System.Text;

namespace Raval.App.Install;

/// <summary>The metadata of a GGUF model file that the models manifest needs.</summary>
internal sealed record GgufInfo(
    uint Version,
    long TensorCount,
    string? Architecture,
    string? Name,
    string? License,
    long? ContextLength,
    int? PoolingType,
    IReadOnlyDictionary<string, object?> Values);

/// <summary>
/// Reads the key/value header of a GGUF file (llama.cpp's model format, little-endian, versions 2 and 3) without
/// loading the model: arrays (the tokenizer's vocabulary) are skipped, scalars and strings are kept.
/// </summary>
internal static class Gguf
{
    public const uint Magic = 0x46554747; // "GGUF"
    private const int MaxString = 64 * 1024 * 1024;

    public static GgufInfo ReadFile(string path)
    {
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        return Read(s);
    }

    public static GgufInfo Read(Stream stream)
    {
        using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (r.ReadUInt32() != Magic) throw new InvalidDataException("not a GGUF file (magic number)");
        var version = r.ReadUInt32();
        if (version is < 2 or > 3)
            throw new InvalidDataException(version > 0xFFFF ? "big-endian GGUF files are not supported" : $"GGUF version {version} is not supported");
        var tensors = r.ReadUInt64();
        var count = r.ReadUInt64();
        if (count > 1_000_000) throw new InvalidDataException($"GGUF header claims {count} metadata entries");
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (ulong i = 0; i < count; i++)
        {
            var key = ReadString(r);
            var type = r.ReadUInt32();
            var value = ReadValue(r, type, 0);
            if (type != 9) values[key] = value;
        }
        var arch = values.GetValueOrDefault("general.architecture") as string;
        long? ctx = arch is not null && values.TryGetValue(arch + ".context_length", out var c) ? AsLong(c) : null;
        int? pooling = arch is not null && values.TryGetValue(arch + ".pooling_type", out var p) ? (int?)AsLong(p) : null;
        return new GgufInfo(version, (long)Math.Min(tensors, long.MaxValue), arch,
            values.GetValueOrDefault("general.name") as string, values.GetValueOrDefault("general.license") as string, ctx, pooling, values);
    }

    private static long? AsLong(object? v) => v switch
    {
        byte b => b, sbyte sb => sb, ushort us => us, short s => s, uint ui => ui, int i => i,
        ulong ul => ul > long.MaxValue ? long.MaxValue : (long)ul, long l => l,
        float f => (long)f, double d => (long)d,
        _ => null,
    };

    private static string ReadString(BinaryReader r)
    {
        var len = r.ReadUInt64();
        if (len > MaxString) throw new InvalidDataException($"GGUF string of {len} bytes");
        var bytes = r.ReadBytes((int)len);
        if (bytes.Length != (int)len) throw new EndOfStreamException();
        return Encoding.UTF8.GetString(bytes);
    }

    private static void Skip(BinaryReader r, long bytes)
    {
        if (bytes <= 0) return;
        var s = r.BaseStream;
        if (s.CanSeek)
        {
            if (s.Position + bytes > s.Length) throw new EndOfStreamException();
            s.Seek(bytes, SeekOrigin.Current);
            return;
        }
        var buffer = new byte[Math.Min(bytes, 1 << 16)];
        while (bytes > 0)
        {
            var n = s.Read(buffer, 0, (int)Math.Min(bytes, buffer.Length));
            if (n <= 0) throw new EndOfStreamException();
            bytes -= n;
        }
    }

    private static int FixedSize(uint type) => type switch
    {
        0 or 1 or 7 => 1,
        2 or 3 => 2,
        4 or 5 or 6 => 4,
        10 or 11 or 12 => 8,
        _ => 0,
    };

    private static object? ReadValue(BinaryReader r, uint type, int depth)
    {
        switch (type)
        {
            case 0: return r.ReadByte();
            case 1: return r.ReadSByte();
            case 2: return r.ReadUInt16();
            case 3: return r.ReadInt16();
            case 4: return r.ReadUInt32();
            case 5: return r.ReadInt32();
            case 6: return r.ReadSingle();
            case 7: return r.ReadByte() != 0;
            case 8: return ReadString(r);
            case 9:
            {
                if (depth > 4) throw new InvalidDataException("GGUF arrays nested too deeply");
                var itemType = r.ReadUInt32();
                var n = r.ReadUInt64();
                if (n > int.MaxValue) throw new InvalidDataException($"GGUF array of {n} items");
                var size = FixedSize(itemType);
                if (size > 0) { Skip(r, (long)n * size); return null; }
                for (ulong k = 0; k < n; k++)
                {
                    if (itemType != 8) { ReadValue(r, itemType, depth + 1); continue; }
                    var len = r.ReadUInt64();
                    if (len > MaxString) throw new InvalidDataException($"GGUF string of {len} bytes");
                    Skip(r, (long)len);
                }
                return null;
            }
            case 10: return r.ReadUInt64();
            case 11: return r.ReadInt64();
            case 12: return r.ReadDouble();
            default: throw new InvalidDataException($"unknown GGUF value type {type}");
        }
    }
}
